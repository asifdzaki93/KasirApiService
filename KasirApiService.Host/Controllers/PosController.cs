using System.Globalization;
using System.Security.Claims;
using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using KasirApiService.Core.Reports;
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
    private readonly JwtAuthService _jwt;

    public PosController(PosService pos, PricingPromoService pricing, IFirebirdDbFactory db, JwtAuthService jwt)
    {
        _pos = pos;
        _pricing = pricing;
        _db = db;
        _jwt = jwt;
    }

    [HttpGet("quote")]
    public async Task<IActionResult> QuoteItem(
        [FromQuery] string code,
        [FromQuery] decimal qty = 1,
        [FromQuery] string? customer = null,
        [FromQuery] string? unit = null,
        [FromServices] MasterCatalogService catalog = null!)
    {
        var quote = await _pricing.QuoteItemAsync(code, qty, customer, unit);
        if (quote is null)
            return NotFound(ApiResponse<object>.Fail("Barang tidak ditemukan."));

        if (catalog is not null)
        {
            var imgUrl = await catalog.GetItemImageUrlAsync(quote.KodeBarang);
            if (!string.IsNullOrWhiteSpace(imgUrl))
                quote.ImageUrl = imgUrl.Contains("size=", StringComparison.OrdinalIgnoreCase)
                    ? imgUrl
                    : $"{imgUrl}&size=thumb";
        }
        return Ok(ApiResponse<object>.Ok(quote));
    }

    [HttpGet("cart-promo")]
    public async Task<IActionResult> EvaluateCartPromo([FromQuery] decimal total)
    {
        var promo = await _pricing.EvaluateCartTotalPromoAsync(total);
        return Ok(ApiResponse<object?>.Ok(promo));
    }

    [HttpPost("sales")]
    [RequireMenu("MN0012")]
    public async Task<IActionResult> CreateSale([FromBody] CreateSaleRequest req)
    {
        try
        {
            var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
            var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
            var role = User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
            bool callerPriv = role.Equals("Administrator", StringComparison.OrdinalIgnoreCase)
                || role.Equals("Supervisor", StringComparison.OrdinalIgnoreCase);

            string? supId = null;
            string? supName = null;
            if (!string.IsNullOrWhiteSpace(req.SupervisorOverrideToken)
                && _jwt.TryValidateSupervisorOverrideToken(req.SupervisorOverrideToken, out var vId, out var vName))
            {
                supId = vId;
                supName = vName;
            }

            return Ok(ApiResponse<object>.Ok(await _pos.CreateSaleAsync(req, kdKar, nmKar, callerPriv, supId, supName)));
        }
        catch (KeyNotFoundException ex) { return NotFound(ApiResponse<object>.Fail(ex.Message)); }
        catch (ArgumentException ex) { return BadRequest(ApiResponse<object>.Fail(ex.Message)); }
        catch (InvalidOperationException ex) { return BadRequest(ApiResponse<object>.Fail(ex.Message)); }
    }

    [HttpPost("audit-event")]
    [RequireMenu("MN0012")]
    public async Task<IActionResult> RecordPosAuditEvent([FromBody] PosAuditEventRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        string supNote = "";
        if (!string.IsNullOrWhiteSpace(req.SupervisorOverrideToken)
            && _jwt.TryValidateSupervisorOverrideToken(req.SupervisorOverrideToken, out var supId, out var supName))
        {
            supNote = $" · Supervisor: {supId} ({supName})";
        }
        string target = string.IsNullOrWhiteSpace(req.Target) ? "POS" : req.Target.Trim();
        string ket = $"{(req.Keterangan ?? "Aktivitas POS").Trim()} · Kasir: {kdKar} ({nmKar}){supNote}";
        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await UserLogService.WriteAsync(conn, tx, kdKar, target, ket, string.IsNullOrWhiteSpace(req.Aksi) ? "OVERRIDE" : req.Aksi.Trim());
        });
        return Ok(ApiResponse<object>.Ok(new { Recorded = true }));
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
                COALESCE(SUM(CASE
                    WHEN COALESCE(STATUS_TERBAYAR, 1) = 1
                     AND (COALESCE(TOTAL_TRANS, 0) - COALESCE(NILAI_KARTU, 0) - COALESCE(NILAI_VOUCHER, 0) - COALESCE(NILAI_POIN, 0)) > 0
                    THEN (COALESCE(TOTAL_TRANS, 0) - COALESCE(NILAI_KARTU, 0) - COALESCE(NILAI_VOUCHER, 0) - COALESCE(NILAI_POIN, 0))
                    ELSE 0
                END), 0) AS TOTAL_TUNAI,
                SUM(CASE
                    WHEN COALESCE(STATUS_TERBAYAR, 1) = 1
                     AND (COALESCE(TOTAL_TRANS, 0) - COALESCE(NILAI_KARTU, 0) - COALESCE(NILAI_VOUCHER, 0) - COALESCE(NILAI_POIN, 0)) > 0
                    THEN 1 ELSE 0
                END) AS CNT_TUNAI,
                COALESCE(SUM(COALESCE(NILAI_KARTU, 0) + COALESCE(NILAI_VOUCHER, 0) + COALESCE(NILAI_POIN, 0)), 0) AS TOTAL_NON_TUNAI,
                SUM(CASE WHEN COALESCE(NILAI_KARTU, 0) > 0 OR COALESCE(NILAI_VOUCHER, 0) > 0 OR COALESCE(NILAI_POIN, 0) > 0 THEN 1 ELSE 0 END) AS CNT_NON_TUNAI,
                COALESCE(SUM(CASE WHEN COALESCE(STATUS_TERBAYAR, 1) = 0 THEN COALESCE(TOTAL_TRANS, 0) ELSE 0 END), 0) AS TOTAL_KREDIT,
                SUM(CASE WHEN COALESCE(STATUS_TERBAYAR, 1) = 0 THEN 1 ELSE 0 END) AS CNT_KREDIT,
                COALESCE(SUM(COALESCE(NILAI_KARTU, 0)), 0) AS TOTAL_KARTU,
                COALESCE(SUM(CASE WHEN COALESCE(NILAI_KARTU, 0) > 0 AND (UPPER(TRIM(COALESCE(KODE_BANK, ''))) = 'QRIS' OR UPPER(TRIM(COALESCE(JNS_KARTU, ''))) = 'QRIS') THEN COALESCE(NILAI_KARTU, 0) ELSE 0 END), 0) AS TOTAL_QRIS,
                SUM(CASE WHEN COALESCE(NILAI_KARTU, 0) > 0 AND (UPPER(TRIM(COALESCE(KODE_BANK, ''))) = 'QRIS' OR UPPER(TRIM(COALESCE(JNS_KARTU, ''))) = 'QRIS') THEN 1 ELSE 0 END) AS CNT_QRIS,
                COALESCE(SUM(CASE WHEN COALESCE(NILAI_KARTU, 0) > 0 AND UPPER(TRIM(COALESCE(KODE_BANK, ''))) <> 'QRIS' AND UPPER(TRIM(COALESCE(JNS_KARTU, ''))) <> 'QRIS' THEN COALESCE(NILAI_KARTU, 0) ELSE 0 END), 0) AS TOTAL_EDC,
                SUM(CASE WHEN COALESCE(NILAI_KARTU, 0) > 0 AND UPPER(TRIM(COALESCE(KODE_BANK, ''))) <> 'QRIS' AND UPPER(TRIM(COALESCE(JNS_KARTU, ''))) <> 'QRIS' THEN 1 ELSE 0 END) AS CNT_EDC,
                COALESCE(SUM(COALESCE(NILAI_VOUCHER, 0)), 0) AS TOTAL_VOUCHER,
                COALESCE(SUM(COALESCE(NILAI_POIN, 0)), 0) AS TOTAL_POIN,
                COALESCE(SUM(COALESCE(ADMIN_KARTU_NILAI, 0)), 0) AS TOTAL_ADMIN_KARTU,
                COALESCE(SUM(CASE
                    WHEN COALESCE(NILAI_KARTU, 0) > 0 THEN
                        COALESCE(NILAI_KARTU, 0) * COALESCE(
                            NULLIF((SELECT FIRST 1 COALESCE(b.BIAYA_ADMIN, 0) FROM BANK b WHERE UPPER(TRIM(b.KODE_BANK)) = UPPER(TRIM(TRANS_JUAL.KODE_BANK))), 0),
                            COALESCE(ADMIN_KARTU_PERSEN, 0)
                        ) / 100.0
                    ELSE 0
                END), 0) AS EST_MDR_KARTU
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
                COALESCE(ADMIN_KARTU_NILAI, 0) AS ADMIN_KARTU_NILAI,
                COALESCE(ADMIN_KARTU_PERSEN, 0) AS ADMIN_KARTU_PERSEN,
                TRIM(COALESCE(KODE_BANK, '')) AS KODE_BANK,
                TRIM(COALESCE(JNS_KARTU, '')) AS JNS_KARTU,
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
        decimal totalKartu = Convert.ToDecimal(summary.TOTAL_KARTU);
        decimal totalAdminKartu = Convert.ToDecimal(summary.TOTAL_ADMIN_KARTU);
        decimal estMdrKartu = Math.Round(Convert.ToDecimal(summary.EST_MDR_KARTU), 0, MidpointRounding.AwayFromZero);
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
            CountKredit = Convert.ToInt32(summary.CNT_KREDIT),
            TotalKartu = totalKartu,
            TotalQris = Convert.ToDecimal(summary.TOTAL_QRIS),
            CountQris = Convert.ToInt32(summary.CNT_QRIS),
            TotalEdc = Convert.ToDecimal(summary.TOTAL_EDC),
            CountEdc = Convert.ToInt32(summary.CNT_EDC),
            TotalVoucher = Convert.ToDecimal(summary.TOTAL_VOUCHER),
            TotalPoin = Convert.ToDecimal(summary.TOTAL_POIN),
            TotalAdminKartu = totalAdminKartu,
            TotalPokokKartu = Math.Max(0m, totalKartu - totalAdminKartu),
            EstMdrKartu = estMdrKartu,
            EstMasukBank = Math.Max(0m, totalKartu - estMdrKartu)
        }));
    }

    [HttpGet("sales/{notrans}")]
    public async Task<IActionResult> GetSaleDetail(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var no = notrans.Trim();
        var headerRow = await conn.QueryFirstOrDefaultAsync("SELECT FIRST 1 * FROM TRANS_JUAL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)", new { N = no });
        if (headerRow is null) return NotFound(ApiResponse<object>.Fail("Transaksi tidak ditemukan."));

        var headerDict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in (IDictionary<string, object?>)headerRow)
            headerDict[kv.Key] = kv.Value is string s ? s.Trim() : kv.Value;

        var details = await conn.QueryAsync("SELECT * FROM TRANS_JUAL_DETIL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N) ORDER BY URUTAN", new { N = no });
        var rawInstallments = (await conn.QueryAsync("SELECT * FROM TRANS_JUAL_CICILAN WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N) ORDER BY SETORANKE", new { N = no })).ToList();

        decimal Dec(IDictionary<string, object?> d, string k) =>
            d.TryGetValue(k, out var v) && v is not null && v is not DBNull ? Convert.ToDecimal(v) : 0m;
        int Int(IDictionary<string, object?> d, string k) =>
            d.TryGetValue(k, out var v) && v is not null && v is not DBNull ? Convert.ToInt32(v) : 0;
        string Str(IDictionary<string, object?> d, string k) =>
            d.TryGetValue(k, out var v) && v is not null && v is not DBNull ? (Convert.ToString(v)?.Trim() ?? string.Empty) : string.Empty;
        DateTime? Dt(IDictionary<string, object?> d, string k) =>
            d.TryGetValue(k, out var v) && v is not null && v is not DBNull ? Convert.ToDateTime(v).Date : null;

        var detailsList = details.ToList();
        decimal subtotalItems = 0m;
        foreach (var d in detailsList)
        {
            var ds = (IDictionary<string, object?>)d;
            decimal sub = Dec(ds, "SUBTOTAL");
            if (sub <= 0m)
            {
                decimal q = Dec(ds, "QTY");
                if (q <= 0m) q = Dec(ds, "QTY_JUAL");
                sub = q * Dec(ds, "HRG_JUAL");
            }
            subtotalItems += sub;
        }

        var today = DateTime.Today;
        var enrichedInstallments = new List<Dictionary<string, object?>>(rawInstallments.Count);
        decimal totalTagihanCicilan = 0m;
        decimal totalPotonganCicilan = 0m;
        decimal totalDendaCicilan = 0m;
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
            decimal kewajiban = tagihan + denda;
            decimal maxCash = Math.Max(0m, kewajiban - pot);
            decimal effPaid = isPaid ? maxCash : Math.Min(terbayarAmt, maxCash);
            decimal sisa = isPaid ? 0m : Math.Max(0m, kewajiban - effPaid - pot);
            bool isOverdue = !isPaid && sisa > 0m && jth.HasValue && jth.Value < today;

            string ket = Str(src, "KETERANGAN");
            string? caraBayar = ExtractPaymentMethodFromNote(ket);
            if (string.IsNullOrWhiteSpace(caraBayar) && (isPaid || effPaid > 0m))
                caraBayar = "Tunai";

            string status = isPaid || sisa <= 0m
                ? "Lunas"
                : effPaid > 0m
                    ? "Sebagian"
                    : isOverdue
                        ? "Jatuh Tempo"
                        : "Belum Bayar";

            totalTagihanCicilan += tagihan;
            totalPotonganCicilan += pot;
            totalDendaCicilan += denda;
            totalSudahDibayar += effPaid;
            totalSisaCicilan += sisa;
            if (isPaid || sisa <= 0m) cicilanTerbayarCount++;

            item["id"] = $"{no}#{ke}";
            item["setoranKe"] = ke;
            item["tglJatuhTempo"] = jth?.ToString("yyyy-MM-dd");
            item["tglBayar"] = tglByr?.ToString("yyyy-MM-dd");
            item["jmlTagihan"] = tagihan;
            item["jmlBayar"] = effPaid;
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
                         WHEN ((COALESCE(c.JMLBAYAR, 0) + COALESCE(c.DENDA, 0)) - COALESCE(c.JMLTERBAYAR, 0) - COALESCE(c.POTONGAN, 0)) > 0
                              THEN ((COALESCE(c.JMLBAYAR, 0) + COALESCE(c.DENDA, 0)) - COALESCE(c.JMLTERBAYAR, 0) - COALESCE(c.POTONGAN, 0))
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
        decimal diskonPersen = Dec(headerDict, "DISKON");
        decimal potonganNota = Dec(headerDict, "POTONGAN");
        decimal biayaLain = Dec(headerDict, "BIAYA_LAIN");
        decimal adminKartuNilai = Dec(headerDict, "ADMIN_KARTU_NILAI");
        decimal biayaAdminPersen = Dec(headerDict, "BIAYA_ADMIN_PERSEN");
        decimal biayaAdminNilai = Dec(headerDict, "BIAYA_ADMIN");
        decimal nilaiTunai = Dec(headerDict, "JML_BAYAR");
        decimal dibayarHeader = Dec(headerDict, "DIBAYAR");
        decimal nilaiKartu = Dec(headerDict, "NILAI_KARTU");
        decimal nilaiVoucher = Dec(headerDict, "NILAI_VOUCHER");
        decimal nilaiPoin = Dec(headerDict, "NILAI_POIN");
        decimal totalKredit = Dec(headerDict, "TOTAL_KREDIT");
        if (totalKredit <= 0m && totalTagihanCicilan > 0m) totalKredit = totalTagihanCicilan;
        if (subtotalItems <= 0m)
            subtotalItems = Math.Max(0m, totalTrans + potonganNota - biayaLain - adminKartuNilai - biayaAdminNilai);
        decimal diskonNominal = (diskonPersen > 0m ? Math.Round(subtotalItems * (diskonPersen / 100m), 2, MidpointRounding.AwayFromZero) : 0m) + potonganNota;

        decimal kreditPokok = totalKredit > 0m
            ? Math.Max(0m, totalKredit - biayaAdminNilai)
            : Math.Max(0m, totalTrans - dibayarHeader - nilaiKartu - nilaiVoucher - nilaiPoin);
        int jmlCicilan = Int(headerDict, "JML_CICILAN");
        if (jmlCicilan <= 0 && enrichedInstallments.Count > 0) jmlCicilan = enrichedInstallments.Count;
        bool isCredit = Str(headerDict, "CARA_BAYAR").Equals("Kredit", StringComparison.OrdinalIgnoreCase) || totalKredit > 0m || jmlCicilan > 0;
        bool statusLunas = Int(headerDict, "STATUS_TERBAYAR") == 1;
        decimal sisaPiutang = statusLunas
            ? 0m
            : enrichedInstallments.Count > 0
                ? totalSisaCicilan
                : Math.Max(0m, totalKredit);
        decimal dpPaid = dibayarHeader + nilaiKartu + nilaiVoucher + nilaiPoin;
        decimal totalDibayarAll = isCredit
            ? (dpPaid + totalSudahDibayar)
            : (dpPaid > 0m ? dpPaid : nilaiTunai);

        string jenisJatuhTempo = Str(headerDict, "JNS_CICILAN");
        DateTime? tglJthTempo = Dt(headerDict, "TGL_JTH_TEMPO");

        // Tambahkan alias camelCase terstandar langsung di header (backward-compatible)
        var (ppnPct, ppnNom, roundNom, pureBiaya) = await LoadSaleTaxMetaAsync(conn, no);
        if (ppnNom > 0m)
            biayaLain = pureBiaya;

        headerDict["ppnPersen"] = ppnPct;
        headerDict["ppnNominal"] = ppnNom;
        headerDict["pembulatanNominal"] = roundNom;
        headerDict["BIAYA_LAIN"] = biayaLain;
        headerDict["subtotalItems"] = subtotalItems;
        headerDict["diskonNominal"] = diskonNominal;
        headerDict["totalDibayarAll"] = totalDibayarAll;
        headerDict["piutangLalu"] = piutangLalu;
        headerDict["kreditPokok"] = kreditPokok;
        headerDict["jenisJatuhTempo"] = string.IsNullOrWhiteSpace(jenisJatuhTempo) ? null : jenisJatuhTempo;
        headerDict["tglJatuhTempo"] = tglJthTempo?.ToString("yyyy-MM-dd");
        headerDict["biayaAdminPersen"] = biayaAdminPersen;
        headerDict["biayaAdminNilai"] = biayaAdminNilai;
        headerDict["totalKredit"] = totalKredit;
        headerDict["totalPotonganCicilan"] = totalPotonganCicilan;
        headerDict["totalDendaCicilan"] = totalDendaCicilan;
        headerDict["jmlCicilan"] = jmlCicilan;
        headerDict["cicilanTerbayar"] = cicilanTerbayarCount;
        headerDict["sudahDibayar"] = totalSudahDibayar;
        headerDict["sisaPiutang"] = sisaPiutang;
        headerDict["nilaiTunai"] = nilaiTunai;
        headerDict["nilaiKartu"] = nilaiKartu;
        headerDict["jenisKartu"] = Str(headerDict, "JNS_KARTU");
        headerDict["adminKartuPersen"] = Dec(headerDict, "ADMIN_KARTU_PERSEN");
        headerDict["adminKartuNilai"] = adminKartuNilai;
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
            TotalPotonganCicilan = totalPotonganCicilan,
            TotalDendaCicilan = totalDendaCicilan,
            JmlCicilan = jmlCicilan,
            CicilanTerbayar = cicilanTerbayarCount,
            SudahDibayar = totalSudahDibayar,
            SisaPiutang = sisaPiutang
        };

        return Ok(ApiResponse<object>.Ok(new
        {
            Header = headerDict,
            CreditSummary = creditSummary,
            Details = detailsList,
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
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM TRANS_JUAL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)", new { N = notrans.Trim() });
        if (header is null) return NotFound(ApiResponse<object>.Fail("Transaksi tidak ditemukan."));
        var details = (await conn.QueryAsync("SELECT * FROM TRANS_JUAL_DETIL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N) ORDER BY URUTAN", new { N = notrans.Trim() })).ToList();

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
        var (ppnPct, ppnNom, _, pureBiaya) = await LoadSaleTaxMetaAsync(conn, no);
        if (ppnNom > 0m)
            biaya = pureBiaya;
        decimal vch = header.NILAI_VOUCHER is null or DBNull ? 0m : Convert.ToDecimal(header.NILAI_VOUCHER);
        decimal poinNil = header.NILAI_POIN is null or DBNull ? 0m : Convert.ToDecimal(header.NILAI_POIN);
        decimal dibayar = header.DIBAYAR is null or DBNull ? 0m : Convert.ToDecimal(header.DIBAYAR);
        if (dibayar == 0) dibayar = header.JML_BAYAR is null or DBNull ? 0m : Convert.ToDecimal(header.JML_BAYAR);
        decimal subtotal = total + disc - biaya - ppnNom + vch + poinNil;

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
                    if (ppnNom > 0) Line($"PPN ({ppnPct:0.##}%)", $"Rp {ppnNom.ToString("N0", id)}");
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
    public async Task<IActionResult> GetReceiptPayload(
        string notrans,
        [FromServices] KasirApiService.Host.Services.ExtendedSettingsStore extStore)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var no = notrans.Trim();
        var seting = await conn.QueryFirstOrDefaultAsync<dynamic>("""
            SELECT FIRST 1
                TRIM(COALESCE(NAMA_PERUSAHAAN, '')) AS NAMA_PERUSAHAAN,
                TRIM(COALESCE(ALAMAT, '')) AS ALAMAT,
                TRIM(COALESCE(KOTA, '')) AS KOTA,
                TRIM(COALESCE(TELP, '')) AS TELP,
                TRIM(COALESCE(FAKTUR_HEADER1, '')) AS FAKTUR_HEADER1,
                TRIM(COALESCE(FAKTUR_HEADER2, '')) AS FAKTUR_HEADER2,
                TRIM(COALESCE(FAKTUR_FOOTER1, '')) AS FAKTUR_FOOTER1,
                TRIM(COALESCE(FAKTUR_FOOTER2, '')) AS FAKTUR_FOOTER2,
                TRIM(COALESCE(FAKTUR_FOOTER3, '')) AS FAKTUR_FOOTER3,
                TRIM(COALESCE(PROMO_NOTE, '')) AS PROMO_NOTE,
                COALESCE(FIELDNAMASTRUK, 0) AS FIELDNAMASTRUK,
                COALESCE(PROMOVCR_NOMINAL, 0) AS PROMOVCR_NOMINAL,
                COALESCE(PROMOVCR_MASA, 30) AS PROMOVCR_MASA,
                TRIM(COALESCE(PROMOVCR_KET1, '')) AS PROMOVCR_KET1,
                TRIM(COALESCE(PROMOVCR_KET2, '')) AS PROMOVCR_KET2,
                TRIM(COALESCE(PROMOVCR_KET3, '')) AS PROMOVCR_KET3
            FROM SETING
            """);
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM TRANS_JUAL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)", new { N = no });
        if (header is null) return NotFound(ApiResponse<object>.Fail("Transaksi tidak ditemukan."));
        var details = await conn.QueryAsync("""
            SELECT d.*, TRIM(COALESCE(b.ALIAS, d.NAMA_BARANG)) AS ALIAS
            FROM TRANS_JUAL_DETIL d
            LEFT JOIN BARANG b ON TRIM(b.KODE_BARANG) = TRIM(d.KODE_BARANG)
            WHERE UPPER(TRIM(d.NOTRANS)) = UPPER(@N)
            ORDER BY d.URUTAN
            """, new { N = no });

        string kdPel = Convert.ToString(header.KODE_PELANGGAN)?.Trim() ?? "Tunai";
        int totalPoinPelanggan = 0;
        if (!kdPel.Equals("Tunai", StringComparison.OrdinalIgnoreCase))
        {
            totalPoinPelanggan = await conn.ExecuteScalarAsync<int?>(
                "SELECT FIRST 1 COALESCE(POIN, 0) FROM PELANGGAN WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kp)",
                new { Kp = kdPel }) ?? 0;
        }

        object? promoVoucher = null;
        string? getVcrKode = header.GET_VOUCHER_KODE is null or DBNull ? null : Convert.ToString(header.GET_VOUCHER_KODE)?.Trim();
        if (!string.IsNullOrWhiteSpace(getVcrKode))
        {
            promoVoucher = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 TRIM(KODE_VOUCHER) AS KODE_VOUCHER, COALESCE(NILAI, 0) AS NILAI, TGL_MULAI, TGL_AKHIR FROM VOUCHER WHERE UPPER(TRIM(KODE_VOUCHER)) = UPPER(@Kv)",
                new { Kv = getVcrKode });
        }

        var (ppnPct, ppnNom, roundNom, pureBiaya) = await LoadSaleTaxMetaAsync(conn, no);
        if (ppnNom > 0m && header is IDictionary<string, object> hDict)
            hDict["BIAYA_LAIN"] = pureBiaya;

        string? kdBank = header.KODE_BANK is null or DBNull ? null : Convert.ToString(header.KODE_BANK)?.Trim();
        string? namaBank = null;
        if (!string.IsNullOrWhiteSpace(kdBank))
        {
            namaBank = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(NAMA_BANK) FROM BANK WHERE UPPER(TRIM(KODE_BANK)) = UPPER(@Kb)",
                new { Kb = kdBank });
        }

        return Ok(ApiResponse<object>.Ok(new
        {
            Store = seting,
            HeaderStruk3 = extStore.GetString("headerStruk3"),
            CetakLogoStruk = extStore.GetBool("cetakLogoStruk", false),
            AutoCetakStruk = extStore.GetBool("autoCetakStruk", false),
            UkuranKertasStruk = extStore.GetString("ukuranKertasStruk", "58"),
            Transaction = header,
            Items = details,
            TotalPoinPelanggan = totalPoinPelanggan,
            PromoVoucher = promoVoucher,
            PpnPersen = ppnPct,
            PpnNominal = ppnNom,
            PembulatanNominal = roundNom,
            NamaBank = namaBank
        }));
    }

    [HttpPost("barcode-payload")]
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

    [HttpGet("pending/{notrans}")]
    public async Task<IActionResult> GetPendingDetail(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var rows = (await conn.QueryAsync<dynamic>(
            "SELECT * FROM TRANS_PENDING WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N) ORDER BY URUTAN",
            new { N = notrans.Trim() })).ToList();
        if (rows.Count == 0) return NotFound(ApiResponse<object>.Fail("Transaksi pending tidak ditemukan."));
        var first = rows[0];
        return Ok(ApiResponse<object>.Ok(new
        {
            Notrans = Convert.ToString(first.NOTRANS)?.Trim(),
            KodePelanggan = Convert.ToString(first.KODE_PELANGGAN)?.Trim() ?? "Tunai",
            NamaPelanggan = Convert.ToString(first.NAMA_PELANGGAN)?.Trim() ?? "Tunai",
            CaraBayar = Convert.ToString(first.CARA_BAYAR)?.Trim() ?? "Tunai",
            Items = rows
        }));
    }

    [HttpGet("customers/{kode}/status")]
    public async Task<IActionResult> GetCustomerFrontdeskStatus(string kode)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var kd = kode.Trim();
        var pel = await conn.QueryFirstOrDefaultAsync<dynamic>("""
            SELECT FIRST 1
                TRIM(KODE_PELANGGAN) AS KODE_PELANGGAN,
                TRIM(COALESCE(NAMA_PELANGGAN, '')) AS NAMA_PELANGGAN,
                TRIM(COALESCE(ALAMAT, '')) AS ALAMAT,
                TRIM(COALESCE(KOTA, '')) AS KOTA,
                TRIM(COALESCE(NO_TLP, '')) AS NO_TLP,
                TRIM(COALESCE(NO_HP, '')) AS NO_HP,
                TRIM(COALESCE(EMAIL, '')) AS EMAIL,
                TRIM(COALESCE(PLEVEL, '')) AS PLEVEL,
                COALESCE(POIN, 0) AS POIN,
                COALESCE(STPOIN, 0) AS STPOIN,
                COALESCE(STDISKON, 0) AS STDISKON,
                COALESCE(BATAS_KREDIT, 0) AS BATAS_KREDIT,
                TGL_LAHIR,
                EXPIRED
            FROM PELANGGAN
            WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kd)
            """, new { Kd = kd });
        if (pel is null) return NotFound(ApiResponse<object>.Fail("Pelanggan tidak ditemukan."));

        var piutang = await conn.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(
                CASE WHEN COALESCE(TOTAL_KREDIT, 0) > COALESCE(JML_BAYAR, 0)
                     THEN COALESCE(TOTAL_KREDIT, 0) - COALESCE(JML_BAYAR, 0) ELSE 0 END
            ), 0)
            FROM TRANS_JUAL
            WHERE UPPER(TRIM(COALESCE(KODE_PELANGGAN, ''))) = UPPER(@Kd)
              AND COALESCE(STATUS_TERBAYAR, 1) = 0
            """, new { Kd = kd });

        DateTime? exp = pel.EXPIRED is null or DBNull ? null : Convert.ToDateTime(pel.EXPIRED).Date;
        DateTime? lahir = pel.TGL_LAHIR is null or DBNull ? null : Convert.ToDateTime(pel.TGL_LAHIR).Date;
        var today = DateTime.Today;
        bool isExpired = exp.HasValue && exp.Value < today;
        bool isBirthdayToday = lahir.HasValue && lahir.Value.Month == today.Month && lahir.Value.Day == today.Day;
        int? age = lahir.HasValue ? Math.Max(0, today.Year - lahir.Value.Year) : null;
        decimal batasKredit = Convert.ToDecimal(pel.BATAS_KREDIT ?? 0m);

        return Ok(ApiResponse<object>.Ok(new
        {
            KodePelanggan = (string)pel.KODE_PELANGGAN,
            NamaPelanggan = (string)pel.NAMA_PELANGGAN,
            Alamat = (string)pel.ALAMAT,
            Kota = (string)pel.KOTA,
            NoTlp = (string)pel.NO_TLP,
            NoHp = (string)pel.NO_HP,
            Email = (string)pel.EMAIL,
            PLevel = (string)pel.PLEVEL,
            Poin = Convert.ToInt32(pel.POIN),
            StPoin = Convert.ToInt32(pel.STPOIN),
            StDiskon = Convert.ToInt32(pel.STDISKON),
            Expired = exp?.ToString("yyyy-MM-dd"),
            IsExpired = isExpired,
            TglLahir = lahir?.ToString("yyyy-MM-dd"),
            IsBirthdayToday = isBirthdayToday,
            Age = age,
            BatasKredit = batasKredit,
            PiutangBerjalan = piutang,
            SisaBatasKredit = batasKredit > 0m ? Math.Max(0m, batasKredit - piutang) : 0m
        }));
    }

    [HttpPost("customers/{kode}/renew")]
    public async Task<IActionResult> RenewCustomerMembership(string kode, [FromQuery] int months = 12)
    {
        var kd = kode.Trim();
        int addMonths = Math.Clamp(months, 1, 120);
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";

        var newExp = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var curExp = await conn.ExecuteScalarAsync<DateTime?>(
                "SELECT FIRST 1 EXPIRED FROM PELANGGAN WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kd)",
                new { Kd = kd }, tx);
            DateTime baseDate = (curExp.HasValue && curExp.Value.Date > DateTime.Today) ? curExp.Value.Date : DateTime.Today;
            DateTime nextExp = baseDate.AddMonths(addMonths);
            int affected = await conn.ExecuteAsync(
                "UPDATE PELANGGAN SET EXPIRED = @Exp WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kd)",
                new { Exp = nextExp, Kd = kd }, tx);
            if (affected == 0) throw new KeyNotFoundException($"Pelanggan '{kd}' tidak ditemukan.");
            await UserLogService.WriteAsync(conn, tx, kdKar, kd, $"Perpanjangan kartu member {kd} s/d {nextExp:dd/MM/yyyy}", "UPDATE");
            return nextExp;
        });

        return Ok(ApiResponse<object>.Ok(new { KodePelanggan = kd, NewExpired = newExp.ToString("yyyy-MM-dd") }));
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
        await conn.ExecuteAsync("DELETE FROM TRANS_PENDING WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)", new { N = notrans.Trim() });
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
            "SELECT FIRST 1 * FROM TRANS_JUAL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N) AND (UPPER(TRIM(COALESCE(KODE, ''))) = 'TR' OR COALESCE(TRIM(NOREF), '') <> '')",
            new { N = no });
        if (header is null) return NotFound(ApiResponse<object>.Fail("Bukti retur penjualan tidak ditemukan."));
        var items = await conn.QueryAsync("SELECT * FROM TRANS_JUAL_DETIL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N) ORDER BY URUTAN", new { N = no });
        return Ok(ApiResponse<object>.Ok(new { Header = header, Items = items }));
    }

    [HttpGet("receivables")]
    [RequireMenu("MN0054")]
    public async Task<IActionResult> GetReceivables([FromQuery] string? customer = null, [FromQuery] string? status = "unpaid", [FromQuery] string? aging = null)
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
        var instWhere = string.IsNullOrWhiteSpace(customer)
            ? "EXISTS (SELECT 1 FROM TRANS_JUAL j WHERE TRIM(j.NOTRANS) = TRIM(c.NOTRANS) AND UPPER(TRIM(COALESCE(j.CARA_BAYAR, ''))) = 'KREDIT')"
            : "EXISTS (SELECT 1 FROM TRANS_JUAL j WHERE TRIM(j.NOTRANS) = TRIM(c.NOTRANS) AND UPPER(TRIM(COALESCE(j.CARA_BAYAR, ''))) = 'KREDIT' AND UPPER(TRIM(COALESCE(j.KODE_PELANGGAN, ''))) = UPPER(@Cust))";

        var allInstallments = (await conn.QueryAsync<dynamic>($"""
            SELECT TRIM(c.NOTRANS) AS NOTRANS, c.SETORANKE, c.TGLSETOR,
                   COALESCE(c.JMLBAYAR, 0) AS JMLBAYAR,
                   COALESCE(c.JMLTERBAYAR, 0) AS JMLTERBAYAR,
                   COALESCE(c.POTONGAN, 0) AS POTONGAN,
                   COALESCE(c.DENDA, 0) AS DENDA,
                   COALESCE(c.TERBAYAR, 0) AS TERBAYAR
            FROM TRANS_JUAL_CICILAN c
            WHERE {instWhere}
            ORDER BY c.NOTRANS, c.SETORANKE
            """, new { Cust = customer?.Trim() })).ToList();

        var instByNo = allInstallments
            .GroupBy(x => (string)x.NOTRANS, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var st = string.IsNullOrWhiteSpace(status) ? "unpaid" : status.Trim().ToLowerInvariant();
        var ag = string.IsNullOrWhiteSpace(aging) ? "all" : aging.Trim().ToLowerInvariant();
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
                decimal denda = Convert.ToDecimal(c.DENDA);
                decimal terbayarAmt = Convert.ToDecimal(c.JMLTERBAYAR);
                decimal pot = Convert.ToDecimal(c.POTONGAN);
                bool paid = Convert.ToInt32(c.TERBAYAR) == 1;
                if (paid && terbayarAmt <= 0m) terbayarAmt = Math.Max(0m, tagihan + denda - pot);
                decimal sisa = paid ? 0m : Math.Max(0m, (tagihan + denda) - terbayarAmt - pot);

                jmlPiutang += tagihan + denda;
                jmlBayar += paid ? Math.Max(terbayarAmt, tagihan + denda - pot) : terbayarAmt;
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
            int overdueDays = isOverdue && effectiveDue.HasValue ? (today - effectiveDue.Value).Days : 0;

            if (ag == "overdue_1_30" && !(overdueDays >= 1 && overdueDays <= 30)) continue;
            if (ag == "overdue_31_60" && !(overdueDays >= 31 && overdueDays <= 60)) continue;
            if (ag == "overdue_60_plus" && !(overdueDays > 60)) continue;
            if (ag == "due" && !(jmlSaldo > 0m && effectiveDue.HasValue && effectiveDue.Value <= today.AddDays(7))) continue;

            results.Add(new Dictionary<string, object?>
            {
                ["NOTRANS"] = no,
                ["TGL_TRANS"] = h.TGL_TRANS,
                ["TGLTRANS"] = h.TGLTRANS,
                ["CARA_BAYAR"] = (string)h.CARA_BAYAR,
                ["TGL_JATUH_TEMPO"] = tglJth?.ToString("yyyy-MM-dd") ?? string.Empty,
                ["TGL_JTH_TEMPO"] = tglJth?.ToString("yyyy-MM-dd") ?? string.Empty,
                ["KODE_PELANGGAN"] = (string)h.KODE_PELANGGAN,
                ["NAMA_PELANGGAN"] = (string)h.NAMA_PELANGGAN,
                ["JML_CICILAN"] = jmlCicilan,
                ["JML_PIUTANG"] = jmlPiutang,
                ["JML_BAYAR"] = jmlBayar,
                ["JML_SALDO"] = jmlSaldo,
                ["SISA_PIUTANG"] = jmlSaldo,
                ["NEXT_SETORAN_KE"] = nextSetoranKe,
                ["jmlCicilan"] = jmlCicilan,
                ["cicilanTerbayar"] = cicilanTerbayar,
                ["totalKredit"] = totalKredit,
                ["biayaAdminPersen"] = Convert.ToDecimal(h.BIAYA_ADMIN_PERSEN),
                ["biayaAdminNilai"] = Convert.ToDecimal(h.BIAYA_ADMIN),
                ["jenisJatuhTempo"] = string.IsNullOrWhiteSpace((string)h.JNS_CICILAN) ? null : (string)h.JNS_CICILAN,
                ["nextDueDate"] = effectiveDue?.ToString("yyyy-MM-dd"),
                ["nextInstallmentAmount"] = nextInstallmentAmount,
                ["nextSetoranKe"] = nextSetoranKe,
                ["isOverdue"] = isOverdue,
                ["overdueDays"] = overdueDays
            });
        }

        return Ok(ApiResponse<object>.Ok(results));
    }

    [HttpGet("receivables/by-customer/{kodePelanggan}")]
    [RequireMenu("MN0054")]
    public async Task<IActionResult> GetReceivablesByCustomer(string kodePelanggan)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var rows = await conn.QueryAsync("""
            SELECT TRIM(c.NOTRANS) AS NOTRANS,
                   j.TGL_TRANS,
                   c.SETORANKE,
                   c.TGLSETOR,
                   COALESCE(c.JMLBAYAR, 0) AS JMLBAYAR,
                   COALESCE(c.JMLTERBAYAR, 0) AS JMLTERBAYAR,
                   COALESCE(c.POTONGAN, 0) AS POTONGAN,
                   COALESCE(c.DENDA, 0) AS DENDA,
                   ((COALESCE(c.JMLBAYAR, 0) + COALESCE(c.DENDA, 0)) - (COALESCE(c.JMLTERBAYAR, 0) + COALESCE(c.POTONGAN, 0))) AS KEKURANGAN
            FROM TRANS_JUAL_CICILAN c
            INNER JOIN TRANS_JUAL j ON UPPER(TRIM(j.NOTRANS)) = UPPER(TRIM(c.NOTRANS))
            WHERE COALESCE(c.TERBAYAR, 0) = 0
              AND UPPER(TRIM(COALESCE(j.KODE_PELANGGAN, ''))) = UPPER(@Cust)
            ORDER BY c.TGLSETOR ASC, c.NOTRANS ASC, c.SETORANKE ASC
            """, new { Cust = kodePelanggan.Trim() });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpGet("receivables/{notrans}/receipt-pdf")]
    [RequireMenu("MN0054")]
    public async Task<IActionResult> GetReceivableReceiptPdf(
        string notrans,
        [FromServices] CompanyProfileService profileSvc)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var company = await profileSvc.LoadCompanyProfileAsync(conn);
        var noTrim = notrans.Trim();

        var header = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 TRIM(NOTRANS) AS NOTRANS, TGL_TRANS, TRIM(COALESCE(KODE_PELANGGAN, '')) AS KODE_PELANGGAN, TRIM(COALESCE(NAMA_PELANGGAN, '')) AS NAMA_PELANGGAN, TRIM(COALESCE(CARA_BAYAR, 'Kredit')) AS CARA_BAYAR FROM TRANS_JUAL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)",
            new { N = noTrim });
        if (header is null)
            return NotFound(ApiResponse<object>.Fail($"Nota penjualan '{noTrim}' tidak ditemukan."));

        string no = Convert.ToString(header.NOTRANS)?.Trim() ?? noTrim;
        string cust = Convert.ToString(header.NAMA_PELANGGAN)?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(cust)) cust = Convert.ToString(header.KODE_PELANGGAN)?.Trim() ?? "-";
        string tglStr = header.TGL_TRANS is null or DBNull ? "-" : PdfDocumentStyles.FormatDateLong(Convert.ToDateTime(header.TGL_TRANS));
        string cara = Convert.ToString(header.CARA_BAYAR)?.Trim() ?? "Kredit";

        var rows = (await conn.QueryAsync<dynamic>("""
            SELECT SETORANKE, TGLSETOR, TGLBAYAR,
                   COALESCE(JMLBAYAR, 0) AS JMLBAYAR,
                   COALESCE(JMLTERBAYAR, 0) AS JMLTERBAYAR,
                   COALESCE(POTONGAN, 0) AS POTONGAN,
                   COALESCE(DENDA, 0) AS DENDA,
                   COALESCE(TERBAYAR, 0) AS TERBAYAR,
                   TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN
            FROM TRANS_JUAL_CICILAN
            WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)
            ORDER BY SETORANKE
            """, new { N = no })).ToList();

        decimal totTagihan = 0m, totPot = 0m, totDenda = 0m, totBayar = 0m;
        foreach (var r in rows)
        {
            totTagihan += Convert.ToDecimal(r.JMLBAYAR ?? 0m);
            totPot += Convert.ToDecimal(r.POTONGAN ?? 0m);
            totDenda += Convert.ToDecimal(r.DENDA ?? 0m);
            totBayar += Convert.ToDecimal(r.JMLTERBAYAR ?? 0m);
        }
        decimal totSisa = Math.Max(0m, (totTagihan + totDenda) - (totBayar + totPot));

        string printedBy = User.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Admin";
        PdfDocumentStyles.EnsureLicenseConfigured();

        var doc = Document.Create(c =>
        {
            c.Page(p =>
            {
                p.Size(PageSizes.A4);
                p.Margin(24);
                p.DefaultTextStyle(t => t.FontFamily("Arial").FontSize(8f).FontColor(PdfDocumentStyles.TextDark));
                p.Header().Element(h =>
                    PdfDocumentStyles.ComposeHeader(
                        h, company, "KARTU & BUKTI PEMBAYARAN PIUTANG PENJUALAN",
                        $"No. Nota {no}",
                        $"Pelanggan: {cust} · Tgl Transaksi: {tglStr} · Cara Bayar: {cara}"));

                p.Content().Column(col =>
                {
                    col.Item().Table(t =>
                    {
                        t.ColumnsDefinition(cd =>
                        {
                            cd.ConstantColumn(26);
                            cd.ConstantColumn(64);
                            cd.ConstantColumn(68);
                            cd.ConstantColumn(60);
                            cd.ConstantColumn(56);
                            cd.ConstantColumn(68);
                            cd.ConstantColumn(66);
                            cd.ConstantColumn(62);
                            cd.RelativeColumn();
                        });

                        t.Header(h =>
                        {
                            static IContainer HdrCell(IContainer cc) =>
                                cc.Background(PdfDocumentStyles.PrimaryColor)
                                  .PaddingVertical(5).PaddingHorizontal(3.5f);

                            h.Cell().Element(HdrCell).AlignCenter().Text("Ke").FontColor(Colors.White).Bold().FontSize(7.3f);
                            h.Cell().Element(HdrCell).AlignCenter().Text("Jth Tempo").FontColor(Colors.White).Bold().FontSize(7.3f);
                            h.Cell().Element(HdrCell).AlignRight().Text("Tagihan").FontColor(Colors.White).Bold().FontSize(7.3f);
                            h.Cell().Element(HdrCell).AlignRight().Text("Potongan").FontColor(Colors.White).Bold().FontSize(7.3f);
                            h.Cell().Element(HdrCell).AlignRight().Text("Denda").FontColor(Colors.White).Bold().FontSize(7.3f);
                            h.Cell().Element(HdrCell).AlignRight().Text("Terbayar").FontColor(Colors.White).Bold().FontSize(7.3f);
                            h.Cell().Element(HdrCell).AlignRight().Text("Sisa").FontColor(Colors.White).Bold().FontSize(7.3f);
                            h.Cell().Element(HdrCell).AlignCenter().Text("Tgl Bayar").FontColor(Colors.White).Bold().FontSize(7.3f);
                            h.Cell().Element(HdrCell).AlignCenter().Text("Status").FontColor(Colors.White).Bold().FontSize(7.3f);
                        });

                        for (int i = 0; i < rows.Count; i++)
                        {
                            var r = rows[i];
                            var bg = i % 2 == 1 ? PdfDocumentStyles.ZebraBg : PdfDocumentStyles.White;
                            IContainer BodyCell(IContainer cc) =>
                                cc.Background(bg).BorderBottom(0.4f).BorderColor(PdfDocumentStyles.BorderLight)
                                  .PaddingVertical(4).PaddingHorizontal(3.5f);

                            int ke = Convert.ToInt32(r.SETORANKE ?? (i + 1));
                            string jth = r.TGLSETOR is null or DBNull ? "-" : Convert.ToDateTime(r.TGLSETOR).ToString("dd/MM/yyyy");
                            string tglB = r.TGLBAYAR is null or DBNull ? "-" : Convert.ToDateTime(r.TGLBAYAR).ToString("dd/MM/yyyy");
                            decimal tag = Convert.ToDecimal(r.JMLBAYAR ?? 0m);
                            decimal pot = Convert.ToDecimal(r.POTONGAN ?? 0m);
                            decimal den = Convert.ToDecimal(r.DENDA ?? 0m);
                            decimal bay = Convert.ToDecimal(r.JMLTERBAYAR ?? 0m);
                            decimal sisa = Math.Max(0m, (tag + den) - (bay + pot));
                            bool lunas = Convert.ToInt32(r.TERBAYAR ?? 0) == 1 || sisa <= 0m;

                            t.Cell().Element(BodyCell).AlignCenter().Text(ke.ToString());
                            t.Cell().Element(BodyCell).AlignCenter().Text(jth);
                            t.Cell().Element(BodyCell).AlignRight().Text(PdfDocumentStyles.FormatRupiah(tag));
                            t.Cell().Element(BodyCell).AlignRight().Text(PdfDocumentStyles.FormatRupiah(pot));
                            t.Cell().Element(BodyCell).AlignRight().Text(PdfDocumentStyles.FormatRupiah(den));
                            t.Cell().Element(BodyCell).AlignRight().Text(PdfDocumentStyles.FormatRupiah(bay));
                            t.Cell().Element(BodyCell).AlignRight().Text(PdfDocumentStyles.FormatRupiah(sisa));
                            t.Cell().Element(BodyCell).AlignCenter().Text(tglB);
                            t.Cell().Element(BodyCell).AlignCenter().Text(lunas ? "LUNAS" : "BELUM").Bold().FontColor(lunas ? "#15803D" : "#B91C1C");
                        }
                    });

                    col.Item().PaddingTop(10).AlignRight().Column(tot =>
                    {
                        tot.Item().Text($"Total Tagihan : {PdfDocumentStyles.FormatRupiah(totTagihan)}").FontSize(8.5f);
                        if (totPot > 0m) tot.Item().Text($"Total Potongan: {PdfDocumentStyles.FormatRupiah(totPot)}").FontSize(8.5f);
                        if (totDenda > 0m) tot.Item().Text($"Total Denda   : {PdfDocumentStyles.FormatRupiah(totDenda)}").FontSize(8.5f);
                        tot.Item().Text($"Total Terbayar: {PdfDocumentStyles.FormatRupiah(totBayar)}").FontSize(8.5f).Bold();
                        tot.Item().Text($"Sisa Piutang  : {PdfDocumentStyles.FormatRupiah(totSisa)}").FontSize(9.5f).Bold().FontColor(totSisa > 0m ? "#B91C1C" : "#15803D");
                    });
                });

                p.Footer().Element(f => PdfDocumentStyles.ComposeFooter(f, printedBy, DateTime.Now));
            });
        });

        var bytes = doc.GeneratePdf();
        return File(bytes, "application/pdf", $"kartu_piutang_{no}.pdf");
    }

    [HttpPost("receivables/{notrans}/pay")]
    [RequireMenu("MN0013")]
    public async Task<IActionResult> PayReceivable(string notrans, [FromBody] InstallmentPayRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        try
        {
            return Ok(ApiResponse<object>.Ok(await _pos.PayReceivableAsync(notrans, req, kdKar, nmKar)));
        }
        catch (KeyNotFoundException ex) { return NotFound(ApiResponse<object>.Fail(ex.Message)); }
        catch (ArgumentException ex) { return BadRequest(ApiResponse<object>.Fail(ex.Message)); }
        catch (InvalidOperationException ex) { return Conflict(ApiResponse<object>.Fail(ex.Message)); }
    }

    [HttpPost("receivables/batch-pay")]
    [RequireMenu("MN0013")]
    public async Task<IActionResult> BatchPayReceivables([FromBody] BatchReceivablePayRequest req)
    {
        if (req.Items is null || req.Items.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Daftar pembayaran piutang tidak boleh kosong."));

        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        try
        {
            var res = await _pos.BatchPayReceivablesAsync(req, kdKar, nmKar);
            MasterCatalogService.InvalidateGlobal();
            return Ok(ApiResponse<object>.Ok(res));
        }
        catch (KeyNotFoundException ex) { return NotFound(ApiResponse<object>.Fail(ex.Message)); }
        catch (ArgumentException ex) { return BadRequest(ApiResponse<object>.Fail(ex.Message)); }
        catch (InvalidOperationException ex) { return Conflict(ApiResponse<object>.Fail(ex.Message)); }
    }

    [HttpPost("points/redeem")]
    [RequireMenu("MN0016")]
    public async Task<IActionResult> RedeemPoints([FromBody] PointOrGiftRedeemRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _pos.RedeemPointsAsync(req, kdKar)));
    }

    [HttpPost("points/redeem-voucher")]
    [RequireMenu("MN0016")]
    public async Task<IActionResult> RedeemPointsToVoucher([FromBody] RedeemPointsToVoucherRequest req)
    {
        if (req.PoinTukar <= 0) return BadRequest(ApiResponse<object>.Fail("Jumlah poin harus > 0."));
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var res = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var kp = req.KodePelanggan.Trim();
            var pel = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 COALESCE(POIN, 0) AS POIN, COALESCE(STPOIN, 0) AS STPOIN FROM PELANGGAN WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kp)",
                new { Kp = kp }, tx)
                ?? throw new KeyNotFoundException($"Pelanggan '{kp}' tidak ditemukan.");
            int saldo = Convert.ToInt32(pel.POIN ?? 0);
            if (saldo < req.PoinTukar)
                throw new InvalidOperationException($"Saldo poin tidak cukup (tersedia {saldo}, dibutuhkan {req.PoinTukar}).");

            decimal nilaiVcr = req.NilaiVoucher;
            if (nilaiVcr <= 0m)
            {
                var unitVal = await conn.ExecuteScalarAsync<decimal?>("SELECT FIRST 1 COALESCE(NILAI_POIN, 0) FROM SETING", transaction: tx) ?? 0m;
                nilaiVcr = req.PoinTukar * unitVal;
            }
            if (nilaiVcr <= 0m)
                throw new InvalidOperationException("Nilai voucher harus > 0.");

            string kodeVcr = $"PV{DateTime.Now:yyMMddHHmmss}";
            int masa = Math.Clamp(req.MasaBerlakuHari, 1, 365);
            await conn.ExecuteAsync("""
                INSERT INTO VOUCHER (KODE_VOUCHER, NILAI, TGL_MULAI, TGL_AKHIR, JML, DITERBITKAN, PENUKARAN, STATUS)
                VALUES (@Kv, @Nilai, CURRENT_DATE, @Akhir, 1, 1, 0, 1)
                """, new { Kv = kodeVcr, Nilai = nilaiVcr, Akhir = DateTime.Today.AddDays(masa) }, tx);

            await conn.ExecuteAsync(
                "UPDATE PELANGGAN SET POIN = COALESCE(POIN, 0) - @P WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kp)",
                new { P = req.PoinTukar, Kp = kp }, tx);
            await UserLogService.WriteAsync(conn, tx, kdKar, kodeVcr, $"Tukar {req.PoinTukar} poin member {kp} -> Voucher {kodeVcr} Rp {nilaiVcr:N0}", "INSERT");

            return new { KodeVoucher = kodeVcr, Nilai = nilaiVcr, TglAkhir = DateTime.Today.AddDays(masa).ToString("yyyy-MM-dd"), SisaPoin = saldo - req.PoinTukar };
        });
        return Ok(ApiResponse<object>.Ok(res));
    }

    [HttpGet("rewards/items")]
    public async Task<IActionResult> GetRewardItems([FromQuery] string type = "poin", [FromQuery] string? q = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var qTrim = string.IsNullOrWhiteSpace(q) ? null : q.Trim().ToUpperInvariant();
        string cond = type.Equals("hadiah", StringComparison.OrdinalIgnoreCase)
            ? "COALESCE(AKTIF, 1) = 1"
            : "COALESCE(AKTIF, 1) = 1 AND COALESCE(POIN_PENUKARAN, 0) > 0";
        if (qTrim is not null)
            cond += " AND (UPPER(NAMA_BARANG) CONTAINING @Q OR UPPER(KODE_BARANG) CONTAINING @Q OR UPPER(COALESCE(BARCODE, '')) CONTAINING @Q)";

        var rows = await conn.QueryAsync($"""
            SELECT FIRST 80
                TRIM(KODE_BARANG) AS KODE_BARANG,
                TRIM(NAMA_BARANG) AS NAMA_BARANG,
                TRIM(COALESCE(SATUAN, 'PCS')) AS SATUAN,
                COALESCE(HRG_JUAL, 0) AS HRG_JUAL,
                COALESCE(POIN_PENUKARAN, 0) AS POIN_PENUKARAN,
                COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR
            FROM BARANG
            WHERE {cond}
            ORDER BY NAMA_BARANG
            """, new { Q = qTrim });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpGet("sales/{notrans}/returnable")]
    public async Task<IActionResult> GetReturnableItems(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var no = notrans.Trim();
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 TRIM(NOTRANS) AS NOTRANS, TGL_TRANS, TRIM(COALESCE(NAMA_PELANGGAN, 'Tunai')) AS NAMA_PELANGGAN, TRIM(COALESCE(CARA_BAYAR, 'Tunai')) AS CARA_BAYAR, COALESCE(STATUS_TERBAYAR, 1) AS STATUS_TERBAYAR FROM TRANS_JUAL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)",
            new { N = no });
        if (header is null) return NotFound(ApiResponse<object>.Fail($"Nota '{no}' tidak ditemukan."));

        var items = await conn.QueryAsync("""
            SELECT
                TRIM(KODE_BARANG) AS KODE_BARANG,
                TRIM(NAMA_BARANG) AS NAMA_BARANG,
                TRIM(COALESCE(SATUAN, 'PCS')) AS SATUAN,
                COALESCE(QTY, 0) AS QTY_BELI,
                COALESCE(JML_RETUR, 0) AS JML_RETUR,
                CASE WHEN COALESCE(QTY, 0) - COALESCE(JML_RETUR, 0) > 0 THEN COALESCE(QTY, 0) - COALESCE(JML_RETUR, 0) ELSE 0 END AS MAX_RETUR,
                COALESCE(HRG_JUAL, 0) AS HRG_JUAL
            FROM TRANS_JUAL_DETIL
            WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)
            ORDER BY URUTAN
            """, new { N = no });
        return Ok(ApiResponse<object>.Ok(new { Header = header, Items = items }));
    }

    [HttpGet("top-items")]
    public async Task<IActionResult> GetTopItemsForPos(
        [FromQuery] int limit = 40,
        [FromQuery] int days = 30,
        [FromQuery] string? konsinyasi = null,
        [FromQuery] string? pemasok = null,
        [FromServices] MasterCatalogService? catalog = null)
    {
        limit = Math.Clamp(limit, 1, 100);
        days = Math.Clamp(days, 1, 365);
        DateTime fromDate = DateTime.Today.AddDays(-days);
        int? konsiFilter = konsinyasi?.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "konsinyasi" => 1,
            "0" or "false" or "bukan" => 0,
            _ => null
        };
        string? pemasokFilter = string.IsNullOrWhiteSpace(pemasok) ? null : pemasok.Trim();

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var soldRows = (await conn.QueryAsync<dynamic>("""
            SELECT FIRST @Lim
                TRIM(b.KODE_BARANG) AS KODE_BARANG,
                TRIM(COALESCE(b.NAMA_BARANG, d.NAMA_BARANG)) AS NAMA_BARANG,
                TRIM(COALESCE(b.SATUAN, 'PCS')) AS SATUAN,
                COALESCE(b.HRG_BELI, 0) AS HRG_BELI,
                COALESCE(b.HRG_JUAL, 0) AS HRG_JUAL,
                COALESCE(b.STOK_AKHIR, 0) AS STOK_AKHIR,
                COALESCE(b.KONSINYASI, 0) AS KONSINYASI,
                TRIM(COALESCE(b.PEMASOK, '')) AS PEMASOK,
                SUM(CASE WHEN COALESCE(d.TJUAL, 1) = 1 THEN COALESCE(d.QTY, 0) ELSE -COALESCE(d.QTY, 0) END) AS QTY_TERJUAL
            FROM TRANS_JUAL_DETIL d
            JOIN BARANG b ON UPPER(TRIM(b.KODE_BARANG)) = UPPER(TRIM(d.KODE_BARANG))
            WHERE d.TGL_JUAL >= @FromDate
              AND COALESCE(b.AKTIF, 1) = 1
              AND (@Konsi IS NULL OR COALESCE(b.KONSINYASI, 0) = @Konsi)
              AND (@Pemasok IS NULL OR UPPER(TRIM(COALESCE(b.PEMASOK, ''))) = UPPER(@Pemasok))
            GROUP BY 1, 2, 3, 4, 5, 6, 7, 8
            HAVING SUM(CASE WHEN COALESCE(d.TJUAL, 1) = 1 THEN COALESCE(d.QTY, 0) ELSE -COALESCE(d.QTY, 0) END) > 0
            ORDER BY 9 DESC, 2 ASC
            """, new { Lim = limit, FromDate = fromDate, Konsi = konsiFilter, Pemasok = pemasokFilter })).ToList();

        var result = new List<Dictionary<string, object?>>(limit);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in soldRows)
        {
            string kb = Convert.ToString(r.KODE_BARANG)?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(kb) || !seen.Add(kb)) continue;
            var imgUrl = catalog is not null ? await catalog.GetItemImageUrlAsync(kb) : null;
            result.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["KODE_BARANG"] = kb,
                ["NAMA_BARANG"] = Convert.ToString(r.NAMA_BARANG)?.Trim() ?? kb,
                ["SATUAN"] = Convert.ToString(r.SATUAN)?.Trim() ?? "PCS",
                ["HRG_BELI"] = Convert.ToDecimal(r.HRG_BELI ?? 0m),
                ["HRG_JUAL"] = Convert.ToDecimal(r.HRG_JUAL ?? 0m),
                ["STOK_AKHIR"] = Convert.ToDecimal(r.STOK_AKHIR ?? 0m),
                ["KONSINYASI"] = Convert.ToInt32(r.KONSINYASI ?? 0),
                ["PEMASOK"] = Convert.ToString(r.PEMASOK)?.Trim() ?? string.Empty,
                ["QTY_TERJUAL"] = Convert.ToDecimal(r.QTY_TERJUAL ?? 0m),
                ["GAMBAR"] = imgUrl
            });
        }

        if (result.Count < limit)
        {
            var extraRows = await conn.QueryAsync<dynamic>("""
                SELECT FIRST @Lim
                    TRIM(KODE_BARANG) AS KODE_BARANG,
                    TRIM(NAMA_BARANG) AS NAMA_BARANG,
                    TRIM(COALESCE(SATUAN, 'PCS')) AS SATUAN,
                    COALESCE(HRG_BELI, 0) AS HRG_BELI,
                    COALESCE(HRG_JUAL, 0) AS HRG_JUAL,
                    COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR,
                    COALESCE(KONSINYASI, 0) AS KONSINYASI,
                    TRIM(COALESCE(PEMASOK, '')) AS PEMASOK
                FROM BARANG
                WHERE COALESCE(AKTIF, 1) = 1
                  AND (@Konsi IS NULL OR COALESCE(KONSINYASI, 0) = @Konsi)
                  AND (@Pemasok IS NULL OR UPPER(TRIM(COALESCE(PEMASOK, ''))) = UPPER(@Pemasok))
                ORDER BY NAMA_BARANG ASC
                """, new { Lim = limit * 2, Konsi = konsiFilter, Pemasok = pemasokFilter });
            foreach (var r in extraRows)
            {
                if (result.Count >= limit) break;
                string kb = Convert.ToString(r.KODE_BARANG)?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(kb) || !seen.Add(kb)) continue;
                var imgUrl = catalog is not null ? await catalog.GetItemImageUrlAsync(kb) : null;
                result.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["KODE_BARANG"] = kb,
                    ["NAMA_BARANG"] = Convert.ToString(r.NAMA_BARANG)?.Trim() ?? kb,
                    ["SATUAN"] = Convert.ToString(r.SATUAN)?.Trim() ?? "PCS",
                    ["HRG_BELI"] = Convert.ToDecimal(r.HRG_BELI ?? 0m),
                    ["HRG_JUAL"] = Convert.ToDecimal(r.HRG_JUAL ?? 0m),
                    ["STOK_AKHIR"] = Convert.ToDecimal(r.STOK_AKHIR ?? 0m),
                    ["KONSINYASI"] = Convert.ToInt32(r.KONSINYASI ?? 0),
                    ["PEMASOK"] = Convert.ToString(r.PEMASOK)?.Trim() ?? string.Empty,
                    ["QTY_TERJUAL"] = 0m,
                    ["GAMBAR"] = imgUrl
                });
            }
        }

        return Ok(ApiResponse<object>.Ok(result));
    }

    [HttpPost("customers/{kode}/set-expired")]
    public async Task<IActionResult> SetCustomerExpired(string kode, [FromBody] SetCustomerExpiredRequest req)
    {
        var kd = kode.Trim();
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int affected = await conn.ExecuteAsync(
                "UPDATE PELANGGAN SET EXPIRED = @Exp WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kd)",
                new { Exp = req.ExpiredDate.Date, Kd = kd }, tx);
            if (affected == 0) throw new KeyNotFoundException($"Pelanggan '{kd}' tidak ditemukan.");
            await UserLogService.WriteAsync(conn, tx, kdKar, kd, $"Ubah expired member {kd} -> {req.ExpiredDate:dd/MM/yyyy}", "UPDATE");
        });
        return Ok(ApiResponse<object>.Ok(new { KodePelanggan = kd, NewExpired = req.ExpiredDate.ToString("yyyy-MM-dd") }));
    }

    [HttpPost("internal-usage")]
    [RequireMenu("MN0012")]
    public async Task<IActionResult> CreateInternalUsage([FromBody] InternalUsageRequest req)
    {
        if (req.Items is null || req.Items.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Daftar barang pemakaian internal kosong."));
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";

        try
        {
            var res = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
            {
                var seting = await conn.QueryFirstAsync<dynamic>(
                    "SELECT FIRST 1 TRIM(GUDANG_PENJUALAN) AS GUDANG, COALESCE(IJIN_STOKMIN, 1) AS IJIN_STOKMIN FROM SETING",
                    transaction: tx);
                string rawGd = Convert.ToString(seting.GUDANG)?.Trim() ?? string.Empty;
                string gudang = string.IsNullOrWhiteSpace(req.KodeGudang) ? (string.IsNullOrWhiteSpace(rawGd) ? "GD01" : rawGd) : req.KodeGudang.Trim();
                int ijinStokMin = Convert.ToInt32(seting.IJIN_STOKMIN ?? 1);
                var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx) ?? DateTime.Now.ToString("yyyyMM");
                var nextTid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_TRANS_JUAL_ID, 1) FROM RDB$DATABASE", transaction: tx);
                string notrans = $"PK{DateTime.Now:yyMMdd}{nextTid:D6}";

                decimal totalPokok = 0m;
                var resolved = new List<(string Kode, string Nama, string Sat, decimal HrgBeli, decimal Qty)>();
                foreach (var it in req.Items)
                {
                    if (it.Qty <= 0) continue;
                    var b = await conn.QueryFirstOrDefaultAsync<dynamic>(
                        "SELECT FIRST 1 TRIM(KODE_BARANG) AS KB, TRIM(NAMA_BARANG) AS NB, TRIM(COALESCE(SATUAN, 'PCS')) AS SAT, COALESCE(HRG_BELI, 0) AS HB, COALESCE(STOK_AKHIR, 0) AS STOK FROM BARANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)",
                        new { K = it.KodeBarang.Trim() }, tx)
                        ?? throw new KeyNotFoundException($"Barang '{it.KodeBarang}' tidak ditemukan.");
                    decimal stok = Convert.ToDecimal(b.STOK);
                    string nb = Convert.ToString(b.NB)!;
                    if (ijinStokMin == 0 && stok < it.Qty)
                        throw new InvalidOperationException($"Stok '{nb}' tidak mencukupi (tersedia {stok:0.##}).");
                    decimal hb = Convert.ToDecimal(b.HB);
                    totalPokok += hb * it.Qty;
                    resolved.Add((Convert.ToString(b.KB)!, nb, Convert.ToString(b.SAT)!, hb, it.Qty));
                }

                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_JUAL (NOTRANS, TGL_TRANS, KODE_PELANGGAN, NAMA_PELANGGAN, KODE, CARA_BAYAR, KODE_KARYAWAN, NAMA_KARYAWAN, TOTAL_TRANS, DIBAYAR, STATUS_TERBAYAR, KODE_PERIODE, KODE_GUDANG, TOTALHRGBELI)
                    VALUES (@No, CURRENT_DATE, 'INTERNAL', @Ket, 'PK', 'Pemakaian', @KdKar, @NmKar, @Tot, 0, 1, @Per, @Gud, @Tot)
                    """, new { No = notrans, Ket = string.IsNullOrWhiteSpace(req.Keterangan) ? "Pemakaian Internal" : (req.Keterangan.Length > 100 ? req.Keterangan[..100] : req.Keterangan), KdKar = kdKar, NmKar = nmKar, Tot = totalPokok, Per = periode, Gud = gudang }, tx);

                int ur = 1;
                foreach (var d in resolved)
                {
                    await conn.ExecuteAsync("""
                        INSERT INTO TRANS_JUAL_DETIL (NOTRANS, URUTAN, KODE_BARANG, NAMA_BARANG, HRG_BELI, SATUAN, HRG_JUAL, QTY, SATUAN_JUAL, HRG_JUAL2, QTY_JUAL, DISKON_PERSEN, DISKON, JML_RETUR, SUBTOTAL, JENIS, KODE_GUDANG, TGL_JUAL, TJUAL)
                        VALUES (@No, @Ur, @Kb, @Nb, @Hb, @Sat, @Hb, @Qty, @Sat, @Hb, @Qty, 0, 0, 0, @Sub, 0, @Gud, CURRENT_DATE, 1)
                        """, new { No = notrans, Ur = ur++, Kb = d.Kode, Nb = d.Nama, Hb = d.HrgBeli, Sat = d.Sat, Qty = d.Qty, Sub = d.HrgBeli * d.Qty, Gud = gudang }, tx);
                    await PosService.UpdateGudangStockAsync(conn, tx, periode, gudang, d.Kode, 0, d.Qty);
                    await PosService.InsertKartuStokAsync(conn, tx, periode, d.Kode, d.Nama, notrans, 0, d.Qty);
                }

                return new { Notrans = notrans, ItemCount = resolved.Count, TotalPokok = totalPokok };
            });
            MasterCatalogService.InvalidateGlobal();
            return Ok(ApiResponse<object>.Ok(res));
        }
        catch (KeyNotFoundException ex) { return NotFound(ApiResponse<object>.Fail(ex.Message)); }
        catch (InvalidOperationException ex) { return BadRequest(ApiResponse<object>.Fail(ex.Message)); }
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
            "SELECT FIRST 1 * FROM VOUCHER WHERE TRIM(KODE_VOUCHER) = @K AND STATUS = 1 AND CURRENT_DATE BETWEEN TGL_MULAI AND TGL_AKHIR AND (COALESCE(JML, 0) <= 0 OR COALESCE(PENUKARAN, 0) < COALESCE(JML, 0))",
            new { K = kode.Trim() });
        return v is null ? NotFound(ApiResponse<object>.Fail("Voucher tidak valid, kuota habis, atau sudah kedaluwarsa.")) : Ok(ApiResponse<object>.Ok(v));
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
        var res = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var prefikRaw = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(PREFIK_SERVICE) FROM SETING", transaction: tx);
            var prefik = string.IsNullOrWhiteSpace(prefikRaw) ? "SV" : prefikRaw.Trim();
            var tid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_TRANS_SERVICE_ID, 1) FROM RDB$DATABASE", transaction: tx);
            string notrans = $"{prefik}{DateTime.Now:yyMMdd}{tid:D6}";
            decimal total = Math.Max(0m, (req.Biaya * req.Qty) - req.DiskonNilai);
            decimal dp = Math.Max(0m, req.UangMuka);
            decimal sisa = Math.Max(0m, total - dp);
            int statusTerbayar = (req.JmlCicilan > 0 && sisa > 0m) ? 0 : 1;

            await conn.ExecuteAsync("""
                INSERT INTO TRANS_SERVICE (KODE, NOTRANS, KODE_SERVICE, KETERANGAN, KODE_KARYAWAN, NAMA_KARYAWAN, TGL_TERIMA, TGL_SELESAI, BIAYA, QTY, DISKON_NILAI, JMLBAYAR, STATUS, KODE_PELANGGAN, NAMA_PELANGGAN, STATUS_TERBAYAR)
                VALUES (@Kd, @No, @Ks, @Ket, @KdKar, @NmKar, CURRENT_DATE, @TglSel, @Biaya, @Qty, @Disc, @Bayar, @St, @Kp, @Np, @StBayar)
                """, new { Kd = prefik, No = notrans, Ks = req.KodeService, Ket = req.Keterangan ?? "", KdKar = kdKar, NmKar = nmKar, TglSel = req.TglSelesai?.Date, req.Biaya, req.Qty, Disc = req.DiskonNilai, Bayar = total, St = req.Status, Kp = req.KodePelanggan, Np = req.NamaPelanggan, StBayar = statusTerbayar }, tx);

            if (statusTerbayar == 0 && req.JmlCicilan > 0)
            {
                decimal per = Math.Round(sisa / req.JmlCicilan, 2);
                var baseDate = req.TglSelesai ?? DateTime.Today.AddMonths(1);
                for (int i = 1; i <= req.JmlCicilan; i++)
                {
                    await conn.ExecuteAsync("""
                        INSERT INTO TRANS_SERVICE_CICILAN (NOTRANS, CICILANKE, JMLBAYAR, TGLSETOR, TERBAYAR, KODE_KARYAWAN, NAMA_KARYAWAN)
                        VALUES (@No, @Ke, @Jml, @Tgl, 0, @KdKar, @NmKar)
                        """, new { No = notrans, Ke = i, Jml = per, Tgl = baseDate.AddMonths(i - 1).Date, KdKar = kdKar, NmKar = nmKar }, tx);
                }
            }
            return new { Notrans = notrans, JmlBayar = total, SisaCicilan = sisa, StatusTerbayar = statusTerbayar };
        });

        return Ok(ApiResponse<object>.Ok(res));
    }

    [HttpPut("service-orders/{notrans}")]
    [RequireMenu("MN0020")]
    public async Task<IActionResult> UpdateServiceOrder(string notrans, [FromBody] ServiceOrderUpdateRequest req)
    {
        string no = notrans.Trim();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        int aff = await conn.ExecuteAsync("""
            UPDATE TRANS_SERVICE
            SET STATUS = @St,
                KETERANGAN = COALESCE(@Ket, KETERANGAN),
                BIAYA = COALESCE(@Biaya, BIAYA),
                JMLBAYAR = CASE WHEN @Biaya IS NOT NULL THEN GREATEST(0, (@Biaya * COALESCE(QTY, 1)) - COALESCE(DISKON_NILAI, 0)) ELSE JMLBAYAR END,
                TGL_SELESAI = COALESCE(@TglSel, TGL_SELESAI),
                TGL_AMBIL = COALESCE(@TglAmbil, TGL_AMBIL)
            WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No)
            """, new { No = no, St = req.Status, Ket = req.Keterangan, Biaya = req.Biaya, TglSel = req.TglSelesai?.Date, TglAmbil = req.TglAmbil?.Date });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Order service '{no}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { Notrans = no, Status = req.Status }));
    }

    [HttpGet("service-orders/{notrans}/installments")]
    [RequireMenu("MN0020")]
    public async Task<IActionResult> GetServiceInstallments(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var rows = await conn.QueryAsync(
            "SELECT * FROM TRANS_SERVICE_CICILAN WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No) ORDER BY CICILANKE",
            new { No = notrans.Trim() });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpPost("service-orders/{notrans}/pay")]
    [RequireMenu("MN0020")]
    public async Task<IActionResult> PayServiceInstallment(string notrans, [FromBody] ServiceInstallmentPayRequest req)
    {
        string no = notrans.Trim();
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var term = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 COALESCE(JMLBAYAR, 0) AS JMLBAYAR, COALESCE(POTONGAN, 0) AS POTONGAN, COALESCE(DENDA, 0) AS DENDA FROM TRANS_SERVICE_CICILAN WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No) AND CICILANKE = @Ke",
                new { No = no, Ke = req.CicilanKe }, tx);
            decimal tagihan = term is null ? 0m : Convert.ToDecimal(term.JMLBAYAR ?? 0m);
            decimal effPot = req.Potongan;
            bool isLunas = !req.JmlBayar.HasValue || req.JmlBayar.Value <= 0m || (req.JmlBayar.Value + effPot) >= tagihan;

            await conn.ExecuteAsync("""
                UPDATE TRANS_SERVICE_CICILAN
                SET TERBAYAR = @Lunas, POTONGAN = @Pot, DENDA = @Denda, KETERANGAN = @Ket,
                    TGLBAYAR = CURRENT_DATE, KODE_KARYAWAN = @KdKar, NAMA_KARYAWAN = @NmKar
                WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No) AND CICILANKE = @Ke
                """, new { Lunas = isLunas ? 1 : 0, No = no, Ke = req.CicilanKe, Pot = effPot, Denda = req.Denda, Ket = req.Keterangan ?? "", KdKar = kdKar, NmKar = nmKar }, tx);

            var unpaid = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM TRANS_SERVICE_CICILAN WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No) AND COALESCE(TERBAYAR, 0) = 0",
                new { No = no }, tx);
            if (unpaid == 0)
                await conn.ExecuteAsync("UPDATE TRANS_SERVICE SET STATUS_TERBAYAR = 1 WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No)", new { No = no }, tx);
        });
        return Ok(ApiResponse<object>.Ok(new { Notrans = no, CicilanKe = req.CicilanKe, Paid = true }));
    }

    [HttpGet("promos/active")]
    public async Task<IActionResult> GetActivePromosForPos()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var qtyDiskon = await conn.QueryAsync("SELECT * FROM BARANG_DISKON_JUMLAH WHERE COALESCE(STATUS, 1) = 1");
        var promo = await conn.QueryAsync("SELECT * FROM BARANG_DISKON_PROMO WHERE COALESCE(STATUS, 1) = 1");
        var total = await conn.QueryAsync("SELECT * FROM BARANG_DISKON_TOTAL WHERE COALESCE(STATUS, 1) = 1");
        var bonus = await conn.QueryAsync("SELECT * FROM BARANG_BONUS WHERE COALESCE(STATUS, 1) = 1");
        return Ok(ApiResponse<object>.Ok(new { DiskonJumlah = qtyDiskon, DiskonPromo = promo, DiskonTotal = total, BarangBonus = bonus }));
    }

    [HttpGet("vouchers/active")]
    public async Task<IActionResult> GetActiveVouchersForPos()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var rows = await conn.QueryAsync(
            "SELECT * FROM VOUCHER WHERE COALESCE(STATUS, 0) = 1 AND CURRENT_DATE BETWEEN TGL_MULAI AND TGL_AKHIR ORDER BY TGL_AKHIR");
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpGet("bundles")]
    public async Task<IActionResult> GetBundlesForPos([FromQuery] string? q = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var rows = (await conn.QueryAsync<dynamic>("""
            SELECT TRIM(bg.KODE_GABUNGAN) AS PARENT_KODE,
                   TRIM(COALESCE(bp.NAMA_BARANG, bg.KODE_GABUNGAN)) AS PARENT_NAMA,
                   COALESCE(bp.HRG_JUAL, 0) AS PARENT_HARGA,
                   TRIM(bg.KODE_BARANG) AS COMP_KODE,
                   TRIM(COALESCE(bc.NAMA_BARANG, bg.KODE_BARANG)) AS COMP_NAMA,
                   COALESCE(bg.JML, 1) AS COMP_QTY
            FROM BARANG_GABUNGAN bg
            LEFT JOIN BARANG bp ON TRIM(bp.KODE_BARANG) = TRIM(bg.KODE_GABUNGAN)
            LEFT JOIN BARANG bc ON TRIM(bc.KODE_BARANG) = TRIM(bg.KODE_BARANG)
            ORDER BY bg.KODE_GABUNGAN, bg.KODE_BARANG
            """)).ToList();

        var qTrim = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        var grouped = rows
            .GroupBy(r => (string)r.PARENT_KODE, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                KodeBarang = g.Key,
                NamaBarang = Convert.ToString(g.First().PARENT_NAMA)?.Trim() ?? g.Key,
                HargaJual = Convert.ToDecimal(g.First().PARENT_HARGA ?? 0m),
                Components = g.Select(x => new
                {
                    KodeBarang = Convert.ToString(x.COMP_KODE)?.Trim() ?? "",
                    NamaBarang = Convert.ToString(x.COMP_NAMA)?.Trim() ?? "",
                    Qty = Convert.ToDecimal(x.COMP_QTY ?? 1m)
                }).ToList()
            })
            .Where(x => qTrim is null
                || x.KodeBarang.Contains(qTrim, StringComparison.OrdinalIgnoreCase)
                || x.NamaBarang.Contains(qTrim, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return Ok(ApiResponse<object>.Ok(grouped));
    }

    [HttpPost("customers/{kode}/adjust-points")]
    public async Task<IActionResult> AdjustCustomerPoints(string kode, [FromBody] AdjustCustomerPointsRequest req)
    {
        var role = User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
        if (!role.Equals("Administrator", StringComparison.OrdinalIgnoreCase)
            && !role.Equals("Supervisor", StringComparison.OrdinalIgnoreCase))
            return StatusCode(403, ApiResponse<object>.Fail("Hanya Administrator atau Supervisor yang dapat mengoreksi poin member."));

        var kd = kode.Trim();
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        int oldPoin = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var cur = await conn.ExecuteScalarAsync<int?>(
                "SELECT FIRST 1 COALESCE(POIN, 0) FROM PELANGGAN WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kd)",
                new { Kd = kd }, tx) ?? throw new KeyNotFoundException($"Pelanggan '{kd}' tidak ditemukan.");
            await conn.ExecuteAsync(
                "UPDATE PELANGGAN SET POIN = @P WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kd)",
                new { P = Math.Max(0, req.NewPoin), Kd = kd }, tx);
            await UserLogService.WriteAsync(conn, tx, kdKar, kd,
                $"Koreksi Poin Member {kd}: {cur} -> {Math.Max(0, req.NewPoin)} ({(req.Keterangan ?? "").Trim()})", "UPDATE");
            return cur;
        });
        return Ok(ApiResponse<object>.Ok(new { KodePelanggan = kd, OldPoin = oldPoin, NewPoin = Math.Max(0, req.NewPoin) }));
    }

    // ==================== DOKUMEN PDF (QuestPDF: A4 / A5 / 1/2 Letter / 1/4 Letter) ====================

    [HttpGet("sales/{notrans}/pdf")]
    public async Task<IActionResult> GetSaleInvoicePdf(string notrans, [FromQuery] string? paper = "a4")
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var (store, header, details, custAddr, _) = await LoadSaleDocDataAsync(conn, notrans.Trim());
        if (header is null) return NotFound(ApiResponse<object>.Fail("Transaksi tidak ditemukan."));

        string no = Convert.ToString(header.NOTRANS)?.Trim() ?? notrans.Trim();
        decimal total = Dec(header.TOTAL_TRANS);
        decimal diskonPersen = Dec(header.DISKON); // NUMERIC(15,2) persentase diskon faktur sesuai PosService
        decimal potongan = Dec(header.POTONGAN);
        decimal biayaLain = Dec(header.BIAYA_LAIN);
        var (ppnPct, ppnNom, roundNom, pureBiaya) = await LoadSaleTaxMetaAsync(conn, no);
        if (ppnNom > 0m)
            biayaLain = pureBiaya;
        decimal biayaAdminKredit = Dec(header.BIAYA_ADMIN);
        decimal adminKartuNilai = Dec(header.ADMIN_KARTU_NILAI);
        decimal adminKartuPersen = Dec(header.ADMIN_KARTU_PERSEN);
        string? kdBankPdf = header.KODE_BANK is null or DBNull ? null : Convert.ToString(header.KODE_BANK)?.Trim();
        string? namaBankPdf = null;
        if (!string.IsNullOrWhiteSpace(kdBankPdf))
        {
            namaBankPdf = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(NAMA_BANK) FROM BANK WHERE UPPER(TRIM(KODE_BANK)) = UPPER(@Kb)",
                new { Kb = kdBankPdf }) ?? kdBankPdf;
        }
        decimal vch = Dec(header.NILAI_VOUCHER);
        decimal poin = Dec(header.NILAI_POIN);
        decimal kartu = Dec(header.NILAI_KARTU);
        decimal kredit = Dec(header.TOTAL_KREDIT);
        decimal dibayar = Dec(header.DIBAYAR);
        if (dibayar == 0m) dibayar = Dec(header.JML_BAYAR);
        decimal subtotal = details.Sum(x => x.Subtotal);
        decimal diskonNominal = diskonPersen > 0m ? Math.Round(subtotal * (diskonPersen / 100m), 2) : 0m;
        if (subtotal == 0m) subtotal = total + potongan - biayaLain - ppnNom - biayaAdminKredit - adminKartuNilai;
        decimal kembalian = Math.Max(0m, (dibayar + vch + poin + kartu) - total);

        string jamText = header.JAM_TRANS switch
        {
            TimeSpan ts => ts.ToString(@"hh\:mm"),
            DateTime dt => dt.ToString("HH:mm"),
            null or DBNull => "",
            var o => Convert.ToString(o)?.Trim() ?? ""
        };

        var model = new SalesInvoicePdfModel(
            store,
            no,
            header.TGL_TRANS is null or DBNull ? "-" : Convert.ToDateTime(header.TGL_TRANS).ToString("dd/MM/yyyy"),
            jamText,
            Convert.ToString(header.NAMA_KARYAWAN)?.Trim() ?? "-",
            Convert.ToString(header.NAMA_PELANGGAN)?.Trim() ?? "Tunai",
            custAddr,
            Convert.ToString(header.CARA_BAYAR)?.Trim() ?? "Tunai",
            details,
            subtotal, diskonNominal, potongan, biayaLain, biayaAdminKredit, total,
            dibayar, vch, poin, kartu,
            Convert.ToString(header.JNS_KARTU)?.Trim() ?? "",
            kredit, kembalian,
            paper,
            ppnPct, ppnNom, roundNom,
            adminKartuNilai, adminKartuPersen, namaBankPdf);

        QuestPDF.Settings.License = LicenseType.Community;
        var bytes = new SalesInvoicePdfDocument(model).GeneratePdf();
        return File(bytes, "application/pdf", $"faktur_{no}.pdf");
    }

    [HttpGet("sales/{notrans}/delivery-note/pdf")]
    public async Task<IActionResult> GetDeliveryNotePdf(string notrans, [FromQuery] string? paper = "a4")
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var (store, header, details, custAddr, custPhone) = await LoadSaleDocDataAsync(conn, notrans.Trim());
        if (header is null) return NotFound(ApiResponse<object>.Fail("Transaksi tidak ditemukan."));

        string no = Convert.ToString(header.NOTRANS)?.Trim() ?? notrans.Trim();
        var model = new DeliveryNotePdfModel(
            store,
            no,
            header.TGL_TRANS is null or DBNull ? "-" : Convert.ToDateTime(header.TGL_TRANS).ToString("dd/MM/yyyy"),
            Convert.ToString(header.NAMA_PELANGGAN)?.Trim() ?? "Tunai",
            custAddr,
            custPhone,
            Convert.ToString(header.NAMA_KARYAWAN)?.Trim() ?? "-",
            details,
            "", // TRANS_JUAL tidak memiliki kolom CATATAN di DATA.FDB
            paper);

        QuestPDF.Settings.License = LicenseType.Community;
        var bytes = new DeliveryNotePdfDocument(model).GeneratePdf();
        return File(bytes, "application/pdf", $"surat_jalan_{no}.pdf");
    }

    [HttpGet("returns/{notrans}/pdf")]
    public async Task<IActionResult> GetSaleReturnPdf(string notrans, [FromQuery] string? paper = "a4")
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var (store, header, details, _, _) = await LoadSaleDocDataAsync(conn, notrans.Trim());
        if (header is null) return NotFound(ApiResponse<object>.Fail("Transaksi retur tidak ditemukan."));

        string no = Convert.ToString(header.NOTRANS)?.Trim() ?? notrans.Trim();
        string noRef = Convert.ToString(header.NOREF)?.Trim() ?? "-";
        decimal totalRetur = Dec(header.TOTAL_TRANS);
        if (totalRetur == 0m) totalRetur = details.Sum(x => x.Subtotal);

        var model = new SalesReturnPdfModel(
            store,
            no,
            noRef,
            header.TGL_TRANS is null or DBNull ? "-" : Convert.ToDateTime(header.TGL_TRANS).ToString("dd/MM/yyyy"),
            Convert.ToString(header.NAMA_KARYAWAN)?.Trim() ?? "-",
            Convert.ToString(header.NAMA_PELANGGAN)?.Trim() ?? "Tunai",
            Convert.ToString(header.CARA_BAYAR)?.Trim() ?? "Tunai",
            details,
            totalRetur,
            "", // TRANS_JUAL tidak memiliki kolom CATATAN di DATA.FDB
            paper);

        QuestPDF.Settings.License = LicenseType.Community;
        var bytes = new SalesReturnPdfDocument(model).GeneratePdf();
        return File(bytes, "application/pdf", $"retur_{no}.pdf");
    }

    private static decimal Dec(object? v) => v is null or DBNull ? 0m : Convert.ToDecimal(v);

    private static async Task<(decimal PpnPersen, decimal PpnNominal, decimal PembulatanNominal, decimal PureBiayaLain)>
        LoadSaleTaxMetaAsync(System.Data.Common.DbConnection conn, string notrans)
    {
        try
        {
            var hasTable = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM RDB$RELATIONS WHERE RDB$RELATION_NAME = 'API_TRANS_JUAL_EXT'");
            if (hasTable == 0)
                return (0m, 0m, 0m, 0m);

            var row = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 COALESCE(PPN_PERSEN, 0) AS PPN_PERSEN, COALESCE(PPN_NOMINAL, 0) AS PPN_NOMINAL, COALESCE(PEMBULATAN_NOMINAL, 0) AS PEMBULATAN_NOMINAL, COALESCE(BIAYA_LAIN_MURNI, 0) AS BIAYA_LAIN_MURNI FROM API_TRANS_JUAL_EXT WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)",
                new { N = notrans });
            if (row is null)
                return (0m, 0m, 0m, 0m);

            return (
                Dec(row.PPN_PERSEN),
                Dec(row.PPN_NOMINAL),
                Dec(row.PEMBULATAN_NOMINAL),
                Dec(row.BIAYA_LAIN_MURNI));
        }
        catch
        {
            return (0m, 0m, 0m, 0m);
        }
    }

    private async Task<(DocStoreInfo Store, dynamic? Header, List<DocLineItem> Items, string CustAddr, string CustPhone)>
        LoadSaleDocDataAsync(System.Data.Common.DbConnection conn, string notrans)
    {
        var seting = await conn.QueryFirstOrDefaultAsync<dynamic>("""
            SELECT FIRST 1
                TRIM(COALESCE(NAMA_PERUSAHAAN, '')) AS NAMA_PERUSAHAAN,
                TRIM(COALESCE(ALAMAT, '')) AS ALAMAT,
                TRIM(COALESCE(KOTA, '')) AS KOTA,
                TRIM(COALESCE(TELP, '')) AS TELP,
                TRIM(COALESCE(FAKTUR_HEADER1, '')) AS FAKTUR_HEADER1,
                TRIM(COALESCE(FAKTUR_FOOTER1, '')) AS FAKTUR_FOOTER1,
                TRIM(COALESCE(FAKTUR_FOOTER2, '')) AS FAKTUR_FOOTER2
            FROM SETING
            """);
        var store = new DocStoreInfo(
            Convert.ToString(seting?.NAMA_PERUSAHAAN)?.Trim() ?? "SIMPOS",
            $"{Convert.ToString(seting?.ALAMAT)?.Trim()} {Convert.ToString(seting?.KOTA)?.Trim()}".Trim(),
            Convert.ToString(seting?.TELP)?.Trim() ?? "",
            Convert.ToString(seting?.FAKTUR_HEADER1)?.Trim() ?? "",
            Convert.ToString(seting?.FAKTUR_FOOTER1)?.Trim() ?? "Terima Kasih",
            Convert.ToString(seting?.FAKTUR_FOOTER2)?.Trim() ?? "",
            new CompanyProfileService(_db).LoadLogoBytes().Bytes);

        var header = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 * FROM TRANS_JUAL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)",
            new { N = notrans });
        if (header is null)
            return (store, null, [], "", "");

        string realNo = Convert.ToString(header.NOTRANS)?.Trim() ?? notrans;
        var rows = await conn.QueryAsync<dynamic>("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG,
                   TRIM(COALESCE(NAMA_BARANG, '')) AS NAMA_BARANG,
                   COALESCE(NULLIF(QTY_JUAL, 0), QTY, 0) AS QTY,
                   COALESCE(NULLIF(TRIM(COALESCE(SATUAN_JUAL, '')), ''), NULLIF(TRIM(COALESCE(SATUAN, '')), ''), 'PCS') AS SATUAN,
                   COALESCE(NULLIF(HRG_JUAL2, 0), HRG_JUAL, 0) AS HRG_JUAL,
                   COALESCE(DISKON, 0) AS DISKON,
                   COALESCE(SUBTOTAL, 0) AS SUBTOTAL
            FROM TRANS_JUAL_DETIL
            WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)
            ORDER BY URUTAN
            """, new { N = realNo });

        var items = rows.Select(d => new DocLineItem(
            Convert.ToString(d.KODE_BARANG)?.Trim() ?? "",
            Convert.ToString(d.NAMA_BARANG)?.Trim() ?? "",
            Dec(d.QTY),
            Convert.ToString(d.SATUAN)?.Trim() ?? "PCS",
            Dec(d.HRG_JUAL),
            Dec(d.DISKON),
            Dec(d.SUBTOTAL))).ToList();

        string custAddr = "";
        string custPhone = "";
        string kdPel = Convert.ToString(header.KODE_PELANGGAN)?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(kdPel) && !kdPel.Equals("Tunai", StringComparison.OrdinalIgnoreCase))
        {
            var cust = await conn.QueryFirstOrDefaultAsync<dynamic>("""
                SELECT FIRST 1
                    TRIM(COALESCE(ALAMAT, '')) AS ALAMAT,
                    TRIM(COALESCE(NULLIF(TRIM(COALESCE(NO_HP, '')), ''), COALESCE(NO_TLP, ''))) AS TELP
                FROM PELANGGAN
                WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kp)
                """, new { Kp = kdPel });
            if (cust is not null)
            {
                custAddr = Convert.ToString(cust.ALAMAT)?.Trim() ?? "";
                custPhone = Convert.ToString(cust.TELP)?.Trim() ?? "";
            }
        }

        return (store, header, items, custAddr, custPhone);
    }
}
