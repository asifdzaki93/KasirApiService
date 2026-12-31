using System.Globalization;
using System.Security.Claims;
using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using KasirApiService.Core.Services;
using KasirApiService.Host.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace KasirApiService.Host.Controllers;

[ApiController]
[Route("api")]
[Authorize]
public sealed class PurchasingInventoryController : ControllerBase
{
    private readonly InventoryPurchasingService _svc;
    private readonly IFirebirdDbFactory _db;

    public PurchasingInventoryController(InventoryPurchasingService svc, IFirebirdDbFactory db)
    {
        _svc = svc;
        _db = db;
    }

    // ==================== PEMBELIAN, PO, HUTANG, GIRO, RETUR ====================
    [HttpPost("purchasing/receipts")]
    [RequireMenu("MN0027")]
    public async Task<IActionResult> CreatePurchase([FromBody] CreatePurchaseRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        var result = await _svc.CreatePurchaseAsync(req, kdKar, nmKar);
        MasterCatalogService.InvalidateGlobal();
        return Ok(ApiResponse<object>.Ok(result));
    }

    [HttpPost("purchasing/orders")]
    [RequireMenu("MN0026")]
    public async Task<IActionResult> CreatePurchaseOrder([FromBody] CreatePurchaseRequest req)
    {
        req.IsOrderOnly = true;
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        var result = await _svc.CreatePurchaseAsync(req, kdKar, nmKar);
        MasterCatalogService.InvalidateGlobal();
        return Ok(ApiResponse<object>.Ok(result));
    }

    [HttpPost("purchasing/orders/{notrans}/receive")]
    [RequireMenu("MN0027")]
    public async Task<IActionResult> ReceiveOrder(
        string notrans,
        [FromQuery] string? kodeGudang = null,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ReceiveOrderRequest? req = null)
    {
        try
        {
            var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
            var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
            var result = await _svc.ReceiveOrderAsync(notrans, kodeGudang, kdKar, nmKar, req);
            MasterCatalogService.InvalidateGlobal();
            return Ok(ApiResponse<object>.Ok(result));
        }
        catch (KeyNotFoundException ex) { return NotFound(ApiResponse<object>.Fail(ex.Message)); }
        catch (ArgumentException ex) { return BadRequest(ApiResponse<object>.Fail(ex.Message)); }
    }

    [HttpGet("purchasing/last-prices")]
    [ProducesResponseType(typeof(ApiResponse<List<LastPurchasePriceDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetLastPurchasePrices(
        [FromQuery] string? codes = null,
        [FromQuery] string? supplier = null,
        [FromQuery] int limit = 2000)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        limit = Math.Clamp(limit, 1, 5000);

        var codeList = string.IsNullOrWhiteSpace(codes)
            ? new List<string>()
            : codes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                   .Distinct(StringComparer.OrdinalIgnoreCase)
                   .Take(500)
                   .ToList();

        var sup = string.IsNullOrWhiteSpace(supplier) ? null : supplier.Trim().ToUpperInvariant();

        var masterPrices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_BARANG) AS KD, COALESCE(HRG_BELI, 0) AS HB FROM BARANG"))
        {
            string kd = Convert.ToString(b.KD)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(kd)) masterPrices[kd] = Convert.ToDecimal(b.HB);
        }

        var supClause = sup is null ? "" : " AND UPPER(TRIM(COALESCE(b.KODE_PEMASOK, ''))) = @Sup";
        var histRows = await conn.QueryAsync<dynamic>($"""
            SELECT FIRST 25000
                TRIM(d.KODE_BARANG) AS KODE_BARANG,
                COALESCE(d.HRG_BELI, 0) AS HRG_BELI,
                b.TGL_TRANS,
                TRIM(b.NOTRANS) AS NOTRANS,
                TRIM(b.KODE_PEMASOK) AS KODE_PEMASOK,
                TRIM(b.NAMA_PEMASOK) AS NAMA_PEMASOK
            FROM TRANS_BELI_DETIL d
            JOIN TRANS_BELI b ON b.NOTRANS = d.NOTRANS
            WHERE COALESCE(b.STATUS_BELI, 0) = 1 AND COALESCE(d.HRG_BELI, 0) > 0{supClause}
            ORDER BY b.TGL_TRANS DESC, b.TID DESC
            """, new { Sup = sup });

        var latest = new Dictionary<string, LastPurchasePriceDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in histRows)
        {
            string kd = Convert.ToString(r.KODE_BARANG)?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(kd) || latest.ContainsKey(kd)) continue;
            decimal hrg = Convert.ToDecimal(r.HRG_BELI);
            string? tgl = r.TGL_TRANS is null or DBNull ? null : Convert.ToDateTime(r.TGL_TRANS).ToString("yyyy-MM-dd");
            masterPrices.TryGetValue(kd, out decimal masterHb);
            latest[kd] = new LastPurchasePriceDto(
                KodeBarang: kd,
                LastPurchasePrice: hrg,
                LastPurchaseDate: tgl,
                LastNotrans: Convert.ToString(r.NOTRANS)?.Trim(),
                KodePemasok: Convert.ToString(r.KODE_PEMASOK)?.Trim(),
                NamaPemasok: Convert.ToString(r.NAMA_PEMASOK)?.Trim(),
                MasterHrgBeli: masterHb);
            if (codeList.Count == 0 && latest.Count >= limit) break;
        }

        List<LastPurchasePriceDto> result;
        if (codeList.Count > 0)
        {
            result = codeList.Select(kd =>
            {
                if (latest.TryGetValue(kd, out var hit)) return hit;
                masterPrices.TryGetValue(kd, out decimal masterHb);
                return new LastPurchasePriceDto(kd, masterHb, null, null, null, null, masterHb);
            }).ToList();
        }
        else
        {
            result = latest.Values.Take(limit).ToList();
        }

        return Ok(ApiResponse<List<LastPurchasePriceDto>>.Ok(result, new { Total = result.Count }));
    }

    [HttpGet("purchasing/receipts")]
    [RequireMenu("MN0057")]
    public async Task<IActionResult> GetPurchases(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? q = null,
        [FromQuery] string? status = null,
        [FromQuery] string? supplier = null,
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

        var dFrom = (from ?? DateTime.Today.AddYears(-2)).Date;
        var dTo = (to ?? DateTime.Today).Date;
        var qTrim = string.IsNullOrWhiteSpace(q) ? null : q.Trim().ToUpperInvariant();
        var st = string.IsNullOrWhiteSpace(status) ? "all" : status.Trim().ToLowerInvariant();
        var sup = string.IsNullOrWhiteSpace(supplier) ? null : supplier.Trim().ToUpperInvariant();
        var pay = string.IsNullOrWhiteSpace(payment) || string.Equals(payment.Trim(), "all", StringComparison.OrdinalIgnoreCase)
            ? null
            : payment.Trim().ToUpperInvariant();
        var paySt = string.IsNullOrWhiteSpace(paymentStatus) ? "all" : paymentStatus.Trim().ToLowerInvariant();

        var clauses = new List<string>
        {
            "b.TGL_TRANS >= @From AND b.TGL_TRANS < @ToNext",
            "COALESCE(TRIM(b.NOREF), '') = ''",
            "UPPER(TRIM(COALESCE(b.KODE, ''))) <> 'PR'",
            "NOT (UPPER(TRIM(b.NOTRANS)) STARTING WITH 'PR')"
        };
        if (qTrim is not null)
        {
            clauses.Add("(UPPER(b.NOTRANS) CONTAINING @Q OR UPPER(b.NAMA_PEMASOK) CONTAINING @Q OR UPPER(b.KODE_PEMASOK) CONTAINING @Q)");
        }
        if (sup is not null) clauses.Add("UPPER(TRIM(COALESCE(b.KODE_PEMASOK, ''))) = @Sup");
        if (pay is not null) clauses.Add("UPPER(TRIM(COALESCE(b.CARA_BAYAR, ''))) = @Pay");
        if (st == "po") clauses.Add("COALESCE(b.STATUS_BELI, 0) = 0");
        else if (st == "received") clauses.Add("COALESCE(b.STATUS_BELI, 0) = 1");
        if (paySt == "lunas") clauses.Add("COALESCE(b.STATUS_TERBAYAR, 1) = 1");
        else if (paySt == "hutang") clauses.Add("COALESCE(b.STATUS_TERBAYAR, 1) = 0");

        var where = string.Join(" AND ", clauses);
        var param = new { From = dFrom, ToNext = dTo.AddDays(1), Q = qTrim, Sup = sup, Pay = pay };

        int total = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM TRANS_BELI b WHERE {where}", param);
        var summary = await conn.QueryFirstAsync<dynamic>($"""
            SELECT
                SUM(CASE WHEN COALESCE(b.STATUS_BELI, 0) = 0 THEN 1 ELSE 0 END) AS PO_COUNT,
                SUM(CASE WHEN COALESCE(b.STATUS_BELI, 0) = 1 THEN 1 ELSE 0 END) AS RECEIVED_COUNT,
                COALESCE(SUM(CASE WHEN COALESCE(b.STATUS_BELI, 0) = 0 THEN COALESCE(b.POTONGAN, 0) ELSE 0 END), 0) AS PO_POTONGAN,
                COALESCE(SUM(CASE WHEN COALESCE(b.STATUS_BELI, 0) = 0 THEN COALESCE(b.BIAYA_LAIN, 0) ELSE 0 END), 0) AS PO_BIAYA,
                COALESCE(SUM(CASE WHEN COALESCE(b.STATUS_BELI, 0) = 1 THEN COALESCE(b.JML_BAYAR, 0) ELSE 0 END), 0) AS RECEIVED_TOTAL,
                COALESCE(SUM(COALESCE(b.JML_BAYAR, 0)), 0) AS TOTAL_BAYAR
            FROM TRANS_BELI b
            WHERE {where}
            """, param);

        var poDetilTotal = await conn.ExecuteScalarAsync<decimal>($"""
            SELECT COALESCE(SUM(COALESCE(d.SUBTOTAL, COALESCE(d.QTY, 0) * COALESCE(d.HRG_BELI, 0))), 0)
            FROM TRANS_BELI b
            JOIN TRANS_BELI_DETIL d ON d.NOTRANS = b.NOTRANS
            WHERE {where} AND COALESCE(b.STATUS_BELI, 0) = 0
            """, param);

        decimal poTotal = Math.Max(0m, poDetilTotal - Convert.ToDecimal(summary.PO_POTONGAN) + Convert.ToDecimal(summary.PO_BIAYA));
        decimal receivedTotal = Convert.ToDecimal(summary.RECEIVED_TOTAL);
        decimal totalBeli = poTotal + receivedTotal;

        var totalHutang = await conn.ExecuteScalarAsync<decimal>("SELECT COALESCE(SUM(JML_SALDO), 0) FROM VIEW_HUTANG");

        string pDir = string.Equals(sortDir, "asc", StringComparison.OrdinalIgnoreCase) ? "ASC" : "DESC";
        string pOrderBy = sortBy?.ToLowerInvariant() switch
        {
            "col1" => $"b.NOTRANS {pDir}",
            "col2" => $"b.TGL_TRANS {pDir}, b.NOTRANS {pDir}",
            "col3" => $"COALESCE(b.NAMA_PEMASOK, '') {pDir}, b.NOTRANS DESC",
            "col4" => $"COALESCE(b.CARA_BAYAR, '') {pDir}, b.NOTRANS DESC",
            "col5" => $"COALESCE(b.JML_BAYAR, 0) {pDir}, b.NOTRANS DESC",
            "col6" => $"COALESCE(b.STATUS_BELI, 0) {pDir}, b.NOTRANS DESC",
            _ => "b.TGL_TRANS DESC, b.NOTRANS DESC"
        };

        var rows = await conn.QueryAsync($"""
            SELECT FIRST {limit} SKIP {skip}
                TRIM(b.NOTRANS) AS NOTRANS,
                TRIM(b.NOFAKTUR) AS NOFAKTUR,
                b.TGL_TRANS,
                TRIM(b.KODE_PEMASOK) AS KODE_PEMASOK,
                TRIM(b.NAMA_PEMASOK) AS NAMA_PEMASOK,
                TRIM(b.CARA_BAYAR) AS CARA_BAYAR,
                COALESCE(b.STATUS_BELI, 0) AS STATUS_BELI,
                COALESCE(b.JML_BAYAR, 0) AS JML_BAYAR,
                CASE
                    WHEN COALESCE(b.JML_BAYAR, 0) > 0 THEN COALESCE(b.JML_BAYAR, 0)
                    ELSE COALESCE((
                        SELECT SUM(COALESCE(d.SUBTOTAL, COALESCE(d.QTY, 0) * COALESCE(d.HRG_BELI, 0)))
                        FROM TRANS_BELI_DETIL d
                        WHERE d.NOTRANS = b.NOTRANS
                    ), 0) - COALESCE(b.POTONGAN, 0) + COALESCE(b.BIAYA_LAIN, 0)
                END AS TOTAL_TRANS,
                COALESCE(b.STATUS_TERBAYAR, 1) AS STATUS_TERBAYAR
            FROM TRANS_BELI b
            WHERE {where}
            ORDER BY {pOrderBy}
            """, param);
        return Ok(ApiResponse<object>.Ok(rows, new
        {
            Total = total,
            Page = page,
            Limit = limit,
            TotalPages = Math.Max(1, (int)Math.Ceiling(total / (double)limit)),
            HasMore = page * limit < total,
            PoCount = Convert.ToInt32(summary.PO_COUNT ?? 0),
            PoTotal = poTotal,
            ReceivedCount = Convert.ToInt32(summary.RECEIVED_COUNT ?? 0),
            ReceivedTotal = receivedTotal,
            TotalBeli = totalBeli,
            TotalHutang = totalHutang
        }));
    }

    [HttpGet("purchasing/receipts/{notrans}")]
    public async Task<IActionResult> GetPurchaseDetail(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var no = notrans.Trim();
        var headerRow = await conn.QueryFirstOrDefaultAsync(
            "SELECT FIRST 1 * FROM TRANS_BELI WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)",
            new { N = no });
        if (headerRow is null)
            return NotFound(ApiResponse<object>.Fail("Transaksi pembelian tidak ditemukan."));

        var headerDict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in (IDictionary<string, object?>)headerRow)
            headerDict[kv.Key] = kv.Value is string s ? s.Trim() : kv.Value;

        var items = (await conn.QueryAsync(
            "SELECT * FROM TRANS_BELI_DETIL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N) ORDER BY URUTAN",
            new { N = no })).ToList();
        var rawInstallments = (await conn.QueryAsync(
            "SELECT * FROM TRANS_BELI_CICILAN WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N) ORDER BY SETORANKE",
            new { N = no })).ToList();

        static decimal Dec(IDictionary<string, object?> d, string k) =>
            d.TryGetValue(k, out var v) && v is not null && v is not DBNull ? Convert.ToDecimal(v) : 0m;
        static int Int(IDictionary<string, object?> d, string k) =>
            d.TryGetValue(k, out var v) && v is not null && v is not DBNull ? Convert.ToInt32(v) : 0;
        static string Str(IDictionary<string, object?> d, string k) =>
            d.TryGetValue(k, out var v) && v is not null && v is not DBNull ? (Convert.ToString(v)?.Trim() ?? string.Empty) : string.Empty;
        static DateTime? Dt(IDictionary<string, object?> d, string k) =>
            d.TryGetValue(k, out var v) && v is not null && v is not DBNull ? Convert.ToDateTime(v).Date : null;

        decimal subtotalItems = 0m;
        foreach (var it in items)
        {
            var ds = (IDictionary<string, object?>)it;
            decimal sub = Dec(ds, "SUBTOTAL");
            if (sub <= 0m)
            {
                decimal q = Dec(ds, "QTY");
                if (q <= 0m) q = Dec(ds, "QTY_BELI");
                sub = q * Dec(ds, "HRG_BELI");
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
            string? caraBayar = ket.Contains("Giro", StringComparison.OrdinalIgnoreCase) ? "Giro"
                : ket.Contains("Transfer", StringComparison.OrdinalIgnoreCase) ? "Transfer"
                : ket.Contains("Tunai", StringComparison.OrdinalIgnoreCase) ? "Tunai"
                : (isPaid || effPaid > 0m) ? "Tunai" : null;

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

        decimal potongan = Dec(headerDict, "POTONGAN");
        decimal biayaLain = Dec(headerDict, "BIAYA_LAIN");
        decimal biayaAdminPersen = Dec(headerDict, "BIAYA_ADMIN_PERSEN");
        decimal biayaAdmin = Dec(headerDict, "BIAYA_ADMIN");
        decimal totalBeli = Dec(headerDict, "TOTAL_BELI");
        if (totalBeli <= 0m) totalBeli = Dec(headerDict, "TOTAL_TRANS");
        if (totalBeli <= 0m) totalBeli = Math.Max(0m, subtotalItems - potongan + biayaLain + biayaAdmin);
        if (subtotalItems <= 0m) subtotalItems = Math.Max(0m, totalBeli + potongan - biayaLain - biayaAdmin);

        decimal jmlBayarHeader = Dec(headerDict, "JML_BAYAR");
        int jmlCicilan = Int(headerDict, "JML_CICILAN");
        if (jmlCicilan <= 0 && enrichedInstallments.Count > 0) jmlCicilan = enrichedInstallments.Count;
        bool statusLunas = Int(headerDict, "STATUS_TERBAYAR") == 1;
        decimal totalHutang = totalTagihanCicilan > 0m ? totalTagihanCicilan : totalBeli;
        decimal sisaHutang = statusLunas
            ? 0m
            : enrichedInstallments.Count > 0
                ? totalSisaCicilan
                : Math.Max(0m, totalHutang - jmlBayarHeader);
        string jenisJatuhTempo = Str(headerDict, "JNS_CICILAN");
        DateTime? tglJthTempo = Dt(headerDict, "TGL_JTH_TEMPO");

        headerDict["subtotalItems"] = subtotalItems;
        headerDict["potonganNominal"] = potongan;
        headerDict["biayaLain"] = biayaLain;
        headerDict["biayaAdminPersen"] = biayaAdminPersen;
        headerDict["biayaAdminNilai"] = biayaAdmin;
        headerDict["totalBeli"] = totalBeli;
        headerDict["totalHutang"] = totalHutang;
        headerDict["totalPotonganCicilan"] = totalPotonganCicilan;
        headerDict["totalDendaCicilan"] = totalDendaCicilan;
        headerDict["jmlCicilan"] = jmlCicilan;
        headerDict["cicilanTerbayar"] = cicilanTerbayarCount;
        headerDict["sudahDibayar"] = totalSudahDibayar;
        headerDict["sisaHutang"] = sisaHutang;
        headerDict["jenisJatuhTempo"] = string.IsNullOrWhiteSpace(jenisJatuhTempo) ? null : jenisJatuhTempo;
        headerDict["tglJatuhTempo"] = tglJthTempo?.ToString("yyyy-MM-dd");

        var debtSummary = new
        {
            JenisJatuhTempo = string.IsNullOrWhiteSpace(jenisJatuhTempo) ? null : jenisJatuhTempo,
            TglJatuhTempo = tglJthTempo?.ToString("yyyy-MM-dd"),
            BiayaAdminPersen = biayaAdminPersen,
            BiayaAdminNilai = biayaAdmin,
            TotalHutang = totalHutang,
            TotalPotonganCicilan = totalPotonganCicilan,
            TotalDendaCicilan = totalDendaCicilan,
            JmlCicilan = jmlCicilan,
            CicilanTerbayar = cicilanTerbayarCount,
            SudahDibayar = totalSudahDibayar,
            SisaHutang = sisaHutang
        };

        return Ok(ApiResponse<object>.Ok(new { Header = headerDict, DebtSummary = debtSummary, Items = items, Installments = enrichedInstallments }));
    }

    private static string DynStr(object? row, params string[] keys)
    {
        if (row is IDictionary<string, object> dict)
        {
            foreach (var k in keys)
            {
                if (dict.TryGetValue(k, out var val) && val is not null && val is not DBNull)
                {
                    var s = Convert.ToString(val)?.Trim();
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
        }
        return string.Empty;
    }

    private static decimal DynDec(object? row, params string[] keys)
    {
        if (row is IDictionary<string, object> dict)
        {
            foreach (var k in keys)
            {
                if (dict.TryGetValue(k, out var val) && val is not null && val is not DBNull)
                {
                    try { return Convert.ToDecimal(val); } catch { }
                }
            }
        }
        return 0m;
    }

    private static DateTime? DynDate(object? row, params string[] keys)
    {
        if (row is IDictionary<string, object> dict)
        {
            foreach (var k in keys)
            {
                if (dict.TryGetValue(k, out var val) && val is not null && val is not DBNull)
                {
                    if (val is DateTime dt) return dt;
                    if (DateTime.TryParse(Convert.ToString(val), out var parsed)) return parsed;
                }
            }
        }
        return null;
    }

    [HttpGet("purchasing/receipts/{notrans}/pdf")]
    public async Task<IActionResult> GetPurchasePdf(
        string notrans,
        [FromServices] CompanyProfileService profileSvc)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var company = await profileSvc.LoadCompanyProfileAsync(conn);
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 * FROM TRANS_BELI WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)", new { N = notrans.Trim() });
        if (header is null) return NotFound(ApiResponse<object>.Fail("Transaksi pembelian tidak ditemukan."));
        var items = (await conn.QueryAsync("SELECT * FROM TRANS_BELI_DETIL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N) ORDER BY URUTAN", new { N = notrans.Trim() })).ToList();

        var itemMap = new Dictionary<string, (string Nama, string Satuan)>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_BARANG) AS KODE, TRIM(NAMA_BARANG) AS NAMA, TRIM(SATUAN) AS SATUAN FROM BARANG"))
        {
            string k = Convert.ToString(b.KODE)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(k))
                itemMap[k] = (Convert.ToString(b.NAMA)?.Trim() ?? k, Convert.ToString(b.SATUAN)?.Trim() ?? string.Empty);
        }

        var supMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_PEMASOK) AS KODE, TRIM(NAMA_PEMASOK) AS NAMA FROM PEMASOK"))
        {
            string k = Convert.ToString(s.KODE)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(k))
                supMap[k] = Convert.ToString(s.NAMA)?.Trim() ?? k;
        }

        var id = CultureInfo.GetCultureInfo("id-ID");
        string no = DynStr(header, "NOTRANS");
        if (string.IsNullOrEmpty(no)) no = notrans.Trim();
        string noref = DynStr(header, "NOREF");
        int stBeli = (int)DynDec(header, "STATUS_BELI");
        if (header is IDictionary<string, object> hd && !hd.ContainsKey("STATUS_BELI")) stBeli = 1;
        string title = !string.IsNullOrWhiteSpace(noref) ? "BUKTI RETUR PEMBELIAN" : (stBeli == 0 ? "PURCHASE ORDER (PO)" : "PENERIMAAN BARANG (GRN)");
        DateTime? tglDt = DynDate((object?)header, "TGL_TRANS");
        string tgl = tglDt.HasValue ? tglDt.Value.ToString("dd MMM yyyy", id) : "-";
        string kdSup = DynStr(header, "KODE_PEMASOK");
        string nmSup = DynStr(header, "NAMA_PEMASOK");
        if (string.IsNullOrEmpty(nmSup) && !string.IsNullOrEmpty(kdSup) && supMap.TryGetValue(kdSup, out var foundSup))
            nmSup = foundSup;
        string sup = $"{kdSup} - {nmSup}".Trim(' ', '-');
        if (string.IsNullOrEmpty(sup)) sup = "-";
        string faktur = DynStr(header, "NOFAKTUR");
        if (string.IsNullOrEmpty(faktur)) faktur = "-";
        string cb = DynStr(header, "CARA_BAYAR");
        if (string.IsNullOrEmpty(cb)) cb = "Tunai";
        decimal pot = DynDec(header, "POTONGAN", "DISKON");
        decimal biaya = DynDec(header, "BIAYA_LAIN", "BIAYA");
        decimal sumItems = items.Sum(x =>
        {
            decimal q = DynDec(x, "QTY");
            decimal h = DynDec(x, "HRG_BELI");
            decimal s = DynDec(x, "SUBTOTAL", "TOTAL");
            return s > 0m ? s : q * h;
        });
        decimal grandTotal = Math.Max(0, sumItems - pot + biaya);
        string printedBy = User.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Admin";

        KasirApiService.Core.Reports.PdfDocumentStyles.EnsureLicenseConfigured();
        var doc = Document.Create(c =>
        {
            c.Page(p =>
            {
                p.Size(PageSizes.A4);
                p.Margin(24);
                p.DefaultTextStyle(t => t.FontFamily("Arial").FontSize(8.2f).FontColor(KasirApiService.Core.Reports.PdfDocumentStyles.TextDark));
                p.Header().Element(h =>
                    KasirApiService.Core.Reports.PdfDocumentStyles.ComposeHeader(
                        h, company, title, $"No. {no} · Tgl {tgl}", $"Pemasok: {sup} · Faktur: {faktur} ({cb})"));
                p.Content().Column(col =>
                {
                    col.Item().Table(t =>
                    {
                        t.ColumnsDefinition(cd =>
                        {
                            cd.ConstantColumn(26);
                            cd.ConstantColumn(80);
                            cd.RelativeColumn();
                            cd.ConstantColumn(55);
                            cd.ConstantColumn(55);
                            cd.ConstantColumn(82);
                            cd.ConstantColumn(88);
                        });
                        t.Header(h =>
                        {
                            static void Th(IContainer x, string s, bool right = false)
                            {
                                var e = x.Background(KasirApiService.Core.Reports.PdfDocumentStyles.PrimaryColor).Padding(4.5f);
                                (right ? e.AlignRight() : e).Text(s).Bold().FontSize(7.5f).FontColor(KasirApiService.Core.Reports.PdfDocumentStyles.White);
                            }
                            Th(h.Cell(), "No"); Th(h.Cell(), "PLU"); Th(h.Cell(), "Nama Barang");
                            Th(h.Cell(), "Satuan"); Th(h.Cell(), "Qty", true); Th(h.Cell(), "Hrg Beli", true); Th(h.Cell(), "Subtotal", true);
                        });
                        int idx = 1;
                        foreach (var it in items)
                        {
                            var bg = idx % 2 == 0 ? Colors.Grey.Lighten5 : Colors.White;
                            decimal qty = DynDec(it, "QTY");
                            decimal hrg = DynDec(it, "HRG_BELI");
                            decimal sub = DynDec(it, "SUBTOTAL", "TOTAL");
                            if (sub <= 0m) sub = qty * hrg;
                            string kdBrg = DynStr(it, "KODE_BARANG");
                            string nmBrg = DynStr(it, "NAMA_BARANG");
                            string satBrg = DynStr(it, "SATUAN_BELI", "SATUAN");
                            if (itemMap.TryGetValue(kdBrg, out var bm))
                            {
                                if (string.IsNullOrEmpty(nmBrg)) nmBrg = bm.Nama;
                                if (string.IsNullOrEmpty(satBrg)) satBrg = bm.Satuan;
                            }
                            t.Cell().Background(bg).Padding(3).Text($"{idx++}").FontSize(8);
                            t.Cell().Background(bg).Padding(3).Text(kdBrg).FontSize(8);
                            t.Cell().Background(bg).Padding(3).Text(nmBrg).FontSize(8);
                            t.Cell().Background(bg).Padding(3).Text(satBrg).FontSize(8);
                            t.Cell().Background(bg).Padding(3).AlignRight().Text($"{qty:N0}").FontSize(8);
                            t.Cell().Background(bg).Padding(3).AlignRight().Text($"Rp {hrg.ToString("N0", id)}").FontSize(8);
                            t.Cell().Background(bg).Padding(3).AlignRight().Text($"Rp {sub.ToString("N0", id)}").FontSize(8);
                        }
                    });
                    col.Item().PaddingTop(8).AlignRight().Column(tot =>
                    {
                        tot.Item().Text($"Subtotal: Rp {sumItems.ToString("N0", id)}");
                        if (pot > 0) tot.Item().Text($"Potongan: -Rp {pot.ToString("N0", id)}");
                        if (biaya > 0) tot.Item().Text($"Biaya Lain: Rp {biaya.ToString("N0", id)}");
                        tot.Item().PaddingTop(2).Text($"TOTAL: Rp {grandTotal.ToString("N0", id)}").Bold().FontSize(11);
                    });
                    col.Item().PaddingTop(26).Row(sig =>
                    {
                        sig.RelativeItem().AlignCenter().Text("Pembuat / Admin\n\n\n( ____________ )");
                        sig.RelativeItem().AlignCenter().Text("Pemasok\n\n\n( ____________ )");
                        sig.RelativeItem().AlignCenter().Text("Penerima Gudang\n\n\n( ____________ )");
                    });
                });
                p.Footer().Element(f => KasirApiService.Core.Reports.PdfDocumentStyles.ComposeFooter(f, printedBy, DateTime.Now));
            });
        });

        return File(doc.GeneratePdf(), "application/pdf", $"pembelian_{no}.pdf");
    }

    [HttpGet("purchasing/low-stock-suggestions")]
    public async Task<IActionResult> GetLowStockSuggestions(
        [FromQuery] string? supplier = null,
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var clauses = new List<string>
        {
            "COALESCE(AKTIF, 1) = 1",
            "COALESCE(STOK_MIN, 0) > 0",
            "COALESCE(STOK_AKHIR, 0) <= COALESCE(STOK_MIN, 0)"
        };
        if (!string.IsNullOrWhiteSpace(supplier)) clauses.Add("UPPER(TRIM(COALESCE(PEMASOK, ''))) = UPPER(@Sup)");
        if (!string.IsNullOrWhiteSpace(divisi)) clauses.Add("UPPER(TRIM(COALESCE(DIVISI, ''))) = UPPER(@Div)");
        if (!string.IsNullOrWhiteSpace(kelompok)) clauses.Add("UPPER(TRIM(COALESCE(KELOMPOK, ''))) = UPPER(@Kel)");

        var rows = await conn.QueryAsync($"""
            SELECT FIRST 200
                TRIM(KODE_BARANG) AS KODE_BARANG,
                TRIM(NAMA_BARANG) AS NAMA_BARANG,
                TRIM(COALESCE(SATUAN, 'PCS')) AS SATUAN,
                COALESCE(HRG_BELI, 0) AS HRG_BELI,
                COALESCE(HRG_JUAL, 0) AS HRG_JUAL,
                COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR,
                COALESCE(STOK_MIN, 0) AS STOK_MIN,
                CASE WHEN COALESCE(STOK_MIN, 0) - COALESCE(STOK_AKHIR, 0) > 0
                     THEN COALESCE(STOK_MIN, 0) - COALESCE(STOK_AKHIR, 0)
                     ELSE 1 END AS SUGGEST_QTY
            FROM BARANG
            WHERE {string.Join(" AND ", clauses)}
            ORDER BY (COALESCE(STOK_MIN, 0) - COALESCE(STOK_AKHIR, 0)) DESC, NAMA_BARANG ASC
            """, new { Sup = supplier?.Trim(), Div = divisi?.Trim(), Kel = kelompok?.Trim() });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    public sealed record BulkReceiveRequest(List<string> NotransList, string? KodeGudang = null);
    public sealed record BatchPayItem(
        string Notrans,
        int SetoranKe,
        decimal JmlBayar,
        decimal Potongan = 0m,
        decimal Denda = 0m,
        string? Keterangan = null);

    public sealed record BatchPayRequest(
        List<BatchPayItem> Items,
        string? CaraBayar = null,
        DateTime? TglBayar = null,
        string? KodeBank = null,
        string? NoRef = null,
        string? NoBg = null,
        DateTime? TglBg = null,
        string? Keterangan = null,
        bool AutoPostToCashBook = true,
        string? CashBookGroup = null);

    [HttpPost("purchasing/orders/bulk-receive")]
    [RequireMenu("MN0027")]
    public async Task<IActionResult> BulkReceiveOrders([FromBody] BulkReceiveRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        int received = 0, skipped = 0;
        foreach (var raw in (req.NotransList ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var no = raw?.Trim() ?? "";
            if (string.IsNullOrEmpty(no)) continue;
            try
            {
                await _svc.ReceiveOrderAsync(no, req.KodeGudang, kdKar, nmKar);
                received++;
            }
            catch { skipped++; }
        }
        return Ok(ApiResponse<object>.Ok(new { Received = received, Skipped = skipped }));
    }

    [HttpDelete("purchasing/orders/{notrans}")]
    [RequireMenu("MN0026")]
    public async Task<IActionResult> DeletePendingOrder(string notrans)
    {
        var no = notrans.Trim();
        var userId = User.Identity?.Name ?? "API";
        var ok = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var row = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 COALESCE(STATUS_BELI, 1) AS ST FROM TRANS_BELI WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)",
                new { N = no }, tx);
            if (row is null) return -1;
            if (Convert.ToInt32(row.ST) != 0) return 0; // Already received — immutable!
            await conn.ExecuteAsync("DELETE FROM TRANS_BELI_DETIL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)", new { N = no }, tx);
            await conn.ExecuteAsync("DELETE FROM TRANS_BELI WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)", new { N = no }, tx);
            await UserLogService.WriteAsync(conn, tx, userId, no, $"Hapus PO Menunggu : {no}", "Delete");
            return 1;
        });
        if (ok == -1) return NotFound(ApiResponse<object>.Fail($"PO '{no}' tidak ditemukan."));
        if (ok == 0) return Conflict(ApiResponse<object>.Fail("Pembelian yang sudah diterima tidak boleh dihapus. Gunakan Retur Pembelian."));
        return Ok(ApiResponse<object>.Ok(new { Deleted = true, Notrans = no }));
    }

    [HttpGet("purchasing/payables")]
    [RequireMenu("MN0059")]
    public async Task<IActionResult> GetPayables([FromQuery] string? supplier = null, [FromQuery] string? status = "unpaid")
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var clauses = new List<string>();
        if (!string.IsNullOrWhiteSpace(supplier))
            clauses.Add("UPPER(TRIM(COALESCE(h.KODE_PEMASOK, ''))) = UPPER(@Sup)");
        var st = string.IsNullOrWhiteSpace(status) ? "unpaid" : status.Trim().ToLowerInvariant();
        if (st == "unpaid") clauses.Add("COALESCE(h.JML_SALDO, 0) > 0");
        else if (st == "paid") clauses.Add("COALESCE(h.JML_SALDO, 0) = 0");
        var where = clauses.Count > 0 ? $"WHERE {string.Join(" AND ", clauses)}" : "";
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync($"""
            SELECT h.*, b.TGL_TRANS, b.TGL_JTH_TEMPO
            FROM VIEW_HUTANG h
            LEFT JOIN TRANS_BELI b ON TRIM(b.NOTRANS) = TRIM(h.NOTRANS)
            {where}
            ORDER BY b.TGL_TRANS DESC, h.NOTRANS DESC
            """, new { Sup = supplier?.Trim() })));
    }

    [HttpGet("purchasing/payables/by-supplier/{kodePemasok}")]
    [RequireMenu("MN0059")]
    public async Task<IActionResult> GetPayablesBySupplier(string kodePemasok)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var rows = await conn.QueryAsync("""
            SELECT TRIM(c.NOTRANS) AS NOTRANS,
                   TRIM(COALESCE(b.NOFAKTUR, '')) AS NOFAKTUR,
                   b.TGL_TRANS,
                   c.SETORANKE,
                   c.TGLSETOR,
                   COALESCE(c.JMLBAYAR, 0) AS JMLBAYAR,
                   COALESCE(c.JMLTERBAYAR, 0) AS JMLTERBAYAR,
                   COALESCE(c.POTONGAN, 0) AS POTONGAN,
                   COALESCE(c.DENDA, 0) AS DENDA,
                   ((COALESCE(c.JMLBAYAR, 0) + COALESCE(c.DENDA, 0)) - (COALESCE(c.JMLTERBAYAR, 0) + COALESCE(c.POTONGAN, 0))) AS KEKURANGAN
            FROM TRANS_BELI_CICILAN c
            INNER JOIN TRANS_BELI b ON TRIM(b.NOTRANS) = TRIM(c.NOTRANS)
            WHERE COALESCE(c.TERBAYAR, 0) = 0
              AND UPPER(TRIM(COALESCE(b.KODE_PEMASOK, ''))) = UPPER(@Sup)
            ORDER BY c.TGLSETOR ASC, c.NOTRANS ASC, c.SETORANKE ASC
            """, new { Sup = kodePemasok.Trim() });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpPost("purchasing/payables/batch-pay")]
    [RequireMenu("MN0028")]
    public async Task<IActionResult> BatchPayPayables([FromBody] BatchPayRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        try
        {
            var tuples = (req.Items ?? [])
                .Select(i => (i.Notrans, i.SetoranKe, i.JmlBayar, i.Potongan, i.Denda, i.Keterangan))
                .ToList();
            var res = await _svc.BatchPayPayablesAsync(
                tuples,
                req.CaraBayar ?? "Tunai",
                (req.TglBayar ?? DateTime.Today).Date,
                req.KodeBank,
                req.NoRef,
                req.NoBg,
                req.TglBg,
                req.Keterangan,
                req.AutoPostToCashBook,
                req.CashBookGroup,
                kdKar,
                nmKar);
            MasterCatalogService.InvalidateGlobal();
            return Ok(ApiResponse<object>.Ok(res));
        }
        catch (KeyNotFoundException ex) { return NotFound(ApiResponse<object>.Fail(ex.Message)); }
        catch (ArgumentException ex) { return BadRequest(ApiResponse<object>.Fail(ex.Message)); }
        catch (InvalidOperationException ex) { return Conflict(ApiResponse<object>.Fail(ex.Message)); }
    }

    [HttpGet("purchasing/payables/{notrans}/receipt-pdf")]
    [RequireMenu("MN0059")]
    public async Task<IActionResult> GetPayableReceiptPdf(
        string notrans,
        [FromServices] CompanyProfileService profileSvc)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var company = await profileSvc.LoadCompanyProfileAsync(conn);
        var noTrim = notrans.Trim();

        var header = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 * FROM TRANS_BELI WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)",
            new { N = noTrim });
        if (header is null)
            return NotFound(ApiResponse<object>.Fail($"Faktur pembelian '{noTrim}' tidak ditemukan."));

        object headerObj = (object)header;
        string no = DynStr(headerObj, "NOTRANS");
        if (string.IsNullOrEmpty(no)) no = noTrim;
        string noFaktur = DynStr(headerObj, "NOFAKTUR");
        string sup = DynStr(headerObj, "NAMA_PEMASOK");
        if (string.IsNullOrEmpty(sup)) sup = DynStr(headerObj, "KODE_PEMASOK");
        DateTime? tglDt = DynDate(headerObj, "TGL_TRANS");
        string tglStr = tglDt.HasValue ? KasirApiService.Core.Reports.PdfDocumentStyles.FormatDateLong(tglDt.Value) : "-";
        string cara = DynStr(headerObj, "CARA_BAYAR");
        decimal dpAwal = DynDec(headerObj, "JML_BAYAR");

        var rows = (await conn.QueryAsync<dynamic>("""
            SELECT SETORANKE, TGLSETOR, TGLBAYAR,
                   COALESCE(JMLBAYAR, 0) AS JMLBAYAR,
                   COALESCE(JMLTERBAYAR, 0) AS JMLTERBAYAR,
                   COALESCE(POTONGAN, 0) AS POTONGAN,
                   COALESCE(DENDA, 0) AS DENDA,
                   COALESCE(TERBAYAR, 0) AS TERBAYAR,
                   TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN,
                   TRIM(COALESCE(NAMA_KARYAWAN, '')) AS NAMA_KARYAWAN
            FROM TRANS_BELI_CICILAN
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
        KasirApiService.Core.Reports.PdfDocumentStyles.EnsureLicenseConfigured();

        var doc = Document.Create(c =>
        {
            c.Page(p =>
            {
                p.Size(PageSizes.A4);
                p.Margin(24);
                p.DefaultTextStyle(t => t.FontFamily("Arial").FontSize(8f).FontColor(KasirApiService.Core.Reports.PdfDocumentStyles.TextDark));
                p.Header().Element(h =>
                    KasirApiService.Core.Reports.PdfDocumentStyles.ComposeHeader(
                        h, company, "KARTU & BUKTI PEMBAYARAN HUTANG PEMBELIAN",
                        $"No. {no}" + (string.IsNullOrEmpty(noFaktur) || noFaktur == no ? "" : $" · Faktur {noFaktur}"),
                        $"Pemasok: {sup} · Tgl Transaksi: {tglStr} · Cara Bayar: {cara}"));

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
                                cc.Background(KasirApiService.Core.Reports.PdfDocumentStyles.PrimaryColor)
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
                            var bg = i % 2 == 1 ? KasirApiService.Core.Reports.PdfDocumentStyles.ZebraBg : KasirApiService.Core.Reports.PdfDocumentStyles.White;
                            IContainer BodyCell(IContainer cc) =>
                                cc.Background(bg).BorderBottom(0.4f).BorderColor(KasirApiService.Core.Reports.PdfDocumentStyles.BorderLight)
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
                            t.Cell().Element(BodyCell).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(tag));
                            t.Cell().Element(BodyCell).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(pot));
                            t.Cell().Element(BodyCell).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(den));
                            t.Cell().Element(BodyCell).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(bay)).SemiBold();
                            t.Cell().Element(BodyCell).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(sisa));
                            t.Cell().Element(BodyCell).AlignCenter().Text(tglB);
                            t.Cell().Element(BodyCell).AlignCenter().Text(lunas ? "Lunas" : "Belum")
                                .SemiBold().FontColor(lunas ? "#107C10" : "#D13438");
                        }
                    });

                    col.Item().PaddingTop(12).Row(row =>
                    {
                        row.RelativeItem().Column(left =>
                        {
                            left.Item().Text("Catatan").FontSize(7.5f).Bold().FontColor(KasirApiService.Core.Reports.PdfDocumentStyles.TextMuted);
                            left.Item().PaddingTop(2).Text(rows.Count == 0
                                ? $"Pembelian ini tercatat lunas / tanpa jadwal cicilan (Total terbayar: {KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(dpAwal)})."
                                : $"Total cicilan: {rows.Count} kali. Dokumen ini sah sebagai arsip pembayaran hutang pemasok.")
                                .FontSize(7.5f).Italic().FontColor(KasirApiService.Core.Reports.PdfDocumentStyles.TextMuted);
                        });
                        row.ConstantItem(18);
                        row.ConstantItem(220).Border(0.75f).BorderColor(KasirApiService.Core.Reports.PdfDocumentStyles.BorderColor)
                            .Background(KasirApiService.Core.Reports.PdfDocumentStyles.KpiBg).Padding(8).Column(sum =>
                            {
                                sum.Item().Row(r => { r.RelativeItem().Text("Total Tagihan + Denda").FontSize(7.6f); r.ConstantItem(96).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(totTagihan + totDenda)).Bold().FontSize(7.6f); });
                                sum.Item().PaddingTop(2).Row(r => { r.RelativeItem().Text("Total Terbayar + Pot.").FontSize(7.6f); r.ConstantItem(96).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(totBayar + totPot)).Bold().FontSize(7.6f).FontColor("#107C10"); });
                                sum.Item().PaddingTop(4).LineHorizontal(0.6f).LineColor(KasirApiService.Core.Reports.PdfDocumentStyles.BorderColor);
                                sum.Item().PaddingTop(4).Row(r => { r.RelativeItem().Text("Sisa Hutang").FontSize(8.5f).Bold(); r.ConstantItem(96).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(totSisa)).Bold().FontSize(9f).FontColor(totSisa > 0 ? "#D13438" : "#107C10"); });
                            });
                    });

                    col.Item().PaddingTop(28).Row(sig =>
                    {
                        sig.RelativeItem().AlignCenter().Column(s =>
                        {
                            s.Item().AlignCenter().Text("Bagian Keuangan,").FontSize(8f);
                            s.Item().Height(40);
                            s.Item().AlignCenter().Text($"( {printedBy} )").FontSize(8f).SemiBold();
                        });
                        sig.ConstantItem(40);
                        sig.RelativeItem().AlignCenter().Column(s =>
                        {
                            s.Item().AlignCenter().Text("Penerima / Pemasok,").FontSize(8f);
                            s.Item().Height(40);
                            s.Item().AlignCenter().Text($"( {sup} )").FontSize(8f).SemiBold();
                        });
                    });
                });

                p.Footer().Element(f => KasirApiService.Core.Reports.PdfDocumentStyles.ComposeFooter(f, printedBy, DateTime.Now));
            });
        });

        return File(doc.GeneratePdf(), "application/pdf", $"kartu_hutang_{no}.pdf");
    }

    [HttpPost("purchasing/payables/{notrans}/pay")]
    [RequireMenu("MN0028")]
    public async Task<IActionResult> PayPayable(string notrans, [FromBody] InstallmentPayRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _svc.PayPayableAsync(notrans, req, kdKar, nmKar)));
    }

    [HttpPost("purchasing/returns")]
    [RequireMenu("MN0031")]
    public async Task<IActionResult> CreatePurchaseReturn([FromBody] PurchaseReturnRequest req)
    {
        try
        {
            var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
            var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
            return Ok(ApiResponse<object>.Ok(await _svc.CreatePurchaseReturnAsync(req, kdKar, nmKar)));
        }
        catch (KeyNotFoundException ex) { return NotFound(ApiResponse<object>.Fail(ex.Message)); }
        catch (ArgumentException ex) { return BadRequest(ApiResponse<object>.Fail(ex.Message)); }
        catch (InvalidOperationException ex) { return BadRequest(ApiResponse<object>.Fail(ex.Message)); }
    }

    [HttpGet("purchasing/returns/{notrans}")]
    [RequireMenu("MN0110")]
    public async Task<IActionResult> GetPurchaseReturnDetail(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var no = notrans.Trim();
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 * FROM TRANS_BELI WHERE TRIM(NOTRANS) = @N AND (UPPER(TRIM(COALESCE(KODE, ''))) = 'PR' OR COALESCE(TRIM(NOREF), '') <> '')",
            new { N = no });
        if (header is null) return NotFound(ApiResponse<object>.Fail("Bukti retur pembelian tidak ditemukan."));
        var items = await conn.QueryAsync("SELECT * FROM TRANS_BELI_DETIL WHERE TRIM(NOTRANS) = @N ORDER BY URUTAN", new { N = no });
        return Ok(ApiResponse<object>.Ok(new { Header = header, Items = items }));
    }

    [HttpGet("purchasing/giro")]
    [RequireMenu("MN0113")]
    public async Task<IActionResult> GetGiro()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("SELECT * FROM TRANS_BG ORDER BY JATUH_TEMPO DESC")));
    }

    [HttpPost("purchasing/giro")]
    [RequireMenu("MN0113")]
    public async Task<IActionResult> CreateGiro([FromBody] GiroRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.NoBg))
            return BadRequest(ApiResponse<object>.Fail("Nomor Bilyet Giro (No. BG) wajib diisi."));
        if (req.JmlBg <= 0m)
            return BadRequest(ApiResponse<object>.Fail("Nominal Bilyet Giro harus lebih besar dari 0."));

        var bg = req.NoBg.Trim();
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";

        try
        {
            await _db.ExecuteInTransactionAsync(async (conn, tx) =>
            {
                var dup = await conn.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM TRANS_BG WHERE UPPER(TRIM(NO_BG)) = UPPER(@Bg)",
                    new { Bg = bg }, tx);
                if (dup > 0)
                    throw new InvalidOperationException($"Bilyet Giro '{bg}' sudah terdaftar.");

                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_BG (NO_BG, JML_BG, TGL_PROSES, JATUH_TEMPO, NOREF, KETERANGAN, KODE_KARYAWAN, NAMA_KARYAWAN)
                    VALUES (@Bg, @Jml, CURRENT_DATE, @Jt, @Ref, @Ket, @KdKar, @NmKar)
                    """, new { Bg = bg, Jml = req.JmlBg, Jt = req.JatuhTempo.Date, Ref = req.NoRef?.Trim() ?? "", Ket = req.Keterangan?.Trim() ?? "", KdKar = kdKar, NmKar = nmKar }, tx);

                await UserLogService.WriteAsync(conn, tx, kdKar, bg, $"Tambah Bilyet Giro {bg} Rp {req.JmlBg:N0}", "INSERT");
            });
            return Ok(ApiResponse<object>.Ok(new { NoBg = bg, Saved = true }));
        }
        catch (InvalidOperationException ex) { return Conflict(ApiResponse<object>.Fail(ex.Message)); }
    }

    [HttpPost("purchasing/giro/{noBg}/clear")]
    [RequireMenu("MN0113")]
    public async Task<IActionResult> ClearGiro(string noBg, [FromBody] GiroClearRequest? req = null)
    {
        var bg = noBg.Trim();
        var opt = req ?? new GiroClearRequest();
        var tglCair = (opt.TglCair ?? DateTime.Today).Date;
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";

        try
        {
            var res = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
            {
                var row = await conn.QueryFirstOrDefaultAsync<dynamic>(
                    "SELECT FIRST 1 TRIM(NO_BG) AS NO_BG, COALESCE(JML_BG, 0) AS JML_BG, TRIM(COALESCE(NOREF, '')) AS NOREF, TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN FROM TRANS_BG WHERE UPPER(TRIM(NO_BG)) = UPPER(@Bg)",
                    new { Bg = bg }, tx)
                    ?? throw new KeyNotFoundException($"Bilyet Giro '{bg}' tidak ditemukan.");

                string oldKet = Convert.ToString(row.KETERANGAN) ?? string.Empty;
                if (oldKet.Contains("[CAIR", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Bilyet Giro '{bg}' sudah ditandai cair sebelumnya.");

                decimal nominal = Convert.ToDecimal(row.JML_BG);
                string noRef = Convert.ToString(row.NOREF) ?? string.Empty;
                string? cashNotrans = null;
                if (opt.AutoPostToCashBook && nominal > 0m)
                {
                    string grp = string.IsNullOrWhiteSpace(opt.CashBookGroup) ? "Bank" : opt.CashBookGroup.Trim();
                    string ketKas = $"Pencairan Bilyet Giro {bg}" + (string.IsNullOrWhiteSpace(noRef) ? "" : $" (Ref: {noRef})")
                        + (string.IsNullOrWhiteSpace(opt.Catatan) ? "" : $" · {opt.Catatan.Trim()}");
                    var (_, pcNo) = await PettyCashLedgerHelper.InsertEntryAsync(
                        conn, tx, grp, "Keluar", nominal, ketKas, kdKar, nmKar,
                        tgl: tglCair, noInvoice: bg, jenisBiaya: "Pencairan Giro");
                    cashNotrans = pcNo;
                }

                string tag = $"[CAIR {tglCair:dd/MM/yyyy}" + (cashNotrans is not null ? $" · {cashNotrans}" : "") + "]";
                string newKet = string.IsNullOrWhiteSpace(oldKet) ? tag : $"{tag} {oldKet}";
                if (!string.IsNullOrWhiteSpace(opt.Catatan)) newKet = $"{newKet} · {opt.Catatan.Trim()}";
                if (newKet.Length > 200) newKet = newKet[..200];

                await conn.ExecuteAsync(
                    "UPDATE TRANS_BG SET KETERANGAN = @Ket WHERE UPPER(TRIM(NO_BG)) = UPPER(@Bg)",
                    new { Ket = newKet, Bg = bg }, tx);

                await UserLogService.WriteAsync(conn, tx, kdKar, bg,
                    $"Cairkan Bilyet Giro {bg} Rp {nominal:N0}" + (cashNotrans is not null ? $" -> Buku Kas {cashNotrans}" : ""), "UPDATE");

                return new { NoBg = bg, Cleared = true, TglCair = tglCair.ToString("yyyy-MM-dd"), CashBookNotrans = cashNotrans };
            });

            MasterCatalogService.InvalidateGlobal();
            return Ok(ApiResponse<object>.Ok(res));
        }
        catch (KeyNotFoundException ex) { return NotFound(ApiResponse<object>.Fail(ex.Message)); }
        catch (InvalidOperationException ex) { return Conflict(ApiResponse<object>.Fail(ex.Message)); }
    }

    [HttpPut("purchasing/giro/{noBg}")]
    [RequireMenu("MN0113")]
    public async Task<IActionResult> UpdateGiro(string noBg, [FromBody] GiroUpdateRequest req)
    {
        var bg = noBg.Trim();
        var userId = User.Identity?.Name ?? "API";
        int aff = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int rows = await conn.ExecuteAsync("""
                UPDATE TRANS_BG
                SET JML_BG = COALESCE(@Jml, JML_BG),
                    JATUH_TEMPO = COALESCE(@Jt, JATUH_TEMPO),
                    NOREF = COALESCE(@Ref, NOREF),
                    KETERANGAN = COALESCE(@Ket, KETERANGAN)
                WHERE UPPER(TRIM(NO_BG)) = UPPER(@Bg)
                """, new { Bg = bg, Jml = req.JmlBg, Jt = req.JatuhTempo?.Date, Ref = req.NoRef, Ket = req.Keterangan }, tx);
            if (rows > 0)
                await UserLogService.WriteAsync(conn, tx, userId, bg, $"Update Bilyet Giro : {bg} ({req.Keterangan ?? ""})", "Update");
            return rows;
        });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Bilyet Giro '{bg}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { NoBg = bg, Updated = true }));
    }

    [HttpDelete("purchasing/giro/{noBg}")]
    [RequireMenu("MN0113")]
    public async Task<IActionResult> DeleteGiro(string noBg)
    {
        var bg = noBg.Trim();
        var userId = User.Identity?.Name ?? "API";
        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("DELETE FROM TRANS_BG WHERE UPPER(TRIM(NO_BG)) = UPPER(@Bg)", new { Bg = bg }, tx);
            await UserLogService.WriteAsync(conn, tx, userId, bg, $"Hapus Bilyet Giro : {bg}", "Delete");
        });
        return Ok(ApiResponse<object>.Ok(new { Deleted = true, NoBg = bg }));
    }

    [HttpGet("purchasing/consignments")]
    [RequireMenu("MN0036")]
    public async Task<IActionResult> GetConsignmentItems(
        [FromQuery] string? supplier = null,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null)
    {
        var dTo = (to ?? DateTime.Today).Date;
        var dFrom = (from ?? dTo.AddDays(-29)).Date;
        if (dTo < dFrom) (dFrom, dTo) = (dTo, dFrom);
        var dToNext = dTo.AddDays(1);

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        bool hasSup = !string.IsNullOrWhiteSpace(supplier);
        string supTrim = hasSup ? supplier!.Trim() : string.Empty;
        string supFilter = hasSup ? " AND UPPER(TRIM(COALESCE(b.PEMASOK, ''))) = UPPER(@Sup)" : string.Empty;

        var sql = $"""
            SELECT TRIM(b.KODE_BARANG) AS KODE_BARANG, TRIM(b.NAMA_BARANG) AS NAMA_BARANG,
                   TRIM(COALESCE(b.SATUAN, 'PCS')) AS SATUAN,
                   TRIM(COALESCE(b.PEMASOK, '')) AS KODE_PEMASOK,
                   TRIM(COALESCE(p.NAMA_PEMASOK, '')) AS NAMA_PEMASOK,
                   COALESCE(b.STOK_MASUK, 0) AS STOK_MASUK, COALESCE(b.STOK_KELUAR, 0) AS STOK_KELUAR,
                   COALESCE(b.STOK_AKHIR, 0) AS STOK_AKHIR, COALESCE(b.HRG_BELI, 0) AS HRG_BELI,
                   COALESCE(b.HRG_JUAL, 0) AS HRG_JUAL
            FROM BARANG b
            LEFT JOIN PEMASOK p ON TRIM(p.KODE_PEMASOK) = TRIM(b.PEMASOK)
            WHERE COALESCE(b.KONSINYASI, 0) = 1{supFilter}
            ORDER BY b.NAMA_BARANG
            """;
        var baseRows = (hasSup
            ? await conn.QueryAsync<dynamic>(sql, new { Sup = supTrim })
            : await conn.QueryAsync<dynamic>(sql)).ToList();

        var soldMap = new Dictionary<string, (decimal Qty, decimal Nilai)>(StringComparer.OrdinalIgnoreCase);
        foreach (var sr in await conn.QueryAsync<dynamic>("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG,
                   COALESCE(SUM(CASE WHEN COALESCE(TJUAL, 1) = 1 THEN COALESCE(QTY, 0) ELSE -COALESCE(QTY, 0) END), 0) AS QTY_NET,
                   COALESCE(SUM(CASE WHEN COALESCE(TJUAL, 1) = 1 THEN (COALESCE(QTY, 0) * COALESCE(HRG_JUAL, 0) - COALESCE(DISKON, 0)) ELSE -(COALESCE(QTY, 0) * COALESCE(HRG_JUAL, 0) - COALESCE(DISKON, 0)) END), 0) AS NILAI_NET
            FROM TRANS_JUAL_DETIL
            WHERE TGL_JUAL >= @From AND TGL_JUAL < @ToNext
            GROUP BY 1
            """, new { From = dFrom, ToNext = dToNext }))
        {
            string kb = Convert.ToString(sr.KODE_BARANG)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(kb))
                soldMap[kb] = (Convert.ToDecimal(sr.QTY_NET), Convert.ToDecimal(sr.NILAI_NET));
        }

        var paidMap = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var pr in await conn.QueryAsync<dynamic>("""
            SELECT UPPER(TRIM(COALESCE(NOINVOICE, ''))) AS KODE_PEMASOK,
                   COALESCE(SUM(COALESCE(KAS_KELUAR, 0)), 0) AS TOTAL_BAYAR
            FROM PETTY_CASH
            WHERE UPPER(TRIM(COALESCE(JENIS_BIAYA, ''))) = 'KONSINYASI'
              AND TGL >= @From AND TGL < @ToNext
            GROUP BY 1
            """, new { From = dFrom, ToNext = dToNext }))
        {
            string kp = Convert.ToString(pr.KODE_PEMASOK)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(kp))
                paidMap[kp] = Convert.ToDecimal(pr.TOTAL_BAYAR);
        }

        var result = baseRows.Select(r =>
        {
            string kd = Convert.ToString(r.KODE_BARANG)?.Trim() ?? string.Empty;
            string kp = Convert.ToString(r.KODE_PEMASOK)?.Trim() ?? string.Empty;
            decimal hrgBeli = Convert.ToDecimal(r.HRG_BELI);
            soldMap.TryGetValue(kd, out var sold);
            paidMap.TryGetValue(kp, out decimal paidSup);
            decimal hakPemasok = Math.Max(0m, sold.Qty) * hrgBeli;
            return new
            {
                KODE_BARANG = kd,
                NAMA_BARANG = Convert.ToString(r.NAMA_BARANG)?.Trim() ?? string.Empty,
                SATUAN = Convert.ToString(r.SATUAN)?.Trim() ?? "PCS",
                KODE_PEMASOK = kp,
                NAMA_PEMASOK = Convert.ToString(r.NAMA_PEMASOK)?.Trim() ?? string.Empty,
                STOK_MASUK = Convert.ToDecimal(r.STOK_MASUK),
                STOK_KELUAR = Convert.ToDecimal(r.STOK_KELUAR),
                STOK_AKHIR = Convert.ToDecimal(r.STOK_AKHIR),
                HRG_BELI = hrgBeli,
                HRG_JUAL = Convert.ToDecimal(r.HRG_JUAL),
                QTY_TERJUAL = sold.Qty,
                NILAI_TERJUAL = sold.Nilai,
                HAK_PEMASOK = hakPemasok,
                SUDAH_DIBAYAR = paidSup,
                PERIODE_FROM = dFrom.ToString("yyyy-MM-dd"),
                PERIODE_TO = dTo.ToString("yyyy-MM-dd")
            };
        }).ToList();

        return Ok(ApiResponse<object>.Ok(result));
    }

    [HttpGet("purchasing/consignments/settlements")]
    [RequireMenu("MN0036")]
    public async Task<IActionResult> GetConsignmentSettlements(
        [FromQuery] string? supplier = null,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null)
    {
        var dTo = (to ?? DateTime.Today).Date;
        var dFrom = (from ?? dTo.AddDays(-29)).Date;
        if (dTo < dFrom) (dFrom, dTo) = (dTo, dFrom);
        var dToNext = dTo.AddDays(1);

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        bool hasSup = !string.IsNullOrWhiteSpace(supplier);
        string supFilter = hasSup ? " AND UPPER(TRIM(COALESCE(pc.NOINVOICE, ''))) = UPPER(@Sup)" : string.Empty;
        var sql = $"""
            SELECT TRIM(pc.NOTRANS) AS NOTRANS,
                   pc.TGL,
                   TRIM(COALESCE(pc.NOINVOICE, '')) AS KODE_PEMASOK,
                   TRIM(COALESCE(p.NAMA_PEMASOK, '')) AS NAMA_PEMASOK,
                   TRIM(COALESCE(pc.KELOMPOK, '')) AS KELOMPOK_KAS,
                   TRIM(COALESCE(pc.KETERANGAN, '')) AS KETERANGAN,
                   COALESCE(pc.KAS_KELUAR, 0) AS NOMINAL,
                   TRIM(COALESCE(pc.NAMA_KARYAWAN, '')) AS NAMA_KARYAWAN
            FROM PETTY_CASH pc
            LEFT JOIN PEMASOK p ON UPPER(TRIM(p.KODE_PEMASOK)) = UPPER(TRIM(pc.NOINVOICE))
            WHERE UPPER(TRIM(COALESCE(pc.JENIS_BIAYA, ''))) = 'KONSINYASI'
              AND pc.TGL >= @From AND pc.TGL < @ToNext{supFilter}
            ORDER BY pc.TGL DESC, pc.NOTRANS DESC
            """;
        var rows = await conn.QueryAsync(sql, new { From = dFrom, ToNext = dToNext, Sup = hasSup ? supplier!.Trim() : null });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpPost("purchasing/consignments/receive")]
    [RequireMenu("MN0037")]
    public async Task<IActionResult> ReceiveConsignment(
        [FromBody] ConsignmentReceiveRequest req,
        [FromServices] MasterCatalogService catalog)
    {
        if (string.IsNullOrWhiteSpace(req.KodePemasok))
            return BadRequest(ApiResponse<object>.Fail("Kode pemasok wajib diisi."));
        if (req.Items is null || req.Items.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Daftar barang konsinyasi kosong."));
        if (req.Items.Any(i => string.IsNullOrWhiteSpace(i.KodeBarang) || i.Qty <= 0m))
            return BadRequest(ApiResponse<object>.Fail("Setiap item harus memiliki kode barang dan qty > 0."));

        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        var kp = req.KodePemasok.Trim();

        var result = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var supName = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(NAMA_PEMASOK) FROM PEMASOK WHERE UPPER(TRIM(KODE_PEMASOK)) = UPPER(@K)",
                new { K = kp }, tx) ?? kp;
            var rawDefGd1 = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(GUDANG_PEMBELIAN) FROM SETING", transaction: tx);
            var defaultGudang = string.IsNullOrWhiteSpace(rawDefGd1) ? "GD01" : rawDefGd1.Trim();
            var gudang = string.IsNullOrWhiteSpace(req.KodeGudang) ? defaultGudang : req.KodeGudang.Trim();
            var periode = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx) ?? DateTime.Now.ToString("yyyyMM");

            var nextTid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_PENYESUAIAN_STOK_ID, 1) FROM RDB$DATABASE", transaction: tx);
            string notrans = $"KN{DateTime.Now:yyMMdd}{nextTid:D6}";
            string ket = string.IsNullOrWhiteSpace(req.Keterangan) ? $"Terima Konsinyasi: {supName}" : req.Keterangan.Trim();

            await conn.ExecuteAsync("""
                INSERT INTO PENYESUAIAN_STOK (KODE, NOTRANS, TGL_TRANS, KODE_KARYAWAN, NAMA_KARYAWAN, KETERANGAN, KODE_PERIODE)
                VALUES ('KN', @Notrans, CURRENT_DATE, @KdKar, @NmKar, @Ket, @Periode)
                """, new { Notrans = notrans, KdKar = kdKar, NmKar = nmKar, Ket = ket, Periode = periode }, tx);

            int urutan = 1;
            decimal totalQty = 0m;
            decimal totalNilai = 0m;
            foreach (var item in req.Items)
            {
                string kb = item.KodeBarang.Trim();
                var brg = await conn.QueryFirstOrDefaultAsync<dynamic>(
                    "SELECT FIRST 1 TRIM(NAMA_BARANG) AS NAMA_BARANG, TRIM(COALESCE(PEMASOK, '')) AS PEMASOK, COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR, COALESCE(HRG_BELI, 0) AS HRG_BELI, COALESCE(HRG_JUAL, 0) AS HRG_JUAL, COALESCE(HPP, 0) AS HPP FROM BARANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@Kd)",
                    new { Kd = kb }, tx)
                    ?? throw new KeyNotFoundException($"Barang '{kb}' tidak ditemukan.");

                string nmBrg = Convert.ToString(brg.NAMA_BARANG)?.Trim() ?? kb;
                string existingSup = Convert.ToString(brg.PEMASOK)?.Trim() ?? string.Empty;
                decimal stokAsli = Convert.ToDecimal(brg.STOK_AKHIR);
                decimal hrgBeli = item.HargaBeli > 0m ? item.HargaBeli : Convert.ToDecimal(brg.HRG_BELI);
                decimal hrgJual = item.HargaJual.HasValue && item.HargaJual.Value > 0m ? item.HargaJual.Value : Convert.ToDecimal(brg.HRG_JUAL);
                decimal hpp = req.UpdateHarga && item.HargaBeli > 0m ? item.HargaBeli : Convert.ToDecimal(brg.HPP);

                await conn.ExecuteAsync("""
                    INSERT INTO PENYESUAIAN_STOK_DETIL (NOTRANS, URUTAN, KODE_BARANG, NAMA_BARANG, STOK_ASLI, STOK_MASUK, STOK_KELUAR, HPP)
                    VALUES (@Notrans, @Urutan, @Kd, @Nm, @Asli, @Masuk, 0, @Hpp)
                    """, new { Notrans = notrans, Urutan = urutan++, Kd = kb, Nm = nmBrg, Asli = stokAsli, Masuk = item.Qty, Hpp = hpp }, tx);

                await conn.ExecuteAsync("""
                    UPDATE BARANG
                    SET KONSINYASI = 1,
                        PEMASOK = CASE WHEN @HasSup = 0 THEN @Sup ELSE PEMASOK END,
                        STOK_MASUK = COALESCE(STOK_MASUK, 0) + @Qty,
                        STOK_AKHIR = COALESCE(STOK_AWAL, 0) + (COALESCE(STOK_MASUK, 0) + @Qty) - COALESCE(STOK_KELUAR, 0) + COALESCE(STOK_OPNAME, 0),
                        HRG_BELI = CASE WHEN @UpdHarga = 1 AND @HrgBeli > 0 THEN @HrgBeli ELSE HRG_BELI END,
                        HRG_JUAL = CASE WHEN @UpdHarga = 1 AND @HrgJual > 0 THEN @HrgJual ELSE HRG_JUAL END,
                        HPP = CASE WHEN @UpdHarga = 1 AND @HrgBeli > 0 THEN @HrgBeli ELSE HPP END,
                        TGLUPDATE = CURRENT_DATE
                    WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@Kd)
                    """, new
                {
                    HasSup = string.IsNullOrWhiteSpace(existingSup) ? 0 : 1,
                    Sup = kp,
                    Qty = item.Qty,
                    UpdHarga = req.UpdateHarga ? 1 : 0,
                    HrgBeli = hrgBeli,
                    HrgJual = hrgJual,
                    Kd = kb
                }, tx);

                await PosService.UpdateGudangStockAsync(conn, tx, periode, gudang, kb, item.Qty, 0);
                await PosService.InsertKartuStokAsync(conn, tx, periode, kb, nmBrg, notrans, item.Qty, 0);

                totalQty += item.Qty;
                totalNilai += item.Qty * hrgBeli;
            }

            await UserLogService.WriteAsync(conn, tx, kdKar, notrans, ket, "Insert");
            return new { Notrans = notrans, KodePemasok = kp, NamaPemasok = supName, Gudang = gudang, ItemCount = req.Items.Count, TotalQty = totalQty, TotalNilai = totalNilai };
        });

        catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(result));
    }

    [HttpPost("purchasing/consignments/return")]
    [RequireMenu("MN0037")]
    public async Task<IActionResult> ReturnConsignment(
        [FromBody] ConsignmentReturnRequest req,
        [FromServices] MasterCatalogService catalog)
    {
        if (string.IsNullOrWhiteSpace(req.KodePemasok))
            return BadRequest(ApiResponse<object>.Fail("Kode pemasok wajib diisi."));
        if (req.Items is null || req.Items.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Daftar barang retur konsinyasi kosong."));
        if (req.Items.Any(i => string.IsNullOrWhiteSpace(i.KodeBarang) || i.Qty <= 0m))
            return BadRequest(ApiResponse<object>.Fail("Setiap item harus memiliki kode barang dan qty > 0."));

        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        var kp = req.KodePemasok.Trim();

        var result = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var supName = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(NAMA_PEMASOK) FROM PEMASOK WHERE UPPER(TRIM(KODE_PEMASOK)) = UPPER(@K)",
                new { K = kp }, tx) ?? kp;
            var rawDefGd2 = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(GUDANG_PEMBELIAN) FROM SETING", transaction: tx);
            var defaultGudang = string.IsNullOrWhiteSpace(rawDefGd2) ? "GD01" : rawDefGd2.Trim();
            var gudang = string.IsNullOrWhiteSpace(req.KodeGudang) ? defaultGudang : req.KodeGudang.Trim();
            var periode = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx) ?? DateTime.Now.ToString("yyyyMM");

            var nextTid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_PENYESUAIAN_STOK_ID, 1) FROM RDB$DATABASE", transaction: tx);
            string notrans = $"KR{DateTime.Now:yyMMdd}{nextTid:D6}";
            string ket = string.IsNullOrWhiteSpace(req.Keterangan) ? $"Retur/Ambil Konsinyasi: {supName}" : req.Keterangan.Trim();

            await conn.ExecuteAsync("""
                INSERT INTO PENYESUAIAN_STOK (KODE, NOTRANS, TGL_TRANS, KODE_KARYAWAN, NAMA_KARYAWAN, KETERANGAN, KODE_PERIODE)
                VALUES ('KR', @Notrans, CURRENT_DATE, @KdKar, @NmKar, @Ket, @Periode)
                """, new { Notrans = notrans, KdKar = kdKar, NmKar = nmKar, Ket = ket, Periode = periode }, tx);

            int urutan = 1;
            decimal totalQty = 0m;
            foreach (var item in req.Items)
            {
                string kb = item.KodeBarang.Trim();
                var brg = await conn.QueryFirstOrDefaultAsync<dynamic>(
                    "SELECT FIRST 1 TRIM(NAMA_BARANG) AS NAMA_BARANG, COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR, COALESCE(HPP, 0) AS HPP FROM BARANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@Kd)",
                    new { Kd = kb }, tx)
                    ?? throw new KeyNotFoundException($"Barang '{kb}' tidak ditemukan.");

                string nmBrg = Convert.ToString(brg.NAMA_BARANG)?.Trim() ?? kb;
                decimal stokAsli = Convert.ToDecimal(brg.STOK_AKHIR);
                decimal hpp = Convert.ToDecimal(brg.HPP);

                await conn.ExecuteAsync("""
                    INSERT INTO PENYESUAIAN_STOK_DETIL (NOTRANS, URUTAN, KODE_BARANG, NAMA_BARANG, STOK_ASLI, STOK_MASUK, STOK_KELUAR, HPP)
                    VALUES (@Notrans, @Urutan, @Kd, @Nm, @Asli, 0, @Keluar, @Hpp)
                    """, new { Notrans = notrans, Urutan = urutan++, Kd = kb, Nm = nmBrg, Asli = stokAsli, Keluar = item.Qty, Hpp = hpp }, tx);

                await conn.ExecuteAsync("""
                    UPDATE BARANG
                    SET STOK_KELUAR = COALESCE(STOK_KELUAR, 0) + @Qty,
                        STOK_AKHIR = COALESCE(STOK_AWAL, 0) + COALESCE(STOK_MASUK, 0) - (COALESCE(STOK_KELUAR, 0) + @Qty) + COALESCE(STOK_OPNAME, 0),
                        TGLUPDATE = CURRENT_DATE
                    WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@Kd)
                    """, new { Qty = item.Qty, Kd = kb }, tx);

                await PosService.UpdateGudangStockAsync(conn, tx, periode, gudang, kb, 0, item.Qty);
                await PosService.InsertKartuStokAsync(conn, tx, periode, kb, nmBrg, notrans, 0, item.Qty);

                totalQty += item.Qty;
            }

            await UserLogService.WriteAsync(conn, tx, kdKar, notrans, ket, "Insert");
            return new { Notrans = notrans, KodePemasok = kp, NamaPemasok = supName, Gudang = gudang, ItemCount = req.Items.Count, TotalQty = totalQty };
        });

        catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(result));
    }

    [HttpGet("purchasing/consignments/documents")]
    [RequireMenu("MN0036")]
    public async Task<IActionResult> GetConsignmentDocuments(
        [FromQuery] string? supplier = null,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? type = null)
    {
        var dTo = (to ?? DateTime.Today).Date;
        var dFrom = (from ?? dTo.AddDays(-29)).Date;
        if (dTo < dFrom) (dFrom, dTo) = (dTo, dFrom);
        var dToNext = dTo.AddDays(1);

        string typeFilter = (type ?? "all").Trim().ToUpperInvariant() switch
        {
            "KN" or "RECEIVE" or "TERIMA" => "KN",
            "KR" or "RETURN" or "RETUR" => "KR",
            _ => "ALL"
        };
        bool hasSup = !string.IsNullOrWhiteSpace(supplier);
        string supTrim = hasSup ? supplier!.Trim() : string.Empty;

        string kodeClause = typeFilter == "ALL"
            ? "UPPER(TRIM(COALESCE(ps.KODE, ''))) IN ('KN', 'KR')"
            : "UPPER(TRIM(COALESCE(ps.KODE, ''))) = @TypeCode";
        string supClause = hasSup
            ? """
               AND (
                   UPPER(COALESCE(ps.KETERANGAN, '')) CONTAINING UPPER(@Sup)
                   OR EXISTS (
                       SELECT 1 FROM PENYESUAIAN_STOK_DETIL d2
                       JOIN BARANG b2 ON UPPER(TRIM(b2.KODE_BARANG)) = UPPER(TRIM(d2.KODE_BARANG))
                       WHERE TRIM(d2.NOTRANS) = TRIM(ps.NOTRANS)
                         AND UPPER(TRIM(COALESCE(b2.PEMASOK, ''))) = UPPER(@Sup)
                   )
               )
              """
            : string.Empty;

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var sql = $"""
            SELECT FIRST 200
                TRIM(ps.NOTRANS) AS NOTRANS,
                TRIM(COALESCE(ps.KODE, '')) AS KODE,
                ps.TGL_TRANS,
                TRIM(COALESCE(ps.NAMA_KARYAWAN, '')) AS NAMA_KARYAWAN,
                TRIM(COALESCE(ps.KETERANGAN, '')) AS KETERANGAN,
                (SELECT COUNT(*) FROM PENYESUAIAN_STOK_DETIL d WHERE TRIM(d.NOTRANS) = TRIM(ps.NOTRANS)) AS ITEM_COUNT,
                (SELECT COALESCE(SUM(CASE WHEN UPPER(TRIM(COALESCE(ps.KODE, ''))) = 'KN' THEN COALESCE(d.STOK_MASUK, 0) ELSE COALESCE(d.STOK_KELUAR, 0) END), 0)
                 FROM PENYESUAIAN_STOK_DETIL d WHERE TRIM(d.NOTRANS) = TRIM(ps.NOTRANS)) AS TOTAL_QTY,
                (SELECT COALESCE(SUM(CASE WHEN UPPER(TRIM(COALESCE(ps.KODE, ''))) = 'KN' THEN COALESCE(d.STOK_MASUK, 0) * COALESCE(d.HPP, 0) ELSE COALESCE(d.STOK_KELUAR, 0) * COALESCE(d.HPP, 0) END), 0)
                 FROM PENYESUAIAN_STOK_DETIL d WHERE TRIM(d.NOTRANS) = TRIM(ps.NOTRANS)) AS TOTAL_NILAI
            FROM PENYESUAIAN_STOK ps
            WHERE {kodeClause}
              AND ps.TGL_TRANS >= @From AND ps.TGL_TRANS < @ToNext
              {supClause}
            ORDER BY ps.TGL_TRANS DESC, ps.NOTRANS DESC
            """;

        var rows = await conn.QueryAsync<dynamic>(sql, new { From = dFrom, ToNext = dToNext, TypeCode = typeFilter, Sup = supTrim });
        var result = rows.Select(r =>
        {
            string kd = Convert.ToString(r.KODE)?.Trim().ToUpperInvariant() ?? "";
            return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["NOTRANS"] = Convert.ToString(r.NOTRANS)?.Trim() ?? "",
                ["KODE"] = kd,
                ["JENIS"] = kd == "KR" ? "Retur / Ambil" : "Penerimaan",
                ["TGL_TRANS"] = r.TGL_TRANS,
                ["NAMA_KARYAWAN"] = Convert.ToString(r.NAMA_KARYAWAN)?.Trim() ?? "",
                ["KETERANGAN"] = Convert.ToString(r.KETERANGAN)?.Trim() ?? "",
                ["ITEM_COUNT"] = Convert.ToInt32(r.ITEM_COUNT ?? 0),
                ["TOTAL_QTY"] = Convert.ToDecimal(r.TOTAL_QTY ?? 0m),
                ["TOTAL_NILAI"] = Convert.ToDecimal(r.TOTAL_NILAI ?? 0m)
            };
        }).ToList();

        return Ok(ApiResponse<object>.Ok(result));
    }

    [HttpGet("purchasing/consignments/documents/{notrans}/pdf")]
    [RequireMenu("MN0036")]
    public async Task<IActionResult> GetConsignmentDocumentPdf(
        string notrans,
        [FromServices] CompanyProfileService profileSvc)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var company = await profileSvc.LoadCompanyProfileAsync(conn);
        var noTrim = notrans.Trim();
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 * FROM PENYESUAIAN_STOK WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)",
            new { N = noTrim });
        if (header is null)
            return NotFound(ApiResponse<object>.Fail($"Dokumen konsinyasi '{noTrim}' tidak ditemukan."));

        object headerObj = (object)header;
        string no = DynStr(headerObj, "NOTRANS");
        if (string.IsNullOrEmpty(no)) no = noTrim;
        string kode = DynStr(headerObj, "KODE").ToUpperInvariant();
        bool isReturn = kode == "KR" || no.StartsWith("KR", StringComparison.OrdinalIgnoreCase);

        var items = (await conn.QueryAsync<dynamic>("""
            SELECT d.URUTAN,
                   TRIM(d.KODE_BARANG) AS KODE_BARANG,
                   TRIM(COALESCE(d.NAMA_BARANG, b.NAMA_BARANG)) AS NAMA_BARANG,
                   TRIM(COALESCE(b.SATUAN, 'PCS')) AS SATUAN,
                   COALESCE(d.STOK_MASUK, 0) AS STOK_MASUK,
                   COALESCE(d.STOK_KELUAR, 0) AS STOK_KELUAR,
                   COALESCE(d.HPP, 0) AS HPP,
                   COALESCE(b.HRG_JUAL, 0) AS HRG_JUAL,
                   TRIM(COALESCE(b.PEMASOK, '')) AS KODE_PEMASOK,
                   TRIM(COALESCE(p.NAMA_PEMASOK, '')) AS NAMA_PEMASOK
            FROM PENYESUAIAN_STOK_DETIL d
            LEFT JOIN BARANG b ON UPPER(TRIM(b.KODE_BARANG)) = UPPER(TRIM(d.KODE_BARANG))
            LEFT JOIN PEMASOK p ON UPPER(TRIM(p.KODE_PEMASOK)) = UPPER(TRIM(b.PEMASOK))
            WHERE UPPER(TRIM(d.NOTRANS)) = UPPER(@N)
            ORDER BY d.URUTAN
            """, new { N = no })).ToList();

        string title = isReturn ? "BUKTI RETUR / PENGAMBILAN KONSINYASI" : "TANDA TERIMA BARANG KONSINYASI";
        DateTime? tglDt = DynDate(headerObj, "TGL_TRANS");
        string tglStr = tglDt.HasValue ? KasirApiService.Core.Reports.PdfDocumentStyles.FormatDateLong(tglDt.Value) : "-";
        string petugas = DynStr(headerObj, "NAMA_KARYAWAN");
        if (string.IsNullOrEmpty(petugas)) petugas = User.FindFirstValue(ClaimTypes.Name) ?? "Admin";
        string ket = DynStr(headerObj, "KETERANGAN");

        var firstSup = items.Select(x => new { Kd = Convert.ToString(x.KODE_PEMASOK)?.Trim() ?? "", Nm = Convert.ToString(x.NAMA_PEMASOK)?.Trim() ?? "" })
                            .FirstOrDefault(x => !string.IsNullOrEmpty(x.Kd) || !string.IsNullOrEmpty(x.Nm));
        var supDisplay = firstSup is not null
            ? $"{firstSup.Kd} - {firstSup.Nm}".Trim(' ', '-')
            : (!string.IsNullOrEmpty(ket) ? ket : "-");

        decimal totalQty = 0m;
        decimal totalNilai = 0m;
        foreach (var x in items)
        {
            object? rawQ = isReturn ? x.STOK_KELUAR : x.STOK_MASUK;
            object? rawH = x.HPP;
            decimal q = rawQ is null or DBNull ? 0m : Convert.ToDecimal(rawQ);
            decimal h = rawH is null or DBNull ? 0m : Convert.ToDecimal(rawH);
            totalQty += q;
            totalNilai += q * h;
        }

        string printedBy = User.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Admin";
        KasirApiService.Core.Reports.PdfDocumentStyles.EnsureLicenseConfigured();

        var doc = Document.Create(c =>
        {
            c.Page(p =>
            {
                p.Size(PageSizes.A4);
                p.Margin(24);
                p.DefaultTextStyle(t => t.FontFamily("Arial").FontSize(8.2f).FontColor(KasirApiService.Core.Reports.PdfDocumentStyles.TextDark));
                p.Header().Element(h =>
                    KasirApiService.Core.Reports.PdfDocumentStyles.ComposeHeader(
                        h, company, title, $"No. {no} · Tgl {tglStr}", $"Pemasok: {supDisplay} · Petugas: {petugas}"));

                p.Content().Column(col =>
                {
                    col.Item().Table(t =>
                    {
                        t.ColumnsDefinition(cd =>
                        {
                            cd.ConstantColumn(24);
                            cd.ConstantColumn(80);
                            cd.RelativeColumn();
                            cd.ConstantColumn(40);
                            cd.ConstantColumn(46);
                            cd.ConstantColumn(76);
                            if (!isReturn) cd.ConstantColumn(76);
                            cd.ConstantColumn(86);
                        });

                        t.Header(h =>
                        {
                            static IContainer HdrCell(IContainer c) =>
                                c.Background(KasirApiService.Core.Reports.PdfDocumentStyles.PrimaryColor)
                                 .PaddingVertical(5).PaddingHorizontal(4);

                            h.Cell().Element(HdrCell).AlignCenter().Text("#").FontColor(Colors.White).Bold().FontSize(7.5f);
                            h.Cell().Element(HdrCell).Text("Kode").FontColor(Colors.White).Bold().FontSize(7.5f);
                            h.Cell().Element(HdrCell).Text("Nama Barang").FontColor(Colors.White).Bold().FontSize(7.5f);
                            h.Cell().Element(HdrCell).AlignCenter().Text("Sat").FontColor(Colors.White).Bold().FontSize(7.5f);
                            h.Cell().Element(HdrCell).AlignRight().Text(isReturn ? "Qty Retur" : "Qty").FontColor(Colors.White).Bold().FontSize(7.5f);
                            h.Cell().Element(HdrCell).AlignRight().Text("Hrg Titip").FontColor(Colors.White).Bold().FontSize(7.5f);
                            if (!isReturn)
                                h.Cell().Element(HdrCell).AlignRight().Text("Hrg Jual").FontColor(Colors.White).Bold().FontSize(7.5f);
                            h.Cell().Element(HdrCell).AlignRight().Text(isReturn ? "Nilai Retur" : "Nilai Titipan").FontColor(Colors.White).Bold().FontSize(7.5f);
                        });

                        for (int i = 0; i < items.Count; i++)
                        {
                            var it = items[i];
                            var bg = i % 2 == 1 ? KasirApiService.Core.Reports.PdfDocumentStyles.ZebraBg : KasirApiService.Core.Reports.PdfDocumentStyles.White;
                            IContainer BodyCell(IContainer cc) =>
                                cc.Background(bg).BorderBottom(0.4f).BorderColor(KasirApiService.Core.Reports.PdfDocumentStyles.BorderLight)
                                  .PaddingVertical(4).PaddingHorizontal(4);

                            string rowKode = Convert.ToString(it.KODE_BARANG)?.Trim() ?? "-";
                            string rowNama = Convert.ToString(it.NAMA_BARANG)?.Trim() ?? "-";
                            string rowSat = Convert.ToString(it.SATUAN)?.Trim() ?? "PCS";
                            decimal qty = isReturn ? Convert.ToDecimal(it.STOK_KELUAR ?? 0m) : Convert.ToDecimal(it.STOK_MASUK ?? 0m);
                            decimal hpp = Convert.ToDecimal(it.HPP ?? 0m);
                            decimal hj = Convert.ToDecimal(it.HRG_JUAL ?? 0m);
                            decimal sub = qty * hpp;

                            t.Cell().Element(BodyCell).AlignCenter().Text((i + 1).ToString());
                            t.Cell().Element(BodyCell).Text(rowKode);
                            t.Cell().Element(BodyCell).Text(rowNama);
                            t.Cell().Element(BodyCell).AlignCenter().Text(rowSat);
                            t.Cell().Element(BodyCell).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatQty(qty));
                            t.Cell().Element(BodyCell).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(hpp));
                            if (!isReturn)
                                t.Cell().Element(BodyCell).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(hj));
                            t.Cell().Element(BodyCell).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(sub)).SemiBold();
                        }
                    });

                    col.Item().PaddingTop(10).Row(row =>
                    {
                        row.RelativeItem().Column(left =>
                        {
                            left.Item().Text("Keterangan / Catatan").FontSize(7.5f).Bold().FontColor(KasirApiService.Core.Reports.PdfDocumentStyles.TextMuted);
                            left.Item().PaddingTop(2).Text(string.IsNullOrWhiteSpace(ket) ? "-" : ket).FontSize(8f);
                            left.Item().PaddingTop(4).Text(isReturn
                                ? "Barang di atas telah dikembalikan / diambil kembali oleh pihak penitip dalam keadaan baik."
                                : "Barang di atas diterima sebagai titip jual (konsinyasi). Pembayaran/settlement dilakukan berdasarkan barang terjual.")
                                .FontSize(7f).Italic().FontColor(KasirApiService.Core.Reports.PdfDocumentStyles.TextMuted);
                        });
                        row.ConstantItem(18);
                        row.ConstantItem(210).Border(0.75f).BorderColor(KasirApiService.Core.Reports.PdfDocumentStyles.BorderColor)
                            .Background(KasirApiService.Core.Reports.PdfDocumentStyles.KpiBg).Padding(8).Column(sum =>
                            {
                                sum.Item().Row(r =>
                                {
                                    r.RelativeItem().Text("Jumlah Item").FontSize(7.8f);
                                    r.ConstantItem(90).AlignRight().Text($"{items.Count} item").Bold().FontSize(7.8f);
                                });
                                sum.Item().PaddingTop(2).Row(r =>
                                {
                                    r.RelativeItem().Text("Total Qty").FontSize(7.8f);
                                    r.ConstantItem(90).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatQty(totalQty)).Bold().FontSize(7.8f);
                                });
                                sum.Item().PaddingTop(4).LineHorizontal(0.6f).LineColor(KasirApiService.Core.Reports.PdfDocumentStyles.BorderColor);
                                sum.Item().PaddingTop(4).Row(r =>
                                {
                                    r.RelativeItem().Text(isReturn ? "Total Nilai Retur" : "Total Nilai Titipan").FontSize(8.5f).Bold();
                                    r.ConstantItem(100).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(totalNilai))
                                        .Bold().FontSize(9f).FontColor(KasirApiService.Core.Reports.PdfDocumentStyles.PrimaryColor);
                                });
                            });
                    });

                    // Signature Block
                    col.Item().PaddingTop(28).Row(sig =>
                    {
                        sig.RelativeItem().AlignCenter().Column(s =>
                        {
                            s.Item().AlignCenter().Text(isReturn ? "Diserahkan Oleh (Toko)," : "Diterima Oleh (Toko),").FontSize(8f);
                            s.Item().Height(42);
                            s.Item().AlignCenter().Text($"( {petugas} )").FontSize(8f).SemiBold();
                        });
                        sig.ConstantItem(40);
                        sig.RelativeItem().AlignCenter().Column(s =>
                        {
                            s.Item().AlignCenter().Text(isReturn ? "Diterima Oleh (Penitip / Pemasok)," : "Diserahkan Oleh (Penitip / Pemasok),").FontSize(8f);
                            s.Item().Height(42);
                            s.Item().AlignCenter().Text($"( {supDisplay} )").FontSize(8f).SemiBold();
                        });
                    });
                });

                p.Footer().Element(f => KasirApiService.Core.Reports.PdfDocumentStyles.ComposeFooter(f, printedBy, DateTime.Now));
            });
        });

        var bytes = doc.GeneratePdf();
        var prefix = isReturn ? "retur_konsinyasi" : "terima_konsinyasi";
        return File(bytes, "application/pdf", $"{prefix}_{no}.pdf");
    }

    [HttpPost("purchasing/consignments/settle")]
    [RequireMenu("MN0038")]
    public async Task<IActionResult> SettleConsignment([FromBody] ConsignmentSettleRequest req)
    {
        if (req.Nominal <= 0m) return BadRequest(ApiResponse<object>.Fail("Nominal settlement harus > 0."));
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        var kp = req.KodePemasok.Trim();

        var notrans = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var prefikRaw = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(PREFIK_PETTY) FROM SETING", transaction: tx);
            var prefik = string.IsNullOrWhiteSpace(prefikRaw) ? "PC" : prefikRaw.Trim();
            var tid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_PETTY_CASH_ID, 1) FROM RDB$DATABASE", transaction: tx);
            string no = $"{prefik}KN{tid:D6}";
            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx) ?? DateTime.Now.ToString("yyyyMM");
            string ket = string.IsNullOrWhiteSpace(req.Keterangan) ? $"Settlement Konsinyasi Pemasok {kp}" : req.Keterangan.Trim();

            await conn.ExecuteAsync("""
                INSERT INTO PETTY_CASH (NOTRANS, KODE, KELOMPOK, TGL_INPUT, NOINVOICE, JENIS, KODE_KARYAWAN, NAMA_KARYAWAN, KETERANGAN, KAS_MASUK, KAS_KELUAR, JENIS_BIAYA, TGL, PERIODE)
                VALUES (@No, @Kd, @Kel, CURRENT_DATE, @Inv, 'Keluar', @KdKar, @NmKar, @Ket, 0, @Nom, 'Konsinyasi', CURRENT_DATE, @Per)
                """, new { No = no, Kd = prefik, Kel = req.KelompokKas, Inv = kp, KdKar = kdKar, NmKar = nmKar, Ket = ket, Nom = req.Nominal, Per = periode }, tx);
            await UserLogService.WriteAsync(conn, tx, kdKar, no, ket, "Insert");
            return no;
        });
        return Ok(ApiResponse<object>.Ok(new { Notrans = notrans, KodePemasok = kp, Nominal = req.Nominal }));
    }

    // ==================== INVENTORI, MUTASI GUDANG/CABANG, PROMO, VOUCHER ====================
    [HttpGet("inventory/adjustments")]
    [RequireMenu("MN0064")]
    public async Task<IActionResult> GetAdjustments(
        [FromQuery] int limit = 200,
        [FromQuery] string? jenis = "opname",
        [FromQuery] string? q = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        limit = Math.Clamp(limit, 1, 500);

        string j = (jenis ?? "opname").Trim().ToLowerInvariant();
        string jenisClause = j switch
        {
            "consignment" => "UPPER(TRIM(COALESCE(ps.KODE, ''))) IN ('KN', 'KR')",
            "all" => "1 = 1",
            _ => "UPPER(TRIM(COALESCE(ps.KODE, ''))) NOT IN ('KN', 'KR')"
        };

        string qTrim = (q ?? string.Empty).Trim();
        string searchClause = string.IsNullOrEmpty(qTrim)
            ? ""
            : " AND (UPPER(TRIM(COALESCE(ps.NOTRANS, ''))) CONTAINING UPPER(@Q) OR UPPER(TRIM(COALESCE(ps.KETERANGAN, ''))) CONTAINING UPPER(@Q) OR UPPER(TRIM(COALESCE(ps.NAMA_KARYAWAN, ''))) CONTAINING UPPER(@Q))";

        var sql = $"""
            SELECT FIRST {limit}
                TRIM(ps.NOTRANS) AS NOTRANS,
                TRIM(COALESCE(ps.KODE, '')) AS KODE,
                ps.TGL_TRANS,
                TRIM(COALESCE(ps.KODE_KARYAWAN, '')) AS KODE_KARYAWAN,
                TRIM(COALESCE(ps.NAMA_KARYAWAN, '')) AS NAMA_KARYAWAN,
                TRIM(COALESCE(ps.KETERANGAN, '')) AS KETERANGAN,
                (SELECT COUNT(*) FROM PENYESUAIAN_STOK_DETIL d WHERE UPPER(TRIM(d.NOTRANS)) = UPPER(TRIM(ps.NOTRANS))) AS ITEM_COUNT,
                (SELECT COALESCE(SUM(COALESCE(d.STOK_MASUK, 0)), 0) FROM PENYESUAIAN_STOK_DETIL d WHERE UPPER(TRIM(d.NOTRANS)) = UPPER(TRIM(ps.NOTRANS))) AS TOTAL_MASUK,
                (SELECT COALESCE(SUM(COALESCE(d.STOK_KELUAR, 0)), 0) FROM PENYESUAIAN_STOK_DETIL d WHERE UPPER(TRIM(d.NOTRANS)) = UPPER(TRIM(ps.NOTRANS))) AS TOTAL_KELUAR,
                (SELECT COALESCE(SUM(COALESCE(d.STOK_MASUK, 0) * COALESCE(d.HPP, 0)), 0) FROM PENYESUAIAN_STOK_DETIL d WHERE UPPER(TRIM(d.NOTRANS)) = UPPER(TRIM(ps.NOTRANS))) AS NILAI_SURPLUS,
                (SELECT COALESCE(SUM(COALESCE(d.STOK_KELUAR, 0) * COALESCE(d.HPP, 0)), 0) FROM PENYESUAIAN_STOK_DETIL d WHERE UPPER(TRIM(d.NOTRANS)) = UPPER(TRIM(ps.NOTRANS))) AS NILAI_SUSUT
            FROM PENYESUAIAN_STOK ps
            WHERE {jenisClause}{searchClause}
            ORDER BY ps.TGL_TRANS DESC, ps.NOTRANS DESC
            """;

        var rows = await conn.QueryAsync<dynamic>(sql, new { Q = qTrim });
        var result = rows.Select(r =>
        {
            decimal masuk = Convert.ToDecimal(r.TOTAL_MASUK ?? 0m);
            decimal keluar = Convert.ToDecimal(r.TOTAL_KELUAR ?? 0m);
            decimal surplus = Convert.ToDecimal(r.NILAI_SURPLUS ?? 0m);
            decimal susut = Convert.ToDecimal(r.NILAI_SUSUT ?? 0m);
            return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["NOTRANS"] = Convert.ToString(r.NOTRANS)?.Trim() ?? "",
                ["KODE"] = Convert.ToString(r.KODE)?.Trim() ?? "",
                ["TGL_TRANS"] = r.TGL_TRANS,
                ["KODE_KARYAWAN"] = Convert.ToString(r.KODE_KARYAWAN)?.Trim() ?? "",
                ["NAMA_KARYAWAN"] = Convert.ToString(r.NAMA_KARYAWAN)?.Trim() ?? "",
                ["KETERANGAN"] = Convert.ToString(r.KETERANGAN)?.Trim() ?? "",
                ["ITEM_COUNT"] = Convert.ToInt32(r.ITEM_COUNT ?? 0),
                ["TOTAL_MASUK"] = masuk,
                ["TOTAL_KELUAR"] = keluar,
                ["SELISIH_QTY"] = masuk - keluar,
                ["NILAI_SURPLUS"] = surplus,
                ["NILAI_SUSUT"] = susut,
                ["DAMPAK_NILAI"] = surplus - susut
            };
        }).ToList();

        return Ok(ApiResponse<object>.Ok(result));
    }

    [HttpGet("inventory/adjustments/{notrans}")]
    [RequireMenu("MN0064")]
    public async Task<IActionResult> GetAdjustmentDetail(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var no = notrans.Trim();
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 * FROM PENYESUAIAN_STOK WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No)", new { No = no });
        if (header is null) return NotFound(ApiResponse<object>.Fail($"Penyesuaian '{no}' tidak ditemukan."));

        var rawItems = (await conn.QueryAsync<dynamic>("""
            SELECT d.URUTAN,
                   TRIM(d.KODE_BARANG) AS KODE_BARANG,
                   TRIM(COALESCE(d.NAMA_BARANG, b.NAMA_BARANG)) AS NAMA_BARANG,
                   TRIM(COALESCE(b.SATUAN, 'PCS')) AS SATUAN,
                   COALESCE(d.STOK_ASLI, 0) AS STOK_ASLI,
                   COALESCE(d.STOK_MASUK, 0) AS STOK_MASUK,
                   COALESCE(d.STOK_KELUAR, 0) AS STOK_KELUAR,
                   COALESCE(d.HPP, 0) AS HPP
            FROM PENYESUAIAN_STOK_DETIL d
            LEFT JOIN BARANG b ON UPPER(TRIM(b.KODE_BARANG)) = UPPER(TRIM(d.KODE_BARANG))
            WHERE UPPER(TRIM(d.NOTRANS)) = UPPER(@No)
            ORDER BY d.URUTAN
            """, new { No = no })).ToList();

        int changedSku = 0;
        decimal totalMasuk = 0m, totalKeluar = 0m, nilaiSurplus = 0m, nilaiSusut = 0m;
        var items = new List<Dictionary<string, object?>>(rawItems.Count);
        foreach (var it in rawItems)
        {
            decimal asli = Convert.ToDecimal(it.STOK_ASLI ?? 0m);
            decimal masuk = Convert.ToDecimal(it.STOK_MASUK ?? 0m);
            decimal keluar = Convert.ToDecimal(it.STOK_KELUAR ?? 0m);
            decimal hpp = Convert.ToDecimal(it.HPP ?? 0m);
            decimal selisih = masuk - keluar;
            decimal fisik = asli + selisih;
            decimal nilaiSelisih = selisih * hpp;

            if (selisih != 0m) changedSku++;
            totalMasuk += masuk;
            totalKeluar += keluar;
            nilaiSurplus += masuk * hpp;
            nilaiSusut += keluar * hpp;

            items.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["URUTAN"] = Convert.ToInt32(it.URUTAN ?? 0),
                ["KODE_BARANG"] = Convert.ToString(it.KODE_BARANG)?.Trim() ?? "",
                ["NAMA_BARANG"] = Convert.ToString(it.NAMA_BARANG)?.Trim() ?? "",
                ["SATUAN"] = Convert.ToString(it.SATUAN)?.Trim() ?? "PCS",
                ["STOK_ASLI"] = asli,
                ["STOK_MASUK"] = masuk,
                ["STOK_KELUAR"] = keluar,
                ["STOK_FISIK"] = fisik,
                ["SELISIH"] = selisih,
                ["HPP"] = hpp,
                ["NILAI_SELISIH"] = nilaiSelisih
            });
        }

        var summary = new
        {
            totalSku = items.Count,
            changedSku,
            totalMasuk,
            totalKeluar,
            selisihQty = totalMasuk - totalKeluar,
            nilaiSurplus,
            nilaiSusut,
            dampakNilai = nilaiSurplus - nilaiSusut
        };

        return Ok(ApiResponse<object>.Ok(new { Header = header, Items = items, Summary = summary }));
    }

    [HttpGet("inventory/adjustments/{notrans}/pdf")]
    [RequireMenu("MN0064")]
    public async Task<IActionResult> GetAdjustmentDetailPdf(
        string notrans,
        [FromServices] CompanyProfileService profileSvc)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var company = await profileSvc.LoadCompanyProfileAsync(conn);
        var noTrim = notrans.Trim();

        var header = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 * FROM PENYESUAIAN_STOK WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)",
            new { N = noTrim });
        if (header is null)
            return NotFound(ApiResponse<object>.Fail($"Dokumen opname '{noTrim}' tidak ditemukan."));

        object headerObj = (object)header;
        string no = DynStr(headerObj, "NOTRANS");
        if (string.IsNullOrEmpty(no)) no = noTrim;
        DateTime? tglDt = DynDate(headerObj, "TGL_TRANS");
        string tglStr = tglDt.HasValue ? KasirApiService.Core.Reports.PdfDocumentStyles.FormatDateLong(tglDt.Value) : "-";
        string petugas = DynStr(headerObj, "NAMA_KARYAWAN");
        if (string.IsNullOrEmpty(petugas)) petugas = User.FindFirstValue(ClaimTypes.Name) ?? "Admin";
        string ket = DynStr(headerObj, "KETERANGAN");

        var rawItems = (await conn.QueryAsync<dynamic>("""
            SELECT d.URUTAN,
                   TRIM(d.KODE_BARANG) AS KODE_BARANG,
                   TRIM(COALESCE(d.NAMA_BARANG, b.NAMA_BARANG)) AS NAMA_BARANG,
                   TRIM(COALESCE(b.SATUAN, 'PCS')) AS SATUAN,
                   COALESCE(d.STOK_ASLI, 0) AS STOK_ASLI,
                   COALESCE(d.STOK_MASUK, 0) AS STOK_MASUK,
                   COALESCE(d.STOK_KELUAR, 0) AS STOK_KELUAR,
                   COALESCE(d.HPP, 0) AS HPP
            FROM PENYESUAIAN_STOK_DETIL d
            LEFT JOIN BARANG b ON UPPER(TRIM(b.KODE_BARANG)) = UPPER(TRIM(d.KODE_BARANG))
            WHERE UPPER(TRIM(d.NOTRANS)) = UPPER(@N)
            ORDER BY d.URUTAN
            """, new { N = no })).ToList();

        decimal totalSurplus = 0m, totalSusut = 0m, totalSelisihQty = 0m;
        int changedCount = 0;
        foreach (var it in rawItems)
        {
            decimal m = Convert.ToDecimal(it.STOK_MASUK ?? 0m);
            decimal k = Convert.ToDecimal(it.STOK_KELUAR ?? 0m);
            decimal h = Convert.ToDecimal(it.HPP ?? 0m);
            decimal s = m - k;
            if (s != 0m) changedCount++;
            totalSelisihQty += s;
            totalSurplus += m * h;
            totalSusut += k * h;
        }
        decimal netoNilai = totalSurplus - totalSusut;

        string printedBy = User.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Admin";
        KasirApiService.Core.Reports.PdfDocumentStyles.EnsureLicenseConfigured();

        var doc = Document.Create(c =>
        {
            c.Page(p =>
            {
                p.Size(PageSizes.A4);
                p.Margin(24);
                p.DefaultTextStyle(t => t.FontFamily("Arial").FontSize(8f).FontColor(KasirApiService.Core.Reports.PdfDocumentStyles.TextDark));
                p.Header().Element(h =>
                    KasirApiService.Core.Reports.PdfDocumentStyles.ComposeHeader(
                        h, company, "BERITA ACARA PENYESUAIAN / STOCK OPNAME",
                        $"No. {no} · Tgl {tglStr}",
                        $"Petugas: {petugas} · Keterangan: {(string.IsNullOrWhiteSpace(ket) ? "-" : ket)}"));

                p.Content().Column(col =>
                {
                    col.Item().Table(t =>
                    {
                        t.ColumnsDefinition(cd =>
                        {
                            cd.ConstantColumn(22);
                            cd.ConstantColumn(72);
                            cd.RelativeColumn();
                            cd.ConstantColumn(44);
                            cd.ConstantColumn(44);
                            cd.ConstantColumn(44);
                            cd.ConstantColumn(68);
                            cd.ConstantColumn(78);
                        });

                        t.Header(h =>
                        {
                            static IContainer HdrCell(IContainer cc) =>
                                cc.Background(KasirApiService.Core.Reports.PdfDocumentStyles.PrimaryColor)
                                  .PaddingVertical(5).PaddingHorizontal(3.5f);

                            h.Cell().Element(HdrCell).AlignCenter().Text("#").FontColor(Colors.White).Bold().FontSize(7.3f);
                            h.Cell().Element(HdrCell).Text("Kode").FontColor(Colors.White).Bold().FontSize(7.3f);
                            h.Cell().Element(HdrCell).Text("Nama Barang").FontColor(Colors.White).Bold().FontSize(7.3f);
                            h.Cell().Element(HdrCell).AlignRight().Text("Sistem").FontColor(Colors.White).Bold().FontSize(7.3f);
                            h.Cell().Element(HdrCell).AlignRight().Text("Fisik").FontColor(Colors.White).Bold().FontSize(7.3f);
                            h.Cell().Element(HdrCell).AlignRight().Text("Selisih").FontColor(Colors.White).Bold().FontSize(7.3f);
                            h.Cell().Element(HdrCell).AlignRight().Text("HPP").FontColor(Colors.White).Bold().FontSize(7.3f);
                            h.Cell().Element(HdrCell).AlignRight().Text("Dampak (Rp)").FontColor(Colors.White).Bold().FontSize(7.3f);
                        });

                        for (int i = 0; i < rawItems.Count; i++)
                        {
                            var it = rawItems[i];
                            var bg = i % 2 == 1 ? KasirApiService.Core.Reports.PdfDocumentStyles.ZebraBg : KasirApiService.Core.Reports.PdfDocumentStyles.White;
                            IContainer BodyCell(IContainer cc) =>
                                cc.Background(bg).BorderBottom(0.4f).BorderColor(KasirApiService.Core.Reports.PdfDocumentStyles.BorderLight)
                                  .PaddingVertical(3.5f).PaddingHorizontal(3.5f);

                            string kd = Convert.ToString(it.KODE_BARANG)?.Trim() ?? "-";
                            string nm = Convert.ToString(it.NAMA_BARANG)?.Trim() ?? "-";
                            decimal asli = Convert.ToDecimal(it.STOK_ASLI ?? 0m);
                            decimal m = Convert.ToDecimal(it.STOK_MASUK ?? 0m);
                            decimal k = Convert.ToDecimal(it.STOK_KELUAR ?? 0m);
                            decimal hpp = Convert.ToDecimal(it.HPP ?? 0m);
                            decimal sel = m - k;
                            decimal fisik = asli + sel;
                            decimal nilai = sel * hpp;

                            string selStr = sel > 0 ? $"+{KasirApiService.Core.Reports.PdfDocumentStyles.FormatQty(sel)}" : KasirApiService.Core.Reports.PdfDocumentStyles.FormatQty(sel);
                            string valColor = nilai > 0 ? "#107C10" : (nilai < 0 ? "#D13438" : KasirApiService.Core.Reports.PdfDocumentStyles.TextDark);
                            string valStr = nilai > 0 ? $"+{KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(nilai)}" : KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(nilai);

                            t.Cell().Element(BodyCell).AlignCenter().Text((i + 1).ToString());
                            t.Cell().Element(BodyCell).Text(kd);
                            t.Cell().Element(BodyCell).Text(nm);
                            t.Cell().Element(BodyCell).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatQty(asli));
                            t.Cell().Element(BodyCell).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatQty(fisik));
                            t.Cell().Element(BodyCell).AlignRight().Text(selStr).SemiBold().FontColor(valColor);
                            t.Cell().Element(BodyCell).AlignRight().Text(KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(hpp));
                            t.Cell().Element(BodyCell).AlignRight().Text(valStr).SemiBold().FontColor(valColor);
                        }
                    });

                    col.Item().PaddingTop(10).Row(row =>
                    {
                        row.RelativeItem().Column(left =>
                        {
                            left.Item().Text("Ringkasan Pemeriksaan").FontSize(7.5f).Bold().FontColor(KasirApiService.Core.Reports.PdfDocumentStyles.TextMuted);
                            left.Item().PaddingTop(2).Text($"Total SKU diperiksa: {rawItems.Count} item ({changedCount} SKU berselisih).").FontSize(7.8f);
                            left.Item().PaddingTop(2).Text($"Total Selisih Qty: {(totalSelisihQty > 0 ? "+" : "")}{KasirApiService.Core.Reports.PdfDocumentStyles.FormatQty(totalSelisihQty)}").FontSize(7.8f);
                            left.Item().PaddingTop(4).Text("Catatan: Berita acara ini dibuat sebagai bukti resmi penyesuaian stok fisik terhadap saldo sistem.")
                                .FontSize(7f).Italic().FontColor(KasirApiService.Core.Reports.PdfDocumentStyles.TextMuted);
                        });
                        row.ConstantItem(18);
                        row.ConstantItem(220).Border(0.75f).BorderColor(KasirApiService.Core.Reports.PdfDocumentStyles.BorderColor)
                            .Background(KasirApiService.Core.Reports.PdfDocumentStyles.KpiBg).Padding(8).Column(sum =>
                            {
                                sum.Item().Row(r =>
                                {
                                    r.RelativeItem().Text("Total Surplus (+)").FontSize(7.8f);
                                    r.ConstantItem(100).AlignRight().Text($"+{KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(totalSurplus)}").Bold().FontSize(7.8f).FontColor("#107C10");
                                });
                                sum.Item().PaddingTop(2).Row(r =>
                                {
                                    r.RelativeItem().Text("Total Susut (-)").FontSize(7.8f);
                                    r.ConstantItem(100).AlignRight().Text($"-{KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(totalSusut)}").Bold().FontSize(7.8f).FontColor("#D13438");
                                });
                                sum.Item().PaddingTop(4).LineHorizontal(0.6f).LineColor(KasirApiService.Core.Reports.PdfDocumentStyles.BorderColor);
                                sum.Item().PaddingTop(4).Row(r =>
                                {
                                    r.RelativeItem().Text("Dampak Neto HPP").FontSize(8.5f).Bold();
                                    string netColor = netoNilai > 0 ? "#107C10" : (netoNilai < 0 ? "#D13438" : KasirApiService.Core.Reports.PdfDocumentStyles.PrimaryColor);
                                    string netText = netoNilai > 0 ? $"+{KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(netoNilai)}" : KasirApiService.Core.Reports.PdfDocumentStyles.FormatRupiah(netoNilai);
                                    r.ConstantItem(110).AlignRight().Text(netText).Bold().FontSize(9f).FontColor(netColor);
                                });
                            });
                    });

                    col.Item().PaddingTop(28).Row(sig =>
                    {
                        sig.RelativeItem().AlignCenter().Column(s =>
                        {
                            s.Item().AlignCenter().Text("Petugas Opname,").FontSize(8f);
                            s.Item().Height(42);
                            s.Item().AlignCenter().Text($"( {petugas} )").FontSize(8f).SemiBold();
                        });
                        sig.ConstantItem(40);
                        sig.RelativeItem().AlignCenter().Column(s =>
                        {
                            s.Item().AlignCenter().Text("Pemeriksa / Manajer,").FontSize(8f);
                            s.Item().Height(42);
                            s.Item().AlignCenter().Text("( .............................. )").FontSize(8f).SemiBold();
                        });
                    });
                });

                p.Footer().Element(f => KasirApiService.Core.Reports.PdfDocumentStyles.ComposeFooter(f, printedBy, DateTime.Now));
            });
        });

        return File(doc.GeneratePdf(), "application/pdf", $"berita_acara_opname_{no}.pdf");
    }

    [HttpPost("inventory/adjustments")]
    [RequireMenu("MN0047")]
    public async Task<IActionResult> CreateAdjustment([FromBody] StockAdjustmentRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        var result = await _svc.CreateStockAdjustmentAsync(req, kdKar, nmKar);
        MasterCatalogService.InvalidateGlobal();
        return Ok(ApiResponse<object>.Ok(result));
    }

    [HttpGet("inventory/warehouse-mutations")]
    [RequireMenu("MN0042")]
    public async Task<IActionResult> GetWarehouseMutations([FromQuery] int limit = 100)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        limit = Math.Clamp(limit, 1, 500);
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync($"SELECT FIRST {limit} * FROM MUTASI_STOK ORDER BY TGL_MUTASI DESC, KODE_MUTASI DESC")));
    }

    [HttpGet("inventory/warehouse-mutations/{kodeMutasi}")]
    [RequireMenu("MN0042")]
    public async Task<IActionResult> GetWarehouseMutationDetail(string kodeMutasi)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var km = kodeMutasi.Trim();
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM MUTASI_STOK WHERE TRIM(KODE_MUTASI) = @Km", new { Km = km });
        if (header is null) return NotFound(ApiResponse<object>.Fail($"Mutasi gudang '{km}' tidak ditemukan."));
        var items = await conn.QueryAsync("SELECT * FROM MUTASI_STOK_DETIL WHERE TRIM(KODE_MUTASI) = @Km", new { Km = km });
        return Ok(ApiResponse<object>.Ok(new { Header = header, Items = items }));
    }

    [HttpPost("inventory/warehouse-mutations")]
    [RequireMenu("MN0042")]
    public async Task<IActionResult> MutateWarehouse([FromBody] WarehouseMutationRequest req)
    {
        var usrId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "admin";
        var result = await _svc.MutateWarehouseAsync(req, usrId);
        MasterCatalogService.InvalidateGlobal();
        return Ok(ApiResponse<object>.Ok(result));
    }

    [HttpGet("inventory/kartu-stok/{kodeBarang}")]
    [RequireMenu("MN0128")]
    public async Task<IActionResult> GetKartuStok(
        string kodeBarang,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 25,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        limit = Math.Clamp(limit, 1, 200);
        page = Math.Max(1, page);
        int skip = (page - 1) * limit;

        var clauses = new List<string> { "UPPER(TRIM(KODE_BARANG)) = UPPER(@K)" };
        if (from.HasValue) clauses.Add("CAST(TGL_TRANS AS DATE) >= @FromDate");
        if (to.HasValue) clauses.Add("CAST(TGL_TRANS AS DATE) <= @ToDate");
        var where = string.Join(" AND ", clauses);

        var param = new
        {
            K = kodeBarang.Trim(),
            FromDate = from?.Date,
            ToDate = to?.Date
        };
        int total = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM KARTU_STOK WHERE {where}", param);

        string kDir = string.Equals(sortDir, "asc", StringComparison.OrdinalIgnoreCase) ? "ASC" : "DESC";
        string kOrderBy = sortBy?.ToLowerInvariant() switch
        {
            "col1" => $"TGL_TRANS {kDir}, TID {kDir}",
            "col2" => $"NOTRANS {kDir}",
            "col3" => $"TID {kDir}",
            "col4" => $"(COALESCE(STOK_MASUK, 0) - COALESCE(STOK_KELUAR, 0)) {kDir}",
            "col5" => $"COALESCE(STOK_AKHIR, 0) {kDir}",
            _ => "TID DESC"
        };

        var rows = await conn.QueryAsync($"""
            SELECT FIRST {limit} SKIP {skip} * FROM KARTU_STOK
            WHERE {where} ORDER BY {kOrderBy}
            """, param);
        return Ok(ApiResponse<object>.Ok(rows, PagedMeta.Create(total, page, limit)));
    }

    [HttpGet("inventory/item-warehouses/{kodeBarang}")]
    public async Task<IActionResult> GetItemWarehouses(string kodeBarang)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var k = kodeBarang.Trim();
        var rows = (await conn.QueryAsync<dynamic>("""
            SELECT TRIM(s.KODE_GUDANG) AS KODE_GUDANG,
                   COALESCE(NULLIF(TRIM(g.NAMA_GUDANG), ''), TRIM(s.KODE_GUDANG)) AS NAMA_GUDANG,
                   COALESCE(s.STOK_AKHIR, 0) AS STOK_AKHIR
            FROM STOK_BARANG_GUDANG s
            LEFT JOIN GUDANG g ON TRIM(g.KODE_GUDANG) = TRIM(s.KODE_GUDANG)
            WHERE UPPER(TRIM(s.KODE_BARANG)) = UPPER(@K)
            ORDER BY s.KODE_GUDANG
            """, new { K = k })).ToList();

        if (rows.Count == 0)
        {
            var fallback = await conn.QueryFirstOrDefaultAsync<dynamic>("""
                SELECT 'UTAMA' AS KODE_GUDANG,
                       'Gudang Utama' AS NAMA_GUDANG,
                       COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR
                FROM BARANG
                WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)
                """, new { K = k });
            if (fallback is not null)
                rows.Add(fallback);
        }

        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpGet("inventory/gudang-summary")]
    public async Task<IActionResult> GetGudangStockSummary(
        [FromQuery] string? gudang = null,
        [FromQuery] string? q = null,
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] string? stockStatus = null)
    {
        var catalog = HttpContext.RequestServices.GetRequiredService<MasterCatalogService>();
        return Ok(ApiResponse<object>.Ok(await catalog.GetInventorySummaryAsync(gudang, q, divisi, kelompok, stockStatus)));
    }

    [HttpGet("inventory/gudang-stock")]
    public async Task<IActionResult> GetGudangStock(
        [FromQuery] string? gudang = null,
        [FromQuery] string? q = null,
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] string? stockStatus = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 60,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null)
    {
        var catalog = HttpContext.RequestServices.GetRequiredService<MasterCatalogService>();
        var (rows, meta) = await catalog.GetInventoryStockAsync(gudang, q, divisi, kelompok, stockStatus, page, limit, sortBy, sortDir);
        return Ok(ApiResponse<object>.Ok(rows, meta));
    }

    [HttpGet("inventory/gudang-stock/all")]
    public async Task<IActionResult> GetAllFilteredGudangStock(
        [FromQuery] string? gudang = null,
        [FromQuery] string? q = null,
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] string? stockStatus = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null)
    {
        var catalog = HttpContext.RequestServices.GetRequiredService<MasterCatalogService>();
        var rows = await catalog.GetAllFilteredInventoryStockAsync(gudang, q, divisi, kelompok, stockStatus, sortBy, sortDir);
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpPost("inventory/bulk-stock-thresholds")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> BulkUpdateStockThresholds([FromBody] BulkStockThresholdsRequest req)
    {
        var kodes = (req.KodeBarangs ?? [])
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (kodes.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 barang."));

        var sets = new List<string>();
        if (req.StokMin.HasValue)
        {
            if (req.StokMin.Value < 0) return BadRequest(ApiResponse<object>.Fail("Stok minimum tidak boleh negatif."));
            sets.Add("STOK_MIN = @StokMin");
        }
        if (req.StokMaks.HasValue)
        {
            if (req.StokMaks.Value < 0) return BadRequest(ApiResponse<object>.Fail("Stok maksimum tidak boleh negatif."));
            sets.Add("STOK_MAKS = @StokMaks");
        }
        if (req.JmlReorder.HasValue)
        {
            if (req.JmlReorder.Value < 0) return BadRequest(ApiResponse<object>.Fail("Jumlah reorder tidak boleh negatif."));
            sets.Add("JML_REORDER = @JmlReorder");
        }
        if (sets.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Centang minimal 1 kolom (Stok Min, Stok Maks, atau Jml Reorder)."));

        var sql = $"UPDATE BARANG SET {string.Join(", ", sets)} WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@Kode)";
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        int updated = 0, skipped = 0;
        foreach (var kode in kodes)
        {
            int aff = await conn.ExecuteAsync(sql, new
            {
                Kode = kode,
                req.StokMin,
                req.StokMaks,
                req.JmlReorder
            }, tx);
            if (aff > 0) updated++; else skipped++;
        }

        await tx.CommitAsync();
        MasterCatalogService.InvalidateGlobal();
        return Ok(ApiResponse<object>.Ok(new { updatedCount = updated, skippedCount = skipped }));
    }

    [HttpPost("inventory/bulk-expiry")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> BulkUpdateItemExpiry([FromBody] BulkItemExpiryRequest req)
    {
        var kodes = (req.KodeBarangs ?? [])
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (kodes.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 barang."));
        if (!req.ClearExpiry && !req.ExpDate.HasValue)
            return BadRequest(ApiResponse<object>.Fail("Pilih tanggal expired atau centang kosongkan tanggal expired."));

        DateTime? expVal = req.ClearExpiry ? null : req.ExpDate!.Value.Date;
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        int updated = 0, skipped = 0;
        foreach (var kode in kodes)
        {
            int aff = await conn.ExecuteAsync(
                "UPDATE BARANG SET \"EXP\" = @Exp WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@Kode)",
                new { Kode = kode, Exp = expVal },
                tx);
            if (aff > 0) updated++; else skipped++;
        }

        await tx.CommitAsync();
        MasterCatalogService.InvalidateGlobal();
        return Ok(ApiResponse<object>.Ok(new { updatedCount = updated, skippedCount = skipped }));
    }

    [HttpGet("inventory/branch-mutations")]
    [RequireMenu("MN0043")]
    public async Task<IActionResult> GetBranchMutations()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("SELECT FIRST 100 * FROM MUTASI_CABANG ORDER BY TID DESC")));
    }

    [HttpPost("inventory/branch-mutations")]
    [RequireMenu("MN0043")]
    public async Task<IActionResult> CreateBranchMutation([FromBody] BranchMutationRequest req)
    {
        var usrId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "admin";
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _svc.CreateBranchMutationAsync(req, usrId, kdKar)));
    }

    [HttpPut("inventory/branch-mutations/{kodeMutasi}/receive")]
    [RequireMenu("MN0045")]
    public async Task<IActionResult> ReceiveBranchMutation(string kodeMutasi)
    {
        var km = kodeMutasi.Trim();
        var userId = User.Identity?.Name ?? "API";
        int aff = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int rows = await conn.ExecuteAsync(
                "UPDATE MUTASI_CABANG SET STATUS = 'Diterima' WHERE UPPER(TRIM(KODE_MUTASI)) = UPPER(@Km)",
                new { Km = km }, tx);
            if (rows > 0)
                await UserLogService.WriteAsync(conn, tx, userId, km, $"Konfirmasi Terima Mutasi Cabang {km}", "Update");
            return rows;
        });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Mutasi cabang '{km}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { KodeMutasi = km, Status = "Diterima" }));
    }

    [HttpGet("inventory/promos")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> GetPromos()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var qtyDiskon = await conn.QueryAsync("SELECT * FROM BARANG_DISKON_JUMLAH");
        var promo = await conn.QueryAsync("SELECT * FROM BARANG_DISKON_PROMO");
        var total = await conn.QueryAsync("SELECT * FROM BARANG_DISKON_TOTAL");
        var bonus = await conn.QueryAsync("SELECT * FROM BARANG_BONUS");
        return Ok(ApiResponse<object>.Ok(new
        {
            DiskonJumlah = qtyDiskon,
            DiskonPromo = promo,
            DiskonTotal = total,
            BarangBonus = bonus,
            qtyDiscounts = qtyDiskon,
            promoDiscounts = promo,
            totalDiscounts = total,
            bonusItems = bonus
        }));
    }

    [HttpPost("inventory/promos/qty")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> CreateQtyPromo([FromBody] PromoQtyRequest req)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            INSERT INTO BARANG_DISKON_JUMLAH (KODE_BARANG, OPERATOR, JUMLAH, JENIS_DISKON, POTONGAN_RP, POTONGAN_PERSEN, HARGA_SATUAN, JENIS_PERIODE, DARI_TGL, SAMPAI_TGL, DARI_JAM, SAMPAI_JAM, STATUS)
            VALUES (@Kb, @Op, @Jml, @Jns, @Rp, @Prs, @Hrg, @Jp, @Dt, @St, @Dj, @Sj, @Status)
            """, new
        {
            Kb = req.KodeBarang.Trim(), Op = req.Operator, Jml = req.Jumlah, Jns = req.JenisDiskon,
            Rp = req.PotonganRp, Prs = req.PotonganPersen, Hrg = req.HargaSatuan, Jp = req.JenisPeriode,
            Dt = req.DariTgl.Date, St = req.SampaiTgl.Date, Dj = TimeSpan.Parse(req.DariJam), Sj = TimeSpan.Parse(req.SampaiJam), req.Status
        });
        return Ok(ApiResponse<object>.Ok(new { Saved = true }));
    }

    [HttpPut("inventory/promos/qty/{kodeBarang}")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> UpdateQtyPromo(string kodeBarang, [FromBody] PromoQtyRequest req)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        int aff = await conn.ExecuteAsync("""
            UPDATE BARANG_DISKON_JUMLAH
            SET OPERATOR = @Op, JUMLAH = @Jml, JENIS_DISKON = @Jns, POTONGAN_RP = @Rp,
                POTONGAN_PERSEN = @Prs, HARGA_SATUAN = @Hrg, JENIS_PERIODE = @Jp,
                DARI_TGL = @Dt, SAMPAI_TGL = @St, DARI_JAM = @Dj, SAMPAI_JAM = @Sj, STATUS = @Status
            WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@Kb)
            """, new
        {
            Kb = kodeBarang.Trim(), Op = req.Operator, Jml = req.Jumlah, Jns = req.JenisDiskon,
            Rp = req.PotonganRp, Prs = req.PotonganPersen, Hrg = req.HargaSatuan, Jp = req.JenisPeriode,
            Dt = req.DariTgl.Date, St = req.SampaiTgl.Date, Dj = TimeSpan.Parse(req.DariJam), Sj = TimeSpan.Parse(req.SampaiJam), req.Status
        });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Promo qty '{kodeBarang}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { Saved = true }));
    }

    [HttpDelete("inventory/promos/qty/{kodeBarang}")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> DeleteQtyPromo(string kodeBarang)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        int aff = await conn.ExecuteAsync("DELETE FROM BARANG_DISKON_JUMLAH WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@Kb)", new { Kb = kodeBarang.Trim() });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Promo qty '{kodeBarang}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { Deleted = true }));
    }

    [HttpGet("inventory/promos/next-code")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> GetNextPromoCode()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(new { NextCode = await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextPromoCodeAsync(conn) }));
    }

    [HttpPost("inventory/promos/promo")]
    [HttpPut("inventory/promos/promo/{kodePromo?}")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> UpsertPeriodPromo(string? kodePromo, [FromBody] PromoPeriodRequest req)
    {
        string kd = string.IsNullOrWhiteSpace(kodePromo) ? (req.KodePromo?.Trim() ?? "") : kodePromo.Trim();

        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            if (string.IsNullOrWhiteSpace(kd))
                kd = await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextPromoCodeAsync(conn, tx);
            await conn.ExecuteAsync("""
                UPDATE OR INSERT INTO BARANG_DISKON_PROMO (KODE_PROMO, JENIS_PERIODE, DARI_TGL, SAMPAI_TGL, DARI_JAM, SAMPAI_JAM, STATUS)
                VALUES (@Kd, @Jp, @Dt, @St, @Dj, @Sj, @Status)
                MATCHING (KODE_PROMO)
                """, new { Kd = kd, Jp = req.JenisPeriode, Dt = req.DariTgl.Date, St = req.SampaiTgl.Date, Dj = TimeSpan.Parse(req.DariJam), Sj = TimeSpan.Parse(req.SampaiJam), req.Status }, tx);

            await conn.ExecuteAsync("DELETE FROM BARANG_DISKON_PROMO_ITEM WHERE UPPER(TRIM(KODE_PROMO)) = UPPER(@Kd)", new { Kd = kd }, tx);
            foreach (var it in req.Items)
            {
                await conn.ExecuteAsync("""
                    INSERT INTO BARANG_DISKON_PROMO_ITEM (KODE_PROMO, KODE_BARANG, JENIS_DISKON, POTONGAN_PERSEN, POTONGAN_RP, HARGA_SATUAN)
                    VALUES (@Kd, @Kb, @Jns, @Prs, @Rp, @Hrg)
                    """, new { Kd = kd, Kb = it.KodeBarang.Trim(), Jns = it.JenisDiskon, Prs = it.PotonganPersen, Rp = it.PotonganRp, Hrg = it.HargaSatuan }, tx);
            }
        });
        return Ok(ApiResponse<object>.Ok(new { KodePromo = kd, Saved = true }));
    }

    [HttpDelete("inventory/promos/promo/{kodePromo}")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> DeletePeriodPromo(string kodePromo)
    {
        string kd = kodePromo.Trim();
        int aff = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("DELETE FROM BARANG_DISKON_PROMO_ITEM WHERE UPPER(TRIM(KODE_PROMO)) = UPPER(@Kd)", new { Kd = kd }, tx);
            return await conn.ExecuteAsync("DELETE FROM BARANG_DISKON_PROMO WHERE UPPER(TRIM(KODE_PROMO)) = UPPER(@Kd)", new { Kd = kd }, tx);
        });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Promo '{kd}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { Deleted = true }));
    }

    [HttpPost("inventory/promos/total")]
    [HttpPut("inventory/promos/total/{kodePromo?}")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> UpsertTotalPromo(string? kodePromo, [FromBody] PromoTotalRequest req)
    {
        string kd = string.IsNullOrWhiteSpace(kodePromo) ? (req.KodePromo?.Trim() ?? "") : kodePromo.Trim();

        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            if (string.IsNullOrWhiteSpace(kd))
                kd = await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextPromoCodeAsync(conn, tx);
            await conn.ExecuteAsync("""
                UPDATE OR INSERT INTO BARANG_DISKON_TOTAL (KODE_PROMO, OPERATOR, NOMINAL, JENIS_PERIODE, DARI_TGL, SAMPAI_TGL, DARI_JAM, SAMPAI_JAM, STATUS)
                VALUES (@Kd, @Op, @Nom, @Jp, @Dt, @St, @Dj, @Sj, @Status)
                MATCHING (KODE_PROMO)
                """, new { Kd = kd, Op = req.Operator, Nom = req.Nominal, Jp = req.JenisPeriode, Dt = req.DariTgl.Date, St = req.SampaiTgl.Date, Dj = TimeSpan.Parse(req.DariJam), Sj = TimeSpan.Parse(req.SampaiJam), req.Status }, tx);

            await conn.ExecuteAsync("DELETE FROM BARANG_DISKON_TOTAL_ITEM WHERE UPPER(TRIM(KODE_PROMO)) = UPPER(@Kd)", new { Kd = kd }, tx);
            await conn.ExecuteAsync("""
                INSERT INTO BARANG_DISKON_TOTAL_ITEM (KODE_PROMO, POTONGAN_PERSEN, KODE_BARANG_BONUS)
                VALUES (@Kd, @Prs, @Bonus)
                """, new { Kd = kd, Prs = req.PotonganPersen, Bonus = string.IsNullOrWhiteSpace(req.KodeBarangBonus) ? null : req.KodeBarangBonus.Trim() }, tx);
        });
        return Ok(ApiResponse<object>.Ok(new { KodePromo = kd, Saved = true }));
    }

    [HttpDelete("inventory/promos/total/{kodePromo}")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> DeleteTotalPromo(string kodePromo)
    {
        string kd = kodePromo.Trim();
        int aff = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("DELETE FROM BARANG_DISKON_TOTAL_ITEM WHERE UPPER(TRIM(KODE_PROMO)) = UPPER(@Kd)", new { Kd = kd }, tx);
            return await conn.ExecuteAsync("DELETE FROM BARANG_DISKON_TOTAL WHERE UPPER(TRIM(KODE_PROMO)) = UPPER(@Kd)", new { Kd = kd }, tx);
        });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Promo total '{kd}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { Deleted = true }));
    }

    [HttpPost("inventory/promos/bonus")]
    [HttpPut("inventory/promos/bonus/{kodeBarang?}")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> UpsertBonusPromo(string? kodeBarang, [FromBody] PromoBonusRequest req)
    {
        string kb = string.IsNullOrWhiteSpace(kodeBarang) ? req.KodeBarang.Trim() : kodeBarang.Trim();
        if (string.IsNullOrWhiteSpace(kb)) return BadRequest(ApiResponse<object>.Fail("Kode barang wajib diisi."));

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            UPDATE OR INSERT INTO BARANG_BONUS (KODE_BARANG, OPERATOR, JUMLAH, KODE_BARANG_BONUS, HARGA_SATUAN, JENIS_PERIODE, DARI_TGL, SAMPAI_TGL, DARI_JAM, SAMPAI_JAM, STATUS)
            VALUES (@Kb, @Op, @Jml, @Bonus, @Hrg, @Jp, @Dt, @St, @Dj, @Sj, @Status)
            MATCHING (KODE_BARANG)
            """, new
        {
            Kb = kb, Op = req.Operator, Jml = req.Jumlah, Bonus = req.KodeBarangBonus.Trim(), Hrg = req.HargaSatuan,
            Jp = req.JenisPeriode, Dt = req.DariTgl.Date, St = req.SampaiTgl.Date, Dj = TimeSpan.Parse(req.DariJam), Sj = TimeSpan.Parse(req.SampaiJam), req.Status
        });
        return Ok(ApiResponse<object>.Ok(new { KodeBarang = kb, Saved = true }));
    }

    [HttpDelete("inventory/promos/bonus/{kodeBarang}")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> DeleteBonusPromo(string kodeBarang)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        int aff = await conn.ExecuteAsync("DELETE FROM BARANG_BONUS WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@Kb)", new { Kb = kodeBarang.Trim() });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Promo bonus '{kodeBarang}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { Deleted = true }));
    }

    [HttpGet("inventory/vouchers")]
    [RequireMenu("MN0049")]
    public async Task<IActionResult> GetVouchers()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("SELECT * FROM VOUCHER ORDER BY TGL_MULAI DESC")));
    }

    [HttpGet("inventory/vouchers/next-code")]
    [RequireMenu("MN0049")]
    public async Task<IActionResult> GetNextVoucherCode()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(new { NextCode = await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextVoucherCodeAsync(conn) }));
    }

    [HttpPost("inventory/vouchers")]
    [HttpPut("inventory/vouchers/{kodeVoucher?}")]
    [RequireMenu("MN0049")]
    public async Task<IActionResult> UpsertVoucher(string? kodeVoucher, [FromBody] VoucherRequest req)
    {
        string kv = string.IsNullOrWhiteSpace(kodeVoucher) ? (req.KodeVoucher?.Trim() ?? "") : kodeVoucher.Trim();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        if (string.IsNullOrWhiteSpace(kv))
            kv = await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextVoucherCodeAsync(conn);
        await conn.ExecuteAsync("""
            UPDATE OR INSERT INTO VOUCHER (KODE_VOUCHER, NILAI, TGL_MULAI, TGL_AKHIR, JML, DITERBITKAN, PENUKARAN, STATUS)
            VALUES (@K, @N, @M, @A, @J, @J, 0, @S)
            MATCHING (KODE_VOUCHER)
            """, new { K = kv, N = req.Nilai, M = req.TglMulai.Date, A = req.TglAkhir.Date, J = req.Jml, S = req.Status });
        return Ok(ApiResponse<object>.Ok(new { KodeVoucher = kv, Saved = true }));
    }

    [HttpDelete("inventory/vouchers/{kodeVoucher}")]
    [RequireMenu("MN0049")]
    public async Task<IActionResult> DeleteVoucher(string kodeVoucher)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        int aff = await conn.ExecuteAsync("DELETE FROM VOUCHER WHERE UPPER(TRIM(KODE_VOUCHER)) = UPPER(@K)", new { K = kodeVoucher.Trim() });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Voucher '{kodeVoucher}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { Deleted = true }));
    }
}
