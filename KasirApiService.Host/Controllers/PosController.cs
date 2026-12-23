using System.Globalization;
using System.Security.Claims;
using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using KasirApiService.Core.Services;
using KasirApiService.Host.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace KasirApiService.Host.Controllers;

[ApiController]
[Route("api/pos")]
[Authorize]
public sealed class PosController : ControllerBase
{
    private readonly PosService _pos;
    private readonly PricingPromoService _pricing;
    private readonly IFirebirdDbFactory _db;

    public PosController(PosService pos, PricingPromoService pricing, IFirebirdDbFactory db)
    {
        _pos = pos;
        _pricing = pricing;
        _db = db;
    }

    [HttpGet("quote")]
    public async Task<IActionResult> QuoteItem([FromQuery] string code, [FromQuery] decimal qty = 1, [FromQuery] string? customer = null, [FromQuery] string? unit = null)
    {
        var quote = await _pricing.QuoteItemAsync(code, qty, customer, unit);
        return quote is null ? NotFound(ApiResponse<object>.Fail("Barang tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(quote));
    }

    [HttpPost("sales")]
    [RequireMenu("MN0012")]
    public async Task<IActionResult> CreateSale([FromBody] CreateSaleRequest req)
    {
        try
        {
            var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
            var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
            return Ok(ApiResponse<object>.Ok(await _pos.CreateSaleAsync(req, kdKar, nmKar)));
        }
        catch (KeyNotFoundException ex) { return NotFound(ApiResponse<object>.Fail(ex.Message)); }
        catch (ArgumentException ex) { return BadRequest(ApiResponse<object>.Fail(ex.Message)); }
    }

    [HttpGet("sales")]
    [RequireMenu("MN0052")]
    public async Task<IActionResult> GetSales(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? q = null,
        [FromQuery] string? customer = null,
        [FromQuery] string? cashier = null,
        [FromQuery] string? payment = null,
        [FromQuery] string? paymentStatus = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 25,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        limit = Math.Clamp(limit, 1, 200);
        page = Math.Max(1, page);
        int skip = (page - 1) * limit;

        var dFrom = (from ?? DateTime.Today.AddDays(-30)).Date;
        var dTo = (to ?? DateTime.Today).Date;
        var qTrim = string.IsNullOrWhiteSpace(q) ? null : q.Trim().ToUpperInvariant();
        var cust = string.IsNullOrWhiteSpace(customer) ? null : customer.Trim().ToUpperInvariant();
        var cash = string.IsNullOrWhiteSpace(cashier) ? null : cashier.Trim().ToUpperInvariant();
        var pay = string.IsNullOrWhiteSpace(payment) ? "all" : payment.Trim().ToLowerInvariant();
        var paySt = string.IsNullOrWhiteSpace(paymentStatus) ? "all" : paymentStatus.Trim().ToLowerInvariant();

        var clauses = new List<string>
        {
            "TGL_TRANS >= @From AND TGL_TRANS < @ToNext",
            "COALESCE(TRIM(NOREF), '') = ''",
            "UPPER(TRIM(COALESCE(KODE, ''))) <> 'TR'",
            "NOT (UPPER(TRIM(NOTRANS)) STARTING WITH 'TR')"
        };
        if (qTrim is not null)
        {
            clauses.Add("(UPPER(NOTRANS) CONTAINING @Q OR UPPER(NAMA_PELANGGAN) CONTAINING @Q OR UPPER(KODE_PELANGGAN) CONTAINING @Q)");
        }
        if (cust is not null)
            clauses.Add("UPPER(TRIM(COALESCE(KODE_PELANGGAN, ''))) = @Cust");
        if (cash is not null)
            clauses.Add("UPPER(TRIM(COALESCE(KODE_KARYAWAN, ''))) = @Cash");
        switch (pay)
        {
            case "tunai":
                clauses.Add("COALESCE(NILAI_KARTU, 0) = 0 AND COALESCE(NILAI_VOUCHER, 0) = 0 AND COALESCE(NILAI_POIN, 0) = 0 AND COALESCE(STATUS_TERBAYAR, 1) = 1");
                break;
            case "nontunai":
                clauses.Add("(COALESCE(NILAI_KARTU, 0) > 0 OR COALESCE(NILAI_VOUCHER, 0) > 0 OR COALESCE(NILAI_POIN, 0) > 0)");
                break;
            case "kartu":
                clauses.Add("COALESCE(NILAI_KARTU, 0) > 0");
                break;
            case "voucher":
                clauses.Add("COALESCE(NILAI_VOUCHER, 0) > 0");
                break;
            case "poin":
                clauses.Add("COALESCE(NILAI_POIN, 0) > 0");
                break;
            case "kredit":
                clauses.Add("(UPPER(TRIM(COALESCE(CARA_BAYAR, ''))) = 'KREDIT' OR COALESCE(STATUS_TERBAYAR, 1) = 0)");
                break;
        }
        if (paySt == "lunas") clauses.Add("COALESCE(STATUS_TERBAYAR, 1) = 1");
        else if (paySt == "piutang") clauses.Add("COALESCE(STATUS_TERBAYAR, 1) = 0");

        var where = string.Join(" AND ", clauses);
        var param = new { From = dFrom, ToNext = dTo.AddDays(1), Q = qTrim, Cust = cust, Cash = cash };

        int total = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM TRANS_JUAL WHERE {where}", param);
        var summary = await conn.QueryFirstAsync<dynamic>($"""
            SELECT
                COALESCE(SUM(TOTAL_TRANS), 0) AS TOTAL_PENJUALAN,
                COALESCE(SUM(CASE WHEN COALESCE(NILAI_KARTU, 0) = 0 AND COALESCE(NILAI_VOUCHER, 0) = 0 AND COALESCE(NILAI_POIN, 0) = 0 AND COALESCE(STATUS_TERBAYAR, 1) = 1 THEN COALESCE(TOTAL_TRANS, 0) ELSE 0 END), 0) AS TOTAL_TUNAI,
                SUM(CASE WHEN COALESCE(NILAI_KARTU, 0) = 0 AND COALESCE(NILAI_VOUCHER, 0) = 0 AND COALESCE(NILAI_POIN, 0) = 0 AND COALESCE(STATUS_TERBAYAR, 1) = 1 THEN 1 ELSE 0 END) AS CNT_TUNAI,
                COALESCE(SUM(CASE WHEN COALESCE(NILAI_KARTU, 0) > 0 OR COALESCE(NILAI_VOUCHER, 0) > 0 OR COALESCE(NILAI_POIN, 0) > 0 THEN COALESCE(TOTAL_TRANS, 0) ELSE 0 END), 0) AS TOTAL_NON_TUNAI,
                SUM(CASE WHEN COALESCE(NILAI_KARTU, 0) > 0 OR COALESCE(NILAI_VOUCHER, 0) > 0 OR COALESCE(NILAI_POIN, 0) > 0 THEN 1 ELSE 0 END) AS CNT_NON_TUNAI,
                COALESCE(SUM(CASE WHEN COALESCE(STATUS_TERBAYAR, 1) = 0 THEN COALESCE(TOTAL_TRANS, 0) ELSE 0 END), 0) AS TOTAL_KREDIT,
                SUM(CASE WHEN COALESCE(STATUS_TERBAYAR, 1) = 0 THEN 1 ELSE 0 END) AS CNT_KREDIT
            FROM TRANS_JUAL
            WHERE {where}
            """, param);

        string dir = string.Equals(sortDir, "asc", StringComparison.OrdinalIgnoreCase) ? "ASC" : "DESC";
        string orderBy = sortBy?.ToLowerInvariant() switch
        {
            "col1" or "notrans" => $"NOTRANS {dir}",
            "col2" or "tanggal" => $"TGL_TRANS {dir}, NOTRANS {dir}",
            "col3" or "pelanggan" => $"COALESCE(NAMA_PELANGGAN, '') {dir}, NOTRANS DESC",
            "col4" or "metode" => $"COALESCE(CARA_BAYAR, '') {dir}, NOTRANS DESC",
            "col5" or "total" => $"COALESCE(TOTAL_TRANS, 0) {dir}, NOTRANS DESC",
            "col6" or "saldo" => $"COALESCE(TOTAL_KREDIT, 0) {dir}, NOTRANS DESC",
            _ => "TGL_TRANS DESC, NOTRANS DESC"
        };

        var rows = await conn.QueryAsync($"""
            SELECT FIRST {limit} SKIP {skip}
                TRIM(NOTRANS) AS NOTRANS,
                TRIM(KODE_KARYAWAN) AS KODE_KARYAWAN,
                TRIM(KODE_PELANGGAN) AS KODE_PELANGGAN,
                TRIM(NAMA_PELANGGAN) AS NAMA_PELANGGAN,
                TGL_TRANS,
                JAM_TRANS,
                TRIM(COALESCE(CARA_BAYAR, 'Tunai')) AS CARA_BAYAR,
                COALESCE(TOTAL_TRANS, 0) AS TOTAL_TRANS,
                COALESCE(TOTAL_TRANS, 0) AS TOTALJUAL,
                COALESCE(JML_BAYAR, 0) AS JML_BAYAR,
                COALESCE(NILAI_VOUCHER, 0) AS NILAI_VOUCHER,
                COALESCE(NILAI_KARTU, 0) AS NILAI_KARTU,
                COALESCE(NILAI_POIN, 0) AS NILAI_POIN,
                CASE
                    WHEN COALESCE(STATUS_TERBAYAR, 1) = 1 THEN 0
                    WHEN COALESCE(TOTAL_KREDIT, 0) > 0 THEN COALESCE(TOTAL_KREDIT, 0)
                    WHEN (COALESCE(TOTAL_TRANS, 0) - COALESCE(JML_BAYAR, 0) - COALESCE(NILAI_KARTU, 0) - COALESCE(NILAI_VOUCHER, 0) - COALESCE(NILAI_POIN, 0)) > 0
                        THEN (COALESCE(TOTAL_TRANS, 0) - COALESCE(JML_BAYAR, 0) - COALESCE(NILAI_KARTU, 0) - COALESCE(NILAI_VOUCHER, 0) - COALESCE(NILAI_POIN, 0))
                    ELSE 0
                END AS SISA_KREDIT,
                COALESCE(STATUS_TERBAYAR, 1) AS STATUS_TERBAYAR
            FROM TRANS_JUAL
            WHERE {where}
            ORDER BY {orderBy}
            """, param);
        return Ok(ApiResponse<object>.Ok(rows, new
        {
            Total = total,
            Page = page,
            Limit = limit,
            TotalPages = Math.Max(1, (int)Math.Ceiling(total / (double)limit)),
            HasMore = page * limit < total,
            TotalPenjualan = Convert.ToDecimal(summary.TOTAL_PENJUALAN),
            TotalTunai = Convert.ToDecimal(summary.TOTAL_TUNAI),
            CountTunai = Convert.ToInt32(summary.CNT_TUNAI),
            TotalNonTunai = Convert.ToDecimal(summary.TOTAL_NON_TUNAI),
            CountNonTunai = Convert.ToInt32(summary.CNT_NON_TUNAI),
            TotalKredit = Convert.ToDecimal(summary.TOTAL_KREDIT),
            CountKredit = Convert.ToInt32(summary.CNT_KREDIT)
        }));
    }

    [HttpGet("sales/{notrans}")]
    public async Task<IActionResult> GetSaleDetail(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var no = notrans.Trim();
        var headerRow = await conn.QueryFirstOrDefaultAsync("SELECT FIRST 1 * FROM TRANS_JUAL WHERE TRIM(NOTRANS) = @N", new { N = no });
        if (headerRow is null) return NotFound(ApiResponse<object>.Fail("Transaksi tidak ditemukan."));

        var headerDict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in (IDictionary<string, object?>)headerRow)
            headerDict[kv.Key] = kv.Value is string s ? s.Trim() : kv.Value;

        var details = await conn.QueryAsync("SELECT * FROM TRANS_JUAL_DETIL WHERE TRIM(NOTRANS) = @N ORDER BY URUTAN", new { N = no });
        var rawInstallments = (await conn.QueryAsync("SELECT * FROM TRANS_JUAL_CICILAN WHERE TRIM(NOTRANS) = @N ORDER BY SETORANKE", new { N = no })).ToList();

        decimal Dec(IDictionary<string, object?> d, string k) =>
            d.TryGetValue(k, out var v) && v is not null && v is not DBNull ? Convert.ToDecimal(v) : 0m;
        int Int(IDictionary<string, object?> d, string k) =>
            d.TryGetValue(k, out var v) && v is not null && v is not DBNull ? Convert.ToInt32(v) : 0;
        string Str(IDictionary<string, object?> d, string k) =>
            d.TryGetValue(k, out var v) && v is not null && v is not DBNull ? (Convert.ToString(v)?.Trim() ?? string.Empty) : string.Empty;
        DateTime? Dt(IDictionary<string, object?> d, string k) =>
            d.TryGetValue(k, out var v) && v is not null && v is not DBNull ? Convert.ToDateTime(v).Date : null;

        var today = DateTime.Today;
        var enrichedInstallments = new List<Dictionary<string, object?>>(rawInstallments.Count);
        decimal totalTagihanCicilan = 0m;
        decimal totalSudahDibayar = 0m;
        decimal totalSisaCicilan = 0m;
        int cicilanTerbayarCount = 0;

        foreach (var raw in rawInstallments)
        {
            var src = (IDictionary<string, object?>)raw;
            var item = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in src)
                item[kv.Key] = kv.Value is string s ? s.Trim() : kv.Value;

            int ke = Int(src, "SETORANKE");
            DateTime? jth = Dt(src, "TGLSETOR");
            DateTime? tglByr = Dt(src, "TGLBAYAR");
            decimal tagihan = Dec(src, "JMLBAYAR");
            decimal terbayarAmt = Dec(src, "JMLTERBAYAR");
            decimal pot = Dec(src, "POTONGAN");
            decimal denda = Dec(src, "DENDA");
            bool isPaid = Int(src, "TERBAYAR") == 1;
            if (isPaid && terbayarAmt <= 0m) terbayarAmt = Math.Max(0m, tagihan - pot);
            decimal sisa = isPaid ? 0m : Math.Max(0m, tagihan - terbayarAmt - pot);
            bool isOverdue = !isPaid && sisa > 0m && jth.HasValue && jth.Value < today;

            string ket = Str(src, "KETERANGAN");
            string? caraBayar = ExtractPaymentMethodFromNote(ket);
            if (string.IsNullOrWhiteSpace(caraBayar) && (isPaid || terbayarAmt > 0m))
                caraBayar = "Tunai";

            string status = isPaid || sisa <= 0m
                ? "Lunas"
                : terbayarAmt > 0m
                    ? "Sebagian"
                    : isOverdue
                        ? "Jatuh Tempo"
                        : "Belum Bayar";

            totalTagihanCicilan += tagihan;
            totalSudahDibayar += isPaid ? Math.Max(terbayarAmt, tagihan - pot) : terbayarAmt;
            totalSisaCicilan += sisa;
            if (isPaid || sisa <= 0m) cicilanTerbayarCount++;

            item["id"] = $"{no}#{ke}";
            item["setoranKe"] = ke;
            item["tglJatuhTempo"] = jth?.ToString("yyyy-MM-dd");
            item["tglBayar"] = tglByr?.ToString("yyyy-MM-dd");
            item["jmlTagihan"] = tagihan;
            item["jmlBayar"] = terbayarAmt;
            item["sisa"] = sisa;
            item["potongan"] = pot;
            item["denda"] = denda;
            item["caraBayar"] = caraBayar;
            item["status"] = status;
            item["isOverdue"] = isOverdue;
            item["keterangan"] = ket;
            enrichedInstallments.Add(item);
        }

        string kdPel = Str(headerDict, "KODE_PELANGGAN");
        DateTime? tglTrans = Dt(headerDict, "TGL_TRANS");
        decimal piutangLalu = 0m;
        if (!string.IsNullOrWhiteSpace(kdPel) && !kdPel.Equals("Tunai", StringComparison.OrdinalIgnoreCase))
        {
            piutangLalu = await conn.ExecuteScalarAsync<decimal?>(
                """
                SELECT COALESCE(SUM(
                    CASE WHEN COALESCE(c.TERBAYAR, 0) = 1 THEN 0
                         WHEN (COALESCE(c.JMLBAYAR, 0) - COALESCE(c.JMLTERBAYAR, 0) - COALESCE(c.POTONGAN, 0)) > 0
                              THEN (COALESCE(c.JMLBAYAR, 0) - COALESCE(c.JMLTERBAYAR, 0) - COALESCE(c.POTONGAN, 0))
                         ELSE 0 END
                ), 0)
                FROM TRANS_JUAL j
                JOIN TRANS_JUAL_CICILAN c ON c.NOTRANS = j.NOTRANS
                WHERE UPPER(TRIM(COALESCE(j.KODE_PELANGGAN, ''))) = UPPER(@Kp)
                  AND TRIM(j.NOTRANS) <> @No
                  AND (@Tgl IS NULL OR j.TGL_TRANS <= @Tgl)
                """,
                new { Kp = kdPel, No = no, Tgl = tglTrans }) ?? 0m;
        }

        decimal totalTrans = Dec(headerDict, "TOTAL_TRANS");
        decimal nilaiTunai = Dec(headerDict, "JML_BAYAR");
        decimal nilaiKartu = Dec(headerDict, "NILAI_KARTU");
        decimal nilaiVoucher = Dec(headerDict, "NILAI_VOUCHER");
        decimal nilaiPoin = Dec(headerDict, "NILAI_POIN");
        decimal biayaAdminPersen = Dec(headerDict, "BIAYA_ADMIN_PERSEN");
        decimal biayaAdminNilai = Dec(headerDict, "BIAYA_ADMIN");
        decimal totalKredit = Dec(headerDict, "TOTAL_KREDIT");
        if (totalKredit <= 0m && totalTagihanCicilan > 0m) totalKredit = totalTagihanCicilan;
        decimal kreditPokok = totalKredit > 0m
            ? Math.Max(0m, totalKredit - biayaAdminNilai)
            : Math.Max(0m, totalTrans - nilaiTunai - nilaiKartu - nilaiVoucher - nilaiPoin);
        int jmlCicilan = Int(headerDict, "JML_CICILAN");
        if (jmlCicilan <= 0 && enrichedInstallments.Count > 0) jmlCicilan = enrichedInstallments.Count;
        bool statusLunas = Int(headerDict, "STATUS_TERBAYAR") == 1;
        decimal sisaPiutang = statusLunas
            ? 0m
            : enrichedInstallments.Count > 0
                ? totalSisaCicilan
                : Math.Max(0m, totalKredit);

        string jenisJatuhTempo = Str(headerDict, "JNS_CICILAN");
        DateTime? tglJthTempo = Dt(headerDict, "TGL_JTH_TEMPO");

        // Tambahkan alias camelCase terstandar langsung di header (backward-compatible)
        headerDict["piutangLalu"] = piutangLalu;
        headerDict["kreditPokok"] = kreditPokok;
        headerDict["jenisJatuhTempo"] = string.IsNullOrWhiteSpace(jenisJatuhTempo) ? null : jenisJatuhTempo;
        headerDict["tglJatuhTempo"] = tglJthTempo?.ToString("yyyy-MM-dd");
        headerDict["biayaAdminPersen"] = biayaAdminPersen;
        headerDict["biayaAdminNilai"] = biayaAdminNilai;
        headerDict["totalKredit"] = totalKredit;
        headerDict["jmlCicilan"] = jmlCicilan;
        headerDict["cicilanTerbayar"] = cicilanTerbayarCount;
        headerDict["sudahDibayar"] = totalSudahDibayar;
        headerDict["sisaPiutang"] = sisaPiutang;
        headerDict["nilaiTunai"] = nilaiTunai;
        headerDict["nilaiKartu"] = nilaiKartu;
        headerDict["jenisKartu"] = Str(headerDict, "JNS_KARTU");
        headerDict["adminKartuPersen"] = Dec(headerDict, "ADMIN_KARTU_PERSEN");
        headerDict["adminKartuNilai"] = Dec(headerDict, "ADMIN_KARTU_NILAI");
        headerDict["nilaiVoucher"] = nilaiVoucher;
        headerDict["kodeVoucher"] = Str(headerDict, "KODE_VOUCHER");
        headerDict["nilaiPoin"] = nilaiPoin;
        headerDict["poinTukar"] = Int(headerDict, "POIN_TUKAR");

        var creditSummary = new
        {
            PiutangLalu = piutangLalu,
            KreditPokok = kreditPokok,
            JenisJatuhTempo = string.IsNullOrWhiteSpace(jenisJatuhTempo) ? null : jenisJatuhTempo,
            TglJatuhTempo = tglJthTempo?.ToString("yyyy-MM-dd"),
            BiayaAdminPersen = biayaAdminPersen,
            BiayaAdminNilai = biayaAdminNilai,
            TotalKredit = totalKredit,
            JmlCicilan = jmlCicilan,
            CicilanTerbayar = cicilanTerbayarCount,
            SudahDibayar = totalSudahDibayar,
            SisaPiutang = sisaPiutang
        };

        return Ok(ApiResponse<object>.Ok(new
        {
            Header = headerDict,
            CreditSummary = creditSummary,
            Details = details,
            Installments = enrichedInstallments
        }));
    }

    private static string? ExtractPaymentMethodFromNote(string note)
    {
        if (string.IsNullOrWhiteSpace(note) || !note.StartsWith('[')) return null;
        int end = note.IndexOf(']');
        if (end <= 1) return null;
        var inside = note[1..end];
        var first = inside.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return string.IsNullOrWhiteSpace(first) ? null : first;
    }

    [HttpGet("sales/{notrans}/receipt-pdf")]
    public async Task<IActionResult> GetSaleReceiptPdf(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var seting = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 NAMA_PERUSAHAAN, ALAMAT, KOTA, TELP, FAKTUR_HEADER1, FAKTUR_HEADER2, FAKTUR_FOOTER1, FAKTUR_FOOTER2, FAKTUR_FOOTER3 FROM SETING");
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM TRANS_JUAL WHERE TRIM(NOTRANS) = @N", new { N = notrans.Trim() });
        if (header is null) return NotFound(ApiResponse<object>.Fail("Transaksi tidak ditemukan."));
        var details = (await conn.QueryAsync("SELECT * FROM TRANS_JUAL_DETIL WHERE TRIM(NOTRANS) = @N ORDER BY URUTAN", new { N = notrans.Trim() })).ToList();

        var id = CultureInfo.GetCultureInfo("id-ID");
        string store = Convert.ToString(seting?.NAMA_PERUSAHAAN)?.Trim() ?? "TOKO";
        string alamat = $"{Convert.ToString(seting?.ALAMAT)?.Trim()} {Convert.ToString(seting?.KOTA)?.Trim()}".Trim();
        string telp = Convert.ToString(seting?.TELP)?.Trim() ?? "";
        string footer1 = Convert.ToString(seting?.FAKTUR_FOOTER1)?.Trim() ?? "Terima Kasih";
        string footer2 = Convert.ToString(seting?.FAKTUR_FOOTER2)?.Trim() ?? "";
        string no = Convert.ToString(header.NOTRANS)?.Trim() ?? notrans.Trim();
        string noref = Convert.ToString(header.NOREF)?.Trim() ?? "";
        bool isRetur = !string.IsNullOrWhiteSpace(noref);
        string tgl = header.TGL_TRANS is null or DBNull ? "-" : Convert.ToDateTime(header.TGL_TRANS).ToString("dd/MM/yyyy", id);
        string jam = Convert.ToString(header.JAM_TRANS)?.Trim() ?? "";
        string kasir = Convert.ToString(header.NAMA_KARYAWAN)?.Trim() ?? "-";
        string pel = Convert.ToString(header.NAMA_PELANGGAN)?.Trim() ?? "Tunai";
        string cb = Convert.ToString(header.CARA_BAYAR)?.Trim() ?? "Tunai";
        decimal total = header.TOTAL_TRANS is null or DBNull ? 0m : Convert.ToDecimal(header.TOTAL_TRANS);
        decimal disc = (header.POTONGAN is null or DBNull ? 0m : Convert.ToDecimal(header.POTONGAN)) + (header.DISKON is null or DBNull ? 0m : Convert.ToDecimal(header.DISKON));
        decimal biaya = header.BIAYA_LAIN is null or DBNull ? 0m : Convert.ToDecimal(header.BIAYA_LAIN);
        decimal vch = header.NILAI_VOUCHER is null or DBNull ? 0m : Convert.ToDecimal(header.NILAI_VOUCHER);
        decimal poinNil = header.NILAI_POIN is null or DBNull ? 0m : Convert.ToDecimal(header.NILAI_POIN);
        decimal dibayar = header.DIBAYAR is null or DBNull ? 0m : Convert.ToDecimal(header.DIBAYAR);
        if (dibayar == 0) dibayar = header.JML_BAYAR is null or DBNull ? 0m : Convert.ToDecimal(header.JML_BAYAR);
        decimal subtotal = total + disc - biaya + vch + poinNil;

        QuestPDF.Settings.License = LicenseType.Community;
        var doc = Document.Create(c =>
        {
            c.Page(p =>
            {
                p.ContinuousSize(80, Unit.Millimetre);
                p.Margin(4, Unit.Millimetre);
                p.DefaultTextStyle(t => t.FontSize(8).FontColor(Colors.Black));
                p.Content().Column(col =>
                {
                    col.Spacing(2);
                    col.Item().AlignCenter().Text(store).FontSize(12).Bold();
                    if (!string.IsNullOrEmpty(alamat)) col.Item().AlignCenter().Text(alamat).FontSize(7);
                    if (!string.IsNullOrEmpty(telp)) col.Item().AlignCenter().Text($"Telp: {telp}").FontSize(7);
                    col.Item().PaddingVertical(2).LineHorizontal(0.5f).LineColor(Colors.Grey.Darken2);
                    col.Item().AlignCenter().Text(isRetur ? "BUKTI RETUR PENJUALAN" : "STRUK PENJUALAN").Bold().FontSize(9);
                    col.Item().Text($"No    : {no}");
                    if (isRetur) col.Item().Text($"Ref   : {noref}");
                    col.Item().Text($"Tgl   : {tgl} {jam}");
                    col.Item().Text($"Kasir : {kasir}");
                    col.Item().Text($"Cust  : {pel} ({cb})");
                    col.Item().PaddingVertical(2).LineHorizontal(0.5f).LineColor(Colors.Grey.Darken2);

                    foreach (var d in details)
                    {
                        string nm = Convert.ToString(d.NAMA_BARANG)?.Trim() ?? "-";
                        decimal q = d.QTY is null or DBNull ? 0m : Convert.ToDecimal(d.QTY);
                        decimal hj = d.HRG_JUAL is null or DBNull ? 0m : Convert.ToDecimal(d.HRG_JUAL);
                        decimal sub = d.SUBTOTAL is null or DBNull ? q * hj : Convert.ToDecimal(d.SUBTOTAL);
                        col.Item().Text(nm).Bold();
                        col.Item().Row(r =>
                        {
                            r.RelativeItem().Text($"{q:N0} x Rp {hj.ToString("N0", id)}");
                            r.ConstantItem(65).AlignRight().Text($"Rp {sub.ToString("N0", id)}");
                        });
                    }

                    col.Item().PaddingVertical(2).LineHorizontal(0.5f).LineColor(Colors.Grey.Darken2);
                    void Line(string lbl, string val, bool bold = false)
                    {
                        col.Item().Row(r =>
                        {
                            var t1 = r.RelativeItem().Text(lbl);
                            var t2 = r.ConstantItem(75).AlignRight().Text(val);
                            if (bold) { t1.Bold(); t2.Bold().FontSize(9); }
                        });
                    }
                    Line("Subtotal", $"Rp {subtotal.ToString("N0", id)}");
                    if (disc > 0) Line("Diskon", $"-Rp {disc.ToString("N0", id)}");
                    if (vch > 0) Line("Voucher", $"-Rp {vch.ToString("N0", id)}");
                    if (poinNil > 0) Line("Poin Tukar", $"-Rp {poinNil.ToString("N0", id)}");
                    if (biaya > 0) Line("Biaya Lain", $"Rp {biaya.ToString("N0", id)}");
                    Line("TOTAL", $"Rp {total.ToString("N0", id)}", true);
                    Line("Dibayar", $"Rp {dibayar.ToString("N0", id)}");
                    Line("Kembali", $"Rp {Math.Max(0, dibayar - total).ToString("N0", id)}");
                    col.Item().PaddingVertical(3).LineHorizontal(0.5f).LineColor(Colors.Grey.Darken2);
                    col.Item().AlignCenter().Text(footer1).FontSize(7.5f).Bold();
                    if (!string.IsNullOrEmpty(footer2)) col.Item().AlignCenter().Text(footer2).FontSize(7);
                });
            });
        });

        var bytes = doc.GeneratePdf();
        return File(bytes, "application/pdf", $"struk_{no}.pdf");
    }

    [HttpGet("sales/{notrans}/receipt-payload")]
    public async Task<IActionResult> GetReceiptPayload(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var seting = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 NAMA_PERUSAHAAN, ALAMAT, KOTA, TELP, FAKTUR_HEADER1, FAKTUR_HEADER2, FAKTUR_FOOTER1, FAKTUR_FOOTER2, FAKTUR_FOOTER3 FROM SETING");
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM TRANS_JUAL WHERE TRIM(NOTRANS) = @N", new { N = notrans.Trim() });
        if (header is null) return NotFound(ApiResponse<object>.Fail("Transaksi tidak ditemukan."));
        var details = await conn.QueryAsync("SELECT * FROM TRANS_JUAL_DETIL WHERE TRIM(NOTRANS) = @N ORDER BY URUTAN", new { N = notrans.Trim() });
        return Ok(ApiResponse<object>.Ok(new { Store = seting, Transaction = header, Items = details }));
    }

    [HttpPost("barcode-payload")]
    [RequireMenu("MN0040")]
    public async Task<IActionResult> GetBarcodePayload([FromBody] BarcodePrintRequest req)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var labels = new List<object>();
        foreach (var item in req.Items)
        {
            var b = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(BARCODE) AS BARCODE, TRIM(ALIAS) AS ALIAS, TRIM(NAMA_BARANG) AS NAMA_BARANG, HRG_JUAL FROM BARANG WHERE TRIM(KODE_BARANG) = @K",
                new { K = item.KodeBarang.Trim() });
            if (b is null) continue;
            for (int i = 0; i < Math.Clamp(item.Copies, 1, 500); i++)
                labels.Add(new { b.KODE_BARANG, b.BARCODE, Alias = b.ALIAS ?? b.NAMA_BARANG, HrgJual = b.HRG_JUAL });
        }
        return Ok(ApiResponse<object>.Ok(new { Columns = 3, Labels = labels }));
    }

    [HttpGet("pending")]
    public async Task<IActionResult> GetPending()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("SELECT * FROM DETIL_PENDING ORDER BY NOTRANS, URUTAN")));
    }

    [HttpPost("pending")]
    [RequireMenu("MN0012")]
    public async Task<IActionResult> SavePending([FromBody] PendingSaleRequest req) =>
        Ok(ApiResponse<object>.Ok(new { Notrans = await _pos.SavePendingAsync(req) }));

    [HttpDelete("pending/{notrans}")]
    [RequireMenu("MN0012")]
    public async Task<IActionResult> DeletePending(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("DELETE FROM TRANS_PENDING WHERE TRIM(NOTRANS) = @N", new { N = notrans.Trim() });
        return Ok(ApiResponse<object>.Ok(new { Deleted = true }));
    }

    [HttpPost("returns")]
    [RequireMenu("MN0014")]
    public async Task<IActionResult> CreateReturn([FromBody] SaleReturnRequest req)
    {
        try
        {
            var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
            var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
            return Ok(ApiResponse<object>.Ok(await _pos.CreateReturnAsync(req, kdKar, nmKar)));
        }
        catch (KeyNotFoundException ex) { return NotFound(ApiResponse<object>.Fail(ex.Message)); }
        catch (ArgumentException ex) { return BadRequest(ApiResponse<object>.Fail(ex.Message)); }
        catch (InvalidOperationException ex) { return BadRequest(ApiResponse<object>.Fail(ex.Message)); }
    }

    [HttpGet("returns/{notrans}")]
    [RequireMenu("MN0095")]
    public async Task<IActionResult> GetSaleReturnDetail(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var no = notrans.Trim();
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 * FROM TRANS_JUAL WHERE TRIM(NOTRANS) = @N AND (UPPER(TRIM(COALESCE(KODE, ''))) = 'TR' OR COALESCE(TRIM(NOREF), '') <> '')",
            new { N = no });
        if (header is null) return NotFound(ApiResponse<object>.Fail("Bukti retur penjualan tidak ditemukan."));
        var items = await conn.QueryAsync("SELECT * FROM TRANS_JUAL_DETIL WHERE TRIM(NOTRANS) = @N ORDER BY URUTAN", new { N = no });
        return Ok(ApiResponse<object>.Ok(new { Header = header, Items = items }));
    }

    [HttpGet("receivables")]
    [RequireMenu("MN0054")]
    public async Task<IActionResult> GetReceivables([FromQuery] string? customer = null, [FromQuery] string? status = "unpaid")
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var clauses = new List<string> { "UPPER(TRIM(COALESCE(j.CARA_BAYAR, ''))) = 'KREDIT'" };
        if (!string.IsNullOrWhiteSpace(customer))
            clauses.Add("UPPER(TRIM(COALESCE(j.KODE_PELANGGAN, ''))) = UPPER(@Cust)");

        var sql = $"""
            SELECT
                TRIM(j.NOTRANS) AS NOTRANS,
                j.TGL_TRANS,
                j.TGL_TRANS AS TGLTRANS,
                TRIM(COALESCE(j.CARA_BAYAR, 'Kredit')) AS CARA_BAYAR,
                j.TGL_JTH_TEMPO,
                TRIM(COALESCE(j.JNS_CICILAN, '')) AS JNS_CICILAN,
                TRIM(COALESCE(j.KODE_PELANGGAN, '')) AS KODE_PELANGGAN,
                TRIM(COALESCE(j.NAMA_PELANGGAN, '')) AS NAMA_PELANGGAN,
                COALESCE(j.TOTAL_TRANS, 0) AS TOTAL_TRANS,
                COALESCE(j.TOTAL_KREDIT, 0) AS TOTAL_KREDIT,
                COALESCE(j.BIAYA_ADMIN_PERSEN, 0) AS BIAYA_ADMIN_PERSEN,
                COALESCE(j.BIAYA_ADMIN, 0) AS BIAYA_ADMIN,
                COALESCE(j.JML_CICILAN, 0) AS HDR_JML_CICILAN,
                COALESCE(j.STATUS_TERBAYAR, 0) AS STATUS_TERBAYAR
            FROM TRANS_JUAL j
            WHERE {string.Join(" AND ", clauses)}
            ORDER BY j.TGL_TRANS DESC, j.NOTRANS DESC
            """;

        var headers = (await conn.QueryAsync<dynamic>(sql, new { Cust = customer?.Trim() })).ToList();
        var allInstallments = (await conn.QueryAsync<dynamic>("""
            SELECT TRIM(NOTRANS) AS NOTRANS, SETORANKE, TGLSETOR,
                   COALESCE(JMLBAYAR, 0) AS JMLBAYAR,
                   COALESCE(JMLTERBAYAR, 0) AS JMLTERBAYAR,
                   COALESCE(POTONGAN, 0) AS POTONGAN,
                   COALESCE(TERBAYAR, 0) AS TERBAYAR
            FROM TRANS_JUAL_CICILAN
            ORDER BY NOTRANS, SETORANKE
            """)).ToList();

        var instByNo = allInstallments
            .GroupBy(x => (string)x.NOTRANS, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var st = string.IsNullOrWhiteSpace(status) ? "unpaid" : status.Trim().ToLowerInvariant();
        var today = DateTime.Today;
        var results = new List<Dictionary<string, object?>>();

        foreach (var h in headers)
        {
            string no = (string)h.NOTRANS;
            instByNo.TryGetValue(no, out var list);
            list ??= [];

            int jmlCicilan = list.Count > 0 ? list.Count : Convert.ToInt32(h.HDR_JML_CICILAN);
            int cicilanTerbayar = 0;
            decimal jmlPiutang = 0m;
            decimal jmlBayar = 0m;
            decimal jmlSaldo = 0m;
            DateTime? nextDueDate = null;
            decimal nextInstallmentAmount = 0m;
            int? nextSetoranKe = null;

            foreach (var c in list)
            {
                decimal tagihan = Convert.ToDecimal(c.JMLBAYAR);
                decimal terbayarAmt = Convert.ToDecimal(c.JMLTERBAYAR);
                decimal pot = Convert.ToDecimal(c.POTONGAN);
                bool paid = Convert.ToInt32(c.TERBAYAR) == 1;
                if (paid && terbayarAmt <= 0m) terbayarAmt = Math.Max(0m, tagihan - pot);
                decimal sisa = paid ? 0m : Math.Max(0m, tagihan - terbayarAmt - pot);

                jmlPiutang += tagihan;
                jmlBayar += paid ? Math.Max(terbayarAmt, tagihan - pot) : terbayarAmt;
                jmlSaldo += sisa;
                if (paid || sisa <= 0m)
                {
                    cicilanTerbayar++;
                }
                else if (nextSetoranKe is null)
                {
                    nextSetoranKe = Convert.ToInt32(c.SETORANKE);
                    nextDueDate = c.TGLSETOR is null or DBNull ? null : Convert.ToDateTime(c.TGLSETOR).Date;
                    nextInstallmentAmount = sisa;
                }
            }

            decimal totalKredit = Convert.ToDecimal(h.TOTAL_KREDIT);
            if (totalKredit <= 0m) totalKredit = jmlPiutang > 0m ? jmlPiutang : Convert.ToDecimal(h.TOTAL_TRANS);
            if (jmlPiutang <= 0m) jmlPiutang = totalKredit;
            if (list.Count == 0 && Convert.ToInt32(h.STATUS_TERBAYAR) == 0) jmlSaldo = totalKredit;

            if (st == "unpaid" && jmlSaldo <= 0m) continue;
            if (st == "paid" && jmlSaldo > 0m) continue;

            DateTime? tglJth = h.TGL_JTH_TEMPO is null or DBNull ? null : Convert.ToDateTime(h.TGL_JTH_TEMPO).Date;
            DateTime? effectiveDue = nextDueDate ?? tglJth;
            bool isOverdue = jmlSaldo > 0m && effectiveDue.HasValue && effectiveDue.Value < today;

            results.Add(new Dictionary<string, object?>
            {
                ["NOTRANS"] = no,
                ["TGL_TRANS"] = h.TGL_TRANS,
                ["TGLTRANS"] = h.TGLTRANS,
                ["CARA_BAYAR"] = (string)h.CARA_BAYAR,
                ["TGL_JATUH_TEMPO"] = tglJth?.ToString("yyyy-MM-dd") ?? string.Empty,
                ["KODE_PELANGGAN"] = (string)h.KODE_PELANGGAN,
                ["NAMA_PELANGGAN"] = (string)h.NAMA_PELANGGAN,
                ["JML_CICILAN"] = jmlCicilan,
                ["JML_PIUTANG"] = jmlPiutang,
                ["JML_BAYAR"] = jmlBayar,
                ["JML_SALDO"] = jmlSaldo,
                // Metadata tambahan untuk Android & Desktop
                ["jmlCicilan"] = jmlCicilan,
                ["cicilanTerbayar"] = cicilanTerbayar,
                ["totalKredit"] = totalKredit,
                ["biayaAdminPersen"] = Convert.ToDecimal(h.BIAYA_ADMIN_PERSEN),
                ["biayaAdminNilai"] = Convert.ToDecimal(h.BIAYA_ADMIN),
                ["jenisJatuhTempo"] = string.IsNullOrWhiteSpace((string)h.JNS_CICILAN) ? null : (string)h.JNS_CICILAN,
                ["nextDueDate"] = effectiveDue?.ToString("yyyy-MM-dd"),
                ["nextInstallmentAmount"] = nextInstallmentAmount,
                ["nextSetoranKe"] = nextSetoranKe,
                ["isOverdue"] = isOverdue
            });
        }

        return Ok(ApiResponse<object>.Ok(results));
    }

    [HttpPost("receivables/{notrans}/pay")]
    [RequireMenu("MN0013")]
    public async Task<IActionResult> PayReceivable(string notrans, [FromBody] InstallmentPayRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _pos.PayReceivableAsync(notrans, req, kdKar, nmKar)));
    }

    [HttpPost("receivables/batch-pay")]
    [RequireMenu("MN0013")]
    public async Task<IActionResult> BatchPayReceivables([FromBody] BatchReceivablePayRequest req)
    {
        if (req.Items is null || req.Items.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Daftar pembayaran piutang tidak boleh kosong."));

        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        var results = new List<object>();
        foreach (var item in req.Items)
        {
            var res = await _pos.PayReceivableAsync(item.Notrans, new InstallmentPayRequest
            {
                SetoranKe = item.SetoranKe,
                JmlBayar = item.JmlBayar,
                Potongan = item.Potongan,
                Denda = item.Denda,
                CaraBayar = item.CaraBayar,
                TglBayar = item.TglBayar,
                KodeBank = item.KodeBank,
                NoRef = item.NoRef,
                Keterangan = item.Keterangan
            }, kdKar, nmKar);
            results.Add(res);
        }

        return Ok(ApiResponse<object>.Ok(new { Count = results.Count, Results = results }));
    }

    [HttpPost("points/redeem")]
    [RequireMenu("MN0016")]
    public async Task<IActionResult> RedeemPoints([FromBody] PointOrGiftRedeemRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _pos.RedeemPointsAsync(req, kdKar)));
    }

    [HttpPost("gifts")]
    [RequireMenu("MN0017")]
    public async Task<IActionResult> GiveGift([FromBody] PointOrGiftRedeemRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _pos.GiveGiftAsync(req, kdKar)));
    }

    [HttpGet("vouchers/{kode}")]
    public async Task<IActionResult> CheckVoucher(string kode)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var v = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 * FROM VOUCHER WHERE TRIM(KODE_VOUCHER) = @K AND STATUS = 1 AND CURRENT_DATE BETWEEN TGL_MULAI AND TGL_AKHIR",
            new { K = kode.Trim() });
        return v is null ? NotFound(ApiResponse<object>.Fail("Voucher tidak valid atau sudah kedaluwarsa.")) : Ok(ApiResponse<object>.Ok(v));
    }

    [HttpGet("service-orders")]
    [RequireMenu("MN0020")]
    public async Task<IActionResult> GetServiceOrders()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("SELECT FIRST 100 * FROM TRANS_SERVICE ORDER BY TID DESC")));
    }

    [HttpPost("service-orders")]
    [RequireMenu("MN0020")]
    public async Task<IActionResult> CreateServiceOrder([FromBody] ServiceOrderRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var prefik = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(PREFIK_SERVICE) FROM SETING") ?? "SV";
        var tid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_TRANS_SERVICE_ID, 0) + 1 FROM RDB$DATABASE");
        string notrans = $"{prefik}{DateTime.Now:yyMMdd}{tid:D6}";
        decimal jmlBayar = (req.Biaya * req.Qty) - req.DiskonNilai;

        await conn.ExecuteAsync("""
            INSERT INTO TRANS_SERVICE (KODE, NOTRANS, KODE_SERVICE, KETERANGAN, KODE_KARYAWAN, NAMA_KARYAWAN, TGL_TERIMA, BIAYA, QTY, DISKON_NILAI, JMLBAYAR, STATUS, KODE_PELANGGAN, NAMA_PELANGGAN, STATUS_TERBAYAR)
            VALUES (@Kd, @No, @Ks, @Ket, @KdKar, @NmKar, CURRENT_DATE, @Biaya, @Qty, @Disc, @Bayar, @St, @Kp, @Np, 1)
            """, new { Kd = prefik, No = notrans, Ks = req.KodeService, Ket = req.Keterangan ?? "", KdKar = kdKar, NmKar = nmKar, req.Biaya, req.Qty, Disc = req.DiskonNilai, Bayar = jmlBayar, St = req.Status, Kp = req.KodePelanggan, Np = req.NamaPelanggan });

        return Ok(ApiResponse<object>.Ok(new { Notrans = notrans, JmlBayar = jmlBayar }));
    }
}
