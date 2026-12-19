using System.Diagnostics;
using System.Security.Claims;
using System.Text;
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
public sealed class ReportsAdminController : ControllerBase
{
    private readonly ReportService _reports;
    private readonly InventoryPurchasingService _inv;
    private readonly AuthService _auth;
    private readonly IFirebirdDbFactory _db;

    public ReportsAdminController(ReportService reports, InventoryPurchasingService inv, AuthService auth, IFirebirdDbFactory db)
    {
        _reports = reports;
        _inv = inv;
        _auth = auth;
        _db = db;
    }

    // ==================== LAPORAN & STATISTIK (MN0078–MN0144) ====================
    [HttpGet("reports/dashboard")]
    public async Task<IActionResult> GetDashboard([FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null) =>
        Ok(ApiResponse<object>.Ok(await _reports.GetDashboardSummaryAsync(from, to)));

    [HttpGet("reports/trends")]
    public async Task<IActionResult> GetTrends([FromQuery] string granularity = "daily", [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null) =>
        Ok(ApiResponse<object>.Ok(await _reports.GetTrendsAsync(granularity, from, to)));

    [HttpGet("reports/expiring")]
    public async Task<IActionResult> GetExpiring([FromQuery] int days = 30) =>
        Ok(ApiResponse<object>.Ok(await _reports.GetExpiringItemsAsync(days)));

    [HttpGet("reports/forecast")]
    public async Task<IActionResult> GetForecast([FromQuery] int lookbackDays = 30, [FromQuery] int leadTimeDays = 7) =>
        Ok(ApiResponse<object>.Ok(await _reports.GetReorderForecastAsync(lookbackDays, leadTimeDays)));

    [HttpGet("reports/reminders")]
    public async Task<IActionResult> GetReminders() =>
        Ok(ApiResponse<object>.Ok(await _reports.GetRemindersAsync()));

    private static bool IsCsv(string? format) =>
        string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase);

    [HttpGet("reports/posisi-stok")]
    [RequireMenu("MN0126")]
    public async Task<IActionResult> GetPosisiStok(
        [FromQuery] string? divisi = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? format = null)
    {
        var key = $"posisi-stok|{divisi?.Trim()}";
        var ds = await _reports.GetCachedOrComputeAsync(key, page <= 1 || IsCsv(format), () => _reports.GetPosisiStokReportAsync(divisi));
        return RespondReport(ds, page, limit, format, "posisi_stok.csv");
    }

    [HttpGet("reports/profit-loss")]
    [RequireMenu("MN0139")]
    public async Task<IActionResult> GetProfitLoss(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? format = null)
    {
        var key = $"profit-loss|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}";
        var ds = await _reports.GetCachedOrComputeAsync(key, page <= 1 || IsCsv(format), () => _reports.GetProfitLossReportAsync(from, to));
        return RespondReport(ds, page, limit, format, "laba_rugi_harian.csv");
    }

    [HttpGet("reports/sales-by-hour")]
    [RequireMenu("MN0086")]
    public async Task<IActionResult> GetSalesByHour(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? format = null)
    {
        var key = $"sales-by-hour|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}";
        var ds = await _reports.GetCachedOrComputeAsync(key, page <= 1 || IsCsv(format), () => _reports.GetSalesByHourReportAsync(from, to));
        return RespondReport(ds, page, limit, format, "penjualan_per_jam.csv");
    }

    [HttpGet("reports/sales-by-division")]
    [RequireMenu("MN0085")]
    public async Task<IActionResult> GetSalesByDivision(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? format = null)
    {
        var key = $"sales-by-division|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}";
        var ds = await _reports.GetCachedOrComputeAsync(key, page <= 1 || IsCsv(format), () => _reports.GetSalesByDivisionReportAsync(from, to));
        return RespondReport(ds, page, limit, format, "penjualan_per_divisi.csv");
    }

    [HttpGet("reports/sales-by-payment")]
    [RequireMenu("MN0090")]
    public async Task<IActionResult> GetSalesByPayment(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? format = null)
    {
        var key = $"sales-by-payment|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}";
        var ds = await _reports.GetCachedOrComputeAsync(key, page <= 1 || IsCsv(format), () => _reports.GetSalesByPaymentReportAsync(from, to));
        return RespondReport(ds, page, limit, format, "penjualan_per_cara_bayar.csv");
    }

    [HttpGet("reports/sales-by-card")]
    [RequireMenu("MN0091")]
    public async Task<IActionResult> GetSalesByCard(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? format = null)
    {
        var key = $"sales-by-card|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}";
        var ds = await _reports.GetCachedOrComputeAsync(key, page <= 1 || IsCsv(format), () => _reports.GetSalesByCardReportAsync(from, to));
        return RespondReport(ds, page, limit, format, "penjualan_per_kartu.csv");
    }

    [HttpGet("reports/top-items")]
    [RequireMenu("MN0123")]
    public async Task<IActionResult> GetTopItems(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? format = null)
    {
        var key = $"top-items|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}";
        var ds = await _reports.GetCachedOrComputeAsync(key, page <= 1 || IsCsv(format), () => _reports.GetTopItemsReportAsync(from, to));
        return RespondReport(ds, page, limit, format, "barang_terlaris_qty.csv");
    }

    [HttpGet("reports/top-revenue")]
    [RequireMenu("MN0124")]
    public async Task<IActionResult> GetTopRevenue(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? format = null)
    {
        var key = $"top-revenue|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}";
        var ds = await _reports.GetCachedOrComputeAsync(key, page <= 1 || IsCsv(format), () => _reports.GetTopRevenueReportAsync(from, to));
        return RespondReport(ds, page, limit, format, "barang_omzet_tertinggi.csv");
    }

    [HttpGet("reports/low-stock")]
    [RequireMenu("MN0121")]
    public async Task<IActionResult> GetLowStock(
        [FromQuery] string? divisi = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? format = null)
    {
        var key = $"low-stock|{divisi?.Trim()}";
        var ds = await _reports.GetCachedOrComputeAsync(key, page <= 1 || IsCsv(format), () => _reports.GetLowStockReportAsync(divisi));
        return RespondReport(ds, page, limit, format, "stok_minimum.csv");
    }

    [HttpGet("reports/over-stock")]
    [RequireMenu("MN0120")]
    public async Task<IActionResult> GetOverStock(
        [FromQuery] string? divisi = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? format = null)
    {
        var key = $"over-stock|{divisi?.Trim()}";
        var ds = await _reports.GetCachedOrComputeAsync(key, page <= 1 || IsCsv(format), () => _reports.GetOverStockReportAsync(divisi));
        return RespondReport(ds, page, limit, format, "over_stok.csv");
    }

    [HttpGet("reports/zero-stock")]
    [RequireMenu("MN0122")]
    public async Task<IActionResult> GetZeroStock(
        [FromQuery] string? divisi = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? format = null)
    {
        var key = $"zero-stock|{divisi?.Trim()}";
        var ds = await _reports.GetCachedOrComputeAsync(key, page <= 1 || IsCsv(format), () => _reports.GetZeroStockReportAsync(divisi));
        return RespondReport(ds, page, limit, format, "stok_kosong.csv");
    }

    [HttpGet("reports/dead-stock")]
    [RequireMenu("MN0125")]
    public async Task<IActionResult> GetDeadStock(
        [FromQuery] int days = 30,
        [FromQuery] string? divisi = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? format = null)
    {
        var key = $"dead-stock|{Math.Abs(days)}|{divisi?.Trim()}";
        var ds = await _reports.GetCachedOrComputeAsync(key, page <= 1 || IsCsv(format), () => _reports.GetDeadStockReportAsync(days, divisi));
        return RespondReport(ds, page, limit, format, $"dead_stock_{Math.Abs(days)}h.csv");
    }

    [HttpGet("reports/stock-valuation")]
    [RequireMenu("MN0129")]
    public async Task<IActionResult> GetStockValuation(
        [FromQuery] string? divisi = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? format = null)
    {
        var key = $"stock-valuation|{divisi?.Trim()}";
        var ds = await _reports.GetCachedOrComputeAsync(key, page <= 1 || IsCsv(format), () => _reports.GetStockValuationReportAsync(divisi));
        return RespondReport(ds, page, limit, format, "nilai_persediaan.csv");
    }

    [HttpGet("reports/returns/sales")]
    [RequireMenu("MN0095")]
    public async Task<IActionResult> GetSalesReturns([FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var dFrom = (from ?? DateTime.Today.AddDays(-30)).Date;
        var dTo = (to ?? DateTime.Today).Date;
        var rows = await conn.QueryAsync("""
            SELECT FIRST 200
                TRIM(NOTRANS) AS NOTRANS,
                TGL_TRANS,
                TRIM(NOREF) AS NOREF,
                TRIM(NAMA_PELANGGAN) AS NAMA_PELANGGAN,
                COALESCE(TOTAL_TRANS, JML_BAYAR, 0) AS TOTAL_TRANS
            FROM TRANS_JUAL
            WHERE UPPER(TRIM(KODE)) = 'TR'
              AND TGL_TRANS >= @From AND TGL_TRANS < @ToNext
            ORDER BY TGL_TRANS DESC, NOTRANS DESC
            """, new { From = dFrom, ToNext = dTo.AddDays(1) });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpGet("reports/returns/purchases")]
    [RequireMenu("MN0110")]
    public async Task<IActionResult> GetPurchaseReturns([FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var dFrom = (from ?? DateTime.Today.AddDays(-30)).Date;
        var dTo = (to ?? DateTime.Today).Date;
        var rows = await conn.QueryAsync("""
            SELECT FIRST 200
                TRIM(NOTRANS) AS NOTRANS,
                TGL_TRANS,
                TRIM(NOREF) AS NOREF,
                TRIM(NAMA_PEMASOK) AS NAMA_PEMASOK,
                COALESCE(JML_BAYAR, 0) AS TOTAL_TRANS
            FROM TRANS_BELI
            WHERE UPPER(TRIM(KODE)) = 'PR'
              AND TGL_TRANS BETWEEN @From AND @To
            ORDER BY TGL_TRANS DESC, NOTRANS DESC
            """, new { From = dFrom, To = dTo });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    // ==================== ADMINISTRATOR (MN0145–MN0152) ====================
    [HttpGet("admin/users")]
    [RequireMenu("MN0146")]
    public async Task<IActionResult> GetUsers()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("SELECT TRIM(KODE_KARYAWAN) AS KODE_KARYAWAN, TRIM(USR_ID) AS USR_ID, TRIM(NAMA_KARYAWAN) AS NAMA_KARYAWAN, TRIM(USR_LEVEL) AS USR_LEVEL, AKTIF FROM USR_DATA")));
    }

    [HttpPost("admin/users")]
    [RequireMenu("MN0146")]
    public async Task<IActionResult> UpsertUser([FromBody] UserCreateUpdateRequest req)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            UPDATE OR INSERT INTO USR_DATA (KODE_KARYAWAN, USR_ID, NAMA_KARYAWAN, PSW, USR_LEVEL, AKTIF)
            VALUES (@Kd, @Id, @Nm, 'API_MANAGED_USER_0000000000000', @Lvl, @Aktif)
            MATCHING (KODE_KARYAWAN, USR_ID)
            """, new { Kd = req.KodeKaryawan.Trim(), Id = req.UsrId.Trim(), Nm = req.NamaKaryawan.Trim(), Lvl = req.UsrLevel.Trim(), req.Aktif });

        if (!string.IsNullOrWhiteSpace(req.ApiPassword))
            await _auth.SetApiPasswordAsync(req.UsrId, req.ApiPassword);

        return Ok(ApiResponse<object>.Ok(new { req.UsrId, Saved = true }));
    }

    [HttpDelete("admin/users/{usrId}")]
    [RequireMenu("MN0146")]
    public async Task<IActionResult> DeactivateUser(string usrId)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("UPDATE USR_DATA SET AKTIF = 0 WHERE UPPER(TRIM(USR_ID)) = UPPER(@U)", new { U = usrId.Trim() });
        return Ok(ApiResponse<object>.Ok(new { UsrId = usrId.Trim(), SoftDeleted = true }));
    }

    [HttpGet("admin/users/{usrId}/menus")]
    [RequireMenu("MN0146")]
    public async Task<IActionResult> GetUserMenusAdmin(string usrId)
    {
        var menus = await _auth.GetUserMenusAsync(usrId, "Kasir");
        return Ok(ApiResponse<object>.Ok(menus));
    }

    [HttpPut("admin/users/{usrId}/menus")]
    [RequireMenu("MN0146")]
    public async Task<IActionResult> SetUserMenus(string usrId, [FromBody] List<UserMenuPermissionItem> items)
    {
        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            foreach (var it in items)
            {
                await conn.ExecuteAsync("""
                    UPDATE OR INSERT INTO USR_MENU (USR_ID, IDMENU, TAMPIL)
                    VALUES (@U, @M, @T)
                    MATCHING (USR_ID, IDMENU)
                    """, new { U = usrId.Trim(), M = it.IdMenu.Trim(), T = it.Tampil }, tx);
            }
        });
        return Ok(ApiResponse<object>.Ok(new { UsrId = usrId.Trim(), UpdatedCount = items.Count }));
    }

    [HttpPut("admin/settings")]
    [RequireMenu("MN0147")]
    public async Task<IActionResult> UpdateSettings([FromBody] Dictionary<string, string?> body)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        if (body.TryGetValue("namaPerusahaan", out var np))
            await conn.ExecuteAsync("UPDATE SETING SET NAMA_PERUSAHAAN = @V", new { V = np });
        if (body.TryGetValue("alamat", out var alm))
            await conn.ExecuteAsync("UPDATE SETING SET ALAMAT = @V", new { V = alm });
        if (body.TryGetValue("telp", out var tlp))
            await conn.ExecuteAsync("UPDATE SETING SET TELP = @V", new { V = tlp });
        if (body.TryGetValue("updateHrgJual", out var uhj) && int.TryParse(uhj, out var iuhj))
            await conn.ExecuteAsync("UPDATE SETING SET UPDATE_HRGJUAL = @V", new { V = iuhj });
        return Ok(ApiResponse<object>.Ok(new { Updated = true }));
    }

    [HttpGet("admin/logs")]
    [RequireMenu("MN0150")]
    public async Task<IActionResult> GetUserLogs([FromQuery] string? q = null, [FromQuery] int page = 1, [FromQuery] int limit = 25)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        limit = Math.Clamp(limit, 1, 200);
        page = Math.Max(1, page);
        int skip = (page - 1) * limit;
        var where = "(@Q IS NULL OR UPPER(IDUSER) CONTAINING UPPER(@Q) OR UPPER(ACTIVITY) CONTAINING UPPER(@Q) OR UPPER(NOREF) CONTAINING UPPER(@Q))";
        var param = new { Q = string.IsNullOrWhiteSpace(q) ? null : q.Trim() };
        int total = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM USR_LOG WHERE {where}", param);
        var rows = await conn.QueryAsync($"SELECT FIRST {limit} SKIP {skip} * FROM USR_LOG WHERE {where} ORDER BY IDLOG DESC", param);
        return Ok(ApiResponse<object>.Ok(rows, PagedMeta.Create(total, page, limit)));
    }

    [HttpPost("admin/close-period")]
    [RequireMenu("MN0149")]
    public async Task<IActionResult> ClosePeriod([FromQuery] string kodePeriode)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        await _inv.ClosePeriodAsync(kodePeriode, kdKar);
        return Ok(ApiResponse<object>.Ok(new { KodePeriode = kodePeriode, Closed = true }));
    }

    [HttpPost("admin/recalc-kartu-stok")]
    [RequireMenu("MN0148")]
    public async Task<IActionResult> RecalcKartuStok()
    {
        await _inv.RecalculateKartuStokAsync();
        return Ok(ApiResponse<object>.Ok(new { Recalculated = true }));
    }

    [HttpGet("admin/backups")]
    [RequireMenu("MN0009")]
    public IActionResult ListBackups()
    {
        string dir = Directory.Exists(_db.Settings.BackUpDataLoc)
            ? _db.Settings.BackUpDataLoc
            : Path.Combine(AppContext.BaseDirectory, "_backup");
        if (!Directory.Exists(dir)) return Ok(ApiResponse<object>.Ok(Array.Empty<object>()));

        var files = Directory.GetFiles(dir, "*.fdk")
            .Select(f => new FileInfo(f))
            .OrderByDescending(fi => fi.CreationTime)
            .Select(fi => new { fi.Name, fi.Length, fi.CreationTime });
        return Ok(ApiResponse<object>.Ok(files));
    }

    [HttpPost("admin/backup")]
    [RequireMenu("MN0009")]
    public async Task<IActionResult> BackupDatabase()
    {
        string gbak = Path.Combine(_db.Settings.ServerFirebird, "bin", "gbak.exe");
        if (!System.IO.File.Exists(gbak))
            gbak = @"C:\Program Files (x86)\Firebird\Firebird_2_5\bin\gbak.exe";
        if (!System.IO.File.Exists(gbak))
            return StatusCode(500, ApiResponse<object>.Fail("gbak.exe tidak ditemukan."));

        string dir = Directory.Exists(_db.Settings.BackUpDataLoc)
            ? _db.Settings.BackUpDataLoc
            : Path.Combine(AppContext.BaseDirectory, "_backup");
        Directory.CreateDirectory(dir);
        string fileName = $"BACKUP_{DateTime.Now:yyyyMMdd_HHmmss}.fdk";
        string outPath = Path.Combine(dir, fileName);

        var psi = new ProcessStartInfo(gbak, $"-b -user {_db.Settings.UserId} -password {_db.Settings.Password} \"{_db.Settings.ComputerName}:{_db.Settings.DatabaseLoc}\" \"{outPath}\"")
        {
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        string err = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        if (proc.ExitCode != 0)
            return StatusCode(500, ApiResponse<object>.Fail($"gbak gagal ({proc.ExitCode}): {err}"));

        return Ok(ApiResponse<object>.Ok(new { FileName = fileName, Bytes = new FileInfo(outPath).Length }));
    }

    private IActionResult RespondReport(ReportDataset dataset, int page, int limit, string? format, string csvFileName)
    {
        if (IsCsv(format))
            return CsvFile(dataset.Rows, csvFileName);

        int safePage = Math.Max(1, page);
        int safeLimit = Math.Clamp(limit, 1, 5000);
        int skip = (safePage - 1) * safeLimit;
        var pageRows = skip >= dataset.Rows.Count ? [] : dataset.Rows.Skip(skip).Take(safeLimit).ToList();
        int cumulative = Math.Min(dataset.Rows.Count, skip + pageRows.Count);
        return Ok(ApiResponse<object>.Ok(pageRows, dataset.Meta.CreatePageMeta(safePage, safeLimit, cumulative)));
    }

    private FileContentResult CsvFile(IReadOnlyList<Dictionary<string, object?>> rows, string fileName)
    {
        var sb = new StringBuilder();
        if (rows.Count > 0)
        {
            var keys = rows[0].Keys.ToList();
            sb.AppendLine(string.Join(",", keys.Select(CsvEscape)));
            foreach (var r in rows)
            {
                sb.AppendLine(string.Join(",", keys.Select(k =>
                    CsvEscape(r.TryGetValue(k, out var val) ? val : null))));
            }
        }
        else
        {
            sb.AppendLine("INFO");
            sb.AppendLine("\"Tidak ada data untuk filter terpilih\"");
        }

        var preamble = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var bytes = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, bytes, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, bytes, preamble.Length, body.Length);
        return File(bytes, "text/csv; charset=utf-8", fileName);
    }

    private static string CsvEscape(object? value)
    {
        if (value is null) return "\"\"";
        var s = value switch
        {
            decimal d => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
            double db => db.ToString(System.Globalization.CultureInfo.InvariantCulture),
            DateTime dt => dt.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty
        };
        return $"\"{s.Replace("\"", "\"\"")}\"";
    }
}
