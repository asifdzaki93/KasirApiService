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
        return Ok(ApiResponse<object>.Ok(await _svc.CreatePurchaseAsync(req, kdKar, nmKar)));
    }

    [HttpPost("purchasing/orders")]
    [RequireMenu("MN0026")]
    public async Task<IActionResult> CreatePurchaseOrder([FromBody] CreatePurchaseRequest req)
    {
        req.IsOrderOnly = true;
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _svc.CreatePurchaseAsync(req, kdKar, nmKar)));
    }

    [HttpPost("purchasing/orders/{notrans}/receive")]
    [RequireMenu("MN0027")]
    public async Task<IActionResult> ReceiveOrder(string notrans, [FromQuery] string? kodeGudang = null)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _svc.ReceiveOrderAsync(notrans, kodeGudang, kdKar, nmKar)));
    }

    [HttpGet("purchasing/receipts")]
    [RequireMenu("MN0057")]
    public async Task<IActionResult> GetPurchases(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? q = null,
        [FromQuery] string? status = null,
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

        var clauses = new List<string> { "TGL_TRANS BETWEEN @From AND @To" };
        if (qTrim is not null)
        {
            clauses.Add("(UPPER(NOTRANS) CONTAINING @Q OR UPPER(NAMA_PEMASOK) CONTAINING @Q OR UPPER(KODE_PEMASOK) CONTAINING @Q)");
        }
        if (st == "po") clauses.Add("COALESCE(STATUS_BELI, 0) = 0");
        else if (st == "received") clauses.Add("COALESCE(STATUS_BELI, 0) = 1");

        var where = string.Join(" AND ", clauses);
        var param = new { From = dFrom, To = dTo, Q = qTrim };

        int total = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM TRANS_BELI WHERE {where}", param);
        var summary = await conn.QueryFirstAsync<dynamic>($"""
            SELECT
                SUM(CASE WHEN COALESCE(STATUS_BELI, 1) = 0 THEN 1 ELSE 0 END) AS PO_COUNT,
                SUM(CASE WHEN COALESCE(STATUS_BELI, 1) = 1 THEN 1 ELSE 0 END) AS RECEIVED_COUNT,
                COALESCE(SUM(JML_BAYAR), 0) AS TOTAL_BELI
            FROM TRANS_BELI
            WHERE {where}
            """, param);
        var totalHutang = await conn.ExecuteScalarAsync<decimal>("SELECT COALESCE(SUM(JML_SALDO), 0) FROM VIEW_HUTANG");

        string pDir = string.Equals(sortDir, "asc", StringComparison.OrdinalIgnoreCase) ? "ASC" : "DESC";
        string pOrderBy = sortBy?.ToLowerInvariant() switch
        {
            "col1" => $"NOTRANS {pDir}",
            "col2" => $"TGL_TRANS {pDir}, NOTRANS {pDir}",
            "col3" => $"COALESCE(NAMA_PEMASOK, '') {pDir}, NOTRANS DESC",
            "col4" => $"COALESCE(CARA_BAYAR, '') {pDir}, NOTRANS DESC",
            "col5" => $"COALESCE(JML_BAYAR, 0) {pDir}, NOTRANS DESC",
            "col6" => $"COALESCE(STATUS_BELI, 1) {pDir}, NOTRANS DESC",
            _ => "TGL_TRANS DESC, NOTRANS DESC"
        };

        var rows = await conn.QueryAsync($"""
            SELECT FIRST {limit} SKIP {skip}
                TRIM(NOTRANS) AS NOTRANS,
                TRIM(NOFAKTUR) AS NOFAKTUR,
                TGL_TRANS,
                TRIM(KODE_PEMASOK) AS KODE_PEMASOK,
                TRIM(NAMA_PEMASOK) AS NAMA_PEMASOK,
                TRIM(CARA_BAYAR) AS CARA_BAYAR,
                COALESCE(STATUS_BELI, 1) AS STATUS_BELI,
                COALESCE(JML_BAYAR, 0) AS JML_BAYAR,
                COALESCE(JML_BAYAR, 0) AS TOTAL_TRANS,
                COALESCE(STATUS_TERBAYAR, 1) AS STATUS_TERBAYAR
            FROM TRANS_BELI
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
            ReceivedCount = Convert.ToInt32(summary.RECEIVED_COUNT ?? 0),
            TotalBeli = Convert.ToDecimal(summary.TOTAL_BELI),
            TotalHutang = totalHutang
        }));
    }

    [HttpGet("purchasing/receipts/{notrans}")]
    public async Task<IActionResult> GetPurchaseDetail(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 * FROM TRANS_BELI WHERE TRIM(NOTRANS) = @N",
            new { N = notrans.Trim() });
        if (header is null)
            return NotFound(ApiResponse<object>.Fail("Transaksi pembelian tidak ditemukan."));

        var items = await conn.QueryAsync(
            "SELECT * FROM TRANS_BELI_DETIL WHERE TRIM(NOTRANS) = @N ORDER BY URUTAN",
            new { N = notrans.Trim() });
        return Ok(ApiResponse<object>.Ok(new { Header = header, Items = items }));
    }

    [HttpGet("purchasing/payables")]
    [RequireMenu("MN0059")]
    public async Task<IActionResult> GetPayables()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("SELECT * FROM VIEW_HUTANG ORDER BY TGLTRANS DESC")));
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
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _svc.CreatePurchaseReturnAsync(req, kdKar, nmKar)));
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
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            INSERT INTO TRANS_BG (NO_BG, JML_BG, TGL_PROSES, JATUH_TEMPO, NOREF, KETERANGAN, KODE_KARYAWAN, NAMA_KARYAWAN)
            VALUES (@Bg, @Jml, CURRENT_DATE, @Jt, @Ref, @Ket, @KdKar, @NmKar)
            """, new { Bg = req.NoBg, Jml = req.JmlBg, Jt = req.JatuhTempo.Date, Ref = req.NoRef ?? "", Ket = req.Keterangan ?? "", KdKar = kdKar, NmKar = nmKar });
        return Ok(ApiResponse<object>.Ok(new { req.NoBg, Saved = true }));
    }

    // ==================== INVENTORI, MUTASI GUDANG/CABANG, PROMO, VOUCHER ====================
    [HttpPost("inventory/adjustments")]
    [RequireMenu("MN0047")]
    public async Task<IActionResult> CreateAdjustment([FromBody] StockAdjustmentRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _svc.CreateStockAdjustmentAsync(req, kdKar, nmKar)));
    }

    [HttpPost("inventory/warehouse-mutations")]
    [RequireMenu("MN0042")]
    public async Task<IActionResult> MutateWarehouse([FromBody] WarehouseMutationRequest req)
    {
        var usrId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _svc.MutateWarehouseAsync(req, usrId)));
    }

    [HttpGet("inventory/kartu-stok/{kodeBarang}")]
    [RequireMenu("MN0128")]
    public async Task<IActionResult> GetKartuStok(
        string kodeBarang,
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
        var param = new { K = kodeBarang.Trim() };
        int total = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM KARTU_STOK WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)", param);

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
            WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K) ORDER BY {kOrderBy}
            """, param);
        return Ok(ApiResponse<object>.Ok(rows, PagedMeta.Create(total, page, limit)));
    }

    [HttpGet("inventory/gudang-stock")]
    public async Task<IActionResult> GetGudangStock(
        [FromQuery] string? gudang = null,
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

        string gDir = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase) ? "DESC" : "ASC";
        string bOrderBy = sortBy?.ToLowerInvariant() switch
        {
            "col1" => $"KODE_BARANG {gDir}",
            "col2" => $"NAMA_BARANG {gDir}",
            "col3" => $"KODE_BARANG {gDir}",
            "col4" => $"COALESCE(STOK_AKHIR, 0) {gDir}",
            "col5" => $"COALESCE(SATUAN, '') {gDir}",
            _ => "NAMA_BARANG ASC"
        };
        string sOrderBy = sortBy?.ToLowerInvariant() switch
        {
            "col1" => $"s.KODE_BARANG {gDir}",
            "col2" => $"b.NAMA_BARANG {gDir}",
            "col3" => $"COALESCE(s.KODE_GUDANG, '') {gDir}",
            "col4" => $"COALESCE(s.STOK_AKHIR, 0) {gDir}",
            "col5" => $"COALESCE(b.SATUAN, '') {gDir}",
            _ => "b.NAMA_BARANG ASC"
        };

        var whereClauses = new List<string> { "1=1" };
        if (!string.IsNullOrWhiteSpace(gudang))
            whereClauses.Add("TRIM(s.KODE_GUDANG) = @G");
        if (!string.IsNullOrWhiteSpace(q))
            whereClauses.Add("(UPPER(b.NAMA_BARANG) CONTAINING @Q OR UPPER(s.KODE_BARANG) CONTAINING @Q)");

        var where = string.Join(" AND ", whereClauses);
        var param = new
        {
            G = string.IsNullOrWhiteSpace(gudang) ? null : gudang.Trim(),
            Q = string.IsNullOrWhiteSpace(q) ? null : q.Trim().ToUpperInvariant()
        };

        int total = await conn.ExecuteScalarAsync<int>($"""
            SELECT COUNT(*) FROM STOK_BARANG_GUDANG s
            LEFT JOIN BARANG b ON TRIM(b.KODE_BARANG) = TRIM(s.KODE_BARANG)
            WHERE {where}
            """, param);

        if (total == 0)
        {
            // Fallback ke BARANG.STOK_AKHIR jika tabel STOK_BARANG_GUDANG tidak aktif/kosong di database legacy
            var bClauses = new List<string> { "COALESCE(AKTIF, 1) = 1" };
            if (!string.IsNullOrWhiteSpace(q))
                bClauses.Add("(UPPER(NAMA_BARANG) CONTAINING @Q OR UPPER(KODE_BARANG) CONTAINING @Q)");
            var bWhere = string.Join(" AND ", bClauses);
            int bTotal = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM BARANG WHERE {bWhere}", new { Q = param.Q });
            var bRows = await conn.QueryAsync($"""
                SELECT FIRST {limit} SKIP {skip}
                    TRIM(KODE_BARANG) AS KODE_BARANG,
                    TRIM(NAMA_BARANG) AS NAMA_BARANG,
                    'UTAMA' AS KODE_GUDANG,
                    COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR,
                    TRIM(SATUAN) AS SATUAN
                FROM BARANG
                WHERE {bWhere}
                ORDER BY {bOrderBy}
                """, new { Q = param.Q });
            return Ok(ApiResponse<object>.Ok(bRows, PagedMeta.Create(bTotal, page, limit)));
        }

        var rows = await conn.QueryAsync($"""
            SELECT FIRST {limit} SKIP {skip}
                TRIM(s.KODE_BARANG) AS KODE_BARANG,
                TRIM(b.NAMA_BARANG) AS NAMA_BARANG,
                TRIM(s.KODE_GUDANG) AS KODE_GUDANG,
                COALESCE(s.STOK_AKHIR, 0) AS STOK_AKHIR,
                TRIM(b.SATUAN) AS SATUAN
            FROM STOK_BARANG_GUDANG s
            LEFT JOIN BARANG b ON TRIM(b.KODE_BARANG) = TRIM(s.KODE_BARANG)
            WHERE {where}
            ORDER BY {sOrderBy}
            """, param);
        return Ok(ApiResponse<object>.Ok(rows, PagedMeta.Create(total, page, limit)));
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
        return Ok(ApiResponse<object>.Ok(new { DiskonJumlah = qtyDiskon, DiskonPromo = promo, DiskonTotal = total, BarangBonus = bonus }));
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

    [HttpGet("inventory/vouchers")]
    [RequireMenu("MN0049")]
    public async Task<IActionResult> GetVouchers()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("SELECT * FROM VOUCHER ORDER BY TGL_MULAI DESC")));
    }

    [HttpPost("inventory/vouchers")]
    [RequireMenu("MN0049")]
    public async Task<IActionResult> UpsertVoucher([FromBody] VoucherRequest req)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            UPDATE OR INSERT INTO VOUCHER (KODE_VOUCHER, NILAI, TGL_MULAI, TGL_AKHIR, JML, DITERBITKAN, PENUKARAN, STATUS)
            VALUES (@K, @N, @M, @A, @J, @J, 0, @S)
            MATCHING (KODE_VOUCHER)
            """, new { K = req.KodeVoucher.Trim(), N = req.Nilai, M = req.TglMulai.Date, A = req.TglAkhir.Date, J = req.Jml, S = req.Status });
        return Ok(ApiResponse<object>.Ok(new { req.KodeVoucher, Saved = true }));
    }
}
