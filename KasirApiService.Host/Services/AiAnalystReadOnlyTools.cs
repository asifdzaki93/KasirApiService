using System.Globalization;
using System.Text;
using System.Text.Json;
using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Services;

namespace KasirApiService.Host.Services;

/// <summary>
/// Eksekutor tool READ-ONLY Firebird + opsional Tavily web_search.
/// Seluruh query strictly SELECT-only, dibatasi FIRST N, dan tanpa data pribadi sensitif.
/// Menyelaraskan Keuangan 5-tab (termasuk Buku Kas, Shift, AP/AR, dan Bilyet Giro) serta filter gudang.
/// </summary>
public sealed class AiAnalystReadOnlyTools
{
    private static readonly CultureInfo IdCulture = CultureInfo.GetCultureInfo("id-ID");

    private readonly IFirebirdDbFactory _db;
    private readonly ReportService _reports;
    private readonly IHttpClientFactory _httpFactory;

    public AiAnalystReadOnlyTools(
        IFirebirdDbFactory db,
        ReportService reports,
        IHttpClientFactory httpFactory)
    {
        _db = db;
        _reports = reports;
        _httpFactory = httpFactory;
    }

    public static object[] BuildOpenAiTools(bool enableWebSearch) =>
        BuildOpenAiTools(null, enableWebSearch);

    public static object[] BuildOpenAiTools(IEnumerable<string>? allowedToolNames, bool enableWebSearch)
    {
        var allow = allowedToolNames is null
            ? null
            : new HashSet<string>(allowedToolNames, StringComparer.OrdinalIgnoreCase);

        var tools = new List<object>();

        void AddTool(string name, string description, object parameters)
        {
            if (allow is not null && !allow.Contains(name))
                return;
            tools.Add(Fn(name, description, parameters));
        }

        AddTool("get_current_datetime",
            "Mengambil hari, tanggal, jam, tanggal kemarin, dan zona waktu nyata server toko.",
            new { type = "object", properties = new { } });

        AddTool("search_store_data",
            "Mencari cepat produk, pelanggan/member (termasuk poin & masa berlaku), pemasok, atau karyawan berdasarkan nama, kode, atau barcode.",
            new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", description = "Kata kunci nama, kode, atau barcode (kosongkan untuk daftar teratas)" },
                    scope = new { type = "string", @enum = new[] { "all", "items", "customers", "suppliers", "employees" } },
                    limit = new { type = "integer", minimum = 1, maximum = 25 }
                }
            });

        AddTool("get_data_health_audit",
            "Memeriksa anomali master barang seperti stok minus, harga modal nol, atau harga jual lebih rendah dari modal. JANGAN dipakai untuk cek omzet atau saran belanja PO.",
            new
            {
                type = "object",
                properties = new
                {
                    warehouse = new { type = "string", description = "Kode gudang opsional" },
                    limit = new { type = "integer", minimum = 1, maximum = 30 }
                }
            });

        AddTool("query_inventory_and_stock",
            "Membaca stok barang master maupun stok per gudang, barang hampir kedaluwarsa, kartu stok keluar-masuk per item, serta daftar stok kritis/minus. JANGAN pakai untuk omzet penjualan atau saran kuantitas PO.",
            new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", description = "Nama atau kode barang opsional" },
                    warehouse = new { type = "string", description = "Kode gudang opsional (mis. GD01)" },
                    item_code = new { type = "string", description = "Kode barang spesifik bila ingin melihat riwayat kartu stok" },
                    low_stock_only = new { type = "boolean", description = "True untuk filter stok <= stok minimum" },
                    negative_only = new { type = "boolean", description = "True untuk filter stok minus" },
                    include_expiring = new { type = "boolean", description = "True untuk menyertakan barang & member yang mendekati kedaluwarsa" },
                    within_days = new { type = "integer", minimum = 1, maximum = 365 },
                    limit = new { type = "integer", minimum = 1, maximum = 40 }
                }
            });

        AddTool("query_stock_opname_progress",
            "Membaca riwayat sesi penyesuaian stok opname terbaru beserta selisih unit dan nilai rupiahnya. JANGAN dipakai untuk stok reguler tanpa opname.",
            new
            {
                type = "object",
                properties = new
                {
                    limit = new { type = "integer", minimum = 1, maximum = 25 }
                }
            });

        AddTool("query_sales_and_margin",
            "Menghitung omzet, modal/HPP, laba kotor, margin %, diskon, jumlah transaksi, dan performa per produk/divisi/metode bayar/harian pada rentang tanggal.",
            new
            {
                type = "object",
                properties = new
                {
                    date_from = new { type = "string", description = "YYYY-MM-DD" },
                    date_to = new { type = "string", description = "YYYY-MM-DD" },
                    group_by = new { type = "string", @enum = new[] { "item", "division", "payment", "day" } },
                    limit = new { type = "integer", minimum = 1, maximum = 30 }
                }
            });

        AddTool("query_purchasing_and_suppliers",
            "Memeriksa order pembelian (PO menunggu/diterima), riwayat belanja pemasok, dan anomali kenaikan/penurunan harga beli >= 15%.",
            new
            {
                type = "object",
                properties = new
                {
                    date_from = new { type = "string", description = "YYYY-MM-DD" },
                    date_to = new { type = "string", description = "YYYY-MM-DD" },
                    supplier_query = new { type = "string" },
                    limit = new { type = "integer", minimum = 1, maximum = 25 }
                }
            });

        AddTool("query_receivables_and_payables",
            "Membaca daftar piutang pelanggan (memperhitungkan denda & potongan) dan hutang pemasok beserta status lewat jatuh tempo.",
            new
            {
                type = "object",
                properties = new
                {
                    kind = new { type = "string", @enum = new[] { "all", "receivables", "payables" } },
                    limit = new { type = "integer", minimum = 1, maximum = 30 }
                }
            });

        AddTool("query_finance_and_cashflow",
            "Membaca saldo & mutasi Buku Kas (Kantor, Bank, Kasir, Operasional), status Setoran & Shift kasir terbaru, serta daftar Bilyet Giro (aktif vs sudah cair).",
            new
            {
                type = "object",
                properties = new
                {
                    date_from = new { type = "string", description = "YYYY-MM-DD" },
                    date_to = new { type = "string", description = "YYYY-MM-DD" },
                    group = new { type = "string", description = "Opsional kelompok kas: Kantor, Bank, Kasir" },
                    limit = new { type = "integer", minimum = 1, maximum = 25 }
                }
            });

        AddTool("compute_reorder_and_best_sellers",
            "Menghitung barang laris, stok kritis, perkiraan hari stok habis, dan saran daftar belanja dengan item_id resmi untuk membuat Draf PO.",
            new
            {
                type = "object",
                properties = new
                {
                    warehouse = new { type = "string", description = "Kode gudang opsional" },
                    period_days = new { type = "integer", minimum = 7, maximum = 365 },
                    lead_time_days = new { type = "integer", minimum = 1, maximum = 90 },
                    limit = new { type = "integer", minimum = 1, maximum = 25 }
                }
            });

        AddTool("query_store_overview_and_alerts",
            "Mengambil gambaran menyeluruh kondisi toko: ringkasan omzet/laba periode, promo diskon berjalan, dan pengingat harian (stok menipis, expired, piutang/hutang/giro jatuh tempo).",
            new
            {
                type = "object",
                properties = new
                {
                    date_from = new { type = "string", description = "YYYY-MM-DD" },
                    date_to = new { type = "string", description = "YYYY-MM-DD" }
                }
            });

        AddTool("query_report_dataset",
            "Membaca data asli laporan analitik dan Laporan PDF (sales-detail, profit-loss, profit-loss-monthly, posisi-stok, sales-by-product, sales-by-group, sales-by-division, sales-by-payment, sales-by-card, sales-by-hour, top-items, top-revenue, low-stock, over-stock, zero-stock, dead-stock, stock-valuation, salesman-commission, loyalty-redemptions, item-history, service-orders, expiring, forecast, consignment-sales, purchasing-summary, purchasing-by-supplier, purchasing-returns).",
            new
            {
                type = "object",
                properties = new
                {
                    report_key = new { type = "string", description = "Kunci laporan yang sedang dibuka atau diminta" },
                    date_from = new { type = "string", description = "YYYY-MM-DD" },
                    date_to = new { type = "string", description = "YYYY-MM-DD" },
                    division = new { type = "string" },
                    group = new { type = "string" },
                    search = new { type = "string" },
                    days = new { type = "integer", minimum = 1, maximum = 365 },
                    limit = new { type = "integer", minimum = 1, maximum = 30 }
                },
                required = new[] { "report_key" }
            });

        AddTool("query_transaction_detail",
            "Membaca header dan rincian item satu dokumen transaksi berdasarkan nomor transaksi (TS* penjualan/struk/faktur/surat jalan, TR* retur jual, PO* order/penerimaan pembelian, PR*/RB* retur beli, KN* terima konsinyasi, KR* retur konsinyasi, SO* opname).",
            new
            {
                type = "object",
                properties = new
                {
                    notrans = new { type = "string", description = "Nomor transaksi (contoh: TS261226163688, PO261225003403, KN2612290001)" },
                    doc_type = new { type = "string", description = "Opsional: receipt, invoice, delivery-note, sale-return, purchase, purchase-return, consignment" }
                },
                required = new[] { "notrans" }
            });

        AddTool("search_app_guide",
            "Mencari panduan langkah-langkah cara menggunakan fitur, menu, shortcut keyboard, pengaturan printer, logo perusahaan, backup, tunnel, Keuangan 5-tab, Utility, maupun FrontDesk (Kasir Kredit Member) beserta tautan navigasi langsung.",
            new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", description = "Topik atau pertanyaan panduan (contoh: atur logo, input konsinyasi, bilyet giro, kredit member kasir, scan faktur)" }
                },
                required = new[] { "query" }
            });

        if (enableWebSearch)
        {
            AddTool("web_search",
                "Mencari informasi eksternal terbaru di web seperti tren harga pasar, ide promo ritel, atau regulasi usaha.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        query = new { type = "string", description = "Kata kunci pencarian ringkas" },
                        max_results = new { type = "integer", minimum = 1, maximum = 5 }
                    },
                    required = new[] { "query" }
                });
        }

        return tools.ToArray();
    }

    private static object Fn(string name, string description, object parameters) => new
    {
        type = "function",
        function = new { name, description, parameters }
    };

    public static string ProgressLabelForTool(string toolName) => toolName switch
    {
        "get_current_datetime" => "Mengecek tanggal & waktu...",
        "search_store_data" => "Mencari data toko...",
        "get_data_health_audit" => "Memeriksa kerapian data barang...",
        "query_inventory_and_stock" or "query_inventory_and_units" => "Mengecek stok & persediaan barang...",
        "query_warehouse_stock_and_card" => "Mengecek stok gudang & kartu stok...",
        "query_stock_opname_progress" => "Membaca hasil stok opname...",
        "query_sales_and_margin" => "Menghitung penjualan & keuntungan...",
        "query_purchasing_and_suppliers" => "Mengecek pembelian & pemasok...",
        "query_receivables_and_payables" => "Mengecek piutang & hutang...",
        "query_finance_and_cashflow" => "Mengecek buku kas, shift & bilyet giro...",
        "query_expiring_items" => "Mengecek barang hampir kedaluwarsa...",
        "compute_reorder_and_best_sellers" => "Menyusun analisis belanja PO...",
        "query_store_overview_and_alerts" or "query_store_summary_and_reminders" => "Membaca ringkasan kondisi & promo toko...",
        "query_promos_and_shifts" => "Mengecek promo & shift kasir...",
        "query_report_dataset" => "Membaca data laporan analitik...",
        "query_transaction_detail" => "Membaca detail dokumen transaksi...",
        "search_app_guide" => "Mencari panduan aplikasi...",
        "web_search" => "Mencari referensi dari web...",
        _ => "Mengecek data toko..."
    };

    public async Task<string> ExecuteToolAsync(
        string toolName,
        string argumentsJson,
        int defaultPeriodDays,
        string? defaultWarehouse,
        int defaultLeadTimeDays,
        string? tavilyKey,
        CancellationToken ct)
    {
        JsonElement args = default;
        using var doc = ParseArgsSafe(argumentsJson, out args);

        object result = toolName.Trim() switch
        {
            "get_current_datetime" => GetCurrentDateTime(),
            "search_store_data" => await SearchStoreDataAsync(args, ct),
            "get_data_health_audit" => await GetDataHealthAuditAsync(
                GetInt(args, "limit", 15, 1, 30),
                GetString(args, "warehouse") ?? defaultWarehouse,
                ct),
            "query_inventory_and_stock" => await QueryInventoryAndStockAsync(
                GetString(args, "query"),
                GetString(args, "warehouse") ?? defaultWarehouse,
                GetString(args, "item_code"),
                GetBool(args, "low_stock_only"),
                GetBool(args, "negative_only"),
                GetBool(args, "include_expiring"),
                GetInt(args, "within_days", 30, 1, 365),
                GetInt(args, "limit", 20, 1, 40),
                ct),
            // Alias kompatibilitas mundur
            "query_inventory_and_units" => await QueryInventoryAndStockAsync(
                GetString(args, "query"),
                defaultWarehouse,
                null,
                GetBool(args, "low_stock_only"),
                GetBool(args, "negative_only"),
                false,
                30,
                GetInt(args, "limit", 20, 1, 40),
                ct),
            "query_warehouse_stock_and_card" => await QueryWarehouseAndCardAsync(
                GetString(args, "warehouse") ?? defaultWarehouse,
                GetString(args, "query"),
                GetString(args, "item_code"),
                GetInt(args, "limit", 15, 1, 30),
                ct),
            "query_stock_opname_progress" => await QueryStockOpnameProgressAsync(
                GetInt(args, "limit", 15, 1, 25), ct),
            "query_sales_and_margin" => await QuerySalesAndMarginAsync(
                ParseDate(GetString(args, "date_from")) ?? DateTime.Today.AddDays(-Math.Max(0, defaultPeriodDays - 1)),
                ParseDate(GetString(args, "date_to")) ?? DateTime.Today,
                GetString(args, "group_by") ?? "item",
                GetInt(args, "limit", 15, 1, 30),
                ct),
            "query_purchasing_and_suppliers" => await QueryPurchasingAndSuppliersAsync(
                ParseDate(GetString(args, "date_from")) ?? DateTime.Today.AddDays(-Math.Max(0, defaultPeriodDays - 1)),
                ParseDate(GetString(args, "date_to")) ?? DateTime.Today,
                GetString(args, "supplier_query"),
                GetInt(args, "limit", 15, 1, 25),
                ct),
            "query_receivables_and_payables" => await QueryReceivablesAndPayablesAsync(
                GetString(args, "kind") ?? "all",
                GetInt(args, "limit", 15, 1, 30),
                ct),
            "query_finance_and_cashflow" => await QueryFinanceAndCashflowAsync(
                ParseDate(GetString(args, "date_from")) ?? DateTime.Today.AddDays(-Math.Max(0, defaultPeriodDays - 1)),
                ParseDate(GetString(args, "date_to")) ?? DateTime.Today,
                GetString(args, "group"),
                GetInt(args, "limit", 15, 1, 25),
                ct),
            "query_expiring_items" => await QueryExpiringItemsAsync(
                GetInt(args, "within_days", 30, 1, 365),
                GetInt(args, "limit", 20, 1, 30),
                ct),
            "compute_reorder_and_best_sellers" => await ComputeReorderAsync(
                GetInt(args, "period_days", defaultPeriodDays, 7, 365),
                GetInt(args, "lead_time_days", defaultLeadTimeDays, 1, 90),
                GetInt(args, "limit", 15, 1, 25),
                GetString(args, "warehouse") ?? defaultWarehouse,
                ct),
            "query_store_overview_and_alerts" or "query_store_summary_and_reminders" => await QueryStoreOverviewAndAlertsAsync(
                ParseDate(GetString(args, "date_from")) ?? DateTime.Today.AddDays(-Math.Max(0, defaultPeriodDays - 1)),
                ParseDate(GetString(args, "date_to")) ?? DateTime.Today,
                ct),
            "query_promos_and_shifts" => await QueryPromosAndShiftsAsync(ct),
            "query_report_dataset" => await QueryReportDatasetRawAsync(
                GetString(args, "report_key") ?? "sales-detail",
                ParseDate(GetString(args, "date_from")) ?? DateTime.Today.AddDays(-Math.Max(0, defaultPeriodDays - 1)),
                ParseDate(GetString(args, "date_to")) ?? DateTime.Today,
                GetString(args, "division"),
                GetString(args, "group"),
                GetString(args, "search"),
                GetInt(args, "days", 30, 1, 365),
                GetInt(args, "limit", 20, 1, 30),
                ct),
            "query_transaction_detail" => await QueryTransactionDetailRawAsync(
                GetString(args, "notrans") ?? "",
                GetString(args, "doc_type"),
                ct),
            "search_app_guide" => SearchAppGuideRaw(GetString(args, "query") ?? ""),
            "web_search" => await ExecuteWebSearchAsync(
                GetString(args, "query") ?? "",
                GetInt(args, "max_results", 4, 1, 5),
                tavilyKey,
                ct),
            _ => new { error = $"Alat '{toolName}' tidak dikenali." }
        };

        return JsonSerializer.Serialize(result);
    }

    public object GetCurrentDateTime()
    {
        var now = DateTime.Now;
        var tz = TimeZoneInfo.Local;
        return new
        {
            iso_date = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            yesterday_iso = now.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            time_hhmm = now.ToString("HH:mm", CultureInfo.InvariantCulture),
            indonesian_date = now.ToString("dddd, d MMMM yyyy", IdCulture),
            day_name = now.ToString("dddd", IdCulture),
            month_year = now.ToString("MMMM yyyy", IdCulture),
            year = now.Year,
            timezone = tz.StandardName
        };
    }

    public async Task<object> SearchStoreDataAsync(JsonElement args, CancellationToken ct)
    {
        var query = (GetString(args, "query") ?? "").Trim();
        var scope = (GetString(args, "scope") ?? "all").Trim().ToLowerInvariant();
        var limit = GetInt(args, "limit", 12, 1, 25);
        return await SearchStoreDataRawAsync(query, scope, limit, ct);
    }

    public async Task<SearchStoreResult> SearchStoreDataRawAsync(string query, string scope, int limit, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        var qUp = query.Trim().ToUpperInvariant();
        bool hasQ = qUp.Length > 0;

        var items = new List<object>();
        var customers = new List<object>();
        var suppliers = new List<object>();
        var employees = new List<object>();

        if (scope is "all" or "items" or "barang" or "produk")
        {
            var where = hasQ
                ? "WHERE COALESCE(AKTIF,1)=1 AND (UPPER(NAMA_BARANG) CONTAINING @Q OR UPPER(KODE_BARANG) CONTAINING @Q OR UPPER(COALESCE(BARCODE,'')) CONTAINING @Q)"
                : "WHERE COALESCE(AKTIF,1)=1";
            var rows = await conn.QueryAsync<dynamic>($"""
                SELECT FIRST {limit}
                    TRIM(KODE_BARANG) AS KODE,
                    TRIM(NAMA_BARANG) AS NAMA,
                    TRIM(COALESCE(SATUAN, 'PCS')) AS SATUAN,
                    COALESCE(STOK_AKHIR, 0) AS STOK,
                    COALESCE(STOK_MIN, 0) AS STOK_MIN,
                    COALESCE(HRG_BELI, 0) AS HRG_BELI,
                    COALESCE(HRG_JUAL, 0) AS HRG_JUAL
                FROM BARANG {where}
                ORDER BY NAMA_BARANG ASC
                """, new { Q = qUp });
            foreach (var r in rows)
            {
                items.Add(new
                {
                    kode = Str(r.KODE),
                    nama = Str(r.NAMA),
                    satuan = Str(r.SATUAN, "PCS"),
                    stok = Dec(r.STOK),
                    stok_min = Dec(r.STOK_MIN),
                    hrg_beli = Dec(r.HRG_BELI),
                    hrg_jual = Dec(r.HRG_JUAL)
                });
            }
        }

        if (scope is "all" or "customers" or "pelanggan" or "member")
        {
            var where = hasQ
                ? "WHERE COALESCE(AKTIF,1)=1 AND (UPPER(NAMA_PELANGGAN) CONTAINING @Q OR UPPER(KODE_PELANGGAN) CONTAINING @Q)"
                : "WHERE COALESCE(AKTIF,1)=1";
            var rows = await conn.QueryAsync<dynamic>($"""
                SELECT FIRST {limit}
                    TRIM(KODE_PELANGGAN) AS KODE,
                    TRIM(NAMA_PELANGGAN) AS NAMA,
                    TRIM(COALESCE(KOTA, '')) AS KOTA,
                    COALESCE(POIN, 0) AS POIN,
                    COALESCE(BATAS_KREDIT, 0) AS LIMIT_KREDIT,
                    EXPIRED
                FROM PELANGGAN {where}
                ORDER BY NAMA_PELANGGAN ASC
                """, new { Q = qUp });
            foreach (var r in rows)
            {
                customers.Add(new
                {
                    kode = Str(r.KODE),
                    nama = Str(r.NAMA),
                    kota = Str(r.KOTA),
                    poin = Dec(r.POIN),
                    limit_kredit = Dec(r.LIMIT_KREDIT),
                    expired = r.EXPIRED is null ? null : Convert.ToDateTime(r.EXPIRED).ToString("yyyy-MM-dd")
                });
            }
        }

        if (scope is "all" or "suppliers" or "pemasok")
        {
            var where = hasQ
                ? "WHERE UPPER(NAMA_PEMASOK) CONTAINING @Q OR UPPER(KODE_PEMASOK) CONTAINING @Q"
                : "";
            var rows = await conn.QueryAsync<dynamic>($"""
                SELECT FIRST {limit}
                    TRIM(KODE_PEMASOK) AS KODE,
                    TRIM(NAMA_PEMASOK) AS NAMA,
                    TRIM(COALESCE(KOTA, '')) AS KOTA
                FROM PEMASOK {where}
                ORDER BY NAMA_PEMASOK ASC
                """, new { Q = qUp });
            foreach (var r in rows)
                suppliers.Add(new { kode = Str(r.KODE), nama = Str(r.NAMA), kota = Str(r.KOTA) });
        }

        if (scope is "all" or "employees" or "karyawan" or "staf")
        {
            var where = hasQ
                ? "WHERE UPPER(NAMA_KARYAWAN) CONTAINING @Q OR UPPER(KODE_KARYAWAN) CONTAINING @Q OR UPPER(COALESCE(JABATAN,'')) CONTAINING @Q"
                : "";
            var rows = await conn.QueryAsync<dynamic>($"""
                SELECT FIRST {limit}
                    TRIM(KODE_KARYAWAN) AS KODE,
                    TRIM(NAMA_KARYAWAN) AS NAMA,
                    TRIM(COALESCE(JABATAN, '')) AS JABATAN,
                    COALESCE(AKTIF, 1) AS AKTIF
                FROM KARYAWAN {where}
                ORDER BY NAMA_KARYAWAN ASC
                """, new { Q = qUp });
            foreach (var r in rows)
                employees.Add(new { kode = Str(r.KODE), nama = Str(r.NAMA), jabatan = Str(r.JABATAN), aktif = Int(r.AKTIF) == 1 });
        }

        return new SearchStoreResult(items, customers, suppliers, employees);
    }

    public sealed record SearchStoreResult(
        List<object> Items,
        List<object> Customers,
        List<object> Suppliers,
        List<object> Employees);

    public Task<DataHealthResult> GetDataHealthAuditRawAsync(int limit, CancellationToken ct) =>
        GetDataHealthAuditRawAsync(limit, null, ct);

    public async Task<DataHealthResult> GetDataHealthAuditRawAsync(int limit, string? warehouse, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var gd = (warehouse ?? "").Trim();
        if (gd.Length > 0)
        {
            int totalActiveWh = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM STOK_BARANG_GUDANG s JOIN BARANG b ON TRIM(b.KODE_BARANG)=TRIM(s.KODE_BARANG) WHERE COALESCE(b.AKTIF,1)=1 AND UPPER(TRIM(s.KODE_GUDANG))=UPPER(@G)",
                new { G = gd });
            int negWh = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM STOK_BARANG_GUDANG s JOIN BARANG b ON TRIM(b.KODE_BARANG)=TRIM(s.KODE_BARANG) WHERE COALESCE(b.AKTIF,1)=1 AND UPPER(TRIM(s.KODE_GUDANG))=UPPER(@G) AND COALESCE(s.STOK_AKHIR,0) < 0",
                new { G = gd });
            int zeroCostWh = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM STOK_BARANG_GUDANG s JOIN BARANG b ON TRIM(b.KODE_BARANG)=TRIM(s.KODE_BARANG) WHERE COALESCE(b.AKTIF,1)=1 AND UPPER(TRIM(s.KODE_GUDANG))=UPPER(@G) AND COALESCE(b.HRG_BELI,0) <= 0",
                new { G = gd });
            int lossWh = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM STOK_BARANG_GUDANG s JOIN BARANG b ON TRIM(b.KODE_BARANG)=TRIM(s.KODE_BARANG) WHERE COALESCE(b.AKTIF,1)=1 AND UPPER(TRIM(s.KODE_GUDANG))=UPPER(@G) AND COALESCE(b.HRG_BELI,0) > 0 AND COALESCE(b.HRG_JUAL,0) > 0 AND COALESCE(b.HRG_JUAL,0) < COALESCE(b.HRG_BELI,0)",
                new { G = gd });

            var whAnomalies = (await conn.QueryAsync<dynamic>($"""
                SELECT FIRST {limit}
                    TRIM(b.KODE_BARANG) AS KODE,
                    TRIM(b.NAMA_BARANG) AS NAMA,
                    TRIM(COALESCE(b.SATUAN, 'PCS')) AS SATUAN,
                    COALESCE(s.STOK_AKHIR, 0) AS STOK,
                    COALESCE(b.HRG_BELI, 0) AS HRG_BELI,
                    COALESCE(b.HRG_JUAL, 0) AS HRG_JUAL
                FROM STOK_BARANG_GUDANG s
                JOIN BARANG b ON TRIM(b.KODE_BARANG) = TRIM(s.KODE_BARANG)
                WHERE COALESCE(b.AKTIF,1)=1
                  AND UPPER(TRIM(s.KODE_GUDANG)) = UPPER(@G)
                  AND (COALESCE(s.STOK_AKHIR,0) < 0
                       OR COALESCE(b.HRG_BELI,0) <= 0
                       OR (COALESCE(b.HRG_BELI,0) > 0 AND COALESCE(b.HRG_JUAL,0) > 0 AND COALESCE(b.HRG_JUAL,0) < COALESCE(b.HRG_BELI,0)))
                ORDER BY COALESCE(s.STOK_AKHIR,0) ASC, b.NAMA_BARANG ASC
                """, new { G = gd })).Select(r => new DataHealthAnomaly(
                    Str(r.KODE), Str(r.NAMA), Str(r.SATUAN, "PCS"),
                    Dec(r.STOK), Dec(r.HRG_BELI), Dec(r.HRG_JUAL))).ToList();

            return new DataHealthResult(totalActiveWh, negWh, zeroCostWh, lossWh, whAnomalies);
        }

        int totalActive = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BARANG WHERE COALESCE(AKTIF,1)=1");
        int negCount = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BARANG WHERE COALESCE(AKTIF,1)=1 AND COALESCE(STOK_AKHIR,0) < 0");
        int zeroCostCount = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BARANG WHERE COALESCE(AKTIF,1)=1 AND COALESCE(HRG_BELI,0) <= 0");
        int lossCount = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BARANG WHERE COALESCE(AKTIF,1)=1 AND COALESCE(HRG_BELI,0) > 0 AND COALESCE(HRG_JUAL,0) > 0 AND COALESCE(HRG_JUAL,0) < COALESCE(HRG_BELI,0)");

        var anomalies = (await conn.QueryAsync<dynamic>($"""
            SELECT FIRST {limit}
                TRIM(KODE_BARANG) AS KODE,
                TRIM(NAMA_BARANG) AS NAMA,
                TRIM(COALESCE(SATUAN, 'PCS')) AS SATUAN,
                COALESCE(STOK_AKHIR, 0) AS STOK,
                COALESCE(HRG_BELI, 0) AS HRG_BELI,
                COALESCE(HRG_JUAL, 0) AS HRG_JUAL
            FROM BARANG
            WHERE COALESCE(AKTIF,1)=1
              AND (COALESCE(STOK_AKHIR,0) < 0
                   OR COALESCE(HRG_BELI,0) <= 0
                   OR (COALESCE(HRG_BELI,0) > 0 AND COALESCE(HRG_JUAL,0) > 0 AND COALESCE(HRG_JUAL,0) < COALESCE(HRG_BELI,0)))
            ORDER BY COALESCE(STOK_AKHIR,0) ASC, NAMA_BARANG ASC
            """)).Select(r => new DataHealthAnomaly(
                Str(r.KODE), Str(r.NAMA), Str(r.SATUAN, "PCS"),
                Dec(r.STOK), Dec(r.HRG_BELI), Dec(r.HRG_JUAL))).ToList();

        return new DataHealthResult(totalActive, negCount, zeroCostCount, lossCount, anomalies);
    }

    public sealed record DataHealthAnomaly(string Kode, string Nama, string Satuan, decimal Stok, decimal HrgBeli, decimal HrgJual);
    public sealed record DataHealthResult(int TotalActive, int NegativeStockCount, int ZeroCostCount, int LossPriceCount, List<DataHealthAnomaly> Anomalies);

    private async Task<object> GetDataHealthAuditAsync(int limit, string? warehouse, CancellationToken ct)
    {
        var h = await GetDataHealthAuditRawAsync(limit, warehouse, ct);
        return new
        {
            gudang = string.IsNullOrWhiteSpace(warehouse) ? "Semua Gudang" : warehouse.Trim(),
            total_barang_aktif = h.TotalActive,
            stok_minus = h.NegativeStockCount,
            harga_modal_kosong = h.ZeroCostCount,
            harga_jual_dibawah_modal = h.LossPriceCount,
            contoh_bermasalah = h.Anomalies
        };
    }

    private async Task<object> QueryInventoryAndStockAsync(
        string? query,
        string? warehouse,
        string? itemCode,
        bool lowOnly,
        bool negOnly,
        bool includeExpiring,
        int withinDays,
        int limit,
        CancellationToken ct)
    {
        var gd = (warehouse ?? "").Trim();
        object inventoryData;
        if (gd.Length > 0 || !string.IsNullOrWhiteSpace(itemCode))
        {
            inventoryData = await QueryWarehouseAndCardAsync(gd, query, itemCode, limit, ct);
        }
        else
        {
            inventoryData = await QueryInventoryAsync(query, lowOnly, negOnly, limit, ct);
        }

        if (!includeExpiring)
            return inventoryData;

        var exp = await QueryExpiringItemsRawAsync(withinDays, limit, ct);
        return new
        {
            inventory = inventoryData,
            barang_hampir_expired = exp.Items,
            member_hampir_berakhir = exp.Members
        };
    }

    private async Task<object> QueryInventoryAsync(string? query, bool lowOnly, bool negOnly, int limit, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var clauses = new List<string> { "COALESCE(AKTIF, 1) = 1" };
        if (!string.IsNullOrWhiteSpace(query))
            clauses.Add("(UPPER(NAMA_BARANG) CONTAINING @Q OR UPPER(KODE_BARANG) CONTAINING @Q OR UPPER(COALESCE(BARCODE,'')) CONTAINING @Q)");
        if (negOnly)
            clauses.Add("COALESCE(STOK_AKHIR, 0) < 0");
        else if (lowOnly)
            clauses.Add("COALESCE(STOK_MIN, 0) > 0 AND COALESCE(STOK_AKHIR, 0) <= COALESCE(STOK_MIN, 0)");

        var rows = await conn.QueryAsync<dynamic>($"""
            SELECT FIRST {limit}
                TRIM(KODE_BARANG) AS KODE,
                TRIM(NAMA_BARANG) AS NAMA,
                TRIM(COALESCE(SATUAN, 'PCS')) AS SATUAN,
                COALESCE(STOK_AKHIR, 0) AS STOK,
                COALESCE(STOK_MIN, 0) AS STOK_MIN,
                COALESCE(STOK_MAKS, 0) AS STOK_MAKS,
                COALESCE(HRG_BELI, 0) AS HRG_BELI,
                COALESCE(HRG_JUAL, 0) AS HRG_JUAL,
                TRIM(COALESCE(PEMASOK, '')) AS PEMASOK
            FROM BARANG
            WHERE {string.Join(" AND ", clauses)}
            ORDER BY COALESCE(STOK_AKHIR, 0) ASC, NAMA_BARANG ASC
            """, new { Q = (query ?? "").Trim().ToUpperInvariant() });

        var list = rows.Select(r => new
        {
            kode = Str(r.KODE),
            nama = Str(r.NAMA),
            satuan = Str(r.SATUAN, "PCS"),
            stok = Dec(r.STOK),
            stok_min = Dec(r.STOK_MIN),
            stok_maks = Dec(r.STOK_MAKS),
            hrg_beli = Dec(r.HRG_BELI),
            hrg_jual = Dec(r.HRG_JUAL),
            pemasok = Str(r.PEMASOK)
        }).ToList();

        return new { count = list.Count, items = list };
    }

    private async Task<object> QueryWarehouseAndCardAsync(string? warehouse, string? query, string? itemCode, int limit, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var qUp = (query ?? itemCode ?? "").Trim().ToUpperInvariant();
        var gd = (warehouse ?? "").Trim();
        var clauses = new List<string> { "1=1" };
        if (gd.Length > 0) clauses.Add("UPPER(TRIM(s.KODE_GUDANG)) = UPPER(@G)");
        if (qUp.Length > 0) clauses.Add("(UPPER(b.NAMA_BARANG) CONTAINING @Q OR UPPER(s.KODE_BARANG) CONTAINING @Q)");

        var stockRows = (await conn.QueryAsync<dynamic>($"""
            SELECT FIRST {limit}
                TRIM(s.KODE_BARANG) AS KODE,
                TRIM(COALESCE(b.NAMA_BARANG, s.KODE_BARANG)) AS NAMA,
                TRIM(s.KODE_GUDANG) AS GUDANG,
                COALESCE(s.STOK_AKHIR, 0) AS STOK,
                TRIM(COALESCE(b.SATUAN, 'PCS')) AS SATUAN
            FROM STOK_BARANG_GUDANG s
            LEFT JOIN BARANG b ON TRIM(b.KODE_BARANG) = TRIM(s.KODE_BARANG)
            WHERE {string.Join(" AND ", clauses)}
            ORDER BY b.NAMA_BARANG ASC
            """, new { G = gd, Q = qUp })).ToList();

        var movements = new List<object>();
        if (!string.IsNullOrWhiteSpace(itemCode))
        {
            var mvRows = await conn.QueryAsync<dynamic>("""
                SELECT FIRST 15
                    TGL_TRANS,
                    TRIM(COALESCE(NOTRANS, '')) AS NOTRANS,
                    TRIM(COALESCE(KETERANGAN, '')) AS KET,
                    COALESCE(STOK_MASUK, 0) AS MASUK,
                    COALESCE(STOK_KELUAR, 0) AS KELUAR,
                    COALESCE(STOK_AKHIR, 0) AS SALDO
                FROM KARTU_STOK
                WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)
                ORDER BY TID DESC
                """, new { K = itemCode.Trim() });
            foreach (var m in mvRows)
            {
                movements.Add(new
                {
                    tgl = m.TGL_TRANS is null ? "" : Convert.ToDateTime(m.TGL_TRANS).ToString("yyyy-MM-dd"),
                    notrans = Str(m.NOTRANS),
                    keterangan = Str(m.KET),
                    masuk = Dec(m.MASUK),
                    keluar = Dec(m.KELUAR),
                    saldo = Dec(m.SALDO)
                });
            }
        }

        return new
        {
            warehouse_stock = stockRows.Select(r => new
            {
                kode = Str(r.KODE),
                nama = Str(r.NAMA),
                gudang = Str(r.GUDANG),
                stok = Dec(r.STOK),
                satuan = Str(r.SATUAN, "PCS")
            }).ToList(),
            kartu_stok_movements = movements
        };
    }

    public async Task<OpnameSummaryResult> QueryStockOpnameProgressRawAsync(int limit, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var headers = (await conn.QueryAsync<dynamic>($"""
            SELECT FIRST 5
                TRIM(NOTRANS) AS NOTRANS,
                TGL_TRANS,
                TRIM(COALESCE(NAMA_KARYAWAN, '')) AS PETUGAS,
                TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN
            FROM PENYESUAIAN_STOK
            ORDER BY TGL_TRANS DESC, NOTRANS DESC
            """)).ToList();

        var latestNo = headers.Count > 0 ? Str(headers[0].NOTRANS) : "";
        var items = new List<OpnameVarianceItem>();
        if (latestNo.Length > 0)
        {
            var detRows = await conn.QueryAsync<dynamic>($"""
                SELECT FIRST {limit}
                    TRIM(KODE_BARANG) AS KODE,
                    TRIM(COALESCE(NAMA_BARANG, KODE_BARANG)) AS NAMA,
                    COALESCE(STOK_ASLI, 0) AS STOK_ASLI,
                    COALESCE(STOK_MASUK, 0) AS MASUK,
                    COALESCE(STOK_KELUAR, 0) AS KELUAR,
                    COALESCE(HPP, 0) AS HPP
                FROM PENYESUAIAN_STOK_DETIL
                WHERE TRIM(NOTRANS) = @N
                ORDER BY ABS(COALESCE(STOK_MASUK, 0) - COALESCE(STOK_KELUAR, 0)) DESC
                """, new { N = latestNo });
            foreach (var d in detRows)
            {
                decimal masuk = Dec(d.MASUK);
                decimal keluar = Dec(d.KELUAR);
                decimal diff = masuk - keluar;
                decimal hpp = Dec(d.HPP);
                items.Add(new OpnameVarianceItem(Str(d.KODE), Str(d.NAMA), Dec(d.STOK_ASLI), diff, diff * hpp));
            }
        }

        string latestDate = headers.Count > 0 && headers[0].TGL_TRANS is not null
            ? Convert.ToDateTime(headers[0].TGL_TRANS).ToString("yyyy-MM-dd")
            : "";
        string latestNote = headers.Count > 0 ? Str(headers[0].KETERANGAN) : "";

        return new OpnameSummaryResult(latestNo, latestDate, latestNote, headers.Count, items);
    }

    public sealed record OpnameVarianceItem(string Kode, string Nama, decimal StokAsli, decimal Selisih, decimal NilaiSelisih);
    public sealed record OpnameSummaryResult(string LatestNotrans, string LatestDate, string LatestNote, int RecentSessionsCount, List<OpnameVarianceItem> Items);

    private async Task<object> QueryStockOpnameProgressAsync(int limit, CancellationToken ct)
    {
        var op = await QueryStockOpnameProgressRawAsync(limit, ct);
        return new
        {
            sesi_terbaru = op.LatestNotrans,
            tanggal = op.LatestDate,
            keterangan = op.LatestNote,
            jumlah_sesi_terakhir = op.RecentSessionsCount,
            total_selisih_unit = op.Items.Sum(x => x.Selisih),
            total_nilai_selisih_rp = op.Items.Sum(x => x.NilaiSelisih),
            detail_selisih = op.Items
        };
    }

    private async Task<object> QuerySalesAndMarginAsync(DateTime from, DateTime to, string groupBy, int limit, CancellationToken ct)
    {
        var summary = await _reports.GetDashboardSummaryAsync(from, to);
        var dataset = groupBy.ToLowerInvariant() switch
        {
            "division" => await _reports.GetSalesByDivisionReportAsync(from, to),
            "payment" => await _reports.GetSalesByPaymentReportAsync(from, to),
            "day" => await _reports.GetProfitLossReportAsync(from, to),
            _ => await _reports.GetSalesByProductReportAsync(from, to)
        };

        var topRows = dataset.Rows.Take(limit).Select(dict =>
            dict.Take(8).ToDictionary(kv => kv.Key, kv => kv.Value)).ToList();

        return new
        {
            periode = $"{from:yyyy-MM-dd} s/d {to:yyyy-MM-dd}",
            ringkasan = new
            {
                omzet = summary.TotalOmzet,
                hpp = summary.TotalHpp,
                laba_kotor = summary.TotalLaba,
                jumlah_transaksi = summary.TotalTransaksi,
                rata_rata_nota = summary.TotalTransaksi > 0 ? Math.Round(summary.TotalOmzet / summary.TotalTransaksi, 0) : 0m
            },
            judul = dataset.Meta.ReportTitle,
            baris = topRows
        };
    }

    public async Task<PurchasingSummaryResult> QueryPurchasingAndSuppliersRawAsync(
        DateTime from, DateTime to, string? supplierQuery, int limit, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var clauses = new List<string> { "b.TGL_TRANS >= @From AND b.TGL_TRANS < @ToNext" };
        if (!string.IsNullOrWhiteSpace(supplierQuery))
            clauses.Add("(UPPER(COALESCE(b.NAMA_PEMASOK,'')) CONTAINING @Sup OR UPPER(COALESCE(b.KODE_PEMASOK,'')) CONTAINING @Sup)");

        var where = string.Join(" AND ", clauses);
        var param = new { From = from.Date, ToNext = to.Date.AddDays(1), Sup = (supplierQuery ?? "").Trim().ToUpperInvariant() };

        var rows = (await conn.QueryAsync<dynamic>($"""
            SELECT FIRST {limit}
                TRIM(b.NOTRANS) AS NOTRANS,
                b.TGL_TRANS,
                TRIM(COALESCE(b.NAMA_PEMASOK, '-')) AS PEMASOK,
                TRIM(COALESCE(b.CARA_BAYAR, 'Tunai')) AS CARA_BAYAR,
                COALESCE(b.STATUS_BELI, 0) AS STATUS_BELI,
                CASE
                    WHEN COALESCE(b.JML_BAYAR, 0) > 0 THEN COALESCE(b.JML_BAYAR, 0)
                    ELSE COALESCE((SELECT SUM(COALESCE(d.SUBTOTAL, COALESCE(d.QTY,0)*COALESCE(d.HRG_BELI,0))) FROM TRANS_BELI_DETIL d WHERE d.NOTRANS = b.NOTRANS), 0) - COALESCE(b.POTONGAN,0) + COALESCE(b.BIAYA_LAIN,0)
                END AS TOTAL_TRANS
            FROM TRANS_BELI b
            WHERE {where}
            ORDER BY b.TGL_TRANS DESC, b.NOTRANS DESC
            """, param)).Select(r => new PurchaseRowSummary(
                Str(r.NOTRANS),
                r.TGL_TRANS is null ? "" : Convert.ToDateTime(r.TGL_TRANS).ToString("yyyy-MM-dd"),
                Str(r.PEMASOK, "-"),
                Str(r.CARA_BAYAR, "Tunai"),
                Int(r.STATUS_BELI) == 1 ? "Diterima" : "Order (PO)",
                Dec(r.TOTAL_TRANS))).ToList();

        int openPoCount = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM TRANS_BELI WHERE COALESCE(STATUS_BELI, 0) = 0");
        decimal totalHutang = await conn.ExecuteScalarAsync<decimal>("SELECT COALESCE(SUM(JML_SALDO), 0) FROM VIEW_HUTANG");

        // Deteksi anomali perubahan harga beli >= 15% dibanding HRG_BELI master barang pada transaksi terbaru
        var priceAnomalies = (await conn.QueryAsync<dynamic>("""
            SELECT FIRST 8
                TRIM(d.KODE_BARANG) AS KODE,
                TRIM(COALESCE(b.NAMA_BARANG, d.KODE_BARANG)) AS NAMA,
                COALESCE(d.HRG_BELI, 0) AS HARGA_NOTA,
                COALESCE(b.HRG_BELI, 0) AS HARGA_MASTER
            FROM TRANS_BELI_DETIL d
            JOIN TRANS_BELI h ON h.NOTRANS = d.NOTRANS
            JOIN BARANG b ON b.KODE_BARANG = d.KODE_BARANG
            WHERE h.TGL_TRANS >= @From
              AND COALESCE(b.HRG_BELI, 0) > 0
              AND COALESCE(d.HRG_BELI, 0) > 0
              AND ABS(COALESCE(d.HRG_BELI, 0) - COALESCE(b.HRG_BELI, 0)) / COALESCE(b.HRG_BELI, 0) >= 0.15
            ORDER BY h.TGL_TRANS DESC
            """, new { From = from.Date })).Select(r => new
        {
            kode = Str(r.KODE),
            nama = Str(r.NAMA),
            harga_nota = Dec(r.HARGA_NOTA),
            harga_master = Dec(r.HARGA_MASTER)
        }).ToList<object>();

        return new PurchasingSummaryResult(openPoCount, totalHutang, rows, priceAnomalies);
    }

    public sealed record PurchaseRowSummary(string Notrans, string Tgl, string Pemasok, string CaraBayar, string Status, decimal Total);
    public sealed record PurchasingSummaryResult(int OpenPoCount, decimal TotalHutang, List<PurchaseRowSummary> Orders, List<object> PriceAnomalies);

    private async Task<object> QueryPurchasingAndSuppliersAsync(DateTime from, DateTime to, string? supplierQuery, int limit, CancellationToken ct)
    {
        var p = await QueryPurchasingAndSuppliersRawAsync(from, to, supplierQuery, limit, ct);
        return new
        {
            po_menunggu = p.OpenPoCount,
            total_sisa_hutang = p.TotalHutang,
            total_nilai_periode = p.Orders.Sum(x => x.Total),
            daftar_pembelian = p.Orders,
            anomali_harga_beli = p.PriceAnomalies
        };
    }

    public async Task<ReceivablesPayablesResult> QueryReceivablesAndPayablesRawAsync(string kind, int limit, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        var today = DateTime.Today;
        var k = kind.Trim().ToLowerInvariant();

        var receivables = new List<DueItem>();
        var payables = new List<DueItem>();
        decimal totalRec = 0m, totalPay = 0m;
        int recOverdue = 0, payOverdue = 0;

        if (k is "all" or "receivables")
        {
            var rows = (await conn.QueryAsync<dynamic>("""
                SELECT
                    TRIM(c.NOTRANS) AS NOTRANS,
                    TRIM(COALESCE(j.NAMA_PELANGGAN, 'Pelanggan')) AS PIHAK,
                    c.TGLSETOR,
                    ((COALESCE(c.JMLBAYAR, 0) + COALESCE(c.DENDA, 0)) - (COALESCE(c.JMLTERBAYAR, 0) + COALESCE(c.POTONGAN, 0))) AS SISA
                FROM TRANS_JUAL_CICILAN c
                JOIN TRANS_JUAL j ON UPPER(TRIM(j.NOTRANS)) = UPPER(TRIM(c.NOTRANS))
                WHERE COALESCE(c.TERBAYAR, 0) = 0
                  AND ((COALESCE(c.JMLBAYAR, 0) + COALESCE(c.DENDA, 0)) - (COALESCE(c.JMLTERBAYAR, 0) + COALESCE(c.POTONGAN, 0))) > 0
                ORDER BY c.TGLSETOR ASC
                """)).ToList();

            foreach (var r in rows)
            {
                decimal sisa = Dec(r.SISA);
                totalRec += sisa;
                DateTime? due = r.TGLSETOR is null ? null : Convert.ToDateTime(r.TGLSETOR).Date;
                bool overdue = due.HasValue && due.Value < today;
                if (overdue) recOverdue++;
                if (receivables.Count < limit)
                    receivables.Add(new DueItem(Str(r.NOTRANS), Str(r.PIHAK, "Pelanggan"), due?.ToString("yyyy-MM-dd") ?? "-", sisa, overdue));
            }
        }

        if (k is "all" or "payables")
        {
            var rows = (await conn.QueryAsync<dynamic>("""
                SELECT
                    TRIM(c.NOTRANS) AS NOTRANS,
                    TRIM(COALESCE(b.NAMA_PEMASOK, 'Pemasok')) AS PIHAK,
                    c.TGLSETOR,
                    (COALESCE(c.JMLBAYAR, 0) - COALESCE(c.JMLTERBAYAR, 0)) AS SISA
                FROM TRANS_BELI_CICILAN c
                JOIN TRANS_BELI b ON UPPER(TRIM(b.NOTRANS)) = UPPER(TRIM(c.NOTRANS))
                WHERE COALESCE(c.TERBAYAR, 0) = 0
                  AND (COALESCE(c.JMLBAYAR, 0) - COALESCE(c.JMLTERBAYAR, 0)) > 0
                ORDER BY c.TGLSETOR ASC
                """)).ToList();

            foreach (var r in rows)
            {
                decimal sisa = Dec(r.SISA);
                totalPay += sisa;
                DateTime? due = r.TGLSETOR is null ? null : Convert.ToDateTime(r.TGLSETOR).Date;
                bool overdue = due.HasValue && due.Value < today;
                if (overdue) payOverdue++;
                if (payables.Count < limit)
                    payables.Add(new DueItem(Str(r.NOTRANS), Str(r.PIHAK, "Pemasok"), due?.ToString("yyyy-MM-dd") ?? "-", sisa, overdue));
            }
        }

        return new ReceivablesPayablesResult(totalRec, recOverdue, receivables, totalPay, payOverdue, payables);
    }

    public sealed record DueItem(string Notrans, string Pihak, string JatuhTempo, decimal Sisa, bool LewatTempo);
    public sealed record ReceivablesPayablesResult(
        decimal TotalPiutang, int PiutangLewatTempo, List<DueItem> Piutang,
        decimal TotalHutang, int HutangLewatTempo, List<DueItem> Hutang);

    private async Task<object> QueryReceivablesAndPayablesAsync(string kind, int limit, CancellationToken ct)
    {
        var rp = await QueryReceivablesAndPayablesRawAsync(kind, limit, ct);
        return new
        {
            ringkasan = new
            {
                total_piutang_rp = rp.TotalPiutang,
                piutang_lewat_tempo = rp.PiutangLewatTempo,
                total_hutang_rp = rp.TotalHutang,
                hutang_lewat_tempo = rp.HutangLewatTempo
            },
            piutang = rp.Piutang,
            hutang = rp.Hutang
        };
    }

    public async Task<ExpiringSummaryResult> QueryExpiringItemsRawAsync(int withinDays, int limit, CancellationToken ct)
    {
        var items = (await _reports.GetExpiringItemsAsync(withinDays)).Take(limit).ToList();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var cutoff = DateTime.Today.AddDays(withinDays);
        var members = (await conn.QueryAsync<dynamic>($"""
            SELECT FIRST {limit}
                TRIM(KODE_PELANGGAN) AS KODE,
                TRIM(NAMA_PELANGGAN) AS NAMA,
                EXPIRED
            FROM PELANGGAN
            WHERE COALESCE(AKTIF, 1) = 1 AND EXPIRED IS NOT NULL AND EXPIRED <= @Cutoff
            ORDER BY EXPIRED ASC
            """, new { Cutoff = cutoff })).Select(r =>
        {
            var exp = Convert.ToDateTime(r.EXPIRED).Date;
            return new ExpiringMemberItem(Str(r.KODE), Str(r.NAMA), exp.ToString("yyyy-MM-dd"), (exp - DateTime.Today).Days);
        }).ToList();

        return new ExpiringSummaryResult(items, members);
    }

    public sealed record ExpiringMemberItem(string Kode, string Nama, string Expired, int SisaHari);
    public sealed record ExpiringSummaryResult(List<object> Items, List<ExpiringMemberItem> Members);

    private async Task<object> QueryExpiringItemsAsync(int withinDays, int limit, CancellationToken ct)
    {
        var exp = await QueryExpiringItemsRawAsync(withinDays, limit, ct);
        return new
        {
            barang_hampir_expired = exp.Items,
            member_hampir_berakhir = exp.Members
        };
    }

    public sealed record CashGroupBalanceItem(string Kelompok, decimal TotalMasuk, decimal TotalKeluar, decimal Saldo);
    public sealed record CashLedgerItem(string Notrans, string Tgl, string Kelompok, string Jenis, decimal Nominal, string Keterangan);
    public sealed record ShiftDepositItem(string Notrans, string Tgl, string Kasir, decimal SaldoAwal, decimal JmlSetor, decimal Selisih, string Status);
    public sealed record GiroSummaryItem(string NoBg, string JatuhTempo, decimal Nominal, string NoRef, string Status, bool LewatTempo);

    public sealed record FinanceCashflowResult(
        decimal TotalSaldoKas,
        decimal SaldoKantor,
        decimal SaldoBank,
        decimal TotalMasukPeriode,
        decimal TotalKeluarPeriode,
        int GiroAktifCount,
        decimal TotalGiroAktif,
        int GiroLewatTempoCount,
        List<CashGroupBalanceItem> Balances,
        List<CashLedgerItem> RecentCashEntries,
        List<ShiftDepositItem> RecentShifts,
        List<GiroSummaryItem> Giros);

    public async Task<FinanceCashflowResult> QueryFinanceAndCashflowRawAsync(
        DateTime from,
        DateTime to,
        string? group,
        int limit,
        CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var grpRows = (await conn.QueryAsync<dynamic>("""
            SELECT TRIM(COALESCE(KELOMPOK, 'Kantor')) AS KELOMPOK,
                   COALESCE(SUM(COALESCE(KAS_MASUK, 0)), 0) AS TOTAL_MASUK,
                   COALESCE(SUM(COALESCE(KAS_KELUAR, 0)), 0) AS TOTAL_KELUAR,
                   COALESCE(SUM(COALESCE(KAS_MASUK, 0) - COALESCE(KAS_KELUAR, 0)), 0) AS SALDO
            FROM PETTY_CASH
            GROUP BY 1
            ORDER BY 1
            """)).Select(r => new CashGroupBalanceItem(
                Str(r.KELOMPOK, "Kantor"),
                Dec(r.TOTAL_MASUK),
                Dec(r.TOTAL_KELUAR),
                Dec(r.SALDO))).ToList();

        decimal totalSaldo = grpRows.Sum(g => g.Saldo);
        decimal saldoKantor = grpRows.Where(g => g.Kelompok.Equals("Kantor", StringComparison.OrdinalIgnoreCase)).Sum(g => g.Saldo);
        decimal saldoBank = grpRows.Where(g => g.Kelompok.Equals("Bank", StringComparison.OrdinalIgnoreCase)).Sum(g => g.Saldo);

        var cashWhere = new List<string> { "TGL >= @From AND TGL < @ToNext" };
        if (!string.IsNullOrWhiteSpace(group))
            cashWhere.Add("UPPER(TRIM(COALESCE(KELOMPOK, 'Kantor'))) = UPPER(@Grp)");

        var periodAgg = await conn.QueryFirstOrDefaultAsync<dynamic>($"""
            SELECT COALESCE(SUM(COALESCE(KAS_MASUK, 0)), 0) AS INFLOW,
                   COALESCE(SUM(COALESCE(KAS_KELUAR, 0)), 0) AS OUTFLOW
            FROM PETTY_CASH
            WHERE {string.Join(" AND ", cashWhere)}
            """, new { From = from.Date, ToNext = to.Date.AddDays(1), Grp = group?.Trim() });

        decimal periodIn = periodAgg is null ? 0m : Dec(periodAgg.INFLOW);
        decimal periodOut = periodAgg is null ? 0m : Dec(periodAgg.OUTFLOW);

        var recentCash = (await conn.QueryAsync<dynamic>($"""
            SELECT FIRST {limit}
                TRIM(NOTRANS) AS NOTRANS,
                TGL,
                TRIM(COALESCE(KELOMPOK, 'Kantor')) AS KELOMPOK,
                COALESCE(KAS_MASUK, 0) AS KAS_MASUK,
                COALESCE(KAS_KELUAR, 0) AS KAS_KELUAR,
                TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN
            FROM PETTY_CASH
            WHERE {string.Join(" AND ", cashWhere)}
            ORDER BY TGL DESC, TID DESC
            """, new { From = from.Date, ToNext = to.Date.AddDays(1), Grp = group?.Trim() }))
            .Select(r =>
            {
                decimal masuk = Dec(r.KAS_MASUK);
                decimal keluar = Dec(r.KAS_KELUAR);
                return new CashLedgerItem(
                    Str(r.NOTRANS),
                    r.TGL is null ? "-" : Convert.ToDateTime(r.TGL).ToString("yyyy-MM-dd"),
                    Str(r.KELOMPOK, "Kantor"),
                    masuk >= keluar ? "Masuk" : "Keluar",
                    masuk >= keluar ? masuk : keluar,
                    Str(r.KETERANGAN));
            }).ToList();

        var recentShifts = (await conn.QueryAsync<dynamic>($"""
            SELECT FIRST {Math.Min(10, limit)}
                TRIM(s.NOTRANS) AS NOTRANS,
                s.TGL_MASUK,
                TRIM(COALESCE(k.NAMA_KARYAWAN, s.KODE_KARYAWAN, '')) AS KASIR,
                COALESCE(s.SALDO_AWAL, 0) AS SALDO_AWAL,
                COALESCE(s.JML_SETOR, 0) AS JML_SETOR,
                COALESCE(s.SELISIH, 0) AS SELISIH,
                COALESCE(s.STATUS, 0) AS STATUS
            FROM SETORAN_KASIR s
            LEFT JOIN KARYAWAN k ON UPPER(TRIM(k.KODE_KARYAWAN)) = UPPER(TRIM(s.KODE_KARYAWAN))
            ORDER BY s.TGL_MASUK DESC, s.NOTRANS DESC
            """)).Select(r => new ShiftDepositItem(
                Str(r.NOTRANS),
                r.TGL_MASUK is null ? "-" : Convert.ToDateTime(r.TGL_MASUK).ToString("yyyy-MM-dd"),
                Str(r.KASIR, "-"),
                Dec(r.SALDO_AWAL),
                Dec(r.JML_SETOR),
                Dec(r.SELISIH),
                Int(r.STATUS) == 1 ? "Shift Aktif" : "Selesai")).ToList();

        var today = DateTime.Today;
        var giroRows = (await conn.QueryAsync<dynamic>("""
            SELECT FIRST 30
                TRIM(NO_BG) AS NO_BG,
                JATUH_TEMPO,
                COALESCE(JML_BG, 0) AS JML_BG,
                TRIM(COALESCE(NOREF, '')) AS NOREF,
                TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN
            FROM TRANS_BG
            ORDER BY JATUH_TEMPO ASC
            """)).Select(r =>
            {
                var ket = Str(r.KETERANGAN);
                bool cair = ket.Contains("[CAIR", StringComparison.OrdinalIgnoreCase);
                DateTime? jt = r.JATUH_TEMPO is null ? null : Convert.ToDateTime(r.JATUH_TEMPO).Date;
                bool overdue = !cair && jt.HasValue && jt.Value < today;
                return new GiroSummaryItem(
                    Str(r.NO_BG),
                    jt?.ToString("yyyy-MM-dd") ?? "-",
                    Dec(r.JML_BG),
                    Str(r.NOREF),
                    cair ? "Sudah Cair" : overdue ? "Aktif (Lewat Tempo)" : "Aktif / Belum Cair",
                    overdue);
            }).ToList();

        var activeGiros = giroRows.Where(g => g.Status != "Sudah Cair").ToList();

        return new FinanceCashflowResult(
            TotalSaldoKas: totalSaldo,
            SaldoKantor: saldoKantor,
            SaldoBank: saldoBank,
            TotalMasukPeriode: periodIn,
            TotalKeluarPeriode: periodOut,
            GiroAktifCount: activeGiros.Count,
            TotalGiroAktif: activeGiros.Sum(g => g.Nominal),
            GiroLewatTempoCount: activeGiros.Count(g => g.LewatTempo),
            Balances: grpRows,
            RecentCashEntries: recentCash,
            RecentShifts: recentShifts,
            Giros: giroRows.Take(limit).ToList());
    }

    private async Task<object> QueryFinanceAndCashflowAsync(
        DateTime from,
        DateTime to,
        string? group,
        int limit,
        CancellationToken ct)
    {
        var f = await QueryFinanceAndCashflowRawAsync(from, to, group, limit, ct);
        return new
        {
            periode = $"{from:yyyy-MM-dd} s/d {to:yyyy-MM-dd}",
            ringkasan_kas = new
            {
                total_saldo_kas_rp = f.TotalSaldoKas,
                saldo_kantor_rp = f.SaldoKantor,
                saldo_bank_rp = f.SaldoBank,
                kas_masuk_periode_rp = f.TotalMasukPeriode,
                kas_keluar_periode_rp = f.TotalKeluarPeriode
            },
            saldo_per_kelompok = f.Balances,
            mutasi_kas_terbaru = f.RecentCashEntries,
            setoran_shift_terbaru = f.RecentShifts,
            ringkasan_giro = new
            {
                giro_aktif_count = f.GiroAktifCount,
                total_giro_aktif_rp = f.TotalGiroAktif,
                giro_lewat_tempo_count = f.GiroLewatTempoCount
            },
            daftar_giro = f.Giros
        };
    }

    public Task<ReorderResult> ComputeReorderRawAsync(int periodDays, int leadTimeDays, int limit, CancellationToken ct) =>
        ComputeReorderRawAsync(periodDays, leadTimeDays, limit, null, ct);

    public async Task<ReorderResult> ComputeReorderRawAsync(int periodDays, int leadTimeDays, int limit, string? warehouse, CancellationToken ct)
    {
        var whStockMap = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var gd = (warehouse ?? "").Trim();
        if (gd.Length > 0)
        {
            await using var conn = _db.CreateConnection();
            await conn.OpenAsync(ct);
            var whRows = await conn.QueryAsync<dynamic>(
                "SELECT TRIM(KODE_BARANG) AS KODE, COALESCE(STOK_AKHIR, 0) AS STOK FROM STOK_BARANG_GUDANG WHERE UPPER(TRIM(KODE_GUDANG)) = UPPER(@G)",
                new { G = gd });
            foreach (var w in whRows)
            {
                var k = Str(w.KODE);
                if (!string.IsNullOrEmpty(k))
                    whStockMap[k] = Dec(w.STOK);
            }
        }

        var raw = (await _reports.GetReorderForecastAsync(periodDays, leadTimeDays)).ToList();
        var items = new List<ReorderItemDto>();
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(raw));
        foreach (var x in doc.RootElement.EnumerateArray())
        {
            var kode = GetString(x, "KodeBarang") ?? "";
            var nama = GetString(x, "NamaBarang") ?? "";
            var sat = GetString(x, "Satuan");
            var pem = GetString(x, "Pemasok") ?? "";
            decimal stokAkhir = x.TryGetProperty("StokAkhir", out var sa) && sa.ValueKind == JsonValueKind.Number ? sa.GetDecimal() : 0m;
            if (gd.Length > 0 && whStockMap.TryGetValue(kode, out var whStok))
                stokAkhir = whStok;

            decimal stokMin = x.TryGetProperty("StokMin", out var sm) && sm.ValueKind == JsonValueKind.Number ? sm.GetDecimal() : 0m;
            decimal hrgBeli = x.TryGetProperty("HrgBeli", out var hb) && hb.ValueKind == JsonValueKind.Number ? hb.GetDecimal() : 0m;
            decimal terjual = x.TryGetProperty("TotalTerjual", out var tj) && tj.ValueKind == JsonValueKind.Number ? tj.GetDecimal() : 0m;
            decimal saran = x.TryGetProperty("SaranQtyOrder", out var so) && so.ValueKind == JsonValueKind.Number ? so.GetDecimal() : 0m;

            if (gd.Length > 0 && stokMin > 0 && stokAkhir > stokMin && saran > 0 && stokAkhir >= Math.Max(stokMin * 2, 1))
                saran = 0m;

            items.Add(new ReorderItemDto(
                Kode: kode,
                Nama: nama,
                Satuan: string.IsNullOrWhiteSpace(sat) ? "PCS" : sat,
                Pemasok: pem,
                StokAkhir: stokAkhir,
                StokMin: stokMin,
                HrgBeli: hrgBeli,
                TotalTerjual: terjual,
                SaranQtyOrder: (int)Math.Max(0, Math.Ceiling(saran))));
        }

        var needOrder = items.Where(i => i.SaranQtyOrder > 0).Take(limit).ToList();
        var topSellers = items.OrderByDescending(i => i.TotalTerjual).Take(Math.Min(10, limit)).ToList();
        return new ReorderResult(items.Count, needOrder.Count, needOrder, topSellers);
    }

    public sealed record ReorderItemDto(
        string Kode, string Nama, string Satuan, string Pemasok,
        decimal StokAkhir, decimal StokMin, decimal HrgBeli, decimal TotalTerjual, int SaranQtyOrder);

    public sealed record ReorderResult(int EvaluatedCount, int NeedOrderCount, List<ReorderItemDto> NeedOrder, List<ReorderItemDto> TopSellers);

    private async Task<object> ComputeReorderAsync(int periodDays, int leadTimeDays, int limit, string? warehouse, CancellationToken ct)
    {
        var r = await ComputeReorderRawAsync(periodDays, leadTimeDays, limit, warehouse, ct);
        return new
        {
            gudang = string.IsNullOrWhiteSpace(warehouse) ? "Semua Gudang" : warehouse.Trim(),
            barang_dievaluasi = r.EvaluatedCount,
            perlu_kulakan = r.NeedOrderCount,
            estimasi_total_belanja_rp = r.NeedOrder.Sum(x => x.SaranQtyOrder * x.HrgBeli),
            saran_belanja = r.NeedOrder.Select(x => new
            {
                item_id = x.Kode,
                item_name = x.Nama,
                unit = x.Satuan,
                pemasok = x.Pemasok,
                stok = x.StokAkhir,
                stok_min = x.StokMin,
                terjual = x.TotalTerjual,
                qty = x.SaranQtyOrder,
                estimated_unit_cost = x.HrgBeli
            }),
            terlaris = r.TopSellers.Select(x => new { kode = x.Kode, nama = x.Nama, terjual = x.TotalTerjual, stok = x.StokAkhir })
        };
    }

    private async Task<object> QueryStoreOverviewAndAlertsAsync(DateTime from, DateTime to, CancellationToken ct)
    {
        var summary = await _reports.GetDashboardSummaryAsync(from, to);
        var remJson = JsonSerializer.Serialize(await _reports.GetRemindersAsync());
        using var remDoc = JsonDocument.Parse(remJson);
        var root = remDoc.RootElement;

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        var qtyPromos = (await conn.QueryAsync<dynamic>("""
            SELECT FIRST 10
                TRIM(d.KODE_BARANG) AS KODE,
                TRIM(COALESCE(b.NAMA_BARANG, d.KODE_BARANG)) AS NAMA,
                COALESCE(d.JUMLAH, 0) AS MIN_QTY,
                COALESCE(d.POTONGAN_PERSEN, 0) AS PERSEN,
                COALESCE(d.POTONGAN_RP, 0) AS RP
            FROM BARANG_DISKON_JUMLAH d
            LEFT JOIN BARANG b ON b.KODE_BARANG = d.KODE_BARANG
            WHERE COALESCE(d.STATUS, 1) = 1
            """)).Select(r => new
        {
            kode = Str(r.KODE),
            nama = Str(r.NAMA),
            min_qty = Dec(r.MIN_QTY),
            diskon_persen = Dec(r.PERSEN),
            diskon_rp = Dec(r.RP)
        }).ToList();

        decimal marginPct = summary.TotalOmzet > 0 ? Math.Round((summary.TotalLaba / summary.TotalOmzet) * 100m, 1) : 0m;

        return new
        {
            periode = $"{from:yyyy-MM-dd} s/d {to:yyyy-MM-dd}",
            omzet = summary.TotalOmzet,
            hpp = summary.TotalHpp,
            laba_kotor = summary.TotalLaba,
            margin_persen = marginPct,
            jumlah_transaksi = summary.TotalTransaksi,
            promo_aktif = qtyPromos,
            stok_menipis = root.TryGetProperty("LowStock", out var ls) ? ls.Clone() : default,
            hampir_expired = root.TryGetProperty("Expiring", out var ex) ? ex.Clone() : default,
            hutang_jatuh_tempo = root.TryGetProperty("PayablesDue", out var pd) ? pd.Clone() : default,
            piutang_jatuh_tempo = root.TryGetProperty("ReceivablesDue", out var rd) ? rd.Clone() : default,
            giro_jatuh_tempo = root.TryGetProperty("GiroDue", out var gd) ? gd.Clone() : default
        };
    }

    private async Task<object> QueryPromosAndShiftsAsync(CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var qtyPromos = (await conn.QueryAsync<dynamic>("""
            SELECT FIRST 15
                TRIM(d.KODE_BARANG) AS KODE,
                TRIM(COALESCE(b.NAMA_BARANG, d.KODE_BARANG)) AS NAMA,
                COALESCE(d.JUMLAH, 0) AS MIN_QTY,
                COALESCE(d.POTONGAN_PERSEN, 0) AS PERSEN,
                COALESCE(d.POTONGAN_RP, 0) AS RP
            FROM BARANG_DISKON_JUMLAH d
            LEFT JOIN BARANG b ON b.KODE_BARANG = d.KODE_BARANG
            WHERE COALESCE(d.STATUS, 1) = 1
            """)).Select(r => new
        {
            kode = Str(r.KODE), nama = Str(r.NAMA), min_qty = Dec(r.MIN_QTY),
            diskon_persen = Dec(r.PERSEN), diskon_rp = Dec(r.RP)
        }).ToList();

        var shifts = (await conn.QueryAsync<dynamic>("""
            SELECT FIRST 5
                TRIM(s.NOTRANS) AS NOTRANS,
                s.TGL_MASUK,
                TRIM(COALESCE(k.NAMA_KARYAWAN, s.KODE_KARYAWAN, '')) AS KASIR,
                COALESCE(s.SALDO_AWAL, 0) AS SALDO_AWAL,
                COALESCE(s.JML_SETOR, 0) AS JML_SETOR,
                COALESCE(s.STATUS, 0) AS STATUS
            FROM SETORAN_KASIR s
            LEFT JOIN KARYAWAN k ON UPPER(TRIM(k.KODE_KARYAWAN)) = UPPER(TRIM(s.KODE_KARYAWAN))
            ORDER BY s.TGL_MASUK DESC, s.NOTRANS DESC
            """)).Select(r => new
        {
            notrans = Str(r.NOTRANS),
            tgl = r.TGL_MASUK is null ? "" : Convert.ToDateTime(r.TGL_MASUK).ToString("yyyy-MM-dd"),
            kasir = Str(r.KASIR),
            saldo_awal = Dec(r.SALDO_AWAL),
            jml_setor = Dec(r.JML_SETOR),
            status = Int(r.STATUS) == 1 ? "Shift Aktif" : "Selesai"
        }).ToList();

        return new { promo_diskon_jumlah = qtyPromos, shift_terbaru = shifts };
    }

    private async Task<object> ExecuteWebSearchAsync(string query, int maxResults, string? tavilyKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tavilyKey) || string.IsNullOrWhiteSpace(query))
            return new { results = Array.Empty<object>(), note = "Pencarian web belum aktif." };

        try
        {
            var client = _httpFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);
            var body = JsonSerializer.Serialize(new
            {
                api_key = tavilyKey,
                query = AiAnalystResponseParser.SanitizeTextForLlm(query),
                max_results = Math.Clamp(maxResults, 1, 5),
                search_depth = "basic"
            });
            using var resp = await client.PostAsync("https://api.tavily.com/search", new StringContent(body, Encoding.UTF8, "application/json"), ct);
            if (!resp.IsSuccessStatusCode)
                return new { results = Array.Empty<object>(), note = "Gagal mengambil hasil pencarian web." };

            var raw = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(raw);
            var list = new List<object>();
            if (doc.RootElement.TryGetProperty("results", out var resArr) && resArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in resArr.EnumerateArray())
                {
                    list.Add(new
                    {
                        title = item.TryGetProperty("title", out var t) ? t.GetString() : "",
                        url = item.TryGetProperty("url", out var u) ? u.GetString() : "",
                        content = item.TryGetProperty("content", out var c) ? c.GetString() : ""
                    });
                }
            }
            return new { results = list };
        }
        catch
        {
            return new { results = Array.Empty<object>(), note = "Pencarian web sementara tidak tersedia." };
        }
    }

    public static object SearchAppGuideRaw(string query)
    {
        var matches = AiAppKnowledgeBase.Search(query, 3);
        return new
        {
            count = matches.Count,
            topics = matches.Select(t => new
            {
                topic_id = t.TopicId,
                title = t.Title,
                area = t.Area,
                steps = t.Steps,
                shortcuts = t.Shortcuts,
                action_link = t.ActionLink is null ? null : new
                {
                    label = t.ActionLink.Label,
                    target_route = t.ActionLink.TargetRoute,
                    sub_target = t.ActionLink.SubTarget,
                    glyph = t.ActionLink.Glyph
                }
            }).ToList()
        };
    }

    public sealed record ReportDatasetReadResult(
        string ReportKey,
        string Title,
        string Period,
        int TotalRows,
        List<string> SummaryItems,
        List<string> Headers,
        List<List<string>> Rows);

    public async Task<ReportDatasetReadResult> QueryReportDatasetRawAsync(
        string reportKey,
        DateTime from,
        DateTime to,
        string? division,
        string? group,
        string? search,
        int days,
        int limit,
        CancellationToken ct)
    {
        var key = (reportKey ?? "sales-detail").Trim().ToLowerInvariant();
        var dFrom = from.Date;
        var dTo = to.Date < dFrom ? dFrom : to.Date;
        var maxRows = Math.Clamp(limit, 1, 30);

        // Khusus Rincian Penjualan (Invoice) yang pada ReportsAdminController dibuat lewat Query langsung
        if (key == "sales-detail")
            return await QuerySalesDetailDatasetAsync(dFrom, dTo, division, group, search, maxRows, ct);

        KasirApiService.Core.Models.ReportDataset ds = key switch
        {
            "profit-loss" => await _reports.GetProfitLossReportAsync(dFrom, dTo, division, group),
            "posisi-stok" => await _reports.GetPosisiStokReportAsync(division, group),
            "sales-by-hour" => await _reports.GetSalesByHourReportAsync(dFrom, dTo),
            "sales-by-division" => await _reports.GetSalesByDivisionReportAsync(dFrom, dTo),
            "sales-by-payment" => await _reports.GetSalesByPaymentReportAsync(dFrom, dTo),
            "sales-by-card" => await _reports.GetSalesByCardReportAsync(dFrom, dTo),
            "sales-by-product" or "top-items" or "top-revenue" => await _reports.GetSalesByProductReportAsync(dFrom, dTo, division, group, search),
            "low-stock" => await _reports.GetLowStockReportAsync(division, group),
            "over-stock" => await _reports.GetOverStockReportAsync(division, group),
            "zero-stock" => await _reports.GetZeroStockReportAsync(division, group),
            "dead-stock" => await _reports.GetDeadStockReportAsync(Math.Clamp(days, 1, 365), division, group),
            "stock-valuation" => await _reports.GetStockValuationReportAsync(division, group),
            "sales-by-group" => await _reports.GetSalesByGroupDatasetAsync(dFrom, dTo),
            "salesman-commission" => await _reports.GetSalesmanCommissionDatasetAsync(dFrom, dTo),
            "loyalty-redemptions" => await _reports.GetLoyaltyRedemptionsDatasetAsync(dFrom, dTo, search),
            "item-history" => await _reports.GetItemHistoryDatasetAsync(dFrom, dTo, search, Math.Max(maxRows, 30)),
            "service-orders" => await _reports.GetServiceOrdersDatasetAsync(dFrom, dTo, search),
            "expiring" => await _reports.GetExpiringDatasetAsync(Math.Clamp(days, 1, 365), division, group, search),
            "forecast" => await _reports.GetForecastDatasetAsync(Math.Clamp(days, 7, 365), 7, division, group, search),
            "consignment-sales" => await _reports.GetConsignmentSalesDatasetAsync(dFrom, dTo, null, search),
            "profit-loss-monthly" => await _reports.GetProfitLossMonthlyReportAsync(dFrom, dTo, division, group),
            "purchasing-summary" => await _reports.GetPurchasingAnalyticsDatasetAsync(dFrom, dTo, "transactions", null, search),
            "purchasing-by-supplier" => await _reports.GetPurchasingAnalyticsDatasetAsync(dFrom, dTo, "by-supplier", null, search),
            "purchasing-returns" => await _reports.GetPurchasingAnalyticsDatasetAsync(dFrom, dTo, "returns", null, search),
            _ => await _reports.GetSalesByProductReportAsync(dFrom, dTo, division, group, search)
        };

        var summaryList = new List<string>();
        if (!string.IsNullOrWhiteSpace(ds.Meta.Kpi1Title)) summaryList.Add($"{ds.Meta.Kpi1Title}: {ds.Meta.Kpi1Value}");
        if (!string.IsNullOrWhiteSpace(ds.Meta.Kpi2Title)) summaryList.Add($"{ds.Meta.Kpi2Title}: {ds.Meta.Kpi2Value}");
        if (!string.IsNullOrWhiteSpace(ds.Meta.Kpi3Title)) summaryList.Add($"{ds.Meta.Kpi3Title}: {ds.Meta.Kpi3Value}");
        if (!string.IsNullOrWhiteSpace(ds.Meta.Kpi4Title)) summaryList.Add($"{ds.Meta.Kpi4Title}: {ds.Meta.Kpi4Value}");

        var firstRow = ds.Rows.FirstOrDefault();
        var colKeys = firstRow is null
            ? new List<string>()
            : firstRow.Keys.Take(6).ToList();

        var rows = new List<List<string>>();
        foreach (var r in ds.Rows.Take(maxRows))
        {
            rows.Add(colKeys.Select(k => r.TryGetValue(k, out var v) ? FormatDynamicValue(k, v) : "-").ToList());
        }

        return new ReportDatasetReadResult(
            ReportKey: key,
            Title: string.IsNullOrWhiteSpace(ds.Meta.ChartTitle) ? key : ds.Meta.ChartTitle,
            Period: $"{dFrom:dd MMM yyyy} – {dTo:dd MMM yyyy}",
            TotalRows: ds.Rows.Count,
            SummaryItems: summaryList,
            Headers: colKeys,
            Rows: rows);
    }

    private async Task<ReportDatasetReadResult> QuerySalesDetailDatasetAsync(
        DateTime from, DateTime to, string? division, string? group, string? search, int limit, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var clauses = new List<string> { "j.TGL_TRANS >= @From AND j.TGL_TRANS < @ToNext" };
        if (!string.IsNullOrWhiteSpace(division))
            clauses.Add("UPPER(TRIM(COALESCE(b.DIVISI, ''))) = UPPER(@Div)");
        if (!string.IsNullOrWhiteSpace(group))
            clauses.Add("UPPER(TRIM(COALESCE(b.KELOMPOK, ''))) = UPPER(@Grp)");
        if (!string.IsNullOrWhiteSpace(search))
            clauses.Add("(UPPER(j.NOTRANS) CONTAINING @Q OR UPPER(COALESCE(j.NAMA_PELANGGAN, '')) CONTAINING @Q OR UPPER(COALESCE(d.NAMA_BARANG, '')) CONTAINING @Q)");

        var sql = $"""
            SELECT FIRST 250
                j.TGL_TRANS,
                TRIM(j.NOTRANS) AS NOTRANS,
                TRIM(COALESCE(j.KODE, '')) AS KODE_TRX,
                TRIM(COALESCE(j.NAMA_PELANGGAN, 'Tunai')) AS PELANGGAN,
                TRIM(COALESCE(k.NAMA_KELOMPOK, b.KELOMPOK, '-')) AS KATEGORI,
                TRIM(COALESCE(d.NAMA_BARANG, b.NAMA_BARANG, '-')) AS NAMA_BARANG,
                COALESCE(d.JML, 0) AS QTY,
                COALESCE(d.HRG_JUAL, 0) AS HARGA,
                COALESCE(d.POTONGAN, 0) AS DISKON,
                COALESCE(d.TOTAL, 0) AS SUBTOTAL
            FROM TRANS_JUAL j
            INNER JOIN TRANS_JUAL_DETIL d ON d.NOTRANS = j.NOTRANS
            LEFT JOIN BARANG b ON UPPER(TRIM(b.KODE_BARANG)) = UPPER(TRIM(d.KODE_BARANG))
            LEFT JOIN KELOMPOK k ON UPPER(TRIM(k.KODE_KELOMPOK)) = UPPER(TRIM(b.KELOMPOK))
            WHERE {string.Join(" AND ", clauses)}
            ORDER BY j.TGL_TRANS DESC, j.NOTRANS DESC, d.URUTAN ASC
            """;

        var allRows = (await conn.QueryAsync<dynamic>(sql, new
        {
            From = from.Date,
            ToNext = to.Date.AddDays(1),
            Div = division?.Trim(),
            Grp = group?.Trim(),
            Q = search?.Trim().ToUpperInvariant()
        })).ToList();

        int trxCount = 0;
        int returnCount = 0;
        var distinctTrx = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        decimal totalQty = 0m;
        decimal totalDisc = 0m;
        decimal totalNet = 0m;

        var sample = new List<List<string>>();
        foreach (var raw in allRows)
        {
            var dict = (IDictionary<string, object?>)raw;
            string notrans = Str(dict.TryGetValue("NOTRANS", out var nt) ? nt : null);
            string kodeTrx = Str(dict.TryGetValue("KODE_TRX", out var kt) ? kt : null).ToUpperInvariant();
            bool isRet = kodeTrx == "TR" || notrans.StartsWith("TR", StringComparison.OrdinalIgnoreCase);
            decimal sign = isRet ? -1m : 1m;
            decimal qty = Dec(dict.TryGetValue("QTY", out var qv) ? qv : null) * sign;
            decimal disc = Dec(dict.TryGetValue("DISKON", out var dv) ? dv : null);
            decimal sub = Dec(dict.TryGetValue("SUBTOTAL", out var sv) ? sv : null) * sign;

            if (distinctTrx.Add(notrans))
            {
                trxCount++;
                if (isRet) returnCount++;
            }
            totalQty += qty;
            totalDisc += disc;
            totalNet += sub;

            if (sample.Count < limit)
            {
                var dtObj = dict.TryGetValue("TGL_TRANS", out var tv) ? tv : null;
                string dtStr = dtObj is DateTime dt ? dt.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) : Str(dtObj, "-");
                sample.Add([
                    dtStr,
                    notrans,
                    Str(dict.TryGetValue("PELANGGAN", out var pv) ? pv : null, "Tunai"),
                    Str(dict.TryGetValue("NAMA_BARANG", out var nv) ? nv : null, "-"),
                    qty.ToString("0.##", CultureInfo.InvariantCulture),
                    AiAnalystResponseParser.FormatRupiah(sub)
                ]);
            }
        }

        decimal avgTrx = trxCount > 0 ? totalNet / trxCount : 0m;
        var summary = new List<string>
        {
            $"Total Transaksi: {trxCount} trx ({returnCount} retur, {allRows.Count} baris)",
            $"Total Qty Bersih: {totalQty:0.##}",
            $"Total Diskon: {AiAnalystResponseParser.FormatRupiah(totalDisc)}",
            $"Total Penjualan Bersih: {AiAnalystResponseParser.FormatRupiah(totalNet)}",
            $"Rata-rata Transaksi: {AiAnalystResponseParser.FormatRupiah(avgTrx)}"
        };

        return new ReportDatasetReadResult(
            ReportKey: "sales-detail",
            Title: "Laporan Rincian Penjualan (Invoice)",
            Period: $"{from:dd MMM yyyy} – {to:dd MMM yyyy}",
            TotalRows: allRows.Count,
            SummaryItems: summary,
            Headers: ["Tanggal", "No. Invoice", "Pelanggan", "Barang", "Qty", "Subtotal"],
            Rows: sample);
    }

    public sealed record TransactionDetailReadResult(
        bool Found,
        string DocType,
        string Notrans,
        string Tanggal,
        string Counterparty,
        string PaymentOrStatus,
        decimal Total,
        string Note,
        List<string> Items);

    public async Task<TransactionDetailReadResult> QueryTransactionDetailRawAsync(string notrans, string? docType, CancellationToken ct)
    {
        var no = (notrans ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(no))
            return new TransactionDetailReadResult(false, docType ?? "", "", "-", "-", "-", 0m, "Nomor transaksi kosong.", []);

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        string hint = (docType ?? "").Trim().ToLowerInvariant();
        bool trySale = no.StartsWith("TS") || no.StartsWith("TR") || hint is "receipt" or "invoice" or "delivery-note" or "sale-return";
        bool tryPurchase = no.StartsWith("PO") || no.StartsWith("PR") || no.StartsWith("RB") || hint is "purchase" or "purchase-return";
        bool tryConsign = no.StartsWith("KN") || no.StartsWith("KR") || no.StartsWith("SO") || hint is "consignment" or "opname";

        if (!trySale && !tryPurchase && !tryConsign)
        {
            trySale = true; tryPurchase = true; tryConsign = true;
        }

        if (trySale)
        {
            var hdr = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM TRANS_JUAL WHERE UPPER(TRIM(NOTRANS)) = @N", new { N = no });
            if (hdr is not null)
            {
                var d = ToCiDict((object)hdr);
                var detRows = (await conn.QueryAsync<dynamic>("SELECT FIRST 30 * FROM TRANS_JUAL_DETIL WHERE UPPER(TRIM(NOTRANS)) = @N ORDER BY URUTAN", new { N = no })).ToList();
                var items = detRows.Select(r =>
                {
                    var it = ToCiDict((object)r);
                    var nm = Str(Get(it, "NAMA_BARANG"), Str(Get(it, "KODE_BARANG")));
                    var qty = Dec(Get(it, "JML"));
                    var hrg = Dec(Get(it, "HRG_JUAL"));
                    var tot = Dec(Get(it, "TOTAL"));
                    return $"{nm} | {qty:0.##} x {AiAnalystResponseParser.FormatRupiah(hrg)} = {AiAnalystResponseParser.FormatRupiah(tot)}";
                }).ToList();

                bool isRet = no.StartsWith("TR") || Str(Get(d, "KODE")).Equals("TR", StringComparison.OrdinalIgnoreCase);
                return new TransactionDetailReadResult(
                    Found: true,
                    DocType: isRet ? "Retur Penjualan" : "Penjualan / Struk",
                    Notrans: Str(Get(d, "NOTRANS"), no),
                    Tanggal: FormatDateObj(Get(d, "TGL_TRANS")),
                    Counterparty: Str(Get(d, "NAMA_PELANGGAN"), "Tunai"),
                    PaymentOrStatus: Str(Get(d, "CARA_BAYAR"), "Tunai"),
                    Total: Dec(Get(d, "TOTAL_TRANS")),
                    Note: Str(Get(d, "KETERANGAN")),
                    Items: items);
            }
        }

        if (tryPurchase)
        {
            var hdr = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM TRANS_BELI WHERE UPPER(TRIM(NOTRANS)) = @N", new { N = no });
            if (hdr is not null)
            {
                var d = ToCiDict((object)hdr);
                var detRows = (await conn.QueryAsync<dynamic>("SELECT FIRST 30 * FROM TRANS_BELI_DETIL WHERE UPPER(TRIM(NOTRANS)) = @N ORDER BY URUTAN", new { N = no })).ToList();
                var items = detRows.Select(r =>
                {
                    var it = ToCiDict((object)r);
                    var nm = Str(Get(it, "NAMA_BARANG"), Str(Get(it, "KODE_BARANG")));
                    var qty = Dec(Get(it, "JML"));
                    var hrg = Dec(Get(it, "HRG_BELI"));
                    var tot = Dec(Get(it, "TOTAL"));
                    return $"{nm} | {qty:0.##} x {AiAnalystResponseParser.FormatRupiah(hrg)} = {AiAnalystResponseParser.FormatRupiah(tot)}";
                }).ToList();

                bool isRet = no.StartsWith("PR") || no.StartsWith("RB") || Str(Get(d, "KODE")).Equals("PR", StringComparison.OrdinalIgnoreCase);
                decimal beliTotal = Dec(Get(d, "TOTAL_TRANS"));
                if (beliTotal <= 0m) beliTotal = Dec(Get(d, "JML_BAYAR"));
                return new TransactionDetailReadResult(
                    Found: true,
                    DocType: isRet ? "Retur Pembelian" : "Pembelian / PO",
                    Notrans: Str(Get(d, "NOTRANS"), no),
                    Tanggal: FormatDateObj(Get(d, "TGL_TRANS")),
                    Counterparty: Str(Get(d, "NAMA_PEMASOK"), Str(Get(d, "KODE_PEMASOK"), "-")),
                    PaymentOrStatus: Str(Get(d, "CARA_BAYAR"), "Tunai"),
                    Total: beliTotal,
                    Note: Str(Get(d, "KETERANGAN")),
                    Items: items);
            }
        }

        if (tryConsign)
        {
            var hdr = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM PENYESUAIAN_STOK WHERE UPPER(TRIM(NOTRANS)) = @N", new { N = no });
            if (hdr is not null)
            {
                var d = ToCiDict((object)hdr);
                var detRows = (await conn.QueryAsync<dynamic>("SELECT FIRST 30 * FROM PENYESUAIAN_STOK_DETIL WHERE UPPER(TRIM(NOTRANS)) = @N ORDER BY URUTAN", new { N = no })).ToList();
                decimal sumVal = 0m;
                var items = detRows.Select(r =>
                {
                    var it = ToCiDict((object)r);
                    var nm = Str(Get(it, "NAMA_BARANG"), Str(Get(it, "KODE_BARANG")));
                    var masuk = Dec(Get(it, "STOK_MASUK"));
                    var keluar = Dec(Get(it, "STOK_KELUAR"));
                    var hpp = Dec(Get(it, "HPP"));
                    var qty = masuk > 0 ? masuk : keluar;
                    sumVal += qty * hpp;
                    return $"{nm} | {(masuk > 0 ? $"+{masuk:0.##}" : $"-{keluar:0.##}")} @ {AiAnalystResponseParser.FormatRupiah(hpp)}";
                }).ToList();

                var kode = Str(Get(d, "KODE")).ToUpperInvariant();
                string dtLabel = kode == "KR" || no.StartsWith("KR") ? "Retur Konsinyasi"
                    : kode == "KN" || no.StartsWith("KN") ? "Terima Konsinyasi"
                    : "Penyesuaian Stok / Opname";

                return new TransactionDetailReadResult(
                    Found: true,
                    DocType: dtLabel,
                    Notrans: Str(Get(d, "NOTRANS"), no),
                    Tanggal: FormatDateObj(Get(d, "TGL_TRANS")),
                    Counterparty: Str(Get(d, "NAMA_KARYAWAN"), "Admin"),
                    PaymentOrStatus: dtLabel,
                    Total: sumVal,
                    Note: Str(Get(d, "KETERANGAN")),
                    Items: items);
            }
        }

        return new TransactionDetailReadResult(false, docType ?? "Dokumen", no, "-", "-", "-", 0m, "Nomor transaksi tidak ditemukan di database.", []);
    }

    private static Dictionary<string, object?> ToCiDict(object row)
    {
        var ci = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in (IDictionary<string, object?>)row)
            ci[kv.Key] = kv.Value;
        return ci;
    }

    private static object? Get(Dictionary<string, object?> d, string key) =>
        d.TryGetValue(key, out var v) ? v : null;

    private static string FormatDateObj(object? v) =>
        v is DateTime dt ? dt.ToString("dd MMM yyyy HH:mm", IdCulture) : Str(v, "-");

    private static string FormatDynamicValue(string key, object? val)
    {
        if (val is null || val is DBNull) return "-";
        if (val is DateTime dt) return dt.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        if (val is decimal dec || val is double || val is float || val is int || val is long)
        {
            var num = Convert.ToDecimal(val);
            var kl = key.ToLowerInvariant();
            if (kl.Contains("qty") || kl.Contains("jml") || kl.Contains("stok") || kl.Contains("count") || kl.Contains("jumlah") || kl.Contains("trx") || kl.Contains("hari") || kl.Contains("persen") || kl.Contains("pct"))
                return num.ToString("0.##", CultureInfo.InvariantCulture);
            if (kl.Contains("omzet") || kl.Contains("laba") || kl.Contains("total") || kl.Contains("harga") || kl.Contains("nilai") || kl.Contains("diskon") || kl.Contains("hpp") || kl.Contains("komisi") || kl.Contains("subtotal") || kl.Contains("modal"))
                return AiAnalystResponseParser.FormatRupiah(num);
            return num.ToString("0.##", CultureInfo.InvariantCulture);
        }
        return Convert.ToString(val)?.Trim() ?? "-";
    }

    private static IDisposable? ParseArgsSafe(string? json, out JsonElement root)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                var emptyDoc = JsonDocument.Parse("{}");
                root = emptyDoc.RootElement;
                return emptyDoc;
            }
            var doc = JsonDocument.Parse(json);
            root = doc.RootElement;
            return doc;
        }
        catch
        {
            var emptyDoc = JsonDocument.Parse("{}");
            root = emptyDoc.RootElement;
            return emptyDoc;
        }
    }

    private static string? GetString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool GetBool(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static int GetInt(JsonElement el, string name, int fallback, int min, int max)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i))
                return Math.Clamp(i, min, max);
            if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var parsed))
                return Math.Clamp(parsed, min, max);
        }
        return Math.Clamp(fallback, min, max);
    }

    private static DateTime? ParseDate(string? s) =>
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt) ? dt.Date : null;

    private static string Str(object? v, string fallback = "") =>
        v is null || v is DBNull ? fallback : (Convert.ToString(v)?.Trim() ?? fallback);

    private static decimal Dec(object? v) =>
        v is null || v is DBNull ? 0m : Convert.ToDecimal(v);

    private static int Int(object? v) =>
        v is null || v is DBNull ? 0 : Convert.ToInt32(v);
}
