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
    private readonly ReportPdfService _pdf;
    private readonly InventoryPurchasingService _inv;
    private readonly AuthService _auth;
    private readonly MasterCatalogService _catalog;
    private readonly IFirebirdDbFactory _db;

    public ReportsAdminController(ReportService reports, ReportPdfService pdf, InventoryPurchasingService inv, AuthService auth, MasterCatalogService catalog, IFirebirdDbFactory db)
    {
        _reports = reports;
        _pdf = pdf;
        _inv = inv;
        _auth = auth;
        _catalog = catalog;
        _db = db;
    }

    // ==================== SYNC VERSIONS (LIGHTWEIGHT MOBILE SYNC) ====================
    [HttpGet("sync/versions")]
    [ProducesResponseType(typeof(ApiResponse<SyncVersionsResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSyncVersions()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var lookups = await _catalog.GetLookupsAsync(false);
        var brg = await conn.QueryFirstAsync<dynamic>("SELECT COUNT(*) AS CNT, COALESCE(SUM(COALESCE(STOK_AKHIR, 0)), 0) AS SUM_STOK, MAX(TGLUPDATE) AS MAX_UPD FROM BARANG");
        var pel = await conn.QueryFirstAsync<dynamic>("SELECT COUNT(*) AS CNT, COALESCE(MAX(PID), 0) AS MAX_ID, COALESCE(SUM(COALESCE(POIN, 0)), 0) AS SUM_POIN FROM PELANGGAN");
        var pem = await conn.QueryFirstAsync<dynamic>("SELECT COUNT(*) AS CNT, COALESCE(MAX(TRIM(KODE_PEMASOK)), '') AS MAX_KD FROM PEMASOK");
        var kar = await conn.QueryFirstAsync<dynamic>("SELECT COUNT(*) AS CNT, COALESCE(MAX(TRIM(KODE_KARYAWAN)), '') AS MAX_KD FROM KARYAWAN");
        var jual = await conn.QueryFirstAsync<dynamic>("SELECT COUNT(*) AS CNT, COALESCE(MAX(TID), 0) AS MAX_ID FROM TRANS_JUAL");
        var beli = await conn.QueryFirstAsync<dynamic>("SELECT COUNT(*) AS CNT, COALESCE(MAX(TID), 0) AS MAX_ID, SUM(CASE WHEN COALESCE(STATUS_BELI, 0) = 0 THEN 1 ELSE 0 END) AS PO_CNT FROM TRANS_BELI");
        var kas = await conn.QueryFirstAsync<dynamic>("SELECT COUNT(*) AS CNT, COALESCE(MAX(TID), 0) AS MAX_ID FROM PETTY_CASH");

        string maxUpd = brg.MAX_UPD is null or DBNull ? "0" : Convert.ToDateTime(brg.MAX_UPD).ToString("yyyyMMdd");
        string catVer = lookups.CatalogTimestampUtc.Ticks.ToString();

        var resp = new SyncVersionsResponse(
            ServerTimeUtc: DateTime.UtcNow,
            Items: $"{brg.CNT}:{Convert.ToDecimal(brg.SUM_STOK):0.##}:{maxUpd}",
            Lookups: catVer,
            Enums: catVer,
            Customers: $"{pel.CNT}:{pel.MAX_ID}:{pel.SUM_POIN}",
            Suppliers: $"{pem.CNT}:{pem.MAX_KD}",
            Employees: $"{kar.CNT}:{kar.MAX_KD}",
            Sales: $"{jual.CNT}:{jual.MAX_ID}",
            Purchasing: $"{beli.CNT}:{beli.MAX_ID}:{beli.PO_CNT ?? 0}",
            Cash: $"{kas.CNT}:{kas.MAX_ID}");

        return Ok(ApiResponse<SyncVersionsResponse>.Ok(resp));
    }

    // ==================== LAPORAN & STATISTIK (MN0078–MN0144) ====================
    [HttpGet("reports/dashboard")]
    [ProducesResponseType(typeof(ApiResponse<DashboardSummaryDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetDashboard([FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null) =>
        Ok(ApiResponse<DashboardSummaryDto>.Ok(await _reports.GetDashboardSummaryAsync(from, to)));

    [HttpGet("reports/trends")]
    [ProducesResponseType(typeof(ApiResponse<TrendResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetTrends([FromQuery] string granularity = "daily", [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null) =>
        Ok(ApiResponse<TrendResponseDto>.Ok(await _reports.GetTrendsAsync(granularity, from, to)));

    [HttpGet("reports/sales-by-group")]
    [ProducesResponseType(typeof(ApiResponse<SalesByGroupResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSalesByGroup(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int limit = 50) =>
        Ok(ApiResponse<SalesByGroupResponseDto>.Ok(await _reports.GetSalesByGroupSummaryAsync(from, to, limit)));

    [HttpGet("reports/expiring")]
    public async Task<IActionResult> GetExpiring([FromQuery] int days = 30)
    {
        var catalog = HttpContext.RequestServices.GetRequiredService<MasterCatalogService>();
        var items = (await _reports.GetExpiringItemsAsync(days)).ToList();
        var imageMap = await catalog.GetItemImageMapAsync();
        var enriched = items.Select(it =>
        {
            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in it.GetType().GetProperties())
                dict[p.Name] = p.GetValue(it);
            var kode = dict.TryGetValue("KODE_BARANG", out var kv) ? Convert.ToString(kv)?.Trim() ?? string.Empty : string.Empty;
            dict["GAMBAR"] = !string.IsNullOrEmpty(kode) && imageMap.TryGetValue(kode, out var url) ? url : null;
            return dict;
        }).ToList();
        return Ok(ApiResponse<object>.Ok(enriched));
    }

    [HttpGet("reports/forecast")]
    public async Task<IActionResult> GetForecast([FromQuery] int lookbackDays = 30, [FromQuery] int leadTimeDays = 7) =>
        Ok(ApiResponse<object>.Ok(await _reports.GetReorderForecastAsync(lookbackDays, leadTimeDays)));

    [HttpGet("reports/reminders")]
    public async Task<IActionResult> GetReminders() =>
        Ok(ApiResponse<object>.Ok(await _reports.GetRemindersAsync()));

    // ==================== CETAK PDF (QuestPDF, A4 Portrait) ====================
    [HttpGet("reports/pdf/sales-detail")]
    [RequireMenu("MN0052")]
    public async Task<IActionResult> GetSalesDetailPdf(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] string? q = null,
        [FromQuery] bool download = false)
    {
        var printedBy = User.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Admin";
        var (bytes, fileName) = await _pdf.BuildSalesDetailPdfAsync(from, to, divisi, kelompok, q, printedBy);
        Response.Headers.ContentDisposition = $"{(download ? "attachment" : "inline")}; filename=\"{fileName}\"";
        return File(bytes, "application/pdf");
    }

    [HttpGet("reports/pdf/{reportKey}")]
    public async Task<IActionResult> GetReportPdf(
        string reportKey,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] string? q = null,
        [FromQuery] bool includeZeroSales = false,
        [FromQuery] int days = 30,
        [FromQuery] string? subMode = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false,
        [FromQuery] bool download = false)
    {
        var key = (reportKey ?? string.Empty).Trim().ToLowerInvariant();
        string? requiredMenu = ResolveReportMenuCode(key);
        if (requiredMenu is null)
            return NotFound(ApiResponse<object>.Fail($"Jenis laporan PDF '{reportKey}' tidak dikenal."));

        if (!await HasMenuPermissionAsync(requiredMenu))
            return StatusCode(StatusCodes.Status403Forbidden, ApiResponse<object>.Fail($"Akses ditolak untuk menu {requiredMenu}."));

        var printedBy = User.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Admin";
        if (key == "purchasing-summary" && !string.Equals(subMode, "by-supplier", StringComparison.OrdinalIgnoreCase))
        {
            var (pBytes, pFileName) = await _pdf.BuildPurchasingDetailPdfAsync(from, to, subMode, q, printedBy);
            Response.Headers.ContentDisposition = $"{(download ? "attachment" : "inline")}; filename=\"{pFileName}\"";
            return File(pBytes, "application/pdf");
        }
        if (key == "sales-detail")
        {
            var (sBytes, sFileName) = await _pdf.BuildSalesDetailPdfAsync(from, to, divisi, kelompok, q, printedBy);
            Response.Headers.ContentDisposition = $"{(download ? "attachment" : "inline")}; filename=\"{sFileName}\"";
            return File(sBytes, "application/pdf");
        }

        var dataset = await LoadReportDatasetForPdfAsync(key, from, to, divisi, kelompok, q, includeZeroSales, days, refresh, subMode);
        var orderedRows = string.IsNullOrWhiteSpace(sortBy)
            ? dataset.Rows
            : SortReportRows(dataset.Rows, key, sortBy, sortDir);

        var (bytes, fileName) = await _pdf.BuildGenericReportPdfAsync(key, dataset, orderedRows, printedBy);
        Response.Headers.ContentDisposition = $"{(download ? "attachment" : "inline")}; filename=\"{fileName}\"";
        return File(bytes, "application/pdf");
    }

    private static string? ResolveReportMenuCode(string key) => key switch
    {
        "posisi-stok" => "MN0126",
        "profit-loss" => "MN0139",
        "sales-by-hour" => "MN0086",
        "sales-by-division" => "MN0085",
        "sales-by-payment" => "MN0090",
        "sales-by-card" => "MN0091",
        "sales-by-product" => "MN0089",
        "top-items" => "MN0123",
        "top-revenue" => "MN0124",
        "low-stock" => "MN0121",
        "over-stock" => "MN0120",
        "zero-stock" => "MN0122",
        "dead-stock" => "MN0125",
        "stock-valuation" => "MN0129",
        "sales-by-group" => "MN0085",
        "salesman-commission" => "MN0100",
        "loyalty-redemptions" => "MN0103",
        "item-history" => "MN0127",
        "service-orders" => "MN0137",
        "expiring" => "MN0126",
        "forecast" => "MN0126",
        "consignment-sales" => "MN0036",
        "purchasing-summary" => "MN0057",
        "sales-detail" => "MN0052",
        _ => null
    };

    private async Task<bool> HasMenuPermissionAsync(string idMenu)
    {
        if (User.IsInRole("Administrator")) return true;
        var usrId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var tampil = await conn.ExecuteScalarAsync<int?>(
            "SELECT FIRST 1 TAMPIL FROM USR_MENU WHERE UPPER(TRIM(USR_ID)) = UPPER(@U) AND UPPER(TRIM(IDMENU)) = UPPER(@M)",
            new { U = usrId.Trim(), M = idMenu.Trim() });
        return tampil == 1;
    }

    private Task<ReportDataset> LoadReportDatasetForPdfAsync(
        string key,
        DateTime? from,
        DateTime? to,
        string? divisi,
        string? kelompok,
        string? q,
        bool includeZeroSales,
        int days,
        bool refresh,
        string? subMode = null) => key switch
    {
        "posisi-stok" => _reports.GetCachedOrComputeAsync($"posisi-stok|{divisi?.Trim()}|{kelompok?.Trim()}", refresh, () => _reports.GetPosisiStokReportAsync(divisi, kelompok)),
        "profit-loss" => string.Equals(subMode, "yearly", StringComparison.OrdinalIgnoreCase)
            ? _reports.GetProfitLossYearlyReportAsync(from, to, divisi, kelompok)
            : string.Equals(subMode, "monthly", StringComparison.OrdinalIgnoreCase)
                ? _reports.GetProfitLossMonthlyReportAsync(from, to, divisi, kelompok)
                : _reports.GetCachedOrComputeAsync($"profit-loss|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}|{divisi?.Trim()}|{kelompok?.Trim()}", refresh, () => _reports.GetProfitLossReportAsync(from, to, divisi, kelompok)),
        "sales-by-hour" => _reports.GetCachedOrComputeAsync($"sales-by-hour|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}", refresh, () => _reports.GetSalesByHourReportAsync(from, to)),
        "sales-by-division" => _reports.GetCachedOrComputeAsync($"sales-by-division|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}", refresh, () => _reports.GetSalesByDivisionReportAsync(from, to)),
        "sales-by-payment" => _reports.GetCachedOrComputeAsync($"sales-by-payment|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}", refresh, () => _reports.GetSalesByPaymentReportAsync(from, to)),
        "sales-by-card" => _reports.GetCachedOrComputeAsync($"sales-by-card|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}", refresh, () => _reports.GetSalesByCardReportAsync(from, to)),
        "sales-by-product" => _reports.GetCachedOrComputeAsync($"sales-by-product|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}|{divisi?.Trim()}|{kelompok?.Trim()}|{q?.Trim().ToUpperInvariant()}|{includeZeroSales}", refresh, () => _reports.GetSalesByProductReportAsync(from, to, divisi, kelompok, q, includeZeroSales, refresh)),
        "top-items" => _reports.GetCachedOrComputeAsync($"top-items|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}|{divisi?.Trim()}|{kelompok?.Trim()}", refresh, () => _reports.GetTopItemsReportAsync(from, to, divisi, kelompok)),
        "top-revenue" => _reports.GetCachedOrComputeAsync($"top-revenue|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}|{divisi?.Trim()}|{kelompok?.Trim()}", refresh, () => _reports.GetTopRevenueReportAsync(from, to, divisi, kelompok)),
        "low-stock" => _reports.GetCachedOrComputeAsync($"low-stock|{divisi?.Trim()}|{kelompok?.Trim()}", refresh, () => _reports.GetLowStockReportAsync(divisi, kelompok)),
        "over-stock" => _reports.GetCachedOrComputeAsync($"over-stock|{divisi?.Trim()}|{kelompok?.Trim()}", refresh, () => _reports.GetOverStockReportAsync(divisi, kelompok)),
        "zero-stock" => _reports.GetCachedOrComputeAsync($"zero-stock|{divisi?.Trim()}|{kelompok?.Trim()}", refresh, () => _reports.GetZeroStockReportAsync(divisi, kelompok)),
        "dead-stock" => _reports.GetCachedOrComputeAsync($"dead-stock|{Math.Abs(days)}|{divisi?.Trim()}|{kelompok?.Trim()}", refresh, () => _reports.GetDeadStockReportAsync(days, divisi, kelompok)),
        "stock-valuation" => _reports.GetCachedOrComputeAsync($"stock-valuation|{divisi?.Trim()}|{kelompok?.Trim()}", refresh, () => _reports.GetStockValuationReportAsync(divisi, kelompok)),
        "sales-by-group" => _reports.GetSalesByGroupDatasetAsync(from, to),
        "salesman-commission" => _reports.GetSalesmanCommissionDatasetAsync(from, to),
        "loyalty-redemptions" => _reports.GetLoyaltyRedemptionsDatasetAsync(from, to, q),
        "item-history" => _reports.GetItemHistoryDatasetAsync(from, to, q),
        "service-orders" => _reports.GetServiceOrdersDatasetAsync(from, to, q),
        "expiring" => _reports.GetExpiringDatasetAsync(days, divisi, kelompok, q),
        "forecast" => _reports.GetForecastDatasetAsync(days, 7, divisi, kelompok, q),
        "consignment-sales" => _reports.GetConsignmentSalesDatasetAsync(from, to, null, q),
        "purchasing-summary" => _reports.GetPurchasingAnalyticsDatasetAsync(from, to, subMode ?? "transactions", null, q),
        "sales-detail" => _reports.GetSalesTransactionsDatasetAsync(from, to, q),
        _ => throw new ArgumentException($"Unknown report key: {key}")
    };

    // ==================== STANDARDIZED ANALYTICS HUB ENDPOINTS (ReportSummaryMeta + CSV + Pagination) ====================
    [HttpGet("reports/analytics/profit-loss-monthly")]
    [RequireMenu("MN0139")]
    public async Task<IActionResult> GetAnalyticsProfitLossMonthly(
        [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null,
        [FromQuery] string? divisi = null, [FromQuery] string? kelompok = null,
        [FromQuery] int page = 1, [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null, [FromQuery] string? sortDir = null, [FromQuery] string? format = null) =>
        RespondReport(await _reports.GetProfitLossMonthlyReportAsync(from, to, divisi, kelompok), "profit-loss", page, limit, sortBy, sortDir, format, "laba_rugi_bulanan.csv");

    [HttpGet("reports/analytics/profit-loss-yearly")]
    [RequireMenu("MN0139")]
    public async Task<IActionResult> GetAnalyticsProfitLossYearly(
        [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null,
        [FromQuery] string? divisi = null, [FromQuery] string? kelompok = null,
        [FromQuery] int page = 1, [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null, [FromQuery] string? sortDir = null, [FromQuery] string? format = null) =>
        RespondReport(await _reports.GetProfitLossYearlyReportAsync(from, to, divisi, kelompok), "profit-loss", page, limit, sortBy, sortDir, format, "laba_rugi_tahunan.csv");

    [HttpGet("reports/analytics/sales-by-group")]
    [RequireMenu("MN0085")]
    public async Task<IActionResult> GetAnalyticsSalesByGroup(
        [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null,
        [FromQuery] int page = 1, [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null, [FromQuery] string? sortDir = null, [FromQuery] string? format = null) =>
        RespondReport(await _reports.GetSalesByGroupDatasetAsync(from, to), "sales-by-group", page, limit, sortBy, sortDir, format, "penjualan_per_kelompok.csv");

    [HttpGet("reports/analytics/sales-detail")]
    [RequireMenu("MN0052")]
    public async Task<IActionResult> GetAnalyticsSalesDetail(
        [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null, [FromQuery] string? q = null,
        [FromQuery] int page = 1, [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null, [FromQuery] string? sortDir = null, [FromQuery] string? format = null) =>
        RespondReport(await _reports.GetSalesTransactionsDatasetAsync(from, to, q), "sales-detail", page, limit, sortBy, sortDir, format, "detail_transaksi_penjualan.csv");

    [HttpGet("reports/analytics/purchasing")]
    [RequireMenu("MN0057")]
    public async Task<IActionResult> GetAnalyticsPurchasing(
        [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null,
        [FromQuery] string? subMode = "transactions", [FromQuery] string? supplier = null, [FromQuery] string? q = null,
        [FromQuery] int page = 1, [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null, [FromQuery] string? sortDir = null, [FromQuery] string? format = null)
    {
        var sortKey = string.Equals(subMode, "by-supplier", StringComparison.OrdinalIgnoreCase) ? "purchasing-by-supplier" : "purchasing-summary";
        return RespondReport(await _reports.GetPurchasingAnalyticsDatasetAsync(from, to, subMode, supplier, q), sortKey, page, limit, sortBy, sortDir, format, $"pembelian_{subMode}.csv");
    }

    [HttpGet("reports/analytics/consignment-sales")]
    [RequireMenu("MN0036")]
    public async Task<IActionResult> GetAnalyticsConsignmentSales(
        [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null,
        [FromQuery] string? supplier = null, [FromQuery] string? q = null,
        [FromQuery] int page = 1, [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null, [FromQuery] string? sortDir = null, [FromQuery] string? format = null) =>
        RespondReport(await _reports.GetConsignmentSalesDatasetAsync(from, to, supplier, q), "consignment-sales", page, limit, sortBy, sortDir, format, "konsinyasi.csv");

    [HttpGet("reports/analytics/salesman-commission")]
    [RequireMenu("MN0100")]
    public async Task<IActionResult> GetAnalyticsSalesmanCommission(
        [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null,
        [FromQuery] int page = 1, [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null, [FromQuery] string? sortDir = null, [FromQuery] string? format = null) =>
        RespondReport(await _reports.GetSalesmanCommissionDatasetAsync(from, to), "salesman-commission", page, limit, sortBy, sortDir, format, "komisi_salesman.csv");

    [HttpGet("reports/analytics/expiring")]
    [RequireMenu("MN0126")]
    public async Task<IActionResult> GetAnalyticsExpiring(
        [FromQuery] int days = 30, [FromQuery] string? divisi = null, [FromQuery] string? kelompok = null, [FromQuery] string? q = null,
        [FromQuery] int page = 1, [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null, [FromQuery] string? sortDir = null, [FromQuery] string? format = null) =>
        RespondReport(await _reports.GetExpiringDatasetAsync(days, divisi, kelompok, q), "expiring", page, limit, sortBy, sortDir, format, "akan_expired.csv");

    [HttpGet("reports/analytics/forecast")]
    [RequireMenu("MN0126")]
    public async Task<IActionResult> GetAnalyticsForecast(
        [FromQuery] int days = 30, [FromQuery] string? divisi = null, [FromQuery] string? kelompok = null, [FromQuery] string? q = null,
        [FromQuery] int page = 1, [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null, [FromQuery] string? sortDir = null, [FromQuery] string? format = null) =>
        RespondReport(await _reports.GetForecastDatasetAsync(days, 7, divisi, kelompok, q), "forecast", page, limit, sortBy, sortDir, format, "forecast_reorder.csv");

    private static bool IsCsv(string? format) =>
        string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase);

    [HttpGet("reports/posisi-stok")]
    [RequireMenu("MN0126")]
    public async Task<IActionResult> GetPosisiStok(
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false,
        [FromQuery] string? format = null)
    {
        var key = $"posisi-stok|{divisi?.Trim()}|{kelompok?.Trim()}";
        bool force = refresh || IsCsv(format) || (page <= 1 && string.IsNullOrWhiteSpace(sortBy));
        var ds = await _reports.GetCachedOrComputeAsync(key, force, () => _reports.GetPosisiStokReportAsync(divisi, kelompok));
        return RespondReport(ds, "posisi-stok", page, limit, sortBy, sortDir, format, "posisi_stok.csv");
    }

    [HttpGet("reports/profit-loss")]
    [RequireMenu("MN0139")]
    public async Task<IActionResult> GetProfitLoss(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false,
        [FromQuery] string? format = null)
    {
        var key = $"profit-loss|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}|{divisi?.Trim()}|{kelompok?.Trim()}";
        bool force = refresh || IsCsv(format) || (page <= 1 && string.IsNullOrWhiteSpace(sortBy));
        var ds = await _reports.GetCachedOrComputeAsync(key, force, () => _reports.GetProfitLossReportAsync(from, to, divisi, kelompok));
        return RespondReport(ds, "profit-loss", page, limit, sortBy, sortDir, format, "laba_rugi_harian.csv");
    }

    [HttpGet("reports/sales-by-hour")]
    [RequireMenu("MN0086")]
    public async Task<IActionResult> GetSalesByHour(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false,
        [FromQuery] string? format = null)
    {
        var key = $"sales-by-hour|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}";
        bool force = refresh || IsCsv(format) || (page <= 1 && string.IsNullOrWhiteSpace(sortBy));
        var ds = await _reports.GetCachedOrComputeAsync(key, force, () => _reports.GetSalesByHourReportAsync(from, to));
        return RespondReport(ds, "sales-by-hour", page, limit, sortBy, sortDir, format, "penjualan_per_jam.csv");
    }

    [HttpGet("reports/sales-by-division")]
    [RequireMenu("MN0085")]
    public async Task<IActionResult> GetSalesByDivision(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false,
        [FromQuery] string? format = null)
    {
        var key = $"sales-by-division|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}";
        bool force = refresh || IsCsv(format) || (page <= 1 && string.IsNullOrWhiteSpace(sortBy));
        var ds = await _reports.GetCachedOrComputeAsync(key, force, () => _reports.GetSalesByDivisionReportAsync(from, to));
        return RespondReport(ds, "sales-by-division", page, limit, sortBy, sortDir, format, "penjualan_per_divisi.csv");
    }

    [HttpGet("reports/sales-by-payment")]
    [RequireMenu("MN0090")]
    public async Task<IActionResult> GetSalesByPayment(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false,
        [FromQuery] string? format = null)
    {
        var key = $"sales-by-payment|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}";
        bool force = refresh || IsCsv(format) || (page <= 1 && string.IsNullOrWhiteSpace(sortBy));
        var ds = await _reports.GetCachedOrComputeAsync(key, force, () => _reports.GetSalesByPaymentReportAsync(from, to));
        return RespondReport(ds, "sales-by-payment", page, limit, sortBy, sortDir, format, "penjualan_per_cara_bayar.csv");
    }

    [HttpGet("reports/sales-by-card")]
    [RequireMenu("MN0091")]
    public async Task<IActionResult> GetSalesByCard(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false,
        [FromQuery] string? format = null)
    {
        var key = $"sales-by-card|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}";
        bool force = refresh || IsCsv(format) || (page <= 1 && string.IsNullOrWhiteSpace(sortBy));
        var ds = await _reports.GetCachedOrComputeAsync(key, force, () => _reports.GetSalesByCardReportAsync(from, to));
        return RespondReport(ds, "sales-by-card", page, limit, sortBy, sortDir, format, "penjualan_per_kartu.csv");
    }

    [HttpGet("reports/sales-by-product")]
    [RequireMenu("MN0089")]
    public async Task<IActionResult> GetSalesByProduct(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] string? q = null,
        [FromQuery] bool includeZeroSales = false,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false,
        [FromQuery] string? format = null)
    {
        var key = $"sales-by-product|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}|{divisi?.Trim()}|{kelompok?.Trim()}|{q?.Trim().ToUpperInvariant()}|{includeZeroSales}";
        bool force = refresh || IsCsv(format) || (page <= 1 && string.IsNullOrWhiteSpace(sortBy));
        var ds = await _reports.GetCachedOrComputeAsync(key, force, () => _reports.GetSalesByProductReportAsync(from, to, divisi, kelompok, q, includeZeroSales, refresh));
        return RespondReport(ds, "sales-by-product", page, limit, sortBy, sortDir, format, "penjualan_per_produk.csv");
    }

    [HttpGet("reports/sales-by-product/{kodeBarang}/transactions")]
    [RequireMenu("MN0089")]
    public async Task<IActionResult> GetSalesByProductTransactions(
        string kodeBarang,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int limit = 150)
    {
        try
        {
            var data = await _reports.GetSalesByProductTransactionsAsync(kodeBarang, from, to, limit);
            return Ok(ApiResponse<object>.Ok(data));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ApiResponse<object>.Fail(ex.Message));
        }
    }

    [HttpGet("reports/top-items")]
    [RequireMenu("MN0123")]
    public async Task<IActionResult> GetTopItems(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false,
        [FromQuery] string? format = null)
    {
        var key = $"top-items|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}|{divisi?.Trim()}|{kelompok?.Trim()}";
        bool force = refresh || IsCsv(format) || (page <= 1 && string.IsNullOrWhiteSpace(sortBy));
        var ds = await _reports.GetCachedOrComputeAsync(key, force, () => _reports.GetTopItemsReportAsync(from, to, divisi, kelompok));
        return RespondReport(ds, "top-items", page, limit, sortBy, sortDir, format, "barang_terlaris_qty.csv");
    }

    [HttpGet("reports/top-revenue")]
    [RequireMenu("MN0124")]
    public async Task<IActionResult> GetTopRevenue(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false,
        [FromQuery] string? format = null)
    {
        var key = $"top-revenue|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}|{divisi?.Trim()}|{kelompok?.Trim()}";
        bool force = refresh || IsCsv(format) || (page <= 1 && string.IsNullOrWhiteSpace(sortBy));
        var ds = await _reports.GetCachedOrComputeAsync(key, force, () => _reports.GetTopRevenueReportAsync(from, to, divisi, kelompok));
        return RespondReport(ds, "top-revenue", page, limit, sortBy, sortDir, format, "barang_omzet_tertinggi.csv");
    }

    [HttpGet("reports/low-stock")]
    [RequireMenu("MN0121")]
    public async Task<IActionResult> GetLowStock(
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false,
        [FromQuery] string? format = null)
    {
        var key = $"low-stock|{divisi?.Trim()}|{kelompok?.Trim()}";
        bool force = refresh || IsCsv(format) || (page <= 1 && string.IsNullOrWhiteSpace(sortBy));
        var ds = await _reports.GetCachedOrComputeAsync(key, force, () => _reports.GetLowStockReportAsync(divisi, kelompok));
        return RespondReport(ds, "low-stock", page, limit, sortBy, sortDir, format, "stok_minimum.csv");
    }

    [HttpGet("reports/over-stock")]
    [RequireMenu("MN0120")]
    public async Task<IActionResult> GetOverStock(
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false,
        [FromQuery] string? format = null)
    {
        var key = $"over-stock|{divisi?.Trim()}|{kelompok?.Trim()}";
        bool force = refresh || IsCsv(format) || (page <= 1 && string.IsNullOrWhiteSpace(sortBy));
        var ds = await _reports.GetCachedOrComputeAsync(key, force, () => _reports.GetOverStockReportAsync(divisi, kelompok));
        return RespondReport(ds, "over-stock", page, limit, sortBy, sortDir, format, "over_stok.csv");
    }

    [HttpGet("reports/zero-stock")]
    [RequireMenu("MN0122")]
    public async Task<IActionResult> GetZeroStock(
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false,
        [FromQuery] string? format = null)
    {
        var key = $"zero-stock|{divisi?.Trim()}|{kelompok?.Trim()}";
        bool force = refresh || IsCsv(format) || (page <= 1 && string.IsNullOrWhiteSpace(sortBy));
        var ds = await _reports.GetCachedOrComputeAsync(key, force, () => _reports.GetZeroStockReportAsync(divisi, kelompok));
        return RespondReport(ds, "zero-stock", page, limit, sortBy, sortDir, format, "stok_kosong.csv");
    }

    [HttpGet("reports/dead-stock")]
    [RequireMenu("MN0125")]
    public async Task<IActionResult> GetDeadStock(
        [FromQuery] int days = 30,
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false,
        [FromQuery] string? format = null)
    {
        var key = $"dead-stock|{Math.Abs(days)}|{divisi?.Trim()}|{kelompok?.Trim()}";
        bool force = refresh || IsCsv(format) || (page <= 1 && string.IsNullOrWhiteSpace(sortBy));
        var ds = await _reports.GetCachedOrComputeAsync(key, force, () => _reports.GetDeadStockReportAsync(days, divisi, kelompok));
        return RespondReport(ds, "dead-stock", page, limit, sortBy, sortDir, format, $"dead_stock_{Math.Abs(days)}h.csv");
    }

    [HttpGet("reports/stock-valuation")]
    [RequireMenu("MN0129")]
    public async Task<IActionResult> GetStockValuation(
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 50,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false,
        [FromQuery] string? format = null)
    {
        var key = $"stock-valuation|{divisi?.Trim()}|{kelompok?.Trim()}";
        bool force = refresh || IsCsv(format) || (page <= 1 && string.IsNullOrWhiteSpace(sortBy));
        var ds = await _reports.GetCachedOrComputeAsync(key, force, () => _reports.GetStockValuationReportAsync(divisi, kelompok));
        return RespondReport(ds, "stock-valuation", page, limit, sortBy, sortDir, format, "nilai_persediaan.csv");
    }

    [HttpGet("reports/returns/sales")]
    [RequireMenu("MN0095")]
    public async Task<IActionResult> GetSalesReturns([FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var dFrom = (from ?? DateTime.Today.AddDays(-30)).Date;
        var dTo = (to ?? DateTime.Today).Date;
        var rows = (await conn.QueryAsync<dynamic>("""
            SELECT FIRST 200
                TRIM(NOTRANS) AS NOTRANS,
                TGL_TRANS,
                TRIM(COALESCE(NOREF, '')) AS NOREF,
                TRIM(COALESCE(KODE_PELANGGAN, '')) AS KODE_PELANGGAN,
                TRIM(COALESCE(NAMA_PELANGGAN, '')) AS NAMA_PELANGGAN,
                TRIM(COALESCE(CARA_BAYAR, 'Tunai')) AS CARA_BAYAR,
                COALESCE(TOTAL_TRANS, JML_BAYAR, 0) AS TOTAL_TRANS
            FROM TRANS_JUAL
            WHERE (UPPER(TRIM(COALESCE(KODE, ''))) = 'TR' OR UPPER(TRIM(NOTRANS)) STARTING WITH 'TR')
              AND TGL_TRANS >= @From AND TGL_TRANS < @ToNext
            ORDER BY TGL_TRANS DESC, NOTRANS DESC
            """, new { From = dFrom, ToNext = dTo.AddDays(1) })).ToList();

        var result = new List<Dictionary<string, object?>>(rows.Count);
        foreach (var r in rows)
        {
            string no = (string)r.NOTRANS;
            var items = (await conn.QueryAsync(
                "SELECT TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(NAMA_BARANG) AS NAMA_BARANG, TRIM(SATUAN) AS SATUAN, COALESCE(QTY, 0) AS QTY, COALESCE(HRG_JUAL, 0) AS HRG_JUAL, COALESCE(SUBTOTAL, 0) AS SUBTOTAL FROM TRANS_JUAL_DETIL WHERE TRIM(NOTRANS) = @N ORDER BY URUTAN",
                new { N = no })).ToList();

            result.Add(new Dictionary<string, object?>
            {
                ["NOTRANS"] = no,
                ["TGL_TRANS"] = r.TGL_TRANS,
                ["NOREF"] = (string)r.NOREF,
                ["KODE_PELANGGAN"] = (string)r.KODE_PELANGGAN,
                ["NAMA_PELANGGAN"] = (string)r.NAMA_PELANGGAN,
                ["CARA_BAYAR"] = (string)r.CARA_BAYAR,
                ["TOTAL_TRANS"] = Convert.ToDecimal(r.TOTAL_TRANS),
                ["metodeRefund"] = (string)r.CARA_BAYAR,
                ["status"] = "Selesai",
                ["items"] = items
            });
        }
        return Ok(ApiResponse<object>.Ok(result));
    }

    [HttpGet("reports/returns/purchases")]
    [RequireMenu("MN0110")]
    public async Task<IActionResult> GetPurchaseReturns([FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var dFrom = (from ?? DateTime.Today.AddDays(-30)).Date;
        var dTo = (to ?? DateTime.Today).Date;
        var rows = (await conn.QueryAsync<dynamic>("""
            SELECT FIRST 200
                TRIM(NOTRANS) AS NOTRANS,
                TGL_TRANS,
                TRIM(COALESCE(NOREF, '')) AS NOREF,
                TRIM(COALESCE(KODE_PEMASOK, '')) AS KODE_PEMASOK,
                TRIM(COALESCE(NAMA_PEMASOK, '')) AS NAMA_PEMASOK,
                TRIM(COALESCE(CARA_BAYAR, 'Tunai')) AS CARA_BAYAR,
                TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN,
                COALESCE(JML_BAYAR, 0) AS TOTAL_TRANS
            FROM TRANS_BELI
            WHERE (UPPER(TRIM(COALESCE(KODE, ''))) = 'PR' OR UPPER(TRIM(NOTRANS)) STARTING WITH 'PR')
              AND TGL_TRANS >= @From AND TGL_TRANS < @ToNext
            ORDER BY TGL_TRANS DESC, NOTRANS DESC
            """, new { From = dFrom, ToNext = dTo.AddDays(1) })).ToList();

        var result = new List<Dictionary<string, object?>>(rows.Count);
        foreach (var r in rows)
        {
            string no = (string)r.NOTRANS;
            var items = (await conn.QueryAsync(
                "SELECT TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(NAMA_BARANG) AS NAMA_BARANG, TRIM(SATUAN) AS SATUAN, COALESCE(QTY, 0) AS QTY, COALESCE(HRG_BELI, 0) AS HRG_BELI, COALESCE(SUBTOTAL, 0) AS SUBTOTAL FROM TRANS_BELI_DETIL WHERE TRIM(NOTRANS) = @N ORDER BY URUTAN",
                new { N = no })).ToList();

            result.Add(new Dictionary<string, object?>
            {
                ["NOTRANS"] = no,
                ["TGL_TRANS"] = r.TGL_TRANS,
                ["NOREF"] = (string)r.NOREF,
                ["KODE_PEMASOK"] = (string)r.KODE_PEMASOK,
                ["NAMA_PEMASOK"] = (string)r.NAMA_PEMASOK,
                ["CARA_BAYAR"] = (string)r.CARA_BAYAR,
                ["KETERANGAN"] = (string)r.KETERANGAN,
                ["TOTAL_TRANS"] = Convert.ToDecimal(r.TOTAL_TRANS),
                ["metodePenyelesaian"] = (string)r.CARA_BAYAR,
                ["status"] = "Selesai",
                ["items"] = items
            });
        }
        return Ok(ApiResponse<object>.Ok(result));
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
        var usrId = req.UsrId.Trim();
        var kdKar = string.IsNullOrWhiteSpace(req.KodeKaryawan) ? usrId : req.KodeKaryawan.Trim();
        var nama = req.NamaKaryawan.Trim();
        var level = string.IsNullOrWhiteSpace(req.UsrLevel) ? "Kasir" : req.UsrLevel.Trim();
        var actor = User.Identity?.Name ?? "API";
        if (string.IsNullOrWhiteSpace(usrId))
            return BadRequest(ApiResponse<object>.Fail("ID User wajib diisi."));

        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var exists = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM USR_DATA WHERE UPPER(TRIM(USR_ID)) = UPPER(@Id)",
                new { Id = usrId }, tx);

            if (exists > 0)
            {
                await conn.ExecuteAsync("""
                    UPDATE USR_DATA
                    SET KODE_KARYAWAN = @Kd,
                        NAMA_KARYAWAN = @Nm,
                        USR_LEVEL = @Lvl,
                        AKTIF = @Aktif,
                        TGLUPDATE = CURRENT_DATE,
                        JAMUPDATE = CURRENT_TIME
                    WHERE UPPER(TRIM(USR_ID)) = UPPER(@Id)
                    """, new { Kd = kdKar, Id = usrId, Nm = nama, Lvl = level, Aktif = req.Aktif != 0 ? 1 : 0 }, tx);
            }
            else
            {
                await conn.ExecuteAsync("""
                    INSERT INTO USR_DATA (KODE_KARYAWAN, USR_ID, NAMA_KARYAWAN, PSW, USR_LEVEL, AKTIF, TGLUPDATE, JAMUPDATE)
                    VALUES (@Kd, @Id, @Nm, 'API_MANAGED_USER_0000000000000', @Lvl, @Aktif, CURRENT_DATE, CURRENT_TIME)
                    """, new { Kd = kdKar, Id = usrId, Nm = nama, Lvl = level, Aktif = req.Aktif != 0 ? 1 : 0 }, tx);
            }

            await UserLogService.WriteAsync(conn, tx, actor, usrId, $"Simpan User {usrId} ({level}, aktif={(req.Aktif != 0 ? 1 : 0)})", exists > 0 ? "Update" : "Insert");
        });

        if (!string.IsNullOrWhiteSpace(req.ApiPassword))
            await _auth.SetApiPasswordAsync(usrId, req.ApiPassword);

        return Ok(ApiResponse<object>.Ok(new { UsrId = usrId, Saved = true }));
    }

    [HttpDelete("admin/users/{usrId}")]
    [RequireMenu("MN0146")]
    public async Task<IActionResult> DeactivateUser(string usrId)
    {
        var u = usrId.Trim();
        var actor = User.Identity?.Name ?? "API";
        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("UPDATE USR_DATA SET AKTIF = 0, TGLUPDATE = CURRENT_DATE, JAMUPDATE = CURRENT_TIME WHERE UPPER(TRIM(USR_ID)) = UPPER(@U)", new { U = u }, tx);
            await UserLogService.WriteAsync(conn, tx, actor, u, $"Nonaktifkan User {u}", "Update");
        });
        return Ok(ApiResponse<object>.Ok(new { UsrId = u, SoftDeleted = true }));
    }

    [HttpGet("admin/users/{usrId}/menus")]
    [RequireMenu("MN0146")]
    public async Task<IActionResult> GetUserMenusAdmin(string usrId)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var level = await conn.ExecuteScalarAsync<string?>(
            "SELECT FIRST 1 TRIM(USR_LEVEL) FROM USR_DATA WHERE UPPER(TRIM(USR_ID)) = UPPER(@U)",
            new { U = usrId.Trim() });
        var menus = await _auth.GetUserMenusAsync(usrId, string.IsNullOrWhiteSpace(level) ? "Kasir" : level);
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
    public async Task<IActionResult> UpdateSettings(
        [FromBody] Dictionary<string, string?> body,
        [FromServices] KasirApiService.Host.Services.ExtendedSettingsStore extStore)
    {
        var strMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["namaPerusahaan"] = "NAMA_PERUSAHAAN",
            ["bidangUsaha"] = "BIDANG_USAHA",
            ["alamat"] = "ALAMAT",
            ["kota"] = "KOTA",
            ["kodePos"] = "KODEPOS",
            ["provinsi"] = "PROVINSI",
            ["telp"] = "TELP",
            ["fax"] = "FAX",
            ["website"] = "WEBSITE",
            ["email"] = "EMAIL",
            ["fakturHeader1"] = "FAKTUR_HEADER1",
            ["headerStruk1"] = "FAKTUR_HEADER1",
            ["fakturHeader2"] = "FAKTUR_HEADER2",
            ["headerStruk2"] = "FAKTUR_HEADER2",
            ["fakturFooter1"] = "FAKTUR_FOOTER1",
            ["footerStruk1"] = "FAKTUR_FOOTER1",
            ["fakturFooter2"] = "FAKTUR_FOOTER2",
            ["footerStruk2"] = "FAKTUR_FOOTER2",
            ["fakturFooter3"] = "FAKTUR_FOOTER3",
            ["footerStruk3"] = "FAKTUR_FOOTER3",
            ["gudangPembelian"] = "GUDANG_PEMBELIAN",
            ["gudangPenjualan"] = "GUDANG_PENJUALAN",
            ["promoVcrKet1"] = "PROMOVCR_KET1",
            ["promoVcrKet2"] = "PROMOVCR_KET2",
            ["promoVcrKet3"] = "PROMOVCR_KET3",
            ["prefikBeli"] = "PREFIK_BELI",
            ["prefikJual"] = "PREFIK_JUAL",
            ["prefikReturBeli"] = "PREFIK_RETUR_BELI",
            ["prefikReturJual"] = "PREFIK_RETUR_JUAL",
            ["prefikPenyesuaian"] = "PREFIK_PENYESUAIAN",
            ["prefikPetty"] = "PREFIK_PETTY",
            ["prefikService"] = "PREFIK_SERVICE",
            ["idPencarian"] = "ID_PENCARIAN",
            ["promoNote"] = "PROMO_NOTE",
            ["poNote"] = "PO_NOTE",
            ["operatorPoin"] = "OPERATOR"
        };
        var intMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["updateHrgBeli"] = "UPDATE_HRGBELI",
            ["updateHrgJual"] = "UPDATE_HRGJUAL",
            ["ijinUserUpdateJual"] = "IJIN_USER_UPDATE_JUAL",
            ["ijinUserUpdateDiskon"] = "IJIN_USER_UPDATE_DISKON",
            ["ijinStokMin"] = "IJIN_STOKMIN",
            ["aktifSetoranKasir"] = "AKTIFSETORANKASIR",
            ["aktifKas"] = "AKTIFKAS",
            ["konfirmasiCetak"] = "KONFIRMASI_CETAK",
            ["fieldNamaStruk"] = "FIELDNAMASTRUK",
            ["barcodeSmKode"] = "BARCODE_SM_KODE",
            ["aktifUserLog"] = "AKTIF_USER_LOG",
            ["backupLogSblmHapus"] = "BACKUP_LOG_SBLMHAPUS",
            ["usrLogin"] = "USR_LOGIN",
            ["poinDariTotalJual"] = "POIN_DARI_TOTALJUAL",
            ["poinBonus"] = "POIN_BONUS",
            ["hadiahMember"] = "HADIAH_MEMBER",
            ["aktifPromo"] = "AKTIF_PROMO",
            ["aktifLevel"] = "AKTIF_LEVEL",
            ["promoVcrMasa"] = "PROMOVCR_MASA",
            ["promoVcrAktif"] = "PROMOVCR_AKTIF",
            ["hrgLevelDgnPersen"] = "HRGLEVELDGNPERSEN",
            ["logMaks"] = "LOG_MAKS"
        };
        var decMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["pembulatan"] = "PEMBULATAN",
            ["nominalPoin"] = "NOMINAL",
            ["nilaiPoin"] = "NILAI_POIN",
            ["nilaiSatuPoin"] = "NILAI_POIN",
            ["promoVcrMinTrans"] = "PROMOVCR_MINTRANS",
            ["promoVcrNominal"] = "PROMOVCR_NOMINAL",
            ["minBeliVoucher"] = "MIN_BELI_VOUCHER"
        };

        static bool TryParseFlagOrEnumInt(string key, string? raw, out int iv)
        {
            iv = 0;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            var t = raw.Trim();
            if (int.TryParse(t, out iv)) return true;
            if (bool.TryParse(t, out var bv)) { iv = bv ? 1 : 0; return true; }
            if (string.Equals(key, "fieldNamaStruk", StringComparison.OrdinalIgnoreCase))
            {
                if (t.Equals("ALIAS", StringComparison.OrdinalIgnoreCase)) { iv = 1; return true; }
                if (t.Equals("NAMA_BARANG", StringComparison.OrdinalIgnoreCase) || t.Equals("NAMA", StringComparison.OrdinalIgnoreCase)) { iv = 0; return true; }
            }
            return false;
        }

        var normalized = new Dictionary<string, string?>(body, StringComparer.OrdinalIgnoreCase);
        if (normalized.TryGetValue("gudangDefault", out var gd) && !string.IsNullOrWhiteSpace(gd))
        {
            if (!normalized.ContainsKey("gudangPembelian")) normalized["gudangPembelian"] = gd;
            if (!normalized.ContainsKey("gudangPenjualan")) normalized["gudangPenjualan"] = gd;
        }

        var userId = User.Identity?.Name ?? "API";
        int updatedCols = 0;
        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var appliedCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, col) in strMap)
            {
                if (normalized.TryGetValue(key, out var val) && appliedCols.Add(col))
                    await conn.ExecuteAsync($"UPDATE SETING SET {col} = @V", new { V = val ?? string.Empty }, tx);
            }
            foreach (var (key, col) in intMap)
            {
                if (normalized.TryGetValue(key, out var raw) && TryParseFlagOrEnumInt(key, raw, out var iv) && appliedCols.Add(col))
                    await conn.ExecuteAsync($"UPDATE SETING SET {col} = @V", new { V = iv }, tx);
            }
            foreach (var (key, col) in decMap)
            {
                if (normalized.TryGetValue(key, out var rawDec)
                    && decimal.TryParse(rawDec, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var dVal)
                    && appliedCols.Add(col))
                {
                    await conn.ExecuteAsync($"UPDATE SETING SET {col} = @V", new { V = dVal }, tx);
                }
            }
            updatedCols = appliedCols.Count;
            if (updatedCols > 0)
                await UserLogService.WriteAsync(conn, tx, userId, "SETING", $"Update Pengaturan Toko ({updatedCols} kolom DB)", "Update");
        });

        // Pengaturan Katalog Produk Global & Google CSE dikelola tunggal di KasirApiService (Tray API / secrets.defaults.json)
        foreach (var managedKey in new[] { "productApiBaseUrl", "productApiKey", "googleCseApiKey", "googleCseCx" })
            normalized.Remove(managedKey);

        extStore.MergeUpdate(normalized);
        return Ok(ApiResponse<object>.Ok(new { Updated = true, UpdatedDbColumns = updatedCols, SettingIniSynced = extStore.SettingIniSynced }));
    }

    [HttpPost("admin/settings/test-product-api")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> TestProductApi([FromServices] ProductImageService productImages, CancellationToken ct)
    {
        var result = await productImages.TestProductApiAsync(ct);
        return Ok(ApiResponse<ProductApiTestResult>.Ok(result));
    }

    [HttpGet("reports/salesman-commission")]
    [RequireMenu("MN0100")]
    public async Task<IActionResult> GetSalesmanCommission([FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null)
    {
        var f = (from ?? DateTime.Today.AddDays(-30)).Date;
        var t = (to ?? DateTime.Today).Date;
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var rows = await conn.QueryAsync("""
            SELECT TRIM(COALESCE(KODE_KARYAWAN, '')) AS KODE_KARYAWAN,
                   COUNT(*) AS JML_KOMISI,
                   COALESCE(SUM(JML), 0) AS TOTAL_KOMISI
            FROM POIN
            WHERE TGL_TRANS BETWEEN @F AND @T
            GROUP BY TRIM(COALESCE(KODE_KARYAWAN, ''))
            ORDER BY TOTAL_KOMISI DESC
            """, new { F = f, T = t });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpGet("reports/loyalty-redemptions")]
    [RequireMenu("MN0103")]
    public async Task<IActionResult> GetLoyaltyRedemptions([FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null, [FromQuery] bool flat = false)
    {
        var f = (from ?? DateTime.Today.AddDays(-30)).Date;
        var t = (to ?? DateTime.Today).Date;
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var points = (await conn.QueryAsync("SELECT * FROM PELANGGAN_TUKAR_POIN WHERE TGL BETWEEN @F AND @T ORDER BY TGL DESC", new { F = f, T = t })).ToList();
        var vouchers = (await conn.QueryAsync("SELECT * FROM VOUCHER_PAKAI WHERE TGL_PENUKARAN BETWEEN @F AND @T ORDER BY TGL_PENUKARAN DESC", new { F = f, T = t })).ToList();
        var gifts = (await conn.QueryAsync("SELECT * FROM PELANGGAN_HADIAH WHERE TGL BETWEEN @F AND @T ORDER BY TGL DESC", new { F = f, T = t })).ToList();
        if (!flat)
            return Ok(ApiResponse<object>.Ok(new { Points = points, Vouchers = vouchers, Gifts = gifts }));

        var combined = new List<object>();
        foreach (var p in points) combined.Add(new { JENIS = "Tukar Poin", NOTRANS = p.NOTRANS, KODE_PELANGGAN = p.KODE_PELANGGAN, TGL = p.TGL, NILAI = p.TOTAL_NILAI, POIN = p.TOTAL_POIN, KETERANGAN = p.KETERANGAN });
        foreach (var v in vouchers) combined.Add(new { JENIS = "Voucher", NOTRANS = v.NOTRANS, KODE_PELANGGAN = v.KODE_PELANGGAN, TGL = v.TGL_PENUKARAN, NILAI = 0m, POIN = 0, KETERANGAN = v.KODE_VOUCHER });
        foreach (var g in gifts) combined.Add(new { JENIS = "Hadiah", NOTRANS = g.NOTRANS, KODE_PELANGGAN = g.KODE_PELANGGAN, TGL = g.TGL, NILAI = g.TOTAL, POIN = 0, KETERANGAN = g.KETERANGAN });
        return Ok(ApiResponse<object>.Ok(combined));
    }

    [HttpGet("reports/item-history/{kodeBarang?}")]
    [RequireMenu("MN0127")]
    public async Task<IActionResult> GetItemHistory(string? kodeBarang = null, [FromQuery] int limit = 100)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        limit = Math.Clamp(limit, 1, 500);
        var kb = string.IsNullOrWhiteSpace(kodeBarang) || kodeBarang.Equals("ALL", StringComparison.OrdinalIgnoreCase) ? null : kodeBarang.Trim();
        var rows = await conn.QueryAsync($"""
            SELECT FIRST {limit} * FROM KARTU_STOK
            WHERE (@Kb IS NULL OR UPPER(TRIM(KODE_BARANG)) = UPPER(@Kb))
            ORDER BY TID DESC
            """, new { Kb = kb });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpGet("reports/service-orders")]
    [RequireMenu("MN0137")]
    public async Task<IActionResult> GetServiceOrdersReport([FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null, [FromQuery] string? status = null)
    {
        var f = (from ?? DateTime.Today.AddDays(-30)).Date;
        var t = (to ?? DateTime.Today).Date;
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var rows = await conn.QueryAsync("""
            SELECT * FROM TRANS_SERVICE
            WHERE TGL_TERIMA BETWEEN @F AND @T
              AND (@St IS NULL OR UPPER(TRIM(COALESCE(STATUS, ''))) = UPPER(@St))
            ORDER BY TGL_TERIMA DESC, TID DESC
            """, new { F = f, T = t, St = string.IsNullOrWhiteSpace(status) ? null : status.Trim() });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpGet("admin/logs")]
    [RequireMenu("MN0150")]
    public async Task<IActionResult> GetUserLogs(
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
        var where = "(@Q IS NULL OR UPPER(IDUSER) CONTAINING UPPER(@Q) OR UPPER(ACTIVITY) CONTAINING UPPER(@Q) OR UPPER(NOREF) CONTAINING UPPER(@Q))";
        var param = new { Q = string.IsNullOrWhiteSpace(q) ? null : q.Trim() };
        int total = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM USR_LOG WHERE {where}", param);

        string dir = string.Equals(sortDir, "asc", StringComparison.OrdinalIgnoreCase) ? "ASC" : "DESC";
        string orderBy = sortBy?.ToLowerInvariant() switch
        {
            "col1" => $"DATELOG {dir}, IDLOG {dir}",
            "col2" => $"IDUSER {dir}, IDLOG DESC",
            "col3" => $"NOREF {dir}, IDLOG DESC",
            "col4" => $"ACTIVITY {dir}, IDLOG DESC",
            _ => "IDLOG DESC"
        };

        var rows = await conn.QueryAsync($"SELECT FIRST {limit} SKIP {skip} * FROM USR_LOG WHERE {where} ORDER BY {orderBy}", param);
        return Ok(ApiResponse<object>.Ok(rows, PagedMeta.Create(total, page, limit)));
    }

    [HttpGet("admin/periods")]
    [RequireMenu("MN0149")]
    public async Task<IActionResult> GetPeriods()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var rows = (await conn.QueryAsync("""
            SELECT FIRST 24
                TRIM(KODE_PERIODE) AS KODE_PERIODE,
                COALESCE(BULAN, 0) AS BULAN,
                TRIM(COALESCE(TAHUN, '')) AS TAHUN,
                COALESCE(AKTIF, 0) AS AKTIF
            FROM PERIODE
            ORDER BY KODE_PERIODE DESC
            """)).ToList();
        var active = rows.FirstOrDefault(r => Convert.ToInt32(r.AKTIF ?? 0) == 1);
        return Ok(ApiResponse<object>.Ok(new
        {
            ActivePeriod = active is null ? null : Convert.ToString(active.KODE_PERIODE)?.Trim(),
            Periods = rows
        }));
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

    public sealed record InventoryUtilityRequest(List<string>? Actions);

    [HttpPost("admin/utility/inventory")]
    [RequireMenu("MN0148")]
    public async Task<IActionResult> RunInventoryUtility([FromBody] InventoryUtilityRequest req)
    {
        var actions = req.Actions?.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim().ToLowerInvariant()).Distinct().ToList() ?? [];
        if (actions.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 aksi Utility Inventori."));

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "admin";
        var summary = new List<string>();

        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            foreach (var action in actions)
            {
                switch (action)
                {
                    case "clear-initial-stock":
                    {
                        int n = await conn.ExecuteAsync("UPDATE BARANG SET STOK_AWAL = 0", transaction: tx);
                        summary.Add($"Hapus Alur Stok Awal ({n} barang)");
                        break;
                    }
                    case "deactivate-zero-stock":
                    {
                        int n = await conn.ExecuteAsync("UPDATE BARANG SET AKTIF = 0 WHERE COALESCE(STOK_AKHIR, 0) <= 0", transaction: tx);
                        summary.Add($"Non-aktifkan stok <= 0 ({n} barang)");
                        break;
                    }
                    case "activate-all-items":
                    {
                        int n = await conn.ExecuteAsync("UPDATE BARANG SET AKTIF = 1", transaction: tx);
                        summary.Add($"Aktifkan semua barang ({n} barang)");
                        break;
                    }
                    case "recalc-member-levels":
                    {
                        int n = await conn.ExecuteAsync("""
                            UPDATE BARANG
                            SET LEVELHRG1 = CASE WHEN COALESCE(LEVELHRG1, 0) <= 0 THEN COALESCE(HRG_JUAL, 0) ELSE LEVELHRG1 END,
                                LEVELHRG2 = CASE WHEN COALESCE(LEVELHRG2, 0) <= 0 THEN COALESCE(HRG_JUAL, 0) ELSE LEVELHRG2 END,
                                LEVELHRG3 = CASE WHEN COALESCE(LEVELHRG3, 0) <= 0 THEN COALESCE(HRG_JUAL, 0) ELSE LEVELHRG3 END,
                                LEVELHRG4 = CASE WHEN COALESCE(LEVELHRG4, 0) <= 0 THEN COALESCE(HRG_JUAL, 0) ELSE LEVELHRG4 END,
                                LEVELHRG5 = CASE WHEN COALESCE(LEVELHRG5, 0) <= 0 THEN COALESCE(HRG_JUAL, 0) ELSE LEVELHRG5 END
                            """, transaction: tx);
                        summary.Add($"Update Level Harga Member ({n} barang)");
                        break;
                    }
                    case "purge-inactive-items":
                    {
                        int n = await conn.ExecuteAsync("""
                            DELETE FROM BARANG b
                            WHERE COALESCE(b.AKTIF, 1) = 0
                              AND NOT EXISTS (SELECT 1 FROM TRANS_JUAL_DETIL jd WHERE TRIM(jd.KODE_BARANG) = TRIM(b.KODE_BARANG))
                              AND NOT EXISTS (SELECT 1 FROM TRANS_BELI_DETIL bd WHERE TRIM(bd.KODE_BARANG) = TRIM(b.KODE_BARANG))
                              AND NOT EXISTS (SELECT 1 FROM KARTU_STOK ks WHERE TRIM(ks.KODE_BARANG) = TRIM(b.KODE_BARANG))
                            """, transaction: tx);
                        summary.Add($"Hapus Barang non-aktif aman ({n} barang)");
                        break;
                    }
                    case "sync-final-stock":
                    {
                        int n = await conn.ExecuteAsync("""
                            UPDATE BARANG b
                            SET STOK_AKHIR = COALESCE((
                                SELECT SUM(COALESCE(gs.STOK_AKHIR, 0))
                                FROM STOK_BARANG_GUDANG gs
                                WHERE TRIM(gs.KODE_BARANG) = TRIM(b.KODE_BARANG)
                            ), COALESCE(b.STOK_AWAL, 0) + COALESCE(b.STOK_MASUK, 0) - COALESCE(b.STOK_KELUAR, 0))
                            """, transaction: tx);
                        summary.Add($"Sesuaikan Stok Akhir ({n} barang)");
                        break;
                    }
                }
            }

            if (summary.Count > 0)
            {
                await UserLogService.WriteAsync(conn, tx, userId, "UTILITY-INV", $"Utility Inventori: {string.Join(", ", summary)}", "Update");
            }
        });

        MasterCatalogService.InvalidateGlobal();
        return Ok(ApiResponse<object>.Ok(new { Processed = summary.Count, Summary = summary }));
    }

    private string ResolveBackupDirectory(bool forWrite = false)
    {
        if (!forWrite)
        {
            if (!string.IsNullOrWhiteSpace(_db.Settings.BackUpDataLoc) && Directory.Exists(_db.Settings.BackUpDataLoc))
                return _db.Settings.BackUpDataLoc;
            var installBackup = Path.Combine(_db.Settings.ResolvedInstallRoot, "_backup");
            if (Directory.Exists(installBackup))
                return installBackup;
            var progDataBackup = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "KasirApiService",
                "_backup");
            if (Directory.Exists(progDataBackup))
                return progDataBackup;
        }
        return KasirApiService.Core.Config.SettingIniReader.ResolveWritableDirectory(
            _db.Settings.BackUpDataLoc,
            _db.Settings.ResolvedInstallRoot,
            "_backup");
    }

    private static string FormatBytesHuman(long bytes)
    {
        var id = System.Globalization.CultureInfo.GetCultureInfo("id-ID");
        if (bytes >= 1024L * 1024L * 1024L) return $"{(bytes / (1024d * 1024d * 1024d)).ToString("N2", id)} GB";
        if (bytes >= 1024L * 1024L) return $"{(bytes / (1024d * 1024d)).ToString("N2", id)} MB";
        if (bytes >= 1024L) return $"{(bytes / 1024d).ToString("N1", id)} KB";
        return $"{bytes} B";
    }

    private string? ResolveSafeBackupFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        var clean = Path.GetFileName(fileName.Trim());
        if (!string.Equals(clean, fileName.Trim(), StringComparison.Ordinal)) return null;
        if (!clean.EndsWith(".fdk", StringComparison.OrdinalIgnoreCase)) return null;
        var dir = Path.GetFullPath(ResolveBackupDirectory());
        var full = Path.GetFullPath(Path.Combine(dir, clean));
        if (!full.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) return null;
        return full;
    }

    [HttpGet("admin/backups")]
    [RequireMenu("MN0009")]
    public IActionResult ListBackups()
    {
        string dir = ResolveBackupDirectory();
        if (!Directory.Exists(dir)) return Ok(ApiResponse<object>.Ok(Array.Empty<object>()));

        var id = System.Globalization.CultureInfo.GetCultureInfo("id-ID");
        var files = Directory.GetFiles(dir, "*.fdk")
            .Select(f => new FileInfo(f))
            .OrderByDescending(fi => fi.CreationTime)
            .Select(fi => new
            {
                fileName = fi.Name,
                name = fi.Name,
                length = fi.Length,
                sizeFormatted = FormatBytesHuman(fi.Length),
                createdAt = fi.CreationTime.ToString("dd MMM yyyy, HH:mm", id),
                createdAtIso = fi.CreationTime.ToString("O"),
                creationTime = fi.CreationTime,
                folder = dir
            });
        return Ok(ApiResponse<object>.Ok(files));
    }

    [HttpGet("admin/backups/{fileName}/download")]
    [RequireMenu("MN0009")]
    public IActionResult DownloadBackup(string fileName)
    {
        var fullPath = ResolveSafeBackupFile(fileName);
        if (fullPath is null || !System.IO.File.Exists(fullPath))
            return NotFound(ApiResponse<object>.Fail("File backup tidak ditemukan atau nama tidak valid."));
        return PhysicalFile(fullPath, "application/octet-stream", Path.GetFileName(fullPath));
    }

    [HttpDelete("admin/backups/{fileName}")]
    [RequireMenu("MN0009")]
    public async Task<IActionResult> DeleteBackup(string fileName)
    {
        var fullPath = ResolveSafeBackupFile(fileName);
        if (fullPath is null || !System.IO.File.Exists(fullPath))
            return NotFound(ApiResponse<object>.Fail("File backup tidak ditemukan atau nama tidak valid."));

        var cleanName = Path.GetFileName(fullPath);
        System.IO.File.Delete(fullPath);

        var actor = User.Identity?.Name ?? "API";
        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
            await UserLogService.WriteAsync(conn, tx, actor, cleanName, $"Hapus Backup DB: {cleanName}", "Delete"));

        return Ok(ApiResponse<object>.Ok(new { FileName = cleanName, Deleted = true }));
    }

    [HttpPost("admin/backup")]
    [RequireMenu("MN0009")]
    public async Task<IActionResult> BackupDatabase()
    {
        string? gbak = KasirApiService.Core.Config.SettingIniReader.ResolveGbakPath(_db.Settings);
        if (string.IsNullOrEmpty(gbak))
            return StatusCode(500, ApiResponse<object>.Fail("Utilitas backup database tidak ditemukan. Pastikan layanan database terpasang dengan benar di server."));

        string dir = ResolveBackupDirectory(forWrite: true);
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
            return StatusCode(500, ApiResponse<object>.Fail("Proses backup gagal dilakukan."));

        return Ok(ApiResponse<object>.Ok(new { FileName = fileName, Bytes = new FileInfo(outPath).Length }));
    }

    // ==================== LOGO PERUSAHAAN (CRUD TANPA ALTER DATA.FDB) ====================
    public sealed record LogoUploadBase64Request(string? Base64, string? FileName);

    [HttpGet("admin/logo")]
    public IActionResult GetCompanyLogo([FromServices] CompanyProfileService profileSvc)
    {
        var (bytes, contentType, fileName) = profileSvc.LoadLogoBytes();
        if (bytes is null || bytes.Length == 0)
            return NotFound(ApiResponse<object>.Fail("Logo perusahaan belum diatur."));
        return File(bytes, contentType, fileName ?? "company_logo.png");
    }

    [HttpPost("admin/logo")]
    [RequireMenu("MN0147")]
    public async Task<IActionResult> UploadCompanyLogo(
        [FromServices] CompanyProfileService profileSvc,
        [FromServices] KasirApiService.Host.Services.ExtendedSettingsStore extStore)
    {
        byte[]? bytes = null;
        string? fileName = null;

        if (Request.HasFormContentType && Request.Form.Files.Count > 0)
        {
            var file = Request.Form.Files[0];
            fileName = file.FileName;
            await using var ms = new MemoryStream();
            await file.CopyToAsync(ms);
            bytes = ms.ToArray();
        }
        else
        {
            var dto = await Request.ReadFromJsonAsync<LogoUploadBase64Request>();
            if (dto is not null && !string.IsNullOrWhiteSpace(dto.Base64))
            {
                var raw = dto.Base64.Trim();
                var comma = raw.IndexOf(',');
                if (comma >= 0) raw = raw[(comma + 1)..];
                bytes = Convert.FromBase64String(raw);
                fileName = dto.FileName;
            }
        }

        if (bytes is null || bytes.Length == 0)
            return BadRequest(ApiResponse<object>.Fail("File logo wajib dikirim (multipart atau base64)."));

        var (ok, savedName, err) = profileSvc.SaveLogo(bytes, fileName);
        if (!ok || string.IsNullOrWhiteSpace(savedName))
            return BadRequest(ApiResponse<object>.Fail(err ?? "Gagal menyimpan logo."));

        extStore.MergeUpdate(new Dictionary<string, string?> { ["companyLogoFile"] = savedName });
        return Ok(ApiResponse<object>.Ok(new { FileName = savedName, Bytes = bytes.Length }));
    }

    [HttpDelete("admin/logo")]
    [RequireMenu("MN0147")]
    public IActionResult DeleteCompanyLogo(
        [FromServices] CompanyProfileService profileSvc,
        [FromServices] KasirApiService.Host.Services.ExtendedSettingsStore extStore)
    {
        profileSvc.DeleteLogoFiles();
        extStore.MergeUpdate(new Dictionary<string, string?> { ["companyLogoFile"] = "__NONE__" });
        return Ok(ApiResponse<object>.Ok(new { Deleted = true }));
    }

    private IActionResult RespondReport(
        ReportDataset dataset,
        string reportKey,
        int page,
        int limit,
        string? sortBy,
        string? sortDir,
        string? format,
        string csvFileName)
    {
        var orderedRows = string.IsNullOrWhiteSpace(sortBy)
            ? dataset.Rows
            : SortReportRows(dataset.Rows, reportKey, sortBy, sortDir);

        if (IsCsv(format))
            return CsvFile(orderedRows, csvFileName);

        int safePage = Math.Max(1, page);
        int safeLimit = Math.Clamp(limit, 1, 5000);
        int skip = (safePage - 1) * safeLimit;
        var pageRows = skip >= orderedRows.Count ? [] : orderedRows.Skip(skip).Take(safeLimit).ToList();
        int cumulative = Math.Min(orderedRows.Count, skip + pageRows.Count);
        return Ok(ApiResponse<object>.Ok(pageRows, dataset.Meta.CreatePageMeta(safePage, safeLimit, cumulative)));
    }

    private static List<Dictionary<string, object?>> SortReportRows(
        IReadOnlyList<Dictionary<string, object?>> rows,
        string reportKey,
        string sortBy,
        string? sortDir)
    {
        string? field = ResolveReportSortField(reportKey, sortBy.Trim().ToLowerInvariant());
        if (field is null) return rows.ToList();

        bool desc = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);
        var comparer = ReportValueComparer.Instance;
        return desc
            ? rows.OrderByDescending(r => r.TryGetValue(field, out var v) ? v : null, comparer).ToList()
            : rows.OrderBy(r => r.TryGetValue(field, out var v) ? v : null, comparer).ToList();
    }

    private static string? ResolveReportSortField(string reportKey, string col) => (reportKey, col) switch
    {
        ("profit-loss", "col1") => "TGL_TRANS",
        ("profit-loss", "col2") => "JML_TRANSAKSI",
        ("profit-loss", "col3") => "MARGIN_PERSEN",
        ("profit-loss", "col4") => "OMZET_BERSIH",
        ("profit-loss", "col5") => "TOTAL_HPP",
        ("profit-loss", "col6") => "LABA_KOTOR",

        ("posisi-stok", "col1") => "KODE_BARANG",
        ("posisi-stok", "col2") => "NAMA_BARANG",
        ("posisi-stok", "col3") => "HRG_BELI",
        ("posisi-stok", "col4") => "STOK_AKHIR",
        ("posisi-stok", "col5") => "HRG_JUAL",
        ("posisi-stok", "status") => "STATUS_STOK",

        ("sales-by-hour", "col1") => "JAM",
        ("sales-by-hour", "col2") => "SEGMEN",
        ("sales-by-hour", "col3") => "JML_TRANSAKSI",
        ("sales-by-hour", "col4") => "TOTAL_OMZET",
        ("sales-by-hour", "col5") => "RATA_STRUK",
        ("sales-by-hour", "col6") => "PORSI_PERSEN",

        ("sales-by-division", "col1") => "KODE_DIVISI",
        ("sales-by-division", "col2") => "NAMA_DIVISI",
        ("sales-by-division", "col3") => "JML_TRANSAKSI",
        ("sales-by-division", "col4") => "TOTAL",
        ("sales-by-division", "col5") => "LABA_KOTOR",
        ("sales-by-division", "col6") => "PORSI_PERSEN",

        ("sales-by-payment", "col1") => "CARA_BAYAR",
        ("sales-by-payment", "col2") => "JML_TRANSAKSI",
        ("sales-by-payment", "col3") => "PORSI_PERSEN",
        ("sales-by-payment", "col4") => "TOTAL",
        ("sales-by-payment", "col5") => "RATA_NILAI",
        ("sales-by-payment", "status") => "KATEGORI",

        ("sales-by-card", "col1") => "NAMA_BANK",
        ("sales-by-card", "col2") => "JENIS_KARTU",
        ("sales-by-card", "col3") => "JML_TRANSAKSI",
        ("sales-by-card", "col4") => "POKOK_BELANJA",
        ("sales-by-card", "col5") => "BIAYA_ADMIN",
        ("sales-by-card", "col6") => "TOTAL_NILAI",
        ("sales-by-card", "col7") => "EST_MASUK_BANK",

        ("sales-by-product", "col1") => "KODE_BARANG",
        ("sales-by-product", "col2") => "NAMA_BARANG",
        ("sales-by-product", "col3") => "HRG_BELI",
        ("sales-by-product", "col4") => "HRG_JUAL",
        ("sales-by-product", "col5") => "QTY_BERSIH",
        ("sales-by-product", "col6") => "OMZET_BERSIH",
        ("sales-by-product", "col7") => "LABA_KOTOR",
        ("sales-by-product", "status") => "STATUS",

        ("top-items", "col1") or ("top-revenue", "col1") => "PERINGKAT",
        ("top-items", "col2") or ("top-revenue", "col2") => "NAMA_BARANG",
        ("top-items", "col3") or ("top-revenue", "col3") => "MARGIN_PERSEN",
        ("top-items", "col4") or ("top-revenue", "col4") => "QTY_TERJUAL",
        ("top-items", "col5") or ("top-revenue", "col5") => "TOTAL_OMZET",
        ("top-items", "col6") or ("top-revenue", "col6") => "LABA_KOTOR",

        ("low-stock", "col1") => "KODE_BARANG",
        ("low-stock", "col2") => "NAMA_BARANG",
        ("low-stock", "col3") => "NAMA_PEMASOK",
        ("low-stock", "col4") => "STOK_AKHIR",
        ("low-stock", "col5") => "REKOMENDASI_PO",
        ("low-stock", "col6") => "ESTIMASI_MODAL",
        ("low-stock", "status") => "STATUS",

        ("over-stock", "col1") => "KODE_BARANG",
        ("over-stock", "col2") => "NAMA_BARANG",
        ("over-stock", "col3") => "EST_SISA_HARI",
        ("over-stock", "col4") => "STOK_AKHIR",
        ("over-stock", "col5") => "KELEBIHAN_QTY",
        ("over-stock", "col6") => "NILAI_OVER_STOK",

        ("zero-stock", "col1") => "KODE_BARANG",
        ("zero-stock", "col2") => "NAMA_BARANG",
        ("zero-stock", "col3") => "NAMA_PEMASOK",
        ("zero-stock", "col4") => "TGL_JUAL_AKHIR",
        ("zero-stock", "col5") => "STOK_AKHIR",
        ("zero-stock", "status") => "STATUS",

        ("dead-stock", "col1") => "KODE_BARANG",
        ("dead-stock", "col2") => "NAMA_BARANG",
        ("dead-stock", "col3") => "HRG_BELI",
        ("dead-stock", "col4") => "TGL_JUAL_AKHIR",
        ("dead-stock", "col5") => "STOK_AKHIR",
        ("dead-stock", "col6") => "NILAI_MENGENDAP",

        ("stock-valuation", "col1") => "KODE_BARANG",
        ("stock-valuation", "col2") => "NAMA_BARANG",
        ("stock-valuation", "col3") => "PORSI_PERSEN",
        ("stock-valuation", "col4") => "STOK_AKHIR",
        ("stock-valuation", "col5") => "HRG_BELI",
        ("stock-valuation", "col6") => "NILAI_PERSEDIAAN",

        ("sales-by-group", "col1") => "KODE_KELOMPOK",
        ("sales-by-group", "col2") => "NAMA_KELOMPOK",
        ("sales-by-group", "col3") => "QTY_TERJUAL",
        ("sales-by-group", "col4") => "OMZET_BERSIH",
        ("sales-by-group", "col5") => "LABA_KOTOR",
        ("sales-by-group", "col6") => "KONTRIBUSI",

        ("sales-detail", "col1") => "NOTRANS",
        ("sales-detail", "col2") => "TGL_TRANS",
        ("sales-detail", "col3") => "NAMA_PELANGGAN",
        ("sales-detail", "col4") => "CARA_BAYAR",
        ("sales-detail", "col5") => "JML_ITEM",
        ("sales-detail", "col6") => "TOTAL_TRANS",

        ("purchasing-summary", "col1") => "NOTRANS",
        ("purchasing-summary", "col2") => "TGL_TRANS",
        ("purchasing-summary", "col3") => "NAMA_PEMASOK",
        ("purchasing-summary", "col4") => "CARA_BAYAR",
        ("purchasing-summary", "col5") => "JML_ITEM",
        ("purchasing-summary", "col6") => "TOTAL_TRANS",

        ("purchasing-by-supplier", "col1") => "KODE_PEMASOK",
        ("purchasing-by-supplier", "col2") => "NAMA_PEMASOK",
        ("purchasing-by-supplier", "col3") => "JML_TRANS",
        ("purchasing-by-supplier", "col4") => "TOTAL_BELANJA",
        ("purchasing-by-supplier", "col5") => "TOTAL_HUTANG",
        ("purchasing-by-supplier", "col6") => "PORSI_PERSEN",

        ("consignment-sales", "col1") => "KODE_BARANG",
        ("consignment-sales", "col2") => "NAMA_BARANG",
        ("consignment-sales", "col3") => "NAMA_PEMASOK",
        ("consignment-sales", "col4") => "STOK_AKHIR",
        ("consignment-sales", "col5") => "QTY_TERJUAL",
        ("consignment-sales", "col6") => "HAK_PEMASOK",

        ("salesman-commission", "col1") => "KODE_KARYAWAN",
        ("salesman-commission", "col2") => "NAMA_KARYAWAN",
        ("salesman-commission", "col3") => "JML_KOMISI",
        ("salesman-commission", "col4") => "TOTAL_KOMISI",
        ("salesman-commission", "col5") => "PORSI",

        ("expiring", "col1") => "KODE_BARANG",
        ("expiring", "col2") => "NAMA_BARANG",
        ("expiring", "col3") => "TGL_EXP",
        ("expiring", "col4") => "STOK_AKHIR",
        ("expiring", "col5") => "NILAI_RISIKO",

        ("forecast", "col1") => "KODE_BARANG",
        ("forecast", "col2") => "NAMA_BARANG",
        ("forecast", "col3") => "AVG_DAILY_SALES",
        ("forecast", "col4") => "STOK_AKHIR",
        ("forecast", "col5") => "SUGGESTED_ORDER_QTY",
        ("forecast", "col6") => "EST_BIAYA",

        _ => null
    };

    private sealed class ReportValueComparer : IComparer<object?>
    {
        public static readonly ReportValueComparer Instance = new();

        public int Compare(object? x, object? y)
        {
            bool xEmpty = IsEmptySentinel(x);
            bool yEmpty = IsEmptySentinel(y);
            if (xEmpty && yEmpty) return 0;
            if (xEmpty) return -1;
            if (yEmpty) return 1;

            if (TryToDecimal(x!, out var dx) && TryToDecimal(y!, out var dy))
                return dx.CompareTo(dy);

            if (x is DateTime dtx && y is DateTime dty)
                return dtx.CompareTo(dty);

            var sx = Convert.ToString(x, System.Globalization.CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
            var sy = Convert.ToString(y, System.Globalization.CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;

            if (TryParseDays(sx, out var daysX) && TryParseDays(sy, out var daysY))
                return daysX.CompareTo(daysY);

            return StringComparer.OrdinalIgnoreCase.Compare(sx, sy);
        }

        private static bool IsEmptySentinel(object? v) =>
            v is null || (v is string s && (string.IsNullOrWhiteSpace(s) || s is "-" or "Belum pernah"));

        private static bool TryToDecimal(object v, out decimal result)
        {
            switch (v)
            {
                case decimal d: result = d; return true;
                case int i: result = i; return true;
                case long l: result = l; return true;
                case double db: result = (decimal)db; return true;
                case float f: result = (decimal)f; return true;
                default: result = 0m; return false;
            }
        }

        private static bool TryParseDays(string s, out int days)
        {
            if (s.EndsWith(" hari", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(s[..^5].Trim().Replace(".", ""), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out days))
                return true;
            days = 0;
            return false;
        }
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
