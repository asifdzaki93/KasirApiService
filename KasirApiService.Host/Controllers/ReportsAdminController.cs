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

    [HttpGet("reports/posisi-stok")]
    [RequireMenu("MN0126")]
    public async Task<IActionResult> GetPosisiStok([FromQuery] string? divisi = null, [FromQuery] string? format = null)
    {
        var rows = (await _reports.GetPosisiStokAsync(divisi)).ToList();
        if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
            return CsvFile(rows, "posisi_stok.csv");
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpGet("reports/profit-loss")]
    [RequireMenu("MN0139")]
    public async Task<IActionResult> GetProfitLoss([FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null, [FromQuery] string? format = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var rows = (await conn.QueryAsync("""
            SELECT TGL_TRANS,
                   COUNT(DISTINCT NOTRANS) AS JML_TRANSAKSI,
                   COALESCE(SUM(SUBTOTAL_BELI), 0) AS TOTAL_HPP,
                   COALESCE(SUM(SUBTOTAL_JUAL), 0) AS TOTAL_PENJUALAN,
                   COALESCE(SUM(LR), 0) AS LABA_RUGI
            FROM VIEW_JUAL_DETIL
            WHERE TGL_TRANS BETWEEN @From AND @To
            GROUP BY TGL_TRANS
            ORDER BY TGL_TRANS DESC
            """, new { From = (from ?? DateTime.Today.AddDays(-30)).Date, To = (to ?? DateTime.Today).Date })).ToList();

        if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
            return CsvFile(rows, "laba_rugi.csv");
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpGet("reports/sales-by-hour")]
    [RequireMenu("MN0086")]
    public async Task<IActionResult> GetSalesByHour([FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var rows = await conn.QueryAsync("""
            SELECT EXTRACT(HOUR FROM JAM_TRANS) AS JAM,
                   COUNT(*) AS JML_TRANSAKSI,
                   COALESCE(SUM(TOTAL_TRANS), 0) AS TOTAL_OMZET
            FROM TRANS_JUAL
            WHERE TGL_TRANS BETWEEN @From AND @To
            GROUP BY EXTRACT(HOUR FROM JAM_TRANS)
            ORDER BY JAM
            """, new { From = (from ?? DateTime.Today).Date, To = (to ?? DateTime.Today).Date });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpGet("reports/sales-by-division")]
    [RequireMenu("MN0085")]
    public async Task<IActionResult> GetSalesByDivision([FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var itemTotals = (await conn.QueryAsync<(string KODE_BARANG, decimal TOTAL)>("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG, COALESCE(SUM(SUBTOTAL_JUAL), 0) AS TOTAL
            FROM VIEW_JUAL_DETIL
            WHERE TGL_TRANS BETWEEN @From AND @To
            GROUP BY 1
            """, new { From = (from ?? DateTime.Today.AddDays(-30)).Date, To = (to ?? DateTime.Today).Date })).ToList();

        var itemDivMap = (await conn.QueryAsync<(string KODE_BARANG, string DIVISI)>("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG, COALESCE(TRIM(DIVISI), '-') AS DIVISI
            FROM BARANG
            """)).ToDictionary(x => x.KODE_BARANG, x => x.DIVISI, StringComparer.OrdinalIgnoreCase);

        var divNameMap = (await conn.QueryAsync<(string KODE_DIVISI, string NAMA_DIVISI)>("""
            SELECT TRIM(KODE_DIVISI) AS KODE_DIVISI, TRIM(NAMA_DIVISI) AS NAMA_DIVISI
            FROM DIVISI
            """)).ToDictionary(x => x.KODE_DIVISI, x => x.NAMA_DIVISI, StringComparer.OrdinalIgnoreCase);

        var grouped = itemTotals
            .GroupBy(x => itemDivMap.TryGetValue(x.KODE_BARANG ?? "", out var d) ? d : "-")
            .Select(g => new
            {
                KODE_DIVISI = g.Key,
                NAMA_DIVISI = divNameMap.TryGetValue(g.Key, out var nm) ? nm : g.Key,
                TOTAL = g.Sum(x => x.TOTAL)
            })
            .OrderByDescending(x => x.TOTAL)
            .ToList();

        return Ok(ApiResponse<object>.Ok(grouped));
    }

    [HttpGet("reports/sales-by-payment")]
    [RequireMenu("MN0090")]
    public async Task<IActionResult> GetSalesByPayment([FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var rows = await conn.QueryAsync("""
            SELECT CARA_BAYAR, COUNT(*) AS JML_TRANSAKSI, COALESCE(SUM(TOTAL_TRANS), 0) AS TOTAL
            FROM TRANS_JUAL
            WHERE TGL_TRANS BETWEEN @From AND @To
            GROUP BY CARA_BAYAR
            """, new { From = (from ?? DateTime.Today.AddDays(-30)).Date, To = (to ?? DateTime.Today).Date });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpGet("reports/sales-by-card")]
    [RequireMenu("MN0091")]
    public async Task<IActionResult> GetSalesByCard([FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var rows = await conn.QueryAsync("""
            SELECT * FROM VIEW_CARA_BAYAR
            WHERE TGL_TRANS BETWEEN @From AND @To
            ORDER BY TGL_TRANS DESC
            """, new { From = (from ?? DateTime.Today.AddDays(-30)).Date, To = (to ?? DateTime.Today).Date });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpGet("reports/top-items")]
    [RequireMenu("MN0123")]
    public async Task<IActionResult> GetTopItems([FromQuery] int limit = 20)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync($"SELECT FIRST {Math.Clamp(limit, 1, 100)} * FROM VIEW_JML_JUAL ORDER BY JMLJUAL DESC")));
    }

    [HttpGet("reports/top-revenue")]
    [RequireMenu("MN0124")]
    public async Task<IActionResult> GetTopRevenue([FromQuery] int limit = 20)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync($"SELECT FIRST {Math.Clamp(limit, 1, 100)} * FROM VIEW_JML_OMZET ORDER BY JML_OMZET DESC")));
    }

    [HttpGet("reports/low-stock")]
    [RequireMenu("MN0121")]
    public async Task<IActionResult> GetLowStock()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(NAMA_BARANG) AS NAMA_BARANG,
                   COALESCE(STOK_MIN, 0) AS STOK_MIN, COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR
            FROM BARANG
            WHERE AKTIF = 1 AND COALESCE(STOK_AKHIR, 0) <= COALESCE(STOK_MIN, 0)
            ORDER BY STOK_AKHIR ASC
            """)));
    }

    [HttpGet("reports/over-stock")]
    [RequireMenu("MN0120")]
    public async Task<IActionResult> GetOverStock()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(NAMA_BARANG) AS NAMA_BARANG,
                   COALESCE(STOK_MAKS, 0) AS STOK_MAKS, COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR
            FROM BARANG
            WHERE AKTIF = 1 AND COALESCE(STOK_MAKS, 0) > 0 AND COALESCE(STOK_AKHIR, 0) > COALESCE(STOK_MAKS, 0)
            ORDER BY STOK_AKHIR DESC
            """)));
    }

    [HttpGet("reports/zero-stock")]
    [RequireMenu("MN0122")]
    public async Task<IActionResult> GetZeroStock()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(NAMA_BARANG) AS NAMA_BARANG, COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR
            FROM BARANG WHERE AKTIF = 1 AND COALESCE(STOK_AKHIR, 0) <= 0 ORDER BY NAMA_BARANG
            """)));
    }

    [HttpGet("reports/dead-stock")]
    [RequireMenu("MN0125")]
    public async Task<IActionResult> GetDeadStock([FromQuery] int days = 30)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var cutoff = DateTime.Today.AddDays(-Math.Abs(days));
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(NAMA_BARANG) AS NAMA_BARANG,
                   COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR, TGL_JUAL_AKHIR
            FROM BARANG
            WHERE AKTIF = 1 AND COALESCE(STOK_AKHIR, 0) > 0
              AND (TGL_JUAL_AKHIR IS NULL OR TGL_JUAL_AKHIR < @Cutoff)
            ORDER BY NAMA_BARANG
            """, new { Cutoff = cutoff })));
    }

    [HttpGet("reports/stock-valuation")]
    [RequireMenu("MN0129")]
    public async Task<IActionResult> GetStockValuation()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(NAMA_BARANG) AS NAMA_BARANG,
                   COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR,
                   COALESCE(HRG_BELI, 0) AS HRG_BELI,
                   COALESCE(STOK_AKHIR, 0) * COALESCE(HRG_BELI, 0) AS NILAI_PERSEDIAAN
            FROM BARANG
            WHERE AKTIF = 1 AND COALESCE(STOK_AKHIR, 0) > 0
            ORDER BY NILAI_PERSEDIAAN DESC
            """)));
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
                COALESCE(TOTAL_TRANS, 0) AS TOTAL_TRANS
            FROM TRANS_JUAL
            WHERE UPPER(TRIM(KODE)) = 'TR'
              AND TGL_TRANS BETWEEN @From AND @To
            ORDER BY TGL_TRANS DESC, NOTRANS DESC
            """, new { From = dFrom, To = dTo });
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

    private FileContentResult CsvFile(IEnumerable<dynamic> rows, string fileName)
    {
        var list = rows.ToList();
        var sb = new StringBuilder();
        if (list.Count > 0 && list[0] is IDictionary<string, object> first)
        {
            sb.AppendLine(string.Join(",", first.Keys));
            foreach (var r in list)
            {
                if (r is IDictionary<string, object> dict)
                    sb.AppendLine(string.Join(",", dict.Values.Select(v => $"\"{Convert.ToString(v)?.Replace("\"", "\"\"")}\"")));
            }
        }
        return File(Encoding.UTF8.GetBytes(sb.ToString()), "text/csv", fileName);
    }
}
