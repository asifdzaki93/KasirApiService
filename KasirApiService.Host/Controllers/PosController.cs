using System.Security.Claims;
using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using KasirApiService.Core.Services;
using KasirApiService.Host.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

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

        var clauses = new List<string> { "TGL_TRANS BETWEEN @From AND @To" };
        if (qTrim is not null)
        {
            clauses.Add("(UPPER(NOTRANS) CONTAINING @Q OR UPPER(NAMA_PELANGGAN) CONTAINING @Q OR UPPER(KODE_PELANGGAN) CONTAINING @Q)");
        }
        var where = string.Join(" AND ", clauses);
        var param = new { From = dFrom, To = dTo, Q = qTrim };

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
                COALESCE(TOTAL_TRANS, 0) AS TOTAL_TRANS,
                COALESCE(TOTAL_TRANS, 0) AS TOTALJUAL,
                COALESCE(JML_BAYAR, 0) AS JML_BAYAR,
                COALESCE(NILAI_VOUCHER, 0) AS NILAI_VOUCHER,
                COALESCE(NILAI_KARTU, 0) AS NILAI_KARTU,
                COALESCE(NILAI_POIN, 0) AS NILAI_POIN,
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
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM TRANS_JUAL WHERE TRIM(NOTRANS) = @N", new { N = notrans.Trim() });
        if (header is null) return NotFound(ApiResponse<object>.Fail("Transaksi tidak ditemukan."));
        var details = await conn.QueryAsync("SELECT * FROM TRANS_JUAL_DETIL WHERE TRIM(NOTRANS) = @N ORDER BY URUTAN", new { N = notrans.Trim() });
        return Ok(ApiResponse<object>.Ok(new { Header = header, Details = details }));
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
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _pos.CreateReturnAsync(req, kdKar, nmKar)));
    }

    [HttpGet("receivables")]
    [RequireMenu("MN0054")]
    public async Task<IActionResult> GetReceivables()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("SELECT * FROM VIEW_CICILAN ORDER BY TGLTRANS DESC")));
    }

    [HttpPost("receivables/{notrans}/pay")]
    [RequireMenu("MN0013")]
    public async Task<IActionResult> PayReceivable(string notrans, [FromBody] InstallmentPayRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _pos.PayReceivableAsync(notrans, req, kdKar, nmKar)));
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
