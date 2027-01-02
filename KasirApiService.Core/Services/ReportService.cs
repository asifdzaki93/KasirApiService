using System.Collections.Concurrent;
using System.Globalization;
using Dapper;
using FirebirdSql.Data.FirebirdClient;
using KasirApiService.Core.Config;
using KasirApiService.Core.Data;
using KasirApiService.Core.Helpers;
using KasirApiService.Core.Models;

namespace KasirApiService.Core.Services;

public sealed class ReportService
{
    private static readonly CultureInfo IdCulture = CultureInfo.GetCultureInfo("id-ID");
    private static readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, ReportDataset Dataset)> SnapshotCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, ProductSalesBaseSnapshot Snapshot)> ProductSalesBaseCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly IFirebirdDbFactory _db;
    private readonly IExtendedSettingsProvider? _extSettings;

    public ReportService(IFirebirdDbFactory db, IExtendedSettingsProvider? extSettings = null)
    {
        _db = db;
        _extSettings = extSettings;
    }

    private (int CutoffDay, int FiscalStartMonth) GetPeriodConfig()
    {
        int cutoff = FinancialPeriodHelper.NormalizeCutoffDay(_extSettings?.GetInt("financialCutoffDay", 1) ?? 1);
        int startMonth = FinancialPeriodHelper.NormalizeFiscalStartMonth(_extSettings?.GetInt("fiscalYearStartMonth", 1) ?? 1);
        return (cutoff, startMonth);
    }

    public async Task<ReportDataset> GetCachedOrComputeAsync(
        string cacheKey,
        bool forceRefresh,
        Func<Task<ReportDataset>> factory)
    {
        var now = DateTime.UtcNow;
        foreach (var kv in SnapshotCache)
        {
            if (kv.Value.ExpiresUtc <= now)
                SnapshotCache.TryRemove(kv.Key, out _);
        }

        string fullKey = $"{_db.Settings.DatabaseLoc}|{cacheKey}";
        if (!forceRefresh && SnapshotCache.TryGetValue(fullKey, out var hit) && hit.ExpiresUtc > now)
            return hit.Dataset;

        var ds = await factory();
        SnapshotCache[fullKey] = (now.AddSeconds(90), ds);
        return ds;
    }

    private static string Rp(decimal value) => $"Rp {Math.Round(value, 0).ToString("N0", IdCulture)}";
    private static string Num(decimal value) => value.ToString(value % 1 == 0 ? "N0" : "N2", IdCulture);
    private static string Num(int value) => value.ToString("N0", IdCulture);
    private static string Pct(decimal value) => $"{value.ToString("N1", IdCulture)}%";
    private static string FormatRange(DateTime from, DateTime to) =>
        from.Date == to.Date
            ? from.ToString("dd MMM yyyy", IdCulture)
            : $"{from.ToString("dd MMM yyyy", IdCulture)} – {to.ToString("dd MMM yyyy", IdCulture)}";

    private static (DateTime From, DateTime To, DateTime ToNext) NormalizeRange(DateTime? from, DateTime? to, int defaultDaysBack)
    {
        var dTo = (to ?? DateTime.Today).Date;
        var dFrom = (from ?? dTo.AddDays(-defaultDaysBack)).Date;
        if (dTo < dFrom) (dFrom, dTo) = (dTo, dFrom);
        return (dFrom, dTo, dTo.AddDays(1));
    }

    private sealed record BarangMeta(
        string Kode,
        string Barcode,
        string Barcode2,
        string Nama,
        string Satuan,
        string DivisiKode,
        string KelompokKode,
        string PemasokKode,
        decimal StokAwal,
        decimal StokMasuk,
        decimal StokKeluar,
        decimal StokAkhir,
        decimal StokMin,
        decimal StokMaks,
        decimal JmlReorder,
        decimal HrgBeli,
        decimal HrgJual,
        int Aktif);

    private readonly record struct ProductSalesAgg(
        decimal QtyJual,
        decimal QtyRetur,
        decimal Diskon,
        decimal OmzetBersih,
        decimal HppBersih,
        int JmlTx);

    private sealed record ProductSalesBaseSnapshot(
        MasterLookupCache Master,
        Dictionary<string, ProductSalesAgg> AggMap);

    private sealed class MasterLookupCache
    {
        public Dictionary<string, BarangMeta> BarangMap { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> DivisiMap { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> KelompokMap { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> PemasokMap { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> BankMap { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string DivisiName(string? kode)
        {
            var k = (kode ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(k)) return "Tanpa Divisi";
            return DivisiMap.TryGetValue(k, out var nm) && !string.IsNullOrWhiteSpace(nm) ? nm : k;
        }

        public string KelompokName(string? kode)
        {
            var k = (kode ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(k)) return "-";
            return KelompokMap.TryGetValue(k, out var nm) && !string.IsNullOrWhiteSpace(nm) ? nm : k;
        }

        public string KelompokKey(string? kode)
        {
            var k = (kode ?? string.Empty).Trim();
            return string.IsNullOrEmpty(k) ? "-" : k;
        }

        public string KelompokDisplayName(string? kode)
        {
            var k = (kode ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(k) || k == "-") return "Tanpa Kelompok";
            return KelompokMap.TryGetValue(k, out var nm) && !string.IsNullOrWhiteSpace(nm) ? nm : k;
        }

        public string PemasokName(string? kode)
        {
            var k = (kode ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(k)) return "-";
            return PemasokMap.TryGetValue(k, out var nm) && !string.IsNullOrWhiteSpace(nm) ? nm : k;
        }

        public Dictionary<string, decimal> BankAdminRateMap { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string BankName(string? kode)
        {
            var k = (kode ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(k)) return "Lainnya";
            return BankMap.TryGetValue(k, out var nm) && !string.IsNullOrWhiteSpace(nm) ? nm : k;
        }

        public decimal BankAdminRate(string? kode)
        {
            var k = (kode ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(k)) return 0m;
            return BankAdminRateMap.TryGetValue(k, out var rate) ? rate : 0m;
        }

        public static bool MatchesDivisi(string? itemDivisi, string? divFilter) =>
            string.IsNullOrWhiteSpace(divFilter) ||
            string.Equals((itemDivisi ?? string.Empty).Trim(), divFilter.Trim(), StringComparison.OrdinalIgnoreCase);

        public static bool MatchesKelompok(string? itemKelompok, string? kelFilter)
        {
            if (string.IsNullOrWhiteSpace(kelFilter)) return true;
            var f = kelFilter.Trim();
            var k = (itemKelompok ?? string.Empty).Trim();
            return f == "-" ? string.IsNullOrEmpty(k) : string.Equals(k, f, StringComparison.OrdinalIgnoreCase);
        }

        public IEnumerable<BarangMeta> ActiveItems(string? divisiFilter = null, string? kelompokFilter = null) =>
            BarangMap.Values.Where(b =>
                b.Aktif == 1 &&
                MatchesDivisi(b.DivisiKode, divisiFilter) &&
                MatchesKelompok(b.KelompokKode, kelompokFilter));
    }

    private static async Task<MasterLookupCache> LoadMasterLookupsAsync(FbConnection conn, bool includeRefs = true)
    {
        var cache = new MasterLookupCache();

        var items = await conn.QueryAsync<dynamic>("""
            SELECT
                TRIM(KODE_BARANG) AS KODE_BARANG,
                TRIM(BARCODE) AS BARCODE,
                TRIM(BARCODE2) AS BARCODE2,
                TRIM(NAMA_BARANG) AS NAMA_BARANG,
                TRIM(SATUAN) AS SATUAN,
                TRIM(DIVISI) AS DIVISI,
                TRIM(KELOMPOK) AS KELOMPOK,
                TRIM(PEMASOK) AS PEMASOK,
                COALESCE(STOK_AWAL, 0) AS STOK_AWAL,
                COALESCE(STOK_MASUK, 0) AS STOK_MASUK,
                COALESCE(STOK_KELUAR, 0) AS STOK_KELUAR,
                COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR,
                COALESCE(STOK_MIN, 0) AS STOK_MIN,
                COALESCE(STOK_MAKS, 0) AS STOK_MAKS,
                COALESCE(JML_REORDER, 0) AS JML_REORDER,
                COALESCE(HRG_BELI, 0) AS HRG_BELI,
                COALESCE(HRG_JUAL, 0) AS HRG_JUAL,
                COALESCE(AKTIF, 1) AS AKTIF
            FROM BARANG
            """);

        foreach (var r in items)
        {
            string kode = Convert.ToString(r.KODE_BARANG)?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(kode)) continue;
            cache.BarangMap[kode] = new BarangMeta(
                kode,
                Convert.ToString(r.BARCODE)?.Trim() ?? string.Empty,
                Convert.ToString(r.BARCODE2)?.Trim() ?? string.Empty,
                Convert.ToString(r.NAMA_BARANG)?.Trim() ?? kode,
                Convert.ToString(r.SATUAN)?.Trim() ?? "PCS",
                Convert.ToString(r.DIVISI)?.Trim() ?? string.Empty,
                Convert.ToString(r.KELOMPOK)?.Trim() ?? string.Empty,
                Convert.ToString(r.PEMASOK)?.Trim() ?? string.Empty,
                Convert.ToDecimal(r.STOK_AWAL),
                Convert.ToDecimal(r.STOK_MASUK),
                Convert.ToDecimal(r.STOK_KELUAR),
                Convert.ToDecimal(r.STOK_AKHIR),
                Convert.ToDecimal(r.STOK_MIN),
                Convert.ToDecimal(r.STOK_MAKS),
                Convert.ToDecimal(r.JML_REORDER),
                Convert.ToDecimal(r.HRG_BELI),
                Convert.ToDecimal(r.HRG_JUAL),
                Convert.ToInt32(r.AKTIF));
        }

        if (includeRefs)
        {
            foreach (var d in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_DIVISI) AS KODE, TRIM(NAMA_DIVISI) AS NAMA FROM DIVISI"))
            {
                string k = Convert.ToString(d.KODE)?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(k)) cache.DivisiMap[k] = Convert.ToString(d.NAMA)?.Trim() ?? k;
            }
            foreach (var g in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_KELOMPOK) AS KODE, TRIM(NAMA_KELOMPOK) AS NAMA FROM KELOMPOK"))
            {
                string k = Convert.ToString(g.KODE)?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(k)) cache.KelompokMap[k] = Convert.ToString(g.NAMA)?.Trim() ?? k;
            }
            foreach (var p in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_PEMASOK) AS KODE, TRIM(NAMA_PEMASOK) AS NAMA FROM PEMASOK"))
            {
                string k = Convert.ToString(p.KODE)?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(k)) cache.PemasokMap[k] = Convert.ToString(p.NAMA)?.Trim() ?? k;
            }
            foreach (var b in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_BANK) AS KODE, TRIM(NAMA_BANK) AS NAMA, COALESCE(BIAYA_ADMIN, 0) AS BIAYA_ADMIN FROM BANK"))
            {
                string k = Convert.ToString(b.KODE)?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(k))
                {
                    cache.BankMap[k] = Convert.ToString(b.NAMA)?.Trim() ?? k;
                    cache.BankAdminRateMap[k] = Convert.ToDecimal(b.BIAYA_ADMIN);
                }
            }
        }

        return cache;
    }

    private static async Task<Dictionary<string, DateTime>> LoadLastSoldDatesAsync(FbConnection conn)
    {
        var map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var rows = await conn.QueryAsync<dynamic>("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG,
                   MAX(CAST(TGL_JUAL AS DATE)) AS LAST_SOLD
            FROM TRANS_JUAL_DETIL
            WHERE COALESCE(TJUAL, 1) = 1
            GROUP BY 1
            """);

        foreach (var r in rows)
        {
            string k = Convert.ToString(r.KODE_BARANG)?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(k) || r.LAST_SOLD is null) continue;
            map[k] = Convert.ToDateTime(r.LAST_SOLD).Date;
        }
        return map;
    }

    private static List<ReportBreakdownDto> BuildDivisionBreakdowns(
        IEnumerable<(string DivisiName, decimal Amount, string Subtitle)> entries,
        int topCount = 6,
        bool isCurrency = true)
    {
        var ordered = entries
            .Where(x => x.Amount > 0)
            .OrderByDescending(x => x.Amount)
            .ToList();

        decimal total = ordered.Sum(x => x.Amount);
        if (total <= 0) return [];

        return ordered.Take(topCount).Select(x =>
        {
            decimal pct = x.Amount / total * 100m;
            return new ReportBreakdownDto(
                x.DivisiName,
                x.Subtitle,
                x.Amount,
                isCurrency ? Rp(x.Amount) : Num(x.Amount),
                Pct(pct),
                Math.Clamp((double)pct, 0, 100));
        }).ToList();
    }

    private static List<ReportPieSliceDto> BuildCategoryPie(
        IEnumerable<(string Key, string Label, decimal Value)> entries,
        string valueMode = "currency",
        int topCount = 7)
    {
        var ordered = entries
            .Where(x => x.Value > 0)
            .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Key: g.First().Key, Label: g.First().Label, Value: g.Sum(i => i.Value)))
            .Where(x => x.Value > 0)
            .OrderByDescending(x => x.Value)
            .ToList();

        decimal total = ordered.Sum(x => x.Value);
        if (total <= 0) return [];

        string FormatVal(decimal v) => valueMode switch
        {
            "unit" => $"{Num(v)} unit",
            "sku" => $"{Num(v)} SKU",
            _ => Rp(v)
        };

        var slices = new List<ReportPieSliceDto>();
        foreach (var x in ordered.Take(topCount))
        {
            decimal pct = x.Value / total * 100m;
            slices.Add(new ReportPieSliceDto(
                x.Key,
                x.Label,
                x.Value,
                FormatVal(x.Value),
                Pct(pct),
                Math.Round((double)pct, 2),
                IsOther: false));
        }

        if (ordered.Count > topCount)
        {
            decimal rest = ordered.Skip(topCount).Sum(x => x.Value);
            if (rest > 0)
            {
                decimal pct = rest / total * 100m;
                slices.Add(new ReportPieSliceDto(
                    "__OTHER__",
                    $"Lainnya ({ordered.Count - topCount})",
                    rest,
                    FormatVal(rest),
                    Pct(pct),
                    Math.Round((double)pct, 2),
                    IsOther: true));
            }
        }

        return slices;
    }

    private static string BuildScopeLabel(MasterLookupCache master, string? divisi, string? kelompok)
    {
        var parts = new List<string>
        {
            string.IsNullOrWhiteSpace(divisi) ? "Semua Divisi" : master.DivisiName(divisi)
        };
        if (!string.IsNullOrWhiteSpace(kelompok))
            parts.Add(master.KelompokDisplayName(kelompok));
        return string.Join(" · ", parts);
    }

    // ==================== DASHBOARD & UTILITIES ====================

    public async Task<DashboardSummaryDto> GetDashboardSummaryAsync(DateTime? from = null, DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 0);

        var headerAgg = await conn.QueryFirstAsync<dynamic>("""
            SELECT
                COUNT(CASE WHEN UPPER(TRIM(KODE)) = 'TS' THEN 1 END) AS TOTAL_TRANSAKSI,
                COUNT(CASE WHEN UPPER(TRIM(KODE)) = 'TS' AND COALESCE(STATUS_TERBAYAR, 1) = 1 THEN 1 END) AS TRANSAKSI_LUNAS,
                COALESCE(SUM(CASE WHEN UPPER(TRIM(KODE)) = 'TS' THEN COALESCE(POTONGAN, 0) ELSE 0 END), 0) AS TOTAL_POTONGAN
            FROM TRANS_JUAL
            WHERE TGL_TRANS >= @From AND TGL_TRANS < @ToNext
            """, new { From = dFrom, ToNext = dToNext });

        var detailAgg = await conn.QueryFirstAsync<dynamic>("""
            SELECT
                COALESCE(SUM(CASE WHEN COALESCE(TJUAL, 1) = 1
                    THEN (COALESCE(QTY, 0) * COALESCE(HRG_JUAL, 0)) - COALESCE(DISKON, 0)
                    ELSE -((COALESCE(QTY, 0) * COALESCE(HRG_JUAL, 0)) - COALESCE(DISKON, 0))
                END), 0) AS NET_OMZET,
                COALESCE(SUM(CASE WHEN COALESCE(TJUAL, 1) = 1
                    THEN COALESCE(QTY, 0) * COALESCE(HRG_BELI, 0)
                    ELSE -(COALESCE(QTY, 0) * COALESCE(HRG_BELI, 0))
                END), 0) AS NET_HPP
            FROM TRANS_JUAL_DETIL
            WHERE TGL_JUAL >= @From AND TGL_JUAL < @ToNext
            """, new { From = dFrom, ToNext = dToNext });

        var stockAgg = await conn.QueryFirstAsync<dynamic>("""
            SELECT
                COUNT(*) AS TOTAL_BARANG_AKTIF,
                COUNT(CASE WHEN COALESCE(STOK_AKHIR, 0) > 0
                    AND COALESCE(STOK_AKHIR, 0) <= CASE WHEN COALESCE(STOK_MIN, 0) > 0 THEN STOK_MIN ELSE 5 END
                    THEN 1 END) AS STOK_MENIPIS,
                COALESCE(SUM(CASE WHEN COALESCE(STOK_AKHIR, 0) > 0
                    THEN COALESCE(STOK_AKHIR, 0) * COALESCE(HRG_BELI, 0)
                    ELSE 0 END), 0) AS TOTAL_NILAI_STOK
            FROM BARANG
            WHERE COALESCE(AKTIF, 1) = 1
            """);

        var poAgg = await conn.QueryFirstAsync<dynamic>("""
            SELECT
                COUNT(*) AS PO_AKTIF_COUNT,
                COALESCE(SUM(COALESCE(POTONGAN, 0)), 0) AS PO_POTONGAN,
                COALESCE(SUM(COALESCE(BIAYA_LAIN, 0)), 0) AS PO_BIAYA_LAIN
            FROM TRANS_BELI
            WHERE COALESCE(STATUS_BELI, 0) = 0
            """);

        var poDetilTotal = await conn.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(COALESCE(d.SUBTOTAL, COALESCE(d.QTY, 0) * COALESCE(d.HRG_BELI, 0))), 0)
            FROM TRANS_BELI b
            JOIN TRANS_BELI_DETIL d ON TRIM(d.NOTRANS) = TRIM(b.NOTRANS)
            WHERE COALESCE(b.STATUS_BELI, 0) = 0
            """);

        var piutangSaldo = await conn.ExecuteScalarAsync<decimal>(
            "SELECT COALESCE(SUM(JML_SALDO), 0) FROM VIEW_CICILAN");

        var hutangSaldo = await conn.ExecuteScalarAsync<decimal>(
            "SELECT COALESCE(SUM(JML_SALDO), 0) FROM VIEW_HUTANG");

        decimal totalOmzet = Convert.ToDecimal(detailAgg.NET_OMZET) - Convert.ToDecimal(headerAgg.TOTAL_POTONGAN);
        decimal totalHpp = Convert.ToDecimal(detailAgg.NET_HPP);
        decimal totalLaba = totalOmzet - totalHpp;
        int totalTransaksi = Convert.ToInt32(headerAgg.TOTAL_TRANSAKSI);
        int transaksiLunas = Convert.ToInt32(headerAgg.TRANSAKSI_LUNAS);
        int totalItems = Convert.ToInt32(stockAgg.TOTAL_BARANG_AKTIF);
        int stokMenipis = Convert.ToInt32(stockAgg.STOK_MENIPIS);
        decimal totalNilaiStok = Convert.ToDecimal(stockAgg.TOTAL_NILAI_STOK);
        int poAktifCount = Convert.ToInt32(poAgg.PO_AKTIF_COUNT);
        decimal poAktifTotal = Math.Max(0m, poDetilTotal - Convert.ToDecimal(poAgg.PO_POTONGAN) + Convert.ToDecimal(poAgg.PO_BIAYA_LAIN));

        return new DashboardSummaryDto
        {
            TotalOmzet = totalOmzet,
            TotalHpp = totalHpp,
            TotalLaba = totalLaba,
            TotalTransaksi = totalTransaksi,
            TransaksiLunas = transaksiLunas,
            TotalNilaiStok = totalNilaiStok,
            StokMenipis = stokMenipis,
            PoAktifCount = poAktifCount,
            PoAktifTotal = poAktifTotal,

            Tanggal = dFrom == dTo ? dFrom.ToString("yyyy-MM-dd") : $"{dFrom:yyyy-MM-dd} s/d {dTo:yyyy-MM-dd}",
            TotalTransaksiHariIni = totalTransaksi,
            OmzetHariIni = totalOmzet,
            LabaKotorHariIni = totalLaba,
            TotalBarangAktif = totalItems,
            BarangStokMinimum = stokMenipis,
            TotalPiutang = piutangSaldo,
            TotalHutang = hutangSaldo
        };
    }

    public async Task<IEnumerable<dynamic>> GetPosisiStokAsync(string? divisi = null)
    {
        var ds = await GetPosisiStokReportAsync(divisi);
        return ds.Rows;
    }

    /// <summary>
    /// Fixed version of legacy PROC_PETTY_CASH (computes accurate running balance without 1-row lag,
    /// supports date/type/search filters and returns full KASIR.exe metadata including JENIS_BIAYA &amp; JENISNERACA).
    /// </summary>
    public async Task<IEnumerable<object>> GetPettyCashWithRunningBalanceAsync(
        string kelompok,
        DateTime? startDate = null,
        DateTime? endDate = null,
        string? jenis = null,
        string? search = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var closedPeriods = new HashSet<string>(
            (await conn.QueryAsync<string>("SELECT TRIM(KODE_PERIODE) FROM PERIODE WHERE COALESCE(AKTIF, 1) = 0"))
            .Where(x => !string.IsNullOrWhiteSpace(x)),
            StringComparer.OrdinalIgnoreCase);

        var rows = await conn.QueryAsync<dynamic>("""
            SELECT TID,
                   TRIM(COALESCE(NOTRANS, '')) AS NOTRANS,
                   COALESCE(TGL, TGL_INPUT) AS TGL,
                   TGL_INPUT,
                   TRIM(COALESCE(NOINVOICE, '')) AS NOINVOICE,
                   TRIM(COALESCE(KELOMPOK, '')) AS KELOMPOK,
                   TRIM(COALESCE(JENIS, '')) AS JENIS,
                   TRIM(COALESCE(JENIS_BIAYA, '')) AS JENIS_BIAYA,
                   TRIM(COALESCE(JENISNERACA, '')) AS JENISNERACA,
                   TRIM(COALESCE(KODE_PEMASOK, '')) AS KODE_PEMASOK,
                   TRIM(COALESCE(KODE_KARYAWAN, '')) AS KODE_KARYAWAN,
                   TRIM(COALESCE(NAMA_KARYAWAN, '')) AS NAMA_KARYAWAN,
                   TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN,
                   TRIM(COALESCE(PERIODE, '')) AS PERIODE,
                   COALESCE(KAS_MASUK, 0) AS KAS_MASUK,
                   COALESCE(KAS_KELUAR, 0) AS KAS_KELUAR
            FROM PETTY_CASH
            WHERE UPPER(TRIM(KELOMPOK)) = UPPER(@Kelompok)
            ORDER BY COALESCE(TGL, TGL_INPUT) ASC, TID ASC
            """, new { Kelompok = kelompok.Trim() });

        DateTime? dStart = startDate?.Date;
        DateTime? dEnd = endDate?.Date;
        string? jFilter = string.IsNullOrWhiteSpace(jenis) || jenis.Equals("Semua", StringComparison.OrdinalIgnoreCase)
            ? null : jenis.Trim();
        string? q = string.IsNullOrWhiteSpace(search) ? null : search.Trim();

        decimal saldo = 0m;
        var result = new List<object>();
        foreach (var r in rows)
        {
            decimal masuk = Convert.ToDecimal(r.KAS_MASUK);
            decimal keluar = Convert.ToDecimal(r.KAS_KELUAR);
            saldo += masuk - keluar;

            DateTime? tgl = r.TGL is null or DBNull ? null : Convert.ToDateTime(r.TGL).Date;
            if (dStart.HasValue && (!tgl.HasValue || tgl.Value < dStart.Value)) continue;
            if (dEnd.HasValue && (!tgl.HasValue || tgl.Value > dEnd.Value)) continue;

            string jns = Convert.ToString(r.JENIS) ?? string.Empty;
            if (jFilter is not null && !jns.Equals(jFilter, StringComparison.OrdinalIgnoreCase)) continue;

            string notrans = Convert.ToString(r.NOTRANS) ?? string.Empty;
            string ket = Convert.ToString(r.KETERANGAN) ?? string.Empty;
            string inv = Convert.ToString(r.NOINVOICE) ?? string.Empty;
            string jb = Convert.ToString(r.JENIS_BIAYA) ?? string.Empty;
            string jn = Convert.ToString(r.JENISNERACA) ?? string.Empty;
            string nmKar = Convert.ToString(r.NAMA_KARYAWAN) ?? string.Empty;
            string periode = Convert.ToString(r.PERIODE) ?? string.Empty;

            if (q is not null
                && !notrans.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !ket.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !inv.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !jb.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !jn.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !nmKar.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(new
            {
                TID = Convert.ToInt64(r.TID),
                NOTRANS = notrans,
                TGL = tgl,
                TGL_INPUT = r.TGL_INPUT,
                NOINVOICE = inv,
                KELOMPOK = Convert.ToString(r.KELOMPOK) ?? kelompok.Trim(),
                JENIS = jns,
                JENIS_BIAYA = jb,
                JENISNERACA = jn,
                KODE_PEMASOK = Convert.ToString(r.KODE_PEMASOK) ?? string.Empty,
                KODE_KARYAWAN = Convert.ToString(r.KODE_KARYAWAN) ?? string.Empty,
                NAMA_KARYAWAN = nmKar,
                KETERANGAN = ket,
                PERIODE = periode,
                IsPeriodClosed = !string.IsNullOrWhiteSpace(periode) && closedPeriods.Contains(periode),
                KasMasuk = masuk,
                KasKeluar = keluar,
                SaldoBerjalan = saldo
            });
        }
        return result;
    }

    public async Task<TrendResponseDto> GetTrendsAsync(string granularity = "daily", DateTime? from = null, DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 30);

        var salesHeaders = (await conn.QueryAsync<dynamic>("""
            SELECT CAST(TGL_TRANS AS DATE) AS TGL,
                   COUNT(CASE WHEN UPPER(TRIM(KODE)) = 'TS' THEN 1 END) AS JML_JUAL,
                   COALESCE(SUM(CASE WHEN UPPER(TRIM(KODE)) = 'TS' THEN COALESCE(POTONGAN, 0) ELSE 0 END), 0) AS POTONGAN
            FROM TRANS_JUAL
            WHERE TGL_TRANS >= @From AND TGL_TRANS < @ToNext
            GROUP BY 1
            ORDER BY 1
            """, new { From = dFrom, ToNext = dToNext })).ToList();

        var salesDetails = (await conn.QueryAsync<dynamic>("""
            SELECT CAST(TGL_JUAL AS DATE) AS TGL,
                   COALESCE(SUM(CASE WHEN COALESCE(TJUAL, 1) = 1
                       THEN (COALESCE(QTY, 0) * COALESCE(HRG_JUAL, 0)) - COALESCE(DISKON, 0)
                       ELSE -((COALESCE(QTY, 0) * COALESCE(HRG_JUAL, 0)) - COALESCE(DISKON, 0))
                   END), 0) AS OMZET,
                   COALESCE(SUM(CASE WHEN COALESCE(TJUAL, 1) = 1
                       THEN COALESCE(QTY, 0) * COALESCE(HRG_BELI, 0)
                       ELSE -(COALESCE(QTY, 0) * COALESCE(HRG_BELI, 0))
                   END), 0) AS HPP
            FROM TRANS_JUAL_DETIL
            WHERE TGL_JUAL >= @From AND TGL_JUAL < @ToNext
            GROUP BY 1
            ORDER BY 1
            """, new { From = dFrom, ToNext = dToNext })).ToList();

        var purchases = (await conn.QueryAsync<dynamic>("""
            SELECT CAST(TGL_TRANS AS DATE) AS TGL,
                   COUNT(*) AS JML_BELI,
                   COALESCE(SUM(COALESCE(JML_BAYAR, 0)), 0) AS TOTAL_BELI
            FROM TRANS_BELI
            WHERE TGL_TRANS >= @From AND TGL_TRANS < @ToNext
            GROUP BY 1
            ORDER BY 1
            """, new { From = dFrom, ToNext = dToNext })).ToList();

        static DateTime StartOfWeekMonday(DateTime dt)
        {
            int diff = ((int)dt.DayOfWeek + 6) % 7;
            return dt.Date.AddDays(-diff);
        }

        var (cutoffDay, fiscalStartMonth) = GetPeriodConfig();
        string FormatBucket(DateTime dt) => granularity.Trim().ToLowerInvariant() switch
        {
            "yearly" => FinancialPeriodHelper.ResolveFiscalYear(dt, cutoffDay, fiscalStartMonth).ToString("D4"),
            "monthly" => FinancialPeriodHelper.ResolveClosingMonthKey(dt, cutoffDay),
            "weekly" => StartOfWeekMonday(dt).ToString("yyyy-MM-dd"),
            _ => dt.ToString("yyyy-MM-dd")
        };

        var map = new SortedDictionary<string, (int JmlJual, decimal Omzet, decimal Hpp, int JmlBeli, decimal TotalBeli)>();

        foreach (var sh in salesHeaders)
        {
            string key = FormatBucket(Convert.ToDateTime(sh.TGL));
            map.TryGetValue(key, out var cur);
            map[key] = (
                cur.JmlJual + Convert.ToInt32(sh.JML_JUAL),
                cur.Omzet - Convert.ToDecimal(sh.POTONGAN),
                cur.Hpp,
                cur.JmlBeli,
                cur.TotalBeli);
        }

        foreach (var sd in salesDetails)
        {
            string key = FormatBucket(Convert.ToDateTime(sd.TGL));
            map.TryGetValue(key, out var cur);
            map[key] = (
                cur.JmlJual,
                cur.Omzet + Convert.ToDecimal(sd.OMZET),
                cur.Hpp + Convert.ToDecimal(sd.HPP),
                cur.JmlBeli,
                cur.TotalBeli);
        }

        foreach (var p in purchases)
        {
            string key = FormatBucket(Convert.ToDateTime(p.TGL));
            map.TryGetValue(key, out var cur);
            map[key] = (
                cur.JmlJual,
                cur.Omzet,
                cur.Hpp,
                cur.JmlBeli + Convert.ToInt32(p.JML_BELI),
                cur.TotalBeli + Convert.ToDecimal(p.TOTAL_BELI));
        }

        var items = map.Select(kv =>
        {
            decimal laba = kv.Value.Omzet - kv.Value.Hpp;
            return new TrendItemDto
            {
                Periode = kv.Key,
                Omzet = kv.Value.Omzet,
                Hpp = kv.Value.Hpp,
                Laba = laba,
                JmlTrans = kv.Value.JmlJual,
                JmlJual = kv.Value.JmlJual,
                LabaKotor = laba,
                JmlBeli = kv.Value.JmlBeli,
                TotalBeli = kv.Value.TotalBeli
            };
        }).ToList();

        return new TrendResponseDto { Items = items };
    }

    public async Task<SalesByGroupResponseDto> GetSalesByGroupSummaryAsync(DateTime? from = null, DateTime? to = null, int limit = 50)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 29);
        int safeLimit = Math.Clamp(limit, 1, 500);
        var master = await LoadMasterLookupsAsync(conn);

        var raw = await conn.QueryAsync<dynamic>("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG,
                   COALESCE(TJUAL, 1) AS TJUAL,
                   COALESCE(SUM(COALESCE(QTY, 0)), 0) AS QTY,
                   COALESCE(SUM((COALESCE(QTY, 0) * COALESCE(HRG_JUAL, 0)) - COALESCE(DISKON, 0)), 0) AS OMZET,
                   COALESCE(SUM(COALESCE(QTY, 0) * COALESCE(HRG_BELI, 0)), 0) AS HPP
            FROM TRANS_JUAL_DETIL
            WHERE TGL_JUAL >= @From AND TGL_JUAL < @ToNext
            GROUP BY 1, 2
            """, new { From = dFrom, ToNext = dToNext });

        var groupMap = new Dictionary<string, (string Nama, decimal Omzet, decimal Hpp, decimal Qty)>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in raw)
        {
            string kb = Convert.ToString(r.KODE_BARANG)?.Trim() ?? string.Empty;
            int sign = Convert.ToInt32(r.TJUAL) == 1 ? 1 : -1;
            bool hasMeta = master.BarangMap.TryGetValue(kb, out var bm);
            string kodeKel = hasMeta ? master.KelompokKey(bm!.KelompokKode) : "-";
            string namaKel = hasMeta ? master.KelompokDisplayName(bm!.KelompokKode) : "Tanpa Kelompok";
            if (string.IsNullOrWhiteSpace(namaKel)) namaKel = "Tanpa Kelompok";

            groupMap.TryGetValue(kodeKel, out var cur);
            groupMap[kodeKel] = (
                namaKel,
                cur.Omzet + sign * Convert.ToDecimal(r.OMZET),
                cur.Hpp + sign * Convert.ToDecimal(r.HPP),
                cur.Qty + sign * Convert.ToDecimal(r.QTY));
        }

        var ordered = groupMap
            .Select(kv => new SalesByGroupItemDto
            {
                KodeKelompok = kv.Key,
                NamaKelompok = kv.Value.Nama,
                Omzet = kv.Value.Omzet,
                Hpp = kv.Value.Hpp,
                Laba = kv.Value.Omzet - kv.Value.Hpp,
                Qty = kv.Value.Qty
            })
            .OrderByDescending(x => x.Omzet)
            .ToList();

        return new SalesByGroupResponseDto
        {
            TotalOmzet = ordered.Sum(x => x.Omzet),
            Items = ordered.Take(safeLimit).ToList()
        };
    }

    public async Task<IEnumerable<object>> GetExpiringItemsAsync(int days = 30)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var cutoff = DateTime.Today.AddDays(days);
        var rows = await conn.QueryAsync<dynamic>("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG,
                   TRIM(NAMA_BARANG) AS NAMA_BARANG,
                   COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR,
                   COALESCE(HRG_BELI, 0) AS HRG_BELI,
                   "EXP" AS EXP_DATE
            FROM BARANG
            WHERE COALESCE(AKTIF, 1) = 1 AND "EXP" IS NOT NULL AND "EXP" <= @Cutoff
            ORDER BY "EXP" ASC
            """, new { Cutoff = cutoff });

        var list = new List<object>();
        foreach (var r in rows)
        {
            if (r.EXP_DATE is null) continue;
            DateTime expDate = Convert.ToDateTime(r.EXP_DATE);
            int sisaHari = (expDate.Date - DateTime.Today).Days;
            list.Add(new
            {
                r.KODE_BARANG,
                r.NAMA_BARANG,
                StokAkhir = Convert.ToDecimal(r.STOK_AKHIR),
                HrgBeli = Convert.ToDecimal(r.HRG_BELI),
                ExpDate = expDate.ToString("yyyy-MM-dd"),
                SisaHari = sisaHari,
                Status = sisaHari < 0 ? "Expired" : "Mendekati Expired"
            });
        }
        return list;
    }

    public async Task<IEnumerable<object>> GetReorderForecastAsync(int lookbackDays = 30, int leadTimeDays = 7)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        lookbackDays = Math.Clamp(lookbackDays, 1, 365);
        var since = DateTime.Today.AddDays(-lookbackDays);

        var master = await LoadMasterLookupsAsync(conn, includeRefs: false);

        var soldRows = await conn.QueryAsync<dynamic>("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG,
                   COALESCE(SUM(QTY), 0) AS TOTAL_QTY
            FROM TRANS_JUAL_DETIL
            WHERE TGL_JUAL >= @Since AND COALESCE(TJUAL, 1) = 1
            GROUP BY 1
            """, new { Since = since });

        var soldMap = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var sr in soldRows)
        {
            string k = Convert.ToString(sr.KODE_BARANG)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(k))
                soldMap[k] = Convert.ToDecimal(sr.TOTAL_QTY);
        }

        var result = new List<object>();
        foreach (var b in master.ActiveItems())
        {
            soldMap.TryGetValue(b.Kode, out decimal soldQty);
            decimal avgDaily = Math.Round(soldQty / lookbackDays, 2);
            decimal? estDaysLeft = avgDaily > 0 ? Math.Round(b.StokAkhir / avgDaily, 1) : null;
            decimal targetStock = b.StokMaks > 0 ? b.StokMaks : Math.Max(b.StokMin * 2, avgDaily * (leadTimeDays + 14));
            decimal saranOrder = (b.StokAkhir <= b.StokMin || (estDaysLeft.HasValue && estDaysLeft.Value <= leadTimeDays))
                ? Math.Max(0, Math.Ceiling(targetStock - b.StokAkhir))
                : 0m;

            if (saranOrder > 0 || soldQty > 0 || b.StokAkhir <= b.StokMin)
            {
                result.Add(new
                {
                    KodeBarang = b.Kode,
                    NamaBarang = b.Nama,
                    Satuan = b.Satuan,
                    Pemasok = b.PemasokKode,
                    StokAkhir = b.StokAkhir,
                    StokMin = b.StokMin,
                    StokMaks = b.StokMaks,
                    HrgBeli = b.HrgBeli,
                    TotalTerjual = soldQty,
                    AvgJualHarian = avgDaily,
                    EstimasiHariHabis = estDaysLeft,
                    SaranQtyOrder = saranOrder
                });
            }
        }

        return result.OrderByDescending(x => ((dynamic)x).SaranQtyOrder).ThenBy(x => ((dynamic)x).StokAkhir).ToList();
    }

    public async Task<object> GetRemindersAsync()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var lowStock = (await conn.QueryAsync("""
            SELECT FIRST 20 TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(NAMA_BARANG) AS NAMA_BARANG,
                   COALESCE(STOK_MIN, 0) AS STOK_MIN, COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR
            FROM BARANG
            WHERE COALESCE(AKTIF, 1) = 1
              AND COALESCE(STOK_MIN, 0) > 0
              AND COALESCE(STOK_AKHIR, 0) > 0
              AND COALESCE(STOK_AKHIR, 0) <= COALESCE(STOK_MIN, 0)
            ORDER BY STOK_AKHIR ASC
            """)).ToList();

        var expiring = (await GetExpiringItemsAsync(30)).Take(20).ToList();

        var dueCutoff = DateTime.Today.AddDays(7);
        var payablesDue = (await conn.QueryAsync("""
            SELECT FIRST 20 TRIM(c.NOTRANS) AS NOTRANS, c.SETORANKE, c.TGLSETOR, c.JMLBAYAR,
                   TRIM(b.NAMA_PEMASOK) AS NAMA_PEMASOK
            FROM TRANS_BELI_CICILAN c
            LEFT JOIN TRANS_BELI b ON TRIM(b.NOTRANS) = TRIM(c.NOTRANS)
            WHERE COALESCE(c.TERBAYAR, 0) = 0 AND c.TGLSETOR <= @Cutoff
            ORDER BY c.TGLSETOR ASC
            """, new { Cutoff = dueCutoff })).ToList();

        var receivablesDue = (await conn.QueryAsync("""
            SELECT FIRST 20 TRIM(c.NOTRANS) AS NOTRANS, c.SETORANKE, c.TGLSETOR, c.JMLBAYAR,
                   TRIM(j.NAMA_PELANGGAN) AS NAMA_PELANGGAN
            FROM TRANS_JUAL_CICILAN c
            LEFT JOIN TRANS_JUAL j ON TRIM(j.NOTRANS) = TRIM(c.NOTRANS)
            WHERE COALESCE(c.TERBAYAR, 0) = 0 AND c.TGLSETOR <= @Cutoff
            ORDER BY c.TGLSETOR ASC
            """, new { Cutoff = dueCutoff })).ToList();

        var giroDue = (await conn.QueryAsync("""
            SELECT FIRST 20 TRIM(NO_BG) AS NO_BG, JML_BG, JATUH_TEMPO, TRIM(NOREF) AS NOREF, TRIM(KETERANGAN) AS KETERANGAN
            FROM TRANS_BG
            WHERE JATUH_TEMPO <= @Cutoff
            ORDER BY JATUH_TEMPO ASC
            """, new { Cutoff = dueCutoff })).ToList();

        return new
        {
            TotalAlerts = lowStock.Count + expiring.Count + payablesDue.Count + receivablesDue.Count + giroDue.Count,
            LowStock = lowStock,
            Expiring = expiring,
            PayablesDue = payablesDue,
            ReceivablesDue = receivablesDue,
            GiroDue = giroDue
        };
    }

    // ==================== 13 ACCURATE REPORT DATASETS ====================

    // 1. Laba / Rugi Harian
    public async Task<ReportDataset> GetProfitLossReportAsync(
        DateTime? from = null,
        DateTime? to = null,
        string? divisi = null,
        string? kelompok = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 29);
        var master = await LoadMasterLookupsAsync(conn);
        var divFilter = string.IsNullOrWhiteSpace(divisi) ? null : divisi.Trim();
        var kelFilter = string.IsNullOrWhiteSpace(kelompok) ? null : kelompok.Trim();
        bool isScoped = divFilter is not null || kelFilter is not null;

        var divTotals = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var kelTotals = new Dictionary<string, (string Label, decimal Omzet)>(StringComparer.OrdinalIgnoreCase);
        var map = new SortedDictionary<DateTime, (int Tx, int Ret, decimal Pot, decimal Omzet, decimal Hpp)>();

        decimal sumAdminKartu = 0m;
        if (!isScoped)
        {
            var headerRows = await conn.QueryAsync<dynamic>("""
                SELECT CAST(TGL_TRANS AS DATE) AS TGL,
                       COUNT(CASE WHEN UPPER(TRIM(KODE)) = 'TS' THEN 1 END) AS JML_TX,
                       COUNT(CASE WHEN UPPER(TRIM(KODE)) = 'TR' THEN 1 END) AS JML_RET,
                       COALESCE(SUM(CASE WHEN UPPER(TRIM(KODE)) = 'TS' THEN COALESCE(POTONGAN, 0) ELSE 0 END), 0) AS POTONGAN,
                       COALESCE(SUM(CASE WHEN UPPER(TRIM(KODE)) = 'TS' THEN COALESCE(ADMIN_KARTU_NILAI, 0) ELSE 0 END), 0) AS ADMIN_KARTU
                FROM TRANS_JUAL
                WHERE TGL_TRANS >= @From AND TGL_TRANS < @ToNext
                GROUP BY 1
                """, new { From = dFrom, ToNext = dToNext });

            var detailRows = await conn.QueryAsync<dynamic>("""
                SELECT CAST(TGL_JUAL AS DATE) AS TGL,
                       COALESCE(SUM(CASE WHEN COALESCE(TJUAL, 1) = 1
                           THEN (COALESCE(QTY, 0) * COALESCE(HRG_JUAL, 0)) - COALESCE(DISKON, 0)
                           ELSE -((COALESCE(QTY, 0) * COALESCE(HRG_JUAL, 0)) - COALESCE(DISKON, 0))
                       END), 0) AS NET_OMZET,
                       COALESCE(SUM(CASE WHEN COALESCE(TJUAL, 1) = 1
                           THEN COALESCE(QTY, 0) * COALESCE(HRG_BELI, 0)
                           ELSE -(COALESCE(QTY, 0) * COALESCE(HRG_BELI, 0))
                       END), 0) AS NET_HPP
                FROM TRANS_JUAL_DETIL
                WHERE TGL_JUAL >= @From AND TGL_JUAL < @ToNext
                GROUP BY 1
                """, new { From = dFrom, ToNext = dToNext });

            var itemTotals = await conn.QueryAsync<dynamic>("""
                SELECT TRIM(KODE_BARANG) AS KODE_BARANG,
                       COALESCE(SUM(CASE WHEN COALESCE(TJUAL, 1) = 1
                           THEN (COALESCE(QTY, 0) * COALESCE(HRG_JUAL, 0)) - COALESCE(DISKON, 0)
                           ELSE -((COALESCE(QTY, 0) * COALESCE(HRG_JUAL, 0)) - COALESCE(DISKON, 0))
                       END), 0) AS NET_OMZET
                FROM TRANS_JUAL_DETIL
                WHERE TGL_JUAL >= @From AND TGL_JUAL < @ToNext
                GROUP BY 1
                """, new { From = dFrom, ToNext = dToNext });

            foreach (var it in itemTotals)
            {
                string kb = Convert.ToString(it.KODE_BARANG)?.Trim() ?? string.Empty;
                decimal netOmz = Convert.ToDecimal(it.NET_OMZET);
                bool hasMeta = master.BarangMap.TryGetValue(kb, out var bm);
                string divName = hasMeta ? master.DivisiName(bm!.DivisiKode) : "Tanpa Divisi";
                divTotals[divName] = divTotals.GetValueOrDefault(divName) + netOmz;

                string kelKey = hasMeta ? master.KelompokKey(bm!.KelompokKode) : "-";
                string kelLabel = hasMeta ? master.KelompokDisplayName(bm!.KelompokKode) : "Tanpa Kelompok";
                kelTotals.TryGetValue(kelKey, out var kc);
                kelTotals[kelKey] = (kelLabel, kc.Omzet + netOmz);
            }

            foreach (var h in headerRows)
            {
                DateTime dt = Convert.ToDateTime(h.TGL).Date;
                map.TryGetValue(dt, out var cur);
                map[dt] = (cur.Tx + Convert.ToInt32(h.JML_TX), cur.Ret + Convert.ToInt32(h.JML_RET), cur.Pot + Convert.ToDecimal(h.POTONGAN), cur.Omzet, cur.Hpp);
                sumAdminKartu += Convert.ToDecimal(h.ADMIN_KARTU);
            }
            foreach (var d in detailRows)
            {
                DateTime dt = Convert.ToDateTime(d.TGL).Date;
                map.TryGetValue(dt, out var cur);
                map[dt] = (cur.Tx, cur.Ret, cur.Pot, cur.Omzet + Convert.ToDecimal(d.NET_OMZET), cur.Hpp + Convert.ToDecimal(d.NET_HPP));
            }
        }
        else
        {
            var scopedRows = await conn.QueryAsync<dynamic>("""
                SELECT CAST(TGL_JUAL AS DATE) AS TGL,
                       TRIM(KODE_BARANG) AS KODE_BARANG,
                       TRIM(NOTRANS) AS NOTRANS,
                       COALESCE(TJUAL, 1) AS TJUAL,
                       (COALESCE(QTY, 0) * COALESCE(HRG_JUAL, 0)) - COALESCE(DISKON, 0) AS OMZET,
                       COALESCE(QTY, 0) * COALESCE(HRG_BELI, 0) AS HPP
                FROM TRANS_JUAL_DETIL
                WHERE TGL_JUAL >= @From AND TGL_JUAL < @ToNext
                """, new { From = dFrom, ToNext = dToNext });

            var txPerDay = new Dictionary<DateTime, HashSet<string>>();
            var retPerDay = new Dictionary<DateTime, HashSet<string>>();

            foreach (var r in scopedRows)
            {
                string kb = Convert.ToString(r.KODE_BARANG)?.Trim() ?? string.Empty;
                bool hasMeta = master.BarangMap.TryGetValue(kb, out var bm);
                string divKode = hasMeta ? bm!.DivisiKode : string.Empty;
                string kelKode = hasMeta ? bm!.KelompokKode : string.Empty;
                if (!MasterLookupCache.MatchesDivisi(divKode, divFilter)) continue;

                int tjual = Convert.ToInt32(r.TJUAL);
                int sign = tjual == 1 ? 1 : -1;
                decimal omzet = sign * Convert.ToDecimal(r.OMZET);
                decimal hpp = sign * Convert.ToDecimal(r.HPP);

                // Pie chart selalu memperlihatkan seluruh kelompok dalam divisi terpilih
                string kelKey = hasMeta ? master.KelompokKey(kelKode) : "-";
                string kelLabel = hasMeta ? master.KelompokDisplayName(kelKode) : "Tanpa Kelompok";
                kelTotals.TryGetValue(kelKey, out var kc);
                kelTotals[kelKey] = (kelLabel, kc.Omzet + omzet);

                if (!MasterLookupCache.MatchesKelompok(kelKode, kelFilter)) continue;

                string divName = hasMeta ? master.DivisiName(divKode) : "Tanpa Divisi";
                divTotals[divName] = divTotals.GetValueOrDefault(divName) + omzet;

                DateTime dt = Convert.ToDateTime(r.TGL).Date;
                string nt = Convert.ToString(r.NOTRANS)?.Trim() ?? string.Empty;
                map.TryGetValue(dt, out var cur);
                map[dt] = (cur.Tx, cur.Ret, 0m, cur.Omzet + omzet, cur.Hpp + hpp);

                if (!string.IsNullOrEmpty(nt))
                {
                    var target = tjual == 1 ? txPerDay : retPerDay;
                    if (!target.TryGetValue(dt, out var set)) { set = new HashSet<string>(StringComparer.OrdinalIgnoreCase); target[dt] = set; }
                    set.Add(nt);
                }
            }

            foreach (var dt in map.Keys.ToList())
            {
                var cur = map[dt];
                int tx = txPerDay.TryGetValue(dt, out var ts) ? ts.Count : 0;
                int ret = retPerDay.TryGetValue(dt, out var rs) ? rs.Count : 0;
                map[dt] = (tx, ret, 0m, cur.Omzet, cur.Hpp);
            }
        }

        var rows = new List<Dictionary<string, object?>>();
        var chart = new List<ReportChartPointDto>();
        decimal sumOmzet = 0m, sumHpp = 0m, sumPotongan = 0m;
        int sumTx = 0, sumRet = 0;

        foreach (var kv in map.OrderByDescending(x => x.Key))
        {
            decimal omzetBersih = kv.Value.Omzet - kv.Value.Pot;
            decimal hpp = kv.Value.Hpp;
            decimal laba = omzetBersih - hpp;
            decimal margin = omzetBersih > 0 ? Math.Round(laba / omzetBersih * 100m, 1) : 0m;

            sumOmzet += omzetBersih;
            sumHpp += hpp;
            sumPotongan += kv.Value.Pot;
            sumTx += kv.Value.Tx;
            sumRet += kv.Value.Ret;

            rows.Add(new Dictionary<string, object?>
            {
                ["TGL_TRANS"] = kv.Key.ToString("yyyy-MM-dd"),
                ["JML_TRANSAKSI"] = kv.Value.Tx,
                ["JML_RETUR"] = kv.Value.Ret,
                ["OMZET_BERSIH"] = omzetBersih,
                ["TOTAL_HPP"] = hpp,
                ["LABA_KOTOR"] = laba,
                ["MARGIN_PERSEN"] = margin
            });
        }

        foreach (var kv in map.OrderBy(x => x.Key))
        {
            decimal omzetBersih = kv.Value.Omzet - kv.Value.Pot;
            decimal laba = omzetBersih - kv.Value.Hpp;
            chart.Add(new ReportChartPointDto(kv.Key.ToString("dd/MM"), omzetBersih, laba));
        }

        decimal sumLaba = sumOmzet - sumHpp;
        decimal avgMargin = sumOmzet > 0 ? Math.Round(sumLaba / sumOmzet * 100m, 1) : 0m;
        decimal avgStruk = sumTx > 0 ? Math.Round(sumOmzet / sumTx, 0) : 0m;
        decimal hppPct = sumOmzet > 0 ? Math.Round(sumHpp / sumOmzet * 100m, 1) : 0m;

        // Sinkron dengan Neraca Laba Rugi KASIR.exe: hitung Pendapatan Non-Ops & Beban Operasional dari PETTY_CASH (JENISNERACA)
        decimal pendNonOps = 0m, bebanOps = 0m;
        if (!isScoped)
        {
            var pcRows = await conn.QueryAsync<dynamic>("""
                SELECT UPPER(TRIM(COALESCE(JENISNERACA, ''))) AS JN,
                       COALESCE(SUM(COALESCE(KAS_MASUK, 0)), 0) AS MASUK,
                       COALESCE(SUM(COALESCE(KAS_KELUAR, 0)), 0) AS KELUAR
                FROM PETTY_CASH
                WHERE COALESCE(TGL, TGL_INPUT) >= @From AND COALESCE(TGL, TGL_INPUT) < @ToNext
                  AND TRIM(COALESCE(JENISNERACA, '')) <> ''
                GROUP BY 1
                """, new { From = dFrom, ToNext = dToNext });

            foreach (var p in pcRows)
            {
                string jn = Convert.ToString(p.JN) ?? string.Empty;
                decimal msk = Convert.ToDecimal(p.MASUK);
                decimal klr = Convert.ToDecimal(p.KELUAR);
                if (jn.Contains("PENDAPATAN"))
                    pendNonOps += msk;
                else if (jn.Contains("BIAYA") || jn.Contains("BEBAN") || jn.Contains("GAJI"))
                    bebanOps += klr;
            }
        }

        decimal labaBersih = sumLaba + pendNonOps - bebanOps;
        decimal netMargin = sumOmzet > 0 ? Math.Round(labaBersih / sumOmzet * 100m, 1) : 0m;

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Laba / Rugi Harian",
            Subtitle = $"Periode {FormatRange(dFrom, dTo)} · {BuildScopeLabel(master, divFilter, kelFilter)} · {Num(sumTx)} transaksi jual{(sumRet > 0 ? $", {Num(sumRet)} retur" : "")}",
            Kpi1Title = "Omzet Bersih",
            Kpi1Value = Rp(sumOmzet),
            Kpi1Sub = sumPotongan > 0 ? $"Setelah potongan nota {Rp(sumPotongan)} · Avg {Rp(avgStruk)}" : $"{Num(sumTx)} struk · Avg {Rp(avgStruk)}",
            Kpi2Title = "HPP Bersih",
            Kpi2Value = Rp(sumHpp),
            Kpi2Sub = $"{Pct(hppPct)} dari omzet bersih",
            Kpi3Title = "Laba Kotor",
            Kpi3Value = Rp(sumLaba),
            Kpi3Sub = $"Margin kotor {Pct(avgMargin)}",
            Kpi3Progress = Math.Clamp((double)avgMargin, 0, 100),
            ShowKpi3Progress = true,
            Kpi4Title = isScoped ? "Rata-rata Struk" : "Laba Bersih",
            Kpi4Value = isScoped ? Rp(avgStruk) : Rp(labaBersih),
            Kpi4Sub = isScoped
                ? $"{Num(rows.Count)} hari aktif · {Num(sumRet)} retur"
                : $"Margin bersih {Pct(netMargin)} · Beban {Rp(bebanOps)}{(pendNonOps > 0 ? $" · Pendapatan Lain +{Rp(pendNonOps)}" : "")}",
            ChartTitle = "Tren Laba / Rugi Harian",
            ChartSubtitle = "Perbandingan Omzet Bersih (batang) & Laba Kotor (garis) setelah dikurangi retur",
            PrimarySeriesLabel = "Omzet Bersih",
            SecondarySeriesLabel = "Laba Kotor",
            ShowLineSeries = true,
            IsCurrencyChart = true,
            ChartPoints = chart,
            BreakdownTitle = "Kontribusi Divisi Teratas",
            Breakdowns = BuildDivisionBreakdowns(divTotals.Select(x => (x.Key, x.Value, string.Empty)), 6, true),
            CategoryPieTitle = "Omzet per Kelompok Kategori",
            CategoryPie = BuildCategoryPie(kelTotals.Select(x => (x.Key, x.Value.Label, x.Value.Omzet)), "currency"),
            Footnote = isScoped
                ? "Saat filter Divisi/Kelompok aktif, omzet & HPP dihitung dari baris produk yang sesuai tanpa potongan nota header."
                : $"Rumus: Laba Kotor = Omzet Bersih − HPP. Laba Bersih = Laba Kotor + Pendapatan Lain ({Rp(pendNonOps)}) − Beban Operasional ({Rp(bebanOps)})."
                  + (sumAdminKartu > 0m ? $" Admin Bank periode ini: {Rp(sumAdminKartu)} (tercatat otomatis di Laba Bersih saat settlement diposting ke Buku Bank)." : "")
        };

        return new ReportDataset(rows, meta);
    }

    // 2. Posisi Stok
    public async Task<ReportDataset> GetPosisiStokReportAsync(string? divisi = null, string? kelompok = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var master = await LoadMasterLookupsAsync(conn);
        var divScopeItems = master.ActiveItems(divisi, null).ToList();
        var pieSource = new Dictionary<string, (string Label, decimal Qty)>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in divScopeItems)
        {
            if (b.StokAkhir <= 0) continue;
            string kk = master.KelompokKey(b.KelompokKode);
            pieSource.TryGetValue(kk, out var pc);
            pieSource[kk] = (master.KelompokDisplayName(b.KelompokKode), pc.Qty + b.StokAkhir);
        }

        var items = master.ActiveItems(divisi, kelompok).OrderBy(b => b.Nama, StringComparer.OrdinalIgnoreCase).ToList();

        int countAman = 0, countMelimpah = 0, countKritis = 0, countKosong = 0, countMinus = 0;
        decimal totalFisik = 0m;
        var divUnits = new Dictionary<string, (decimal Qty, int Sku)>(StringComparer.OrdinalIgnoreCase);

        var rows = new List<Dictionary<string, object?>>(items.Count);
        foreach (var b in items)
        {
            string status;
            if (b.StokAkhir < 0) { status = "Minus"; countMinus++; countKosong++; }
            else if (b.StokAkhir == 0) { status = "Habis"; countKosong++; }
            else if (b.StokMin > 0 && b.StokAkhir <= b.StokMin) { status = "Kritis"; countKritis++; }
            else if (b.StokMaks > 0 && b.StokAkhir > b.StokMaks) { status = "Melimpah"; countMelimpah++; }
            else { status = "Aman"; countAman++; }

            string divName = master.DivisiName(b.DivisiKode);
            if (b.StokAkhir > 0)
            {
                totalFisik += b.StokAkhir;
                divUnits.TryGetValue(divName, out var cur);
                divUnits[divName] = (cur.Qty + b.StokAkhir, cur.Sku + 1);
            }

            decimal pctLaba = b.HrgJual > 0 ? Math.Round((b.HrgJual - b.HrgBeli) / b.HrgJual * 100m, 1) : 0m;

            rows.Add(new Dictionary<string, object?>
            {
                ["KODE_BARANG"] = b.Kode,
                ["NAMA_BARANG"] = b.Nama,
                ["NAMA_DIVISI"] = divName,
                ["SATUAN"] = b.Satuan,
                ["STOK_AWAL"] = b.StokAwal,
                ["STOK_MASUK"] = b.StokMasuk,
                ["STOK_KELUAR"] = b.StokKeluar,
                ["STOK_AKHIR"] = b.StokAkhir,
                ["HRG_BELI"] = b.HrgBeli,
                ["HRG_JUAL"] = b.HrgJual,
                ["PERSENTASE_LABA"] = pctLaba,
                ["STATUS_STOK"] = status
            });
        }

        double sehatPct = items.Count > 0 ? (double)(countAman + countMelimpah) / items.Count * 100d : 0d;

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Posisi Stok",
            Subtitle = $"Saldo stok barang aktif · {BuildScopeLabel(master, divisi, kelompok)}",
            Kpi1Title = "Total SKU Aktif",
            Kpi1Value = Num(items.Count),
            Kpi1Sub = $"{Num(countAman)} aman · {Num(countMelimpah)} melimpah",
            Kpi2Title = "Total Unit Fisik (>0)",
            Kpi2Value = Num(totalFisik),
            Kpi2Sub = "Tidak termasuk saldo minus",
            Kpi3Title = "Stok Sehat",
            Kpi3Value = Pct((decimal)sehatPct),
            Kpi3Sub = $"{Num(countAman + countMelimpah)} dari {Num(items.Count)} SKU",
            Kpi3Progress = Math.Clamp(sehatPct, 0, 100),
            ShowKpi3Progress = true,
            Kpi4Title = "Perlu Perhatian",
            Kpi4Value = Num(countKritis + countKosong),
            Kpi4Sub = $"{Num(countKritis)} kritis · {Num(countKosong)} kosong ({Num(countMinus)} minus)",
            BreakdownTitle = "Distribusi Unit Fisik per Divisi",
            Breakdowns = BuildDivisionBreakdowns(divUnits.Select(x => (x.Key, x.Value.Qty, $"{Num(x.Value.Sku)} SKU")), 6, isCurrency: false),
            CategoryPieTitle = "Unit Fisik per Kelompok Kategori",
            CategoryPie = BuildCategoryPie(pieSource.Select(x => (x.Key, x.Value.Label, x.Value.Qty)), "unit"),
            Footnote = "Stok Kritis menampilkan barang dengan stok lebih dari 0 namun di bawah batas minimum."
        };

        return new ReportDataset(rows, meta);
    }

    // 3. Penjualan per Jam
    public async Task<ReportDataset> GetSalesByHourReportAsync(DateTime? from = null, DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 29);

        var raw = (await conn.QueryAsync<dynamic>("""
            SELECT EXTRACT(HOUR FROM JAM_TRANS) AS JAM,
                   COUNT(*) AS JML_TRANSAKSI,
                   COALESCE(SUM(COALESCE(TOTAL_TRANS, 0)), 0) AS TOTAL_OMZET
            FROM TRANS_JUAL
            WHERE TGL_TRANS >= @From AND TGL_TRANS < @ToNext
              AND UPPER(TRIM(KODE)) = 'TS'
              AND JAM_TRANS IS NOT NULL
            GROUP BY 1
            ORDER BY 1
            """, new { From = dFrom, ToNext = dToNext })).ToList();

        var hourMap = new Dictionary<int, (int Tx, decimal Omzet)>();
        foreach (var r in raw)
        {
            int h = Convert.ToInt32(r.JAM);
            hourMap[h] = (Convert.ToInt32(r.JML_TRANSAKSI), Convert.ToDecimal(r.TOTAL_OMZET));
        }

        int minHour = hourMap.Count > 0 ? Math.Min(7, hourMap.Keys.Min()) : 8;
        int maxHour = hourMap.Count > 0 ? Math.Max(22, hourMap.Keys.Max()) : 21;

        static string GetSegmen(int h) => h switch
        {
            >= 5 and <= 10 => "Pagi (05–10)",
            >= 11 and <= 14 => "Siang (11–14)",
            >= 15 and <= 17 => "Sore (15–17)",
            >= 18 and <= 21 => "Malam (18–21)",
            _ => "Larut (22–04)"
        };

        decimal totalOmzet = hourMap.Values.Sum(x => x.Omzet);
        int totalTx = hourMap.Values.Sum(x => x.Tx);
        var peakOmzet = hourMap.OrderByDescending(x => x.Value.Omzet).FirstOrDefault();
        var peakTx = hourMap.OrderByDescending(x => x.Value.Tx).FirstOrDefault();

        var rows = new List<Dictionary<string, object?>>();
        var chart = new List<ReportChartPointDto>();
        var segTotals = new Dictionary<string, (decimal Omzet, int Tx)>();

        for (int h = minHour; h <= maxHour; h++)
        {
            hourMap.TryGetValue(h, out var v);
            string label = $"{h:00}:00";
            string seg = GetSegmen(h);
            decimal avg = v.Tx > 0 ? Math.Round(v.Omzet / v.Tx, 0) : 0m;
            decimal share = totalOmzet > 0 ? Math.Round(v.Omzet / totalOmzet * 100m, 1) : 0m;

            rows.Add(new Dictionary<string, object?>
            {
                ["JAM"] = label,
                ["SEGMEN"] = seg,
                ["JML_TRANSAKSI"] = v.Tx,
                ["TOTAL_OMZET"] = v.Omzet,
                ["RATA_STRUK"] = avg,
                ["PORSI_PERSEN"] = share
            });

            chart.Add(new ReportChartPointDto($"{h:00}", v.Omzet, avg));

            segTotals.TryGetValue(seg, out var sc);
            segTotals[seg] = (sc.Omzet + v.Omzet, sc.Tx + v.Tx);
        }

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Penjualan per Jam",
            Subtitle = $"Distribusi transaksi & jam puncak · {FormatRange(dFrom, dTo)}",
            Kpi1Title = "Jam Puncak Omzet",
            Kpi1Value = hourMap.Count > 0 ? $"{peakOmzet.Key:00}:00" : "-",
            Kpi1Sub = hourMap.Count > 0 ? Rp(peakOmzet.Value.Omzet) : "Belum ada data",
            Kpi2Title = "Jam Teramai",
            Kpi2Value = hourMap.Count > 0 ? $"{peakTx.Key:00}:00" : "-",
            Kpi2Sub = hourMap.Count > 0 ? $"{Num(peakTx.Value.Tx)} transaksi" : "Belum ada data",
            Kpi3Title = "Total Omzet",
            Kpi3Value = Rp(totalOmzet),
            Kpi3Sub = $"{Num(totalTx)} struk penjualan",
            Kpi4Title = "Rata-rata Struk",
            Kpi4Value = Rp(totalTx > 0 ? totalOmzet / totalTx : 0m),
            Kpi4Sub = $"Rentang {minHour:00}:00 – {maxHour:00}:00",
            ChartTitle = "Distribusi Omzet per Jam",
            ChartSubtitle = "Total Omzet (batang) & Rata-rata Nilai Struk (garis) berdasarkan jam transaksi kasir",
            PrimarySeriesLabel = "Omzet",
            SecondarySeriesLabel = "Rata Struk",
            ShowLineSeries = true,
            IsCurrencyChart = true,
            ChartPoints = chart,
            BreakdownTitle = "Distribusi per Segmen Waktu",
            Breakdowns = BuildDivisionBreakdowns(segTotals.Select(x => (x.Key, x.Value.Omzet, $"{Num(x.Value.Tx)} struk")), 6, true),
            Footnote = "Hanya menghitung transaksi penjualan yang memiliki catatan waktu transaksi."
        };

        return new ReportDataset(rows, meta);
    }

    // 4. Penjualan per Divisi
    public async Task<ReportDataset> GetSalesByDivisionReportAsync(DateTime? from = null, DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 29);
        var master = await LoadMasterLookupsAsync(conn);

        var raw = await conn.QueryAsync<dynamic>("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG,
                   COALESCE(TJUAL, 1) AS TJUAL,
                   COALESCE(SUM(COALESCE(QTY, 0)), 0) AS QTY,
                   COALESCE(SUM((COALESCE(QTY, 0) * COALESCE(HRG_JUAL, 0)) - COALESCE(DISKON, 0)), 0) AS OMZET,
                   COALESCE(SUM(COALESCE(QTY, 0) * COALESCE(HRG_BELI, 0)), 0) AS HPP
            FROM TRANS_JUAL_DETIL
            WHERE TGL_JUAL >= @From AND TGL_JUAL < @ToNext
            GROUP BY 1, 2
            """, new { From = dFrom, ToNext = dToNext });

        var txPairs = await conn.QueryAsync<dynamic>("""
            SELECT DISTINCT TRIM(NOTRANS) AS NOTRANS, TRIM(KODE_BARANG) AS KODE_BARANG
            FROM TRANS_JUAL_DETIL
            WHERE TGL_JUAL >= @From AND TGL_JUAL < @ToNext AND COALESCE(TJUAL, 1) = 1
            """, new { From = dFrom, ToNext = dToNext });

        var divMap = new Dictionary<string, (string Nama, decimal Qty, decimal Omzet, decimal Hpp, HashSet<string> Notrans)>(StringComparer.OrdinalIgnoreCase);

        (string Kode, string Nama) ResolveDiv(string kb)
        {
            if (master.BarangMap.TryGetValue(kb, out var bm) && !string.IsNullOrWhiteSpace(bm.DivisiKode))
                return (bm.DivisiKode, master.DivisiName(bm.DivisiKode));
            return ("-", "Tanpa Divisi");
        }

        foreach (var r in raw)
        {
            string kb = Convert.ToString(r.KODE_BARANG)?.Trim() ?? string.Empty;
            int sign = Convert.ToInt32(r.TJUAL) == 1 ? 1 : -1;
            var (kode, nama) = ResolveDiv(kb);

            if (!divMap.TryGetValue(kode, out var cur))
                cur = (nama, 0m, 0m, 0m, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            divMap[kode] = (cur.Nama, cur.Qty + sign * Convert.ToDecimal(r.QTY), cur.Omzet + sign * Convert.ToDecimal(r.OMZET), cur.Hpp + sign * Convert.ToDecimal(r.HPP), cur.Notrans);
        }

        foreach (var p in txPairs)
        {
            string kb = Convert.ToString(p.KODE_BARANG)?.Trim() ?? string.Empty;
            string nt = Convert.ToString(p.NOTRANS)?.Trim() ?? string.Empty;
            var (kode, nama) = ResolveDiv(kb);
            if (!divMap.TryGetValue(kode, out var cur))
            {
                cur = (nama, 0m, 0m, 0m, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                divMap[kode] = cur;
            }
            if (!string.IsNullOrEmpty(nt)) cur.Notrans.Add(nt);
        }

        var ordered = divMap
            .Select(kv => new
            {
                Kode = kv.Key,
                kv.Value.Nama,
                JmlTx = kv.Value.Notrans.Count,
                kv.Value.Qty,
                kv.Value.Omzet,
                kv.Value.Hpp,
                Laba = kv.Value.Omzet - kv.Value.Hpp
            })
            .OrderByDescending(x => x.Omzet)
            .ToList();

        decimal totalOmzet = ordered.Sum(x => x.Omzet);
        decimal totalLaba = ordered.Sum(x => x.Laba);
        decimal totalQty = ordered.Sum(x => x.Qty);
        var top = ordered.FirstOrDefault();

        var rows = ordered.Select(x =>
        {
            decimal margin = x.Omzet > 0 ? Math.Round(x.Laba / x.Omzet * 100m, 1) : 0m;
            decimal share = totalOmzet > 0 ? Math.Round(x.Omzet / totalOmzet * 100m, 1) : 0m;
            return new Dictionary<string, object?>
            {
                ["KODE_DIVISI"] = x.Kode,
                ["NAMA_DIVISI"] = x.Nama,
                ["JML_TRANSAKSI"] = x.JmlTx,
                ["QTY_TERJUAL"] = x.Qty,
                ["TOTAL"] = x.Omzet,
                ["TOTAL_HPP"] = x.Hpp,
                ["LABA_KOTOR"] = x.Laba,
                ["MARGIN_PERSEN"] = margin,
                ["PORSI_PERSEN"] = share
            };
        }).ToList();

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Penjualan per Divisi",
            Subtitle = $"Kontribusi omzet bersih per divisi/kategori · {FormatRange(dFrom, dTo)}",
            Kpi1Title = "Total Omzet Divisi",
            Kpi1Value = Rp(totalOmzet),
            Kpi1Sub = $"Laba kotor {Rp(totalLaba)}",
            Kpi2Title = "Kontributor #1",
            Kpi2Value = top?.Nama ?? "-",
            Kpi2Sub = top is not null && totalOmzet > 0 ? $"{Rp(top.Omzet)} ({Pct(top.Omzet / totalOmzet * 100m)})" : "-",
            Kpi3Title = "Porsi Top Divisi",
            Kpi3Value = top is not null && totalOmzet > 0 ? Pct(top.Omzet / totalOmzet * 100m) : "0%",
            Kpi3Progress = top is not null && totalOmzet > 0 ? Math.Clamp((double)(top.Omzet / totalOmzet * 100m), 0, 100) : 0,
            ShowKpi3Progress = true,
            Kpi4Title = "Unit Terjual",
            Kpi4Value = Num(totalQty),
            Kpi4Sub = $"{Num(ordered.Count)} divisi aktif",
            ChartTitle = "Omzet vs Laba Kotor per Divisi",
            ChartSubtitle = "Perbandingan kontribusi hingga 10 divisi terbesar setelah dikurangi retur",
            PrimarySeriesLabel = "Omzet Bersih",
            SecondarySeriesLabel = "Laba Kotor",
            ShowLineSeries = true,
            IsCurrencyChart = true,
            ChartPoints = ordered.Take(10).Select(x => new ReportChartPointDto(
                x.Nama.Length > 10 ? x.Nama[..10] : x.Nama,
                x.Omzet,
                x.Laba)).ToList(),
            BreakdownTitle = "Peringkat Kontribusi Divisi",
            Breakdowns = BuildDivisionBreakdowns(ordered.Select(x => (x.Nama, x.Omzet, $"{Num(x.Qty)} unit · {Num(x.JmlTx)} struk")), 8, true),
            Footnote = "Dihitung dari rincian penjualan bersih setelah diskon dan retur."
        };

        return new ReportDataset(rows, meta);
    }

    // 5. Penjualan per Cara Bayar
    public async Task<ReportDataset> GetSalesByPaymentReportAsync(DateTime? from = null, DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 29);

        var raw = await conn.QueryAsync<dynamic>("""
            SELECT
                TRIM(CARA_BAYAR) AS CARA_BAYAR,
                TRIM(JNS_KARTU) AS JNS_KARTU,
                TRIM(KODE_BANK) AS KODE_BANK,
                COALESCE(TOTAL_TRANS, 0) AS TOTAL_TRANS,
                COALESCE(JML_BAYAR, 0) AS JML_BAYAR,
                COALESCE(NILAI_KARTU, 0) AS NILAI_KARTU,
                COALESCE(ADMIN_KARTU_NILAI, 0) AS ADMIN_KARTU_NILAI,
                COALESCE(TOTAL_KREDIT, 0) AS TOTAL_KREDIT,
                COALESCE(NILAI_VOUCHER, 0) AS NILAI_VOUCHER,
                COALESCE(NILAI_POIN, 0) AS NILAI_POIN
            FROM TRANS_JUAL
            WHERE TGL_TRANS >= @From AND TGL_TRANS < @ToNext
              AND UPPER(TRIM(KODE)) = 'TS'
            """, new { From = dFrom, ToNext = dToNext });

        var buckets = new Dictionary<string, (string Kategori, int Tx, decimal Total)>(StringComparer.OrdinalIgnoreCase);
        void AddBucket(string name, string kategori, decimal amount)
        {
            if (amount <= 0) return;
            buckets.TryGetValue(name, out var cur);
            buckets[name] = (kategori, cur.Tx + 1, cur.Total + amount);
        }

        int totalNotas = 0;
        decimal totalAdminKartu = 0m;
        foreach (var r in raw)
        {
            totalNotas++;
            string cb = (Convert.ToString(r.CARA_BAYAR) ?? string.Empty).Trim();
            string jk = (Convert.ToString(r.JNS_KARTU) ?? string.Empty).Trim();
            string kb = (Convert.ToString(r.KODE_BANK) ?? string.Empty).Trim();

            decimal totalTrans = Convert.ToDecimal(r.TOTAL_TRANS);
            decimal jmlBayar = Convert.ToDecimal(r.JML_BAYAR);
            decimal nilaiKartu = Convert.ToDecimal(r.NILAI_KARTU);
            decimal totalKredit = Convert.ToDecimal(r.TOTAL_KREDIT);
            decimal nilaiVoucher = Convert.ToDecimal(r.NILAI_VOUCHER);
            decimal nilaiPoin = Convert.ToDecimal(r.NILAI_POIN);
            totalAdminKartu += Convert.ToDecimal(r.ADMIN_KARTU_NILAI);

            if (string.Equals(cb, "Retur", StringComparison.OrdinalIgnoreCase))
            {
                decimal retAmt = jmlBayar > 0 ? jmlBayar : totalTrans;
                if (retAmt > 0) AddBucket("Potongan Retur / Tukar", "Non-Cash", retAmt);
            }
            else
            {
                decimal cashPortion = Math.Max(0m, totalTrans - totalKredit - nilaiKartu - nilaiVoucher - nilaiPoin);
                if (cashPortion > 0) AddBucket("Tunai (Cash)", "Cash", cashPortion);
            }

            if (nilaiKartu > 0)
            {
                if (string.Equals(kb, "QRIS", StringComparison.OrdinalIgnoreCase) || string.Equals(jk, "QRIS", StringComparison.OrdinalIgnoreCase))
                    AddBucket("QRIS", "Non-Cash", nilaiKartu);
                else if (jk.Contains("KREDIT", StringComparison.OrdinalIgnoreCase) || jk.Contains("CREDIT", StringComparison.OrdinalIgnoreCase))
                    AddBucket("Kartu Kredit (EDC)", "Non-Cash", nilaiKartu);
                else
                    AddBucket("Kartu Debit (EDC)", "Non-Cash", nilaiKartu);
            }

            if (totalKredit > 0) AddBucket("Piutang / Cicilan", "Non-Cash", totalKredit);
            if (nilaiVoucher > 0) AddBucket("Voucher / Kupon", "Non-Cash", nilaiVoucher);
            if (nilaiPoin > 0) AddBucket("Tukar Poin", "Non-Cash", nilaiPoin);
        }

        var ordered = buckets
            .Select(kv => new { Metode = kv.Key, kv.Value.Kategori, kv.Value.Tx, kv.Value.Total })
            .OrderByDescending(x => x.Total)
            .ToList();

        decimal grandTotal = ordered.Sum(x => x.Total);
        decimal cashTotal = ordered.Where(x => x.Kategori == "Cash").Sum(x => x.Total);
        decimal nonCashTotal = grandTotal - cashTotal;
        decimal nonCashPct = grandTotal > 0 ? Math.Round(nonCashTotal / grandTotal * 100m, 1) : 0m;

        var rows = ordered.Select(x =>
        {
            decimal avg = x.Tx > 0 ? Math.Round(x.Total / x.Tx, 0) : 0m;
            decimal share = grandTotal > 0 ? Math.Round(x.Total / grandTotal * 100m, 1) : 0m;
            return new Dictionary<string, object?>
            {
                ["CARA_BAYAR"] = x.Metode,
                ["KATEGORI"] = x.Kategori,
                ["JML_TRANSAKSI"] = x.Tx,
                ["TOTAL"] = x.Total,
                ["RATA_NILAI"] = avg,
                ["PORSI_PERSEN"] = share
            };
        }).ToList();

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Penjualan per Cara Bayar",
            Subtitle = $"Komposisi pembayaran aktual (termasuk pembayaran campuran) · {FormatRange(dFrom, dTo)}",
            Kpi1Title = "Total Pembayaran",
            Kpi1Value = Rp(grandTotal),
            Kpi1Sub = $"{Num(totalNotas)} struk penjualan",
            Kpi2Title = "Tunai (Cash)",
            Kpi2Value = Rp(cashTotal),
            Kpi2Sub = grandTotal > 0 ? $"{Pct(cashTotal / grandTotal * 100m)} dari total" : "0%",
            Kpi3Title = "Non-Tunai & Digital",
            Kpi3Value = Rp(nonCashTotal),
            Kpi3Sub = $"Porsi non-tunai {Pct(nonCashPct)}{(totalAdminKartu > 0m ? $" · Admin Bank {Rp(totalAdminKartu)}" : "")}",
            Kpi3Progress = Math.Clamp((double)nonCashPct, 0, 100),
            ShowKpi3Progress = true,
            Kpi4Title = "Metode Aktif",
            Kpi4Value = Num(ordered.Count),
            Kpi4Sub = ordered.FirstOrDefault() is { } top ? $"Utama: {top.Metode}" : "-",
            BreakdownTitle = "Komposisi Cara Bayar",
            Breakdowns = BuildDivisionBreakdowns(ordered.Select(x => (x.Metode, x.Total, $"{x.Kategori} · {Num(x.Tx)} trx")), 8, true),
            Footnote = "Dipecah berdasarkan nominal pembayaran aktual masing-masing metode (tunai, QRIS, kartu, kredit, voucher, dan poin)."
        };

        return new ReportDataset(rows, meta);
    }

    // 6. Penjualan per Kartu / Bank / QRIS
    public async Task<ReportDataset> GetSalesByCardReportAsync(DateTime? from = null, DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 29);
        var master = await LoadMasterLookupsAsync(conn);

        var raw = await conn.QueryAsync<dynamic>("""
            SELECT
                TRIM(KODE_BANK) AS KODE_BANK,
                TRIM(JNS_KARTU) AS JNS_KARTU,
                COUNT(*) AS JML_TX,
                COALESCE(SUM(COALESCE(NILAI_KARTU, 0)), 0) AS TOTAL_NILAI,
                COALESCE(SUM(COALESCE(ADMIN_KARTU_NILAI, 0)), 0) AS BIAYA_ADMIN,
                COALESCE(AVG(NULLIF(ADMIN_KARTU_PERSEN, 0)), 0) AS AVG_ADMIN_PCT
            FROM TRANS_JUAL
            WHERE TGL_TRANS >= @From AND TGL_TRANS < @ToNext
              AND UPPER(TRIM(KODE)) = 'TS'
              AND COALESCE(NILAI_KARTU, 0) > 0
            GROUP BY 1, 2
            """, new { From = dFrom, ToNext = dToNext });

        var grouped = new Dictionary<string, (string KodeBank, string NamaBank, string Jenis, int Tx, decimal Admin, decimal Total, decimal AvgPct)>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in raw)
        {
            string kb = (Convert.ToString(r.KODE_BANK) ?? string.Empty).Trim();
            string jkRaw = (Convert.ToString(r.JNS_KARTU) ?? string.Empty).Trim();
            string namaBank = master.BankName(kb);
            string jenis = string.Equals(kb, "QRIS", StringComparison.OrdinalIgnoreCase) || string.Equals(jkRaw, "QRIS", StringComparison.OrdinalIgnoreCase)
                ? "QRIS"
                : (string.IsNullOrEmpty(jkRaw) ? "Debet" : jkRaw);
            int tx = Convert.ToInt32(r.JML_TX);
            decimal avgPct = Convert.ToDecimal(r.AVG_ADMIN_PCT);

            string key = $"{kb}|{jenis}";
            if (!grouped.TryGetValue(key, out var cur))
                cur = (string.IsNullOrEmpty(kb) ? "-" : kb, namaBank, jenis, 0, 0m, 0m, 0m);

            decimal newTx = cur.Tx + tx;
            decimal weightedPct = newTx > 0 ? ((cur.AvgPct * cur.Tx) + (avgPct * tx)) / newTx : 0m;
            grouped[key] = (cur.KodeBank, cur.NamaBank, cur.Jenis,
                (int)newTx,
                cur.Admin + Convert.ToDecimal(r.BIAYA_ADMIN),
                cur.Total + Convert.ToDecimal(r.TOTAL_NILAI),
                weightedPct);
        }

        var computed = grouped.Values
            .OrderByDescending(x => x.Total)
            .Select(x =>
            {
                decimal pokok = Math.Max(0m, x.Total - x.Admin);
                decimal tarifMdr = master.BankAdminRate(x.KodeBank);
                if (tarifMdr <= 0m && x.Admin > 0m) tarifMdr = x.AvgPct;
                decimal estMdr = Math.Round(x.Total * tarifMdr / 100m, 0, MidpointRounding.AwayFromZero);
                decimal estMasukBank = Math.Max(0m, x.Total - estMdr);
                return (x.KodeBank, x.NamaBank, x.Jenis, x.Tx, x.Admin, x.Total, pokok, tarifMdr, estMdr, estMasukBank);
            })
            .ToList();

        decimal grandTotal = computed.Sum(x => x.Total);
        decimal totalAdmin = computed.Sum(x => x.Admin);
        decimal totalPokok = computed.Sum(x => x.pokok);
        decimal totalEstMdr = computed.Sum(x => x.estMdr);
        decimal totalEstMasuk = computed.Sum(x => x.estMasukBank);
        int totalTx = computed.Sum(x => x.Tx);

        decimal qrisTotal = computed.Where(x => string.Equals(x.Jenis, "QRIS", StringComparison.OrdinalIgnoreCase)).Sum(x => x.Total);
        int qrisTx = computed.Where(x => string.Equals(x.Jenis, "QRIS", StringComparison.OrdinalIgnoreCase)).Sum(x => x.Tx);
        decimal edcTotal = grandTotal - qrisTotal;
        int edcTx = totalTx - qrisTx;
        decimal qrisPct = grandTotal > 0 ? Math.Round(qrisTotal / grandTotal * 100m, 1) : 0m;
        decimal edcPct = grandTotal > 0 ? Math.Round(edcTotal / grandTotal * 100m, 1) : 0m;
        decimal effAdminPct = grandTotal > 0 ? Math.Round(totalAdmin / grandTotal * 100m, 2) : 0m;

        var top = computed.FirstOrDefault();
        decimal topShare = grandTotal > 0 && totalTx > 0 ? Math.Round(top.Total / grandTotal * 100m, 1) : 0m;

        var rows = computed.Select(x =>
        {
            decimal share = grandTotal > 0 ? Math.Round(x.Total / grandTotal * 100m, 1) : 0m;
            return new Dictionary<string, object?>
            {
                ["KODE_BANK"] = x.KodeBank,
                ["NAMA_BANK"] = x.NamaBank,
                ["JENIS_KARTU"] = x.Jenis,
                ["JML_TRANSAKSI"] = x.Tx,
                ["POKOK_BELANJA"] = x.pokok,
                ["BIAYA_ADMIN"] = x.Admin,
                ["TARIF_MDR"] = x.tarifMdr,
                ["EST_MDR"] = x.estMdr,
                ["EST_MASUK_BANK"] = x.estMasukBank,
                ["TOTAL_NILAI"] = x.Total,
                ["PORSI_PERSEN"] = share
            };
        }).ToList();

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Penjualan per Kartu",
            Subtitle = $"Rekap transaksi EDC, Debit, Kredit & QRIS · {FormatRange(dFrom, dTo)}",
            Kpi1Title = "Total Bruto (Gesek/Scan)",
            Kpi1Value = Rp(grandTotal),
            Kpi1Sub = $"{Num(totalTx)} trx · Pokok {Rp(totalPokok)}",
            Kpi2Title = "Komposisi QRIS vs EDC",
            Kpi2Value = grandTotal > 0 ? (qrisTotal >= edcTotal ? $"QRIS {Pct(qrisPct)}" : $"EDC {Pct(edcPct)}") : "Rp 0",
            Kpi2Sub = $"QRIS {Rp(qrisTotal)} ({Num(qrisTx)}) · EDC {Rp(edcTotal)} ({Num(edcTx)})",
            Kpi3Title = "Admin Bank (Ditagih)",
            Kpi3Value = Rp(totalAdmin),
            Kpi3Sub = grandTotal > 0 ? $"{Pct(effAdminPct)} efektif · Est. MDR {Rp(totalEstMdr)}" : "0%",
            Kpi4Title = "Est. Masuk Rekening",
            Kpi4Value = Rp(totalEstMasuk),
            Kpi4Sub = totalTx > 0 ? $"Utama: {top.NamaBank} ({Pct(topShare)})" : "Belum ada transaksi kartu",
            BreakdownTitle = "Peringkat Bank / EDC / QRIS",
            Breakdowns = BuildDivisionBreakdowns(computed.Select(x => ($"{x.NamaBank} · {x.Jenis}", x.Total, $"{Num(x.Tx)} trx · Admin {Rp(x.Admin)} · Est. Bank {Rp(x.estMasukBank)}")), 8, true),
            Footnote = "Bruto = total yang dibayar pelanggan. Pokok = Bruto − Admin Bank. Est. Masuk Rekening = Bruto − Estimasi MDR sesuai tarif bank."
        };

        return new ReportDataset(rows, meta);
    }

    // 7. Barang Terlaris (Qty) & 8. Barang Omzet Tertinggi
    public Task<ReportDataset> GetTopItemsReportAsync(DateTime? from = null, DateTime? to = null, string? divisi = null, string? kelompok = null) =>
        GetProductRankingReportAsync(from, to, byRevenue: false, divisi, kelompok);

    public Task<ReportDataset> GetTopRevenueReportAsync(DateTime? from = null, DateTime? to = null, string? divisi = null, string? kelompok = null) =>
        GetProductRankingReportAsync(from, to, byRevenue: true, divisi, kelompok);

    private async Task<ReportDataset> GetProductRankingReportAsync(DateTime? from, DateTime? to, bool byRevenue, string? divisi = null, string? kelompok = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 29);
        var master = await LoadMasterLookupsAsync(conn);
        var divFilter = string.IsNullOrWhiteSpace(divisi) ? null : divisi.Trim();
        var kelFilter = string.IsNullOrWhiteSpace(kelompok) ? null : kelompok.Trim();

        var raw = await conn.QueryAsync<dynamic>("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG,
                   COALESCE(TJUAL, 1) AS TJUAL,
                   COALESCE(SUM(COALESCE(QTY, 0)), 0) AS QTY,
                   COALESCE(SUM((COALESCE(QTY, 0) * COALESCE(HRG_JUAL, 0)) - COALESCE(DISKON, 0)), 0) AS OMZET,
                   COALESCE(SUM(COALESCE(QTY, 0) * COALESCE(HRG_BELI, 0)), 0) AS HPP
            FROM TRANS_JUAL_DETIL
            WHERE TGL_JUAL >= @From AND TGL_JUAL < @ToNext
            GROUP BY 1, 2
            """, new { From = dFrom, ToNext = dToNext });

        var prodMap = new Dictionary<string, (decimal Qty, decimal Omzet, decimal Hpp)>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in raw)
        {
            string kb = Convert.ToString(r.KODE_BARANG)?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(kb)) continue;
            int sign = Convert.ToInt32(r.TJUAL) == 1 ? 1 : -1;
            prodMap.TryGetValue(kb, out var cur);
            prodMap[kb] = (
                cur.Qty + sign * Convert.ToDecimal(r.QTY),
                cur.Omzet + sign * Convert.ToDecimal(r.OMZET),
                cur.Hpp + sign * Convert.ToDecimal(r.HPP));
        }

        var list = prodMap
            .Where(kv => byRevenue ? kv.Value.Omzet > 0 : kv.Value.Qty > 0)
            .Select(kv =>
            {
                bool hasMeta = master.BarangMap.TryGetValue(kv.Key, out var bm);
                decimal laba = kv.Value.Omzet - kv.Value.Hpp;
                decimal margin = kv.Value.Omzet > 0 ? Math.Round(laba / kv.Value.Omzet * 100m, 1) : 0m;
                return new
                {
                    Kode = kv.Key,
                    Nama = hasMeta ? bm!.Nama : kv.Key,
                    DivKode = hasMeta ? bm!.DivisiKode : string.Empty,
                    KelKode = hasMeta ? bm!.KelompokKode : string.Empty,
                    Divisi = hasMeta ? master.DivisiName(bm!.DivisiKode) : "Tanpa Divisi",
                    Satuan = hasMeta ? bm!.Satuan : "PCS",
                    StokAkhir = hasMeta ? bm!.StokAkhir : 0m,
                    Qty = kv.Value.Qty,
                    Omzet = kv.Value.Omzet,
                    Laba = laba,
                    Margin = margin
                };
            })
            .Where(x => MasterLookupCache.MatchesDivisi(x.DivKode, divFilter))
            .Where(x => MasterLookupCache.MatchesKelompok(x.KelKode, kelFilter))
            .ToList();

        list = byRevenue
            ? list.OrderByDescending(x => x.Omzet).ThenByDescending(x => x.Qty).ToList()
            : list.OrderByDescending(x => x.Qty).ThenByDescending(x => x.Omzet).ToList();

        decimal totalQty = list.Sum(x => x.Qty);
        decimal totalOmzet = list.Sum(x => x.Omzet);
        decimal totalLaba = list.Sum(x => x.Laba);
        var top1 = list.FirstOrDefault();

        var rows = new List<Dictionary<string, object?>>(list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            var x = list[i];
            if (byRevenue)
            {
                rows.Add(new Dictionary<string, object?>
                {
                    ["PERINGKAT"] = i + 1,
                    ["KODE_BARANG"] = x.Kode,
                    ["NAMA_BARANG"] = x.Nama,
                    ["NAMA_DIVISI"] = x.Divisi,
                    ["QTY_TERJUAL"] = x.Qty,
                    ["TOTAL_OMZET"] = x.Omzet,
                    ["LABA_KOTOR"] = x.Laba,
                    ["MARGIN_PERSEN"] = x.Margin,
                    ["STOK_AKHIR"] = x.StokAkhir
                });
            }
            else
            {
                rows.Add(new Dictionary<string, object?>
                {
                    ["PERINGKAT"] = i + 1,
                    ["KODE_BARANG"] = x.Kode,
                    ["NAMA_BARANG"] = x.Nama,
                    ["NAMA_DIVISI"] = x.Divisi,
                    ["SATUAN"] = x.Satuan,
                    ["QTY_TERJUAL"] = x.Qty,
                    ["TOTAL_OMZET"] = x.Omzet,
                    ["LABA_KOTOR"] = x.Laba,
                    ["MARGIN_PERSEN"] = x.Margin
                });
            }
        }

        if (!byRevenue)
        {
            var topDiv = list.GroupBy(x => x.Divisi).Select(g => (g.Key, Qty: g.Sum(i => i.Qty))).OrderByDescending(x => x.Qty).FirstOrDefault();
            var meta = new ReportSummaryMeta
            {
                Total = rows.Count,
                Displayed = rows.Count,
                ReportTitle = "Barang Terlaris (Qty)",
                Subtitle = $"Peringkat berdasarkan jumlah unit terjual bersih · {FormatRange(dFrom, dTo)} · {BuildScopeLabel(master, divFilter, kelFilter)}",
                Kpi1Title = "Total Unit Terjual",
                Kpi1Value = $"{Num(totalQty)} unit",
                Kpi1Sub = $"{Num(list.Count)} SKU terjual",
                Kpi2Title = "Produk #1",
                Kpi2Value = top1?.Nama ?? "-",
                Kpi2Sub = top1 is not null ? $"{Num(top1.Qty)} {top1.Satuan} · {Rp(top1.Omzet)}" : "-",
                Kpi3Title = "Porsi Top 10",
                Kpi3Value = totalQty > 0 ? Pct(list.Take(10).Sum(x => x.Qty) / totalQty * 100m) : "0%",
                Kpi3Progress = totalQty > 0 ? Math.Clamp((double)(list.Take(10).Sum(x => x.Qty) / totalQty * 100m), 0, 100) : 0,
                ShowKpi3Progress = true,
                Kpi4Title = "Divisi Terlaris",
                Kpi4Value = topDiv.Key ?? "-",
                Kpi4Sub = topDiv.Key is not null ? $"{Num(topDiv.Qty)} unit terjual" : "-",
                ChartTitle = "Top 10 Produk Terlaris (Qty)",
                ChartSubtitle = "Jumlah unit terjual bersih (TS − TR) pada periode terpilih",
                PrimarySeriesLabel = "Qty Terjual",
                SecondarySeriesLabel = string.Empty,
                ShowLineSeries = false,
                IsCurrencyChart = false,
                ChartPoints = list.Take(10).Select(x => new ReportChartPointDto(
                    x.Nama.Length > 10 ? x.Nama[..10] : x.Nama,
                    x.Qty,
                    0m)).ToList(),
                BreakdownTitle = "Top 8 Produk (Qty)",
                Breakdowns = BuildDivisionBreakdowns(list.Select(x => (x.Nama, x.Qty, Rp(x.Omzet))), 8, isCurrency: false),
                Footnote = "Mengikuti rentang tanggal terpilih dan sudah dikurangi retur penjualan."
            };
            return new ReportDataset(rows, meta);
        }
        else
        {
            decimal top10Pct = totalOmzet > 0 ? list.Take(10).Sum(x => x.Omzet) / totalOmzet * 100m : 0m;
            var meta = new ReportSummaryMeta
            {
                Total = rows.Count,
                Displayed = rows.Count,
                ReportTitle = "Barang Omzet Tertinggi",
                Subtitle = $"Peringkat berdasarkan kontribusi omzet bersih · {FormatRange(dFrom, dTo)} · {BuildScopeLabel(master, divFilter, kelFilter)}",
                Kpi1Title = "Total Omzet Produk",
                Kpi1Value = Rp(totalOmzet),
                Kpi1Sub = $"{Num(list.Count)} SKU berkontribusi",
                Kpi2Title = "Produk #1",
                Kpi2Value = top1?.Nama ?? "-",
                Kpi2Sub = top1 is not null ? $"{Rp(top1.Omzet)} ({Num(top1.Qty)} unit)" : "-",
                Kpi3Title = "Porsi Top 10",
                Kpi3Value = Pct(top10Pct),
                Kpi3Progress = Math.Clamp((double)top10Pct, 0, 100),
                ShowKpi3Progress = true,
                Kpi4Title = "Total Laba Produk",
                Kpi4Value = Rp(totalLaba),
                Kpi4Sub = totalOmzet > 0 ? $"Margin {Pct(totalLaba / totalOmzet * 100m)}" : "0%",
                ChartTitle = "Top 10 Produk Omzet Tertinggi",
                ChartSubtitle = "Omzet Bersih (batang) & Laba Kotor (garis) — diskon nominal Rupiah dihitung akurat",
                PrimarySeriesLabel = "Omzet Bersih",
                SecondarySeriesLabel = "Laba Kotor",
                ShowLineSeries = true,
                IsCurrencyChart = true,
                ChartPoints = list.Take(10).Select(x => new ReportChartPointDto(
                    x.Nama.Length > 10 ? x.Nama[..10] : x.Nama,
                    x.Omzet,
                    x.Laba)).ToList(),
                BreakdownTitle = "Top 8 Produk (Omzet)",
                Breakdowns = BuildDivisionBreakdowns(list.Select(x => (x.Nama, x.Omzet, $"{Num(x.Qty)} unit · Laba {Rp(x.Laba)}")), 8, true),
                Footnote = "Rumus bersih: (Jumlah × Harga Jual) − Diskon, dikurangi retur penjualan."
            };
            return new ReportDataset(rows, meta);
        }
    }

    // 8b. Penjualan per Produk (MN0089 - Audit lengkap per SKU + Drill-down)
    public async Task<ReportDataset> GetSalesByProductReportAsync(
        DateTime? from = null,
        DateTime? to = null,
        string? divisi = null,
        string? kelompok = null,
        string? q = null,
        bool includeZeroSales = false,
        bool forceRefreshBase = false)
    {
        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 29);
        var baseSnapshot = await GetOrLoadProductSalesBaseAsync(dFrom, dToNext, forceRefreshBase);
        var master = baseSnapshot.Master;
        var aggMap = baseSnapshot.AggMap;

        var divFilter = string.IsNullOrWhiteSpace(divisi) ? null : divisi.Trim();
        var kelFilter = string.IsNullOrWhiteSpace(kelompok) ? null : kelompok.Trim();
        var qFilter = string.IsNullOrWhiteSpace(q) ? null : q.Trim();

        // Hitung Kontribusi Divisi & Pie Chart Kelompok dari seluruh produk bertransaksi dalam divisi terpilih
        var divTotals = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var kelTotals = new Dictionary<string, (string Label, decimal Omzet)>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in aggMap)
        {
            if (kv.Value.OmzetBersih <= 0) continue;
            bool hasMeta = master.BarangMap.TryGetValue(kv.Key, out var bm);
            string divKode = hasMeta ? bm!.DivisiKode : string.Empty;
            if (!MasterLookupCache.MatchesDivisi(divKode, divFilter)) continue;

            string divNama = hasMeta ? master.DivisiName(divKode) : "Tanpa Divisi";
            divTotals[divNama] = divTotals.GetValueOrDefault(divNama) + kv.Value.OmzetBersih;

            string kelKey = hasMeta ? master.KelompokKey(bm!.KelompokKode) : "-";
            string kelLabel = hasMeta ? master.KelompokDisplayName(bm!.KelompokKode) : "Tanpa Kelompok";
            kelTotals.TryGetValue(kelKey, out var kc);
            kelTotals[kelKey] = (kelLabel, kc.Omzet + kv.Value.OmzetBersih);
        }

        var entries = new Dictionary<string, ProductSalesAgg>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in aggMap)
            entries[kv.Key] = kv.Value;

        if (includeZeroSales)
        {
            foreach (var bm in master.ActiveItems(divFilter, kelFilter))
            {
                if (!entries.ContainsKey(bm.Kode))
                    entries[bm.Kode] = new ProductSalesAgg(0m, 0m, 0m, 0m, 0m, 0);
            }
        }

        var list = entries
            .Select(kv =>
            {
                bool hasMeta = master.BarangMap.TryGetValue(kv.Key, out var bm);
                string divKode = hasMeta ? bm!.DivisiKode : string.Empty;
                string kelKode = hasMeta ? bm!.KelompokKode : string.Empty;
                string barcode = hasMeta ? bm!.Barcode : string.Empty;
                string barcode2 = hasMeta ? bm!.Barcode2 : string.Empty;
                string nama = hasMeta ? bm!.Nama : kv.Key;
                string divNama = hasMeta ? master.DivisiName(bm!.DivisiKode) : "Tanpa Divisi";
                string satuan = hasMeta ? bm!.Satuan : "PCS";
                decimal stokAkhir = hasMeta ? bm!.StokAkhir : 0m;
                decimal hrgBeli = hasMeta ? bm!.HrgBeli : 0m;
                decimal hrgJual = hasMeta ? bm!.HrgJual : 0m;

                decimal qtyBersih = kv.Value.QtyJual - kv.Value.QtyRetur;
                decimal laba = kv.Value.OmzetBersih - kv.Value.HppBersih;
                decimal margin = kv.Value.OmzetBersih > 0
                    ? Math.Round(laba / kv.Value.OmzetBersih * 100m, 1)
                    : 0m;

                string status = kv.Value.JmlTx == 0
                    ? "0 Jual"
                    : (kv.Value.QtyRetur > 0 && qtyBersih <= 0 ? "Retur" : "Terjual");

                return new
                {
                    Kode = kv.Key,
                    Barcode = barcode,
                    Barcode2 = barcode2,
                    Nama = nama,
                    DivKode = divKode,
                    KelKode = kelKode,
                    DivNama = divNama,
                    Satuan = satuan,
                    StokAkhir = stokAkhir,
                    HrgBeli = hrgBeli,
                    HrgJual = hrgJual,
                    QtyJual = kv.Value.QtyJual,
                    QtyRetur = kv.Value.QtyRetur,
                    QtyBersih = qtyBersih,
                    Diskon = kv.Value.Diskon,
                    Omzet = kv.Value.OmzetBersih,
                    Hpp = kv.Value.HppBersih,
                    Laba = laba,
                    Margin = margin,
                    JmlTx = kv.Value.JmlTx,
                    Status = status
                };
            })
            .Where(x => MasterLookupCache.MatchesDivisi(x.DivKode, divFilter))
            .Where(x => MasterLookupCache.MatchesKelompok(x.KelKode, kelFilter))
            .Where(x => qFilter is null
                || x.Kode.Contains(qFilter, StringComparison.OrdinalIgnoreCase)
                || x.Nama.Contains(qFilter, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(x.Barcode) && x.Barcode.Contains(qFilter, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(x.Barcode2) && x.Barcode2.Contains(qFilter, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(x => x.Omzet)
            .ThenByDescending(x => x.QtyBersih)
            .ThenBy(x => x.Nama, StringComparer.OrdinalIgnoreCase)
            .ToList();

        decimal totalOmzet = list.Sum(x => x.Omzet);
        decimal totalHpp = list.Sum(x => x.Hpp);
        decimal totalLaba = totalOmzet - totalHpp;
        decimal marginTotal = totalOmzet > 0 ? Math.Round(totalLaba / totalOmzet * 100m, 1) : 0m;
        decimal totalQtyBersih = list.Sum(x => x.QtyBersih);
        decimal totalQtyRetur = list.Sum(x => x.QtyRetur);
        decimal totalDiskon = list.Sum(x => x.Diskon);
        int skuTerjual = list.Count(x => x.JmlTx > 0);
        int skuZero = list.Count(x => x.JmlTx == 0);
        int totalTxBaris = list.Sum(x => x.JmlTx);

        var rows = list.Select(x => new Dictionary<string, object?>
        {
            ["KODE_BARANG"] = x.Kode,
            ["BARCODE"] = x.Barcode,
            ["NAMA_BARANG"] = x.Nama,
            ["NAMA_DIVISI"] = x.DivNama,
            ["SATUAN"] = x.Satuan,
            ["HRG_BELI"] = x.HrgBeli,
            ["HRG_JUAL"] = x.HrgJual,
            ["QTY_JUAL"] = x.QtyJual,
            ["QTY_RETUR"] = x.QtyRetur,
            ["QTY_BERSIH"] = x.QtyBersih,
            ["DISKON"] = x.Diskon,
            ["OMZET_BERSIH"] = x.Omzet,
            ["HPP_BERSIH"] = x.Hpp,
            ["LABA_KOTOR"] = x.Laba,
            ["MARGIN_PERSEN"] = x.Margin,
            ["JML_TRANSAKSI"] = x.JmlTx,
            ["STOK_AKHIR"] = x.StokAkhir,
            ["STATUS"] = x.Status
        }).ToList();

        var subtitleParts = new List<string> { FormatRange(dFrom, dTo), BuildScopeLabel(master, divFilter, kelFilter) };
        if (qFilter is not null) subtitleParts.Add($"Cari: \"{qFilter}\"");
        if (includeZeroSales) subtitleParts.Add("Termasuk 0 terjual");

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Penjualan per Produk",
            Subtitle = string.Join(" · ", subtitleParts),
            Kpi1Title = "Omzet Bersih",
            Kpi1Value = Rp(totalOmzet),
            Kpi1Sub = $"{Num(skuTerjual)} SKU bertransaksi",
            Kpi2Title = "Unit Terjual Bersih",
            Kpi2Value = $"{Num(totalQtyBersih)} unit",
            Kpi2Sub = $"Retur {Num(totalQtyRetur)} · Diskon {Rp(totalDiskon)}",
            Kpi3Title = "Laba Kotor",
            Kpi3Value = Rp(totalLaba),
            Kpi3Sub = $"Margin kotor {Pct(marginTotal)} (HPP {Rp(totalHpp)})",
            Kpi3Progress = Math.Clamp((double)marginTotal, 0, 100),
            ShowKpi3Progress = true,
            Kpi4Title = "Total SKU Ditampilkan",
            Kpi4Value = Num(list.Count),
            Kpi4Sub = includeZeroSales
                ? $"{Num(skuTerjual)} terjual · {Num(skuZero)} kosong"
                : $"{Num(totalTxBaris)} kemunculan nota",
            ChartPoints = [],
            BreakdownTitle = "Kontribusi Divisi Teratas",
            Breakdowns = BuildDivisionBreakdowns(divTotals.Select(x => (x.Key, x.Value, string.Empty)), 6, true),
            CategoryPieTitle = "Omzet per Kelompok Kategori",
            CategoryPie = BuildCategoryPie(kelTotals.Select(x => (x.Key, x.Value.Label, x.Value.Omzet)), "currency"),
            Footnote = "Klik baris produk untuk melihat rincian struk penjualan dan retur."
        };

        return new ReportDataset(rows, meta);
    }

    public async Task<object> GetSalesByProductTransactionsAsync(
        string kodeBarang,
        DateTime? from = null,
        DateTime? to = null,
        int limit = 150)
    {
        if (string.IsNullOrWhiteSpace(kodeBarang))
            throw new ArgumentException("Kode barang wajib diisi.");

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 29);
        int safeLimit = Math.Clamp(limit, 1, 500);
        string kode = kodeBarang.Trim();

        var master = await LoadMasterLookupsAsync(conn, includeRefs: true);
        bool hasMeta = master.BarangMap.TryGetValue(kode, out var bm);

        var detailRows = (await conn.QueryAsync<dynamic>("""
            SELECT
                TRIM(NOTRANS) AS NOTRANS,
                TGL_JUAL,
                COALESCE(TJUAL, 1) AS TJUAL,
                COALESCE(QTY, 0) AS QTY,
                COALESCE(HRG_JUAL, 0) AS HRG_JUAL,
                COALESCE(HRG_BELI, 0) AS HRG_BELI,
                COALESCE(DISKON, 0) AS DISKON
            FROM TRANS_JUAL_DETIL
            WHERE TGL_JUAL >= @From AND TGL_JUAL < @ToNext
              AND UPPER(TRIM(KODE_BARANG)) = UPPER(@Kode)
            ORDER BY TGL_JUAL DESC, NOTRANS DESC
            """, new { From = dFrom, ToNext = dToNext, Kode = kode })).ToList();

        decimal qtyJual = 0m, qtyRetur = 0m, totalDiskon = 0m, omzetBersih = 0m, hppBersih = 0m;
        var distinctNotas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var r in detailRows)
        {
            string no = Convert.ToString(r.NOTRANS)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(no)) distinctNotas.Add(no);

            int tjual = Convert.ToInt32(r.TJUAL);
            decimal qty = Convert.ToDecimal(r.QTY);
            decimal hrgJual = Convert.ToDecimal(r.HRG_JUAL);
            decimal hrgBeli = Convert.ToDecimal(r.HRG_BELI);
            decimal diskon = Convert.ToDecimal(r.DISKON);
            decimal omzet = (qty * hrgJual) - diskon;
            decimal hpp = qty * hrgBeli;

            if (tjual == 1)
            {
                qtyJual += qty;
                totalDiskon += diskon;
                omzetBersih += omzet;
                hppBersih += hpp;
            }
            else
            {
                qtyRetur += qty;
                totalDiskon -= diskon;
                omzetBersih -= omzet;
                hppBersih -= hpp;
            }
        }

        // Single-pass header scan for the date range avoids Firebird IN(...) 1500 limit and composite PK trap
        var headerMap = new Dictionary<string, (string Jam, string Pelanggan, string Kasir, string CaraBayar)>(StringComparer.OrdinalIgnoreCase);
        if (detailRows.Count > 0)
        {
            var headers = await conn.QueryAsync<dynamic>("""
                SELECT
                    TRIM(NOTRANS) AS NOTRANS,
                    JAM_TRANS,
                    TRIM(NAMA_PELANGGAN) AS NAMA_PELANGGAN,
                    TRIM(KODE_KARYAWAN) AS KODE_KARYAWAN,
                    TRIM(CARA_BAYAR) AS CARA_BAYAR
                FROM TRANS_JUAL
                WHERE TGL_TRANS >= @From AND TGL_TRANS < @ToNext
                """, new { From = dFrom, ToNext = dToNext });

            foreach (var h in headers)
            {
                string no = Convert.ToString(h.NOTRANS)?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(no)) continue;
                string jam = h.JAM_TRANS switch
                {
                    TimeSpan ts => ts.ToString(@"hh\:mm"),
                    DateTime dt => dt.ToString("HH:mm"),
                    string s when s.Length >= 5 => s[..5],
                    _ => string.Empty
                };
                headerMap[no] = (
                    jam,
                    Convert.ToString(h.NAMA_PELANGGAN)?.Trim() ?? "Tunai",
                    Convert.ToString(h.KODE_KARYAWAN)?.Trim() ?? "-",
                    Convert.ToString(h.CARA_BAYAR)?.Trim() ?? "Tunai");
            }
        }

        var transactions = detailRows.Take(safeLimit).Select(r =>
        {
            string no = Convert.ToString(r.NOTRANS)?.Trim() ?? string.Empty;
            int tjual = Convert.ToInt32(r.TJUAL);
            int sign = tjual == 1 ? 1 : -1;
            DateTime tgl = Convert.ToDateTime(r.TGL_JUAL);
            decimal qty = Convert.ToDecimal(r.QTY);
            decimal hrgJual = Convert.ToDecimal(r.HRG_JUAL);
            decimal diskon = Convert.ToDecimal(r.DISKON);
            decimal subtotal = sign * ((qty * hrgJual) - diskon);

            headerMap.TryGetValue(no, out var hdr);
            return new
            {
                Notrans = no,
                Tanggal = tgl.ToString("yyyy-MM-dd"),
                Jam = hdr.Jam ?? string.Empty,
                Tipe = tjual == 1 ? "Jual" : "Retur",
                Pelanggan = string.IsNullOrWhiteSpace(hdr.Pelanggan) ? "Tunai" : hdr.Pelanggan,
                Kasir = string.IsNullOrWhiteSpace(hdr.Kasir) ? "-" : hdr.Kasir,
                CaraBayar = string.IsNullOrWhiteSpace(hdr.CaraBayar) ? "Tunai" : hdr.CaraBayar,
                Qty = qty,
                HargaJual = hrgJual,
                Diskon = diskon,
                Subtotal = subtotal
            };
        }).ToList();

        decimal labaKotor = omzetBersih - hppBersih;
        decimal margin = omzetBersih > 0 ? Math.Round(labaKotor / omzetBersih * 100m, 1) : 0m;

        return new
        {
            Summary = new
            {
                KodeBarang = kode,
                Barcode = hasMeta ? bm!.Barcode : string.Empty,
                NamaBarang = hasMeta ? bm!.Nama : kode,
                NamaDivisi = hasMeta ? master.DivisiName(bm!.DivisiKode) : "Tanpa Divisi",
                Satuan = hasMeta ? bm!.Satuan : "PCS",
                StokAkhir = hasMeta ? bm!.StokAkhir : 0m,
                HrgBeli = hasMeta ? bm!.HrgBeli : 0m,
                HrgJual = hasMeta ? bm!.HrgJual : 0m,
                QtyJual = qtyJual,
                QtyRetur = qtyRetur,
                QtyBersih = qtyJual - qtyRetur,
                TotalDiskon = totalDiskon,
                OmzetBersih = omzetBersih,
                HppBersih = hppBersih,
                LabaKotor = labaKotor,
                MarginPersen = margin,
                TotalTransaksi = distinctNotas.Count,
                TotalBaris = detailRows.Count,
                Displayed = transactions.Count,
                Periode = FormatRange(dFrom, dTo)
            },
            Transactions = transactions
        };
    }

    private async Task<ProductSalesBaseSnapshot> GetOrLoadProductSalesBaseAsync(DateTime dFrom, DateTime dToNext, bool forceRefresh)
    {
        var now = DateTime.UtcNow;
        foreach (var kv in ProductSalesBaseCache)
        {
            if (kv.Value.ExpiresUtc <= now)
                ProductSalesBaseCache.TryRemove(kv.Key, out _);
        }

        string cacheKey = $"{_db.Settings.DatabaseLoc}|sales-by-product-base|{dFrom:yyyy-MM-dd}|{dToNext:yyyy-MM-dd}";
        if (!forceRefresh && ProductSalesBaseCache.TryGetValue(cacheKey, out var hit) && hit.ExpiresUtc > now)
            return hit.Snapshot;

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var master = await LoadMasterLookupsAsync(conn, includeRefs: true);
        var raw = await conn.QueryAsync<dynamic>("""
            SELECT
                TRIM(KODE_BARANG) AS KODE_BARANG,
                COALESCE(TJUAL, 1) AS TJUAL,
                COUNT(DISTINCT NOTRANS) AS JML_TX,
                COALESCE(SUM(COALESCE(QTY, 0)), 0) AS QTY,
                COALESCE(SUM(COALESCE(DISKON, 0)), 0) AS DISKON,
                COALESCE(SUM((COALESCE(QTY, 0) * COALESCE(HRG_JUAL, 0)) - COALESCE(DISKON, 0)), 0) AS OMZET,
                COALESCE(SUM(COALESCE(QTY, 0) * COALESCE(HRG_BELI, 0)), 0) AS HPP
            FROM TRANS_JUAL_DETIL
            WHERE TGL_JUAL >= @From AND TGL_JUAL < @ToNext
            GROUP BY 1, 2
            """, new { From = dFrom, ToNext = dToNext });

        var aggMap = new Dictionary<string, ProductSalesAgg>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in raw)
        {
            string kb = Convert.ToString(r.KODE_BARANG)?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(kb)) continue;

            int tjual = Convert.ToInt32(r.TJUAL);
            int sign = tjual == 1 ? 1 : -1;
            decimal qty = Convert.ToDecimal(r.QTY);
            decimal diskon = Convert.ToDecimal(r.DISKON);
            decimal omzet = Convert.ToDecimal(r.OMZET);
            decimal hpp = Convert.ToDecimal(r.HPP);
            int jmlTx = Convert.ToInt32(r.JML_TX);

            aggMap.TryGetValue(kb, out var cur);
            aggMap[kb] = new ProductSalesAgg(
                QtyJual: cur.QtyJual + (tjual == 1 ? qty : 0m),
                QtyRetur: cur.QtyRetur + (tjual == 0 ? qty : 0m),
                Diskon: cur.Diskon + sign * diskon,
                OmzetBersih: cur.OmzetBersih + sign * omzet,
                HppBersih: cur.HppBersih + sign * hpp,
                JmlTx: cur.JmlTx + jmlTx);
        }

        var snapshot = new ProductSalesBaseSnapshot(master, aggMap);
        ProductSalesBaseCache[cacheKey] = (now.AddSeconds(90), snapshot);
        return snapshot;
    }

    // 9. Stok Minimum (0 < STOK_AKHIR <= STOK_MIN, STOK_MIN > 0)
    public async Task<ReportDataset> GetLowStockReportAsync(string? divisi = null, string? kelompok = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var master = await LoadMasterLookupsAsync(conn);
        var pieSource = new Dictionary<string, (string Label, decimal Sku)>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in master.ActiveItems(divisi, null).Where(b => b.StokMin > 0 && b.StokAkhir > 0 && b.StokAkhir <= b.StokMin))
        {
            string kk = master.KelompokKey(b.KelompokKode);
            pieSource.TryGetValue(kk, out var pc);
            pieSource[kk] = (master.KelompokDisplayName(b.KelompokKode), pc.Sku + 1m);
        }

        var items = master.ActiveItems(divisi, kelompok)
            .Where(b => b.StokMin > 0 && b.StokAkhir > 0 && b.StokAkhir <= b.StokMin)
            .Select(b =>
            {
                bool isKritis = b.StokAkhir <= b.StokMin * 0.5m;
                decimal rekPo = b.StokMaks > b.StokMin
                    ? Math.Ceiling(b.StokMaks - b.StokAkhir)
                    : (b.JmlReorder > 0 ? b.JmlReorder : Math.Ceiling(Math.Max(b.StokMin * 2 - b.StokAkhir, b.StokMin)));
                decimal estModal = rekPo * b.HrgBeli;
                return new
                {
                    b.Kode,
                    b.Nama,
                    Divisi = master.DivisiName(b.DivisiKode),
                    Pemasok = master.PemasokName(b.PemasokKode),
                    b.Satuan,
                    b.StokAkhir,
                    b.StokMin,
                    RekPo = rekPo,
                    EstModal = estModal,
                    Status = isKritis ? "Kritis" : "Kurang",
                    Ratio = b.StokAkhir / b.StokMin
                };
            })
            .OrderBy(x => x.Status == "Kritis" ? 0 : 1)
            .ThenBy(x => x.Ratio)
            .ThenBy(x => x.Nama, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int countKritis = items.Count(x => x.Status == "Kritis");
        int countKurang = items.Count - countKritis;
        decimal totalEstModal = items.Sum(x => x.EstModal);
        var byDiv = items.GroupBy(x => x.Divisi).Select(g => (g.Key, (decimal)g.Count(), $"{g.Count(i => i.Status == "Kritis")} kritis"));

        var rows = items.Select(x => new Dictionary<string, object?>
        {
            ["KODE_BARANG"] = x.Kode,
            ["NAMA_BARANG"] = x.Nama,
            ["NAMA_DIVISI"] = x.Divisi,
            ["NAMA_PEMASOK"] = x.Pemasok,
            ["SATUAN"] = x.Satuan,
            ["STOK_AKHIR"] = x.StokAkhir,
            ["STOK_MIN"] = x.StokMin,
            ["REKOMENDASI_PO"] = x.RekPo,
            ["ESTIMASI_MODAL"] = x.EstModal,
            ["STATUS"] = x.Status
        }).ToList();

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Stok Minimum",
            Subtitle = $"Item aktif dengan saldo 0 < Stok ≤ Batas Min · {BuildScopeLabel(master, divisi, kelompok)}",
            Kpi1Title = "Total SKU Minimum",
            Kpi1Value = Num(items.Count),
            Kpi1Sub = "Tidak termasuk stok 0 / minus",
            Kpi2Title = "Status Kritis",
            Kpi2Value = Num(countKritis),
            Kpi2Sub = "Saldo ≤ 50% batas minimum",
            Kpi3Title = "Status Kurang",
            Kpi3Value = Num(countKurang),
            Kpi3Sub = "Saldo 51%–100% batas min",
            Kpi4Title = "Est. Nilai PO",
            Kpi4Value = Rp(totalEstModal),
            Kpi4Sub = "Berdasarkan harga beli terakhir",
            BreakdownTitle = "Sebaran Stok Minimum per Divisi",
            Breakdowns = BuildDivisionBreakdowns(byDiv, 8, isCurrency: false),
            CategoryPieTitle = "SKU Minimum per Kelompok Kategori",
            CategoryPie = BuildCategoryPie(pieSource.Select(x => (x.Key, x.Value.Label, x.Value.Sku)), "sku"),
            Footnote = "Dipisahkan tegas dari laporan Stok Kosong (saldo ≤ 0) agar tidak tumpang tindih."
        };

        return new ReportDataset(rows, meta);
    }

    // 10. Over Stok
    public async Task<ReportDataset> GetOverStockReportAsync(string? divisi = null, string? kelompok = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var master = await LoadMasterLookupsAsync(conn);
        var since30 = DateTime.Today.AddDays(-30);
        var sold30Rows = await conn.QueryAsync<dynamic>("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG, COALESCE(SUM(QTY), 0) AS QTY
            FROM TRANS_JUAL_DETIL
            WHERE TGL_JUAL >= @Since AND COALESCE(TJUAL, 1) = 1
            GROUP BY 1
            """, new { Since = since30 });

        var sold30Map = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var sr in sold30Rows)
        {
            string k = Convert.ToString(sr.KODE_BARANG)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(k)) sold30Map[k] = Convert.ToDecimal(sr.QTY);
        }

        var pieSource = new Dictionary<string, (string Label, decimal Nilai)>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in master.ActiveItems(divisi, null).Where(b => b.StokMaks > 0 && b.StokAkhir > b.StokMaks))
        {
            decimal nilai = (b.StokAkhir - b.StokMaks) * b.HrgBeli;
            if (nilai <= 0) continue;
            string kk = master.KelompokKey(b.KelompokKode);
            pieSource.TryGetValue(kk, out var pc);
            pieSource[kk] = (master.KelompokDisplayName(b.KelompokKode), pc.Nilai + nilai);
        }

        var items = master.ActiveItems(divisi, kelompok)
            .Where(b => b.StokMaks > 0 && b.StokAkhir > b.StokMaks)
            .Select(b =>
            {
                decimal lebih = b.StokAkhir - b.StokMaks;
                decimal nilaiOver = lebih * b.HrgBeli;
                sold30Map.TryGetValue(b.Kode, out decimal s30);
                int? estHari = s30 > 0 ? (int)Math.Round(b.StokAkhir / (s30 / 30m)) : null;
                return new
                {
                    b.Kode,
                    b.Nama,
                    Divisi = master.DivisiName(b.DivisiKode),
                    b.StokAkhir,
                    b.StokMaks,
                    Lebih = lebih,
                    Sold30 = s30,
                    EstHari = estHari,
                    NilaiOver = nilaiOver
                };
            })
            .OrderByDescending(x => x.NilaiOver)
            .ThenByDescending(x => x.Lebih)
            .ToList();

        decimal totalUnitLebih = items.Sum(x => x.Lebih);
        decimal totalNilaiOver = items.Sum(x => x.NilaiOver);
        int tanpaJual = items.Count(x => x.Sold30 <= 0);
        var byDiv = items.GroupBy(x => x.Divisi).Select(g => (g.Key, g.Sum(i => i.NilaiOver), $"{g.Count()} SKU"));

        var rows = items.Select(x => new Dictionary<string, object?>
        {
            ["KODE_BARANG"] = x.Kode,
            ["NAMA_BARANG"] = x.Nama,
            ["NAMA_DIVISI"] = x.Divisi,
            ["STOK_AKHIR"] = x.StokAkhir,
            ["STOK_MAKS"] = x.StokMaks,
            ["KELEBIHAN_QTY"] = x.Lebih,
            ["EST_SISA_HARI"] = x.EstHari.HasValue ? (object?)$"{Num(x.EstHari.Value)} hari" : "Lambat",
            ["NILAI_OVER_STOK"] = x.NilaiOver
        }).ToList();

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Over Stok",
            Subtitle = $"Barang yang melebihi batas stok maksimum · {BuildScopeLabel(master, divisi, kelompok)}",
            Kpi1Title = "Total SKU Over",
            Kpi1Value = Num(items.Count),
            Kpi1Sub = "Stok akhir > stok maks",
            Kpi2Title = "Unit Berlebih",
            Kpi2Value = $"{Num(totalUnitLebih)} unit",
            Kpi2Sub = "Akumulasi di atas batas maks",
            Kpi3Title = "Nilai Modal Berlebih",
            Kpi3Value = Rp(totalNilaiOver),
            Kpi3Sub = "Kelebihan × Harga Beli terakhir",
            Kpi4Title = "Tanpa Jual (30h)",
            Kpi4Value = Num(tanpaJual),
            Kpi4Sub = "Over stok tidak bergerak 30 hari",
            BreakdownTitle = "Nilai Over Stok per Divisi",
            Breakdowns = BuildDivisionBreakdowns(byDiv, 8, isCurrency: true),
            CategoryPieTitle = "Nilai Over Stok per Kelompok",
            CategoryPie = BuildCategoryPie(pieSource.Select(x => (x.Key, x.Value.Label, x.Value.Nilai)), "currency"),
            Footnote = "Estimasi sisa hari dihitung dari kecepatan penjualan 30 hari terakhir."
        };

        return new ReportDataset(rows, meta);
    }

    // 11. Stok Kosong (STOK_AKHIR <= 0, termasuk Minus)
    public async Task<ReportDataset> GetZeroStockReportAsync(string? divisi = null, string? kelompok = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var master = await LoadMasterLookupsAsync(conn);
        var lastSoldMap = await LoadLastSoldDatesAsync(conn);
        var today = DateTime.Today;

        var pieSource = new Dictionary<string, (string Label, decimal Sku)>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in master.ActiveItems(divisi, null).Where(b => b.StokAkhir <= 0))
        {
            string kk = master.KelompokKey(b.KelompokKode);
            pieSource.TryGetValue(kk, out var pc);
            pieSource[kk] = (master.KelompokDisplayName(b.KelompokKode), pc.Sku + 1m);
        }

        var items = master.ActiveItems(divisi, kelompok)
            .Where(b => b.StokAkhir <= 0)
            .Select(b =>
            {
                bool hasSold = lastSoldMap.TryGetValue(b.Kode, out var dt);
                int? hariKosong = hasSold ? Math.Max(0, (today - dt).Days) : null;
                return new
                {
                    b.Kode,
                    b.Nama,
                    Divisi = master.DivisiName(b.DivisiKode),
                    Pemasok = master.PemasokName(b.PemasokKode),
                    LastSold = hasSold ? (DateTime?)dt : null,
                    HariKosong = hariKosong,
                    b.StokAkhir,
                    Status = b.StokAkhir < 0 ? "Minus" : "Habis"
                };
            })
            .OrderByDescending(x => x.LastSold.HasValue)
            .ThenByDescending(x => x.LastSold)
            .ThenBy(x => x.StokAkhir)
            .ThenBy(x => x.Nama, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int countHabis = items.Count(x => x.StokAkhir == 0);
        int countMinus = items.Count(x => x.StokAkhir < 0);
        int baruHabis = items.Count(x => x.HariKosong.HasValue && x.HariKosong.Value <= 7);
        var byDiv = items.GroupBy(x => x.Divisi).Select(g => (g.Key, (decimal)g.Count(), $"{g.Count(i => i.StokAkhir < 0)} minus · {g.Count(i => i.StokAkhir == 0)} habis"));

        var rows = items.Select(x => new Dictionary<string, object?>
        {
            ["KODE_BARANG"] = x.Kode,
            ["NAMA_BARANG"] = x.Nama,
            ["NAMA_DIVISI"] = x.Divisi,
            ["NAMA_PEMASOK"] = x.Pemasok,
            ["TGL_JUAL_AKHIR"] = x.LastSold?.ToString("yyyy-MM-dd") ?? "Belum pernah",
            ["HARI_KOSONG"] = x.HariKosong.HasValue ? $"{Num(x.HariKosong.Value)} hari" : "-",
            ["STOK_AKHIR"] = x.StokAkhir,
            ["STATUS"] = x.Status
        }).ToList();

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Stok Kosong",
            Subtitle = $"Item aktif dengan saldo ≤ 0 · diurutkan dari yang terakhir terjual · {BuildScopeLabel(master, divisi, kelompok)}",
            Kpi1Title = "Total SKU Kosong",
            Kpi1Value = Num(items.Count),
            Kpi1Sub = "Saldo 0 dan saldo minus",
            Kpi2Title = "Stok Habis (0)",
            Kpi2Value = Num(countHabis),
            Kpi2Sub = "Siap dipesan ulang ke pemasok",
            Kpi3Title = "Stok Minus (<0)",
            Kpi3Value = Num(countMinus),
            Kpi3Sub = "Perlu koreksi / opname stok",
            Kpi4Title = "Baru Terjual (≤7h)",
            Kpi4Value = Num(baruHabis),
            Kpi4Sub = "Prioritas tinggi untuk restock",
            BreakdownTitle = "Sebaran Stok Kosong per Divisi",
            Breakdowns = BuildDivisionBreakdowns(byDiv, 8, isCurrency: false),
            CategoryPieTitle = "SKU Kosong per Kelompok Kategori",
            CategoryPie = BuildCategoryPie(pieSource.Select(x => (x.Key, x.Value.Label, x.Value.Sku)), "sku"),
            Footnote = "Tanggal terjual terakhir diambil langsung dari riwayat penjualan barang."
        };

        return new ReportDataset(rows, meta);
    }

    // 12. Dead Stock (berdasarkan transaksi TS asli)
    public async Task<ReportDataset> GetDeadStockReportAsync(int days = 30, string? divisi = null, string? kelompok = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        days = Math.Clamp(Math.Abs(days), 1, 3650);
        var cutoff = DateTime.Today.AddDays(-days);
        var today = DateTime.Today;

        var master = await LoadMasterLookupsAsync(conn);
        var lastSoldMap = await LoadLastSoldDatesAsync(conn);

        var pieSource = new Dictionary<string, (string Label, decimal Nilai)>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in master.ActiveItems(divisi, null).Where(b => b.StokAkhir > 0))
        {
            if (lastSoldMap.TryGetValue(b.Kode, out var dt) && dt >= cutoff) continue;
            decimal nilai = b.StokAkhir * b.HrgBeli;
            if (nilai <= 0) continue;
            string kk = master.KelompokKey(b.KelompokKode);
            pieSource.TryGetValue(kk, out var pc);
            pieSource[kk] = (master.KelompokDisplayName(b.KelompokKode), pc.Nilai + nilai);
        }

        var items = master.ActiveItems(divisi, kelompok)
            .Where(b => b.StokAkhir > 0)
            .Select(b =>
            {
                bool hasSold = lastSoldMap.TryGetValue(b.Kode, out var dt);
                if (hasSold && dt >= cutoff) return null;
                int? hari = hasSold ? Math.Max(0, (today - dt).Days) : null;
                return new
                {
                    b.Kode,
                    b.Nama,
                    Divisi = master.DivisiName(b.DivisiKode),
                    LastSold = hasSold ? (DateTime?)dt : null,
                    Hari = hari,
                    b.StokAkhir,
                    b.HrgBeli,
                    NilaiMengendap = b.StokAkhir * b.HrgBeli
                };
            })
            .Where(x => x is not null)
            .Select(x => x!)
            .OrderByDescending(x => x.NilaiMengendap)
            .ThenByDescending(x => x.StokAkhir)
            .ToList();

        decimal totalModal = items.Sum(x => x.NilaiMengendap);
        decimal totalUnit = items.Sum(x => x.StokAkhir);
        int belumPernah = items.Count(x => !x.LastSold.HasValue);
        var byDiv = items.GroupBy(x => x.Divisi).Select(g => (g.Key, g.Sum(i => i.NilaiMengendap), $"{g.Count()} SKU"));

        var rows = items.Select(x => new Dictionary<string, object?>
        {
            ["KODE_BARANG"] = x.Kode,
            ["NAMA_BARANG"] = x.Nama,
            ["NAMA_DIVISI"] = x.Divisi,
            ["TGL_JUAL_AKHIR"] = x.LastSold?.ToString("yyyy-MM-dd") ?? "Belum pernah",
            ["HARI_TIDAK_TERJUAL"] = x.Hari.HasValue ? $"{Num(x.Hari.Value)} hari" : "∞",
            ["STOK_AKHIR"] = x.StokAkhir,
            ["HRG_BELI"] = x.HrgBeli,
            ["NILAI_MENGENDAP"] = x.NilaiMengendap
        }).ToList();

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = $"Dead Stock (≥ {days} Hari)",
            Subtitle = $"Barang bersaldo > 0 tanpa penjualan sejak {cutoff:dd MMM yyyy} · {BuildScopeLabel(master, divisi, kelompok)}",
            Kpi1Title = "SKU Dead Stock",
            Kpi1Value = Num(items.Count),
            Kpi1Sub = $"Tidak terjual ≥ {days} hari",
            Kpi2Title = "Modal Mengendap",
            Kpi2Value = Rp(totalModal),
            Kpi2Sub = "Stok fisik × Harga Beli terakhir",
            Kpi3Title = "Unit Mengendap",
            Kpi3Value = $"{Num(totalUnit)} unit",
            Kpi3Sub = "Rekomendasi diskon / bundling",
            Kpi4Title = "Belum Pernah Terjual",
            Kpi4Value = Num(belumPernah),
            Kpi4Sub = "Tidak ada transaksi TS tercatat",
            BreakdownTitle = "Modal Mengendap per Divisi",
            Breakdowns = BuildDivisionBreakdowns(byDiv, 8, isCurrency: true),
            CategoryPieTitle = "Modal Mengendap per Kelompok",
            CategoryPie = BuildCategoryPie(pieSource.Select(x => (x.Key, x.Value.Label, x.Value.Nilai)), "currency"),
            Footnote = "Tanggal terjual terakhir diambil langsung dari riwayat penjualan barang."
        };

        return new ReportDataset(rows, meta);
    }

    // 13. Nilai Persediaan (Harga Beli Terakhir)
    public async Task<ReportDataset> GetStockValuationReportAsync(string? divisi = null, string? kelompok = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var master = await LoadMasterLookupsAsync(conn);
        var pieSource = new Dictionary<string, (string Label, decimal Nilai)>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in master.ActiveItems(divisi, null).Where(b => b.StokAkhir > 0))
        {
            decimal nilai = b.StokAkhir * b.HrgBeli;
            if (nilai <= 0) continue;
            string kk = master.KelompokKey(b.KelompokKode);
            pieSource.TryGetValue(kk, out var pc);
            pieSource[kk] = (master.KelompokDisplayName(b.KelompokKode), pc.Nilai + nilai);
        }

        var items = master.ActiveItems(divisi, kelompok)
            .Where(b => b.StokAkhir > 0)
            .Select(b =>
            {
                decimal nilaiModal = b.StokAkhir * b.HrgBeli;
                decimal nilaiJual = b.StokAkhir * b.HrgJual;
                return new
                {
                    b.Kode,
                    b.Nama,
                    Divisi = master.DivisiName(b.DivisiKode),
                    b.Satuan,
                    b.StokAkhir,
                    b.HrgBeli,
                    NilaiModal = nilaiModal,
                    NilaiJual = nilaiJual
                };
            })
            .OrderByDescending(x => x.NilaiModal)
            .ToList();

        decimal totalModal = items.Sum(x => x.NilaiModal);
        decimal totalJual = items.Sum(x => x.NilaiJual);
        decimal potensiLaba = totalJual - totalModal;
        decimal totalUnit = items.Sum(x => x.StokAkhir);
        decimal marginEst = totalJual > 0 ? Math.Round(potensiLaba / totalJual * 100m, 1) : 0m;

        var byDiv = items
            .GroupBy(x => x.Divisi)
            .Select(g => (g.Key, g.Sum(i => i.NilaiModal), $"{Num(g.Sum(i => i.StokAkhir))} unit · {g.Count()} SKU"));

        var rows = items.Select(x =>
        {
            decimal share = totalModal > 0 ? Math.Round(x.NilaiModal / totalModal * 100m, 2) : 0m;
            return new Dictionary<string, object?>
            {
                ["KODE_BARANG"] = x.Kode,
                ["NAMA_BARANG"] = x.Nama,
                ["NAMA_DIVISI"] = x.Divisi,
                ["SATUAN"] = x.Satuan,
                ["STOK_AKHIR"] = x.StokAkhir,
                ["HRG_BELI"] = x.HrgBeli,
                ["NILAI_PERSEDIAAN"] = x.NilaiModal,
                ["NILAI_JUAL"] = x.NilaiJual,
                ["PORSI_PERSEN"] = share
            };
        }).ToList();

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Nilai Persediaan",
            Subtitle = $"Valuasi stok fisik (> 0) berdasarkan Harga Beli Terakhir · {BuildScopeLabel(master, divisi, kelompok)}",
            Kpi1Title = "Total Nilai Persediaan",
            Kpi1Value = Rp(totalModal),
            Kpi1Sub = "Stok fisik × Harga Beli terakhir",
            Kpi2Title = "Estimasi Nilai Jual",
            Kpi2Value = Rp(totalJual),
            Kpi2Sub = "Jika seluruh stok terjual",
            Kpi3Title = "Potensi Laba Kotor",
            Kpi3Value = Rp(potensiLaba),
            Kpi3Sub = $"Estimasi margin {Pct(marginEst)}",
            Kpi3Progress = Math.Clamp((double)marginEst, 0, 100),
            ShowKpi3Progress = true,
            Kpi4Title = "SKU & Unit Positif",
            Kpi4Value = $"{Num(items.Count)} SKU",
            Kpi4Sub = $"{Num(totalUnit)} unit fisik",
            BreakdownTitle = "Valuasi Persediaan per Divisi",
            Breakdowns = BuildDivisionBreakdowns(byDiv, 8, isCurrency: true),
            CategoryPieTitle = "Nilai Persediaan per Kelompok",
            CategoryPie = BuildCategoryPie(pieSource.Select(x => (x.Key, x.Value.Label, x.Value.Nilai)), "currency"),
            Footnote = "Nilai persediaan dihitung berdasarkan Harga Beli terakhir pada Master Barang."
        };

        return new ReportDataset(rows, meta);
    }

    private static string ReadDynStr(object row, params string[] keys)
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

    private static decimal ReadDynDec(object row, params string[] keys)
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

    private static DateTime? ReadDynDate(object row, params string[] keys)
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

    public async Task<ReportDataset> GetSalesByGroupDatasetAsync(DateTime? from, DateTime? to)
    {
        var (dFrom, dTo, _) = NormalizeRange(from, to, 29);
        var summary = await GetSalesByGroupSummaryAsync(dFrom, dTo, 500);
        decimal totalOmz = summary.Items.Sum(x => x.Omzet);
        decimal totalHpp = summary.Items.Sum(x => x.Hpp);
        decimal totalLaba = totalOmz - totalHpp;
        decimal totalQty = summary.Items.Sum(x => x.Qty);
        decimal margin = totalOmz > 0 ? Math.Round(totalLaba / totalOmz * 100m, 1) : 0m;

        var rows = summary.Items.Select(x => new Dictionary<string, object?>
        {
            ["KODE_KELOMPOK"] = x.KodeKelompok,
            ["NAMA_KELOMPOK"] = x.NamaKelompok,
            ["QTY_TERJUAL"] = x.Qty,
            ["OMZET_BERSIH"] = x.Omzet,
            ["HPP_BERSIH"] = x.Hpp,
            ["LABA_KOTOR"] = x.Laba,
            ["KONTRIBUSI"] = totalOmz > 0 ? Math.Round(x.Omzet / totalOmz * 100m, 1) : 0m
        }).ToList();

        var top = summary.Items.FirstOrDefault();
        var topShare = top is not null && totalOmz > 0 ? Math.Round(top.Omzet / totalOmz * 100m, 1) : 0m;
        var footnote = top is not null
            ? $"Kesimpulan: Kelompok terlaris adalah {top.NamaKelompok} dengan kontribusi {Pct(topShare)} ({Rp(top.Omzet)}) dari total omzet periode ini."
            : "Tidak ada transaksi penjualan pada periode ini.";

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Penjualan per Kelompok",
            Subtitle = $"Periode {dFrom:dd MMM yyyy} – {dTo:dd MMM yyyy} · {Num(summary.Items.Count)} Kelompok",
            Kpi1Title = "Total Omzet Bersih",
            Kpi1Value = Rp(totalOmz),
            Kpi1Sub = $"{Num(totalQty)} unit terjual",
            Kpi2Title = "Total HPP",
            Kpi2Value = Rp(totalHpp),
            Kpi2Sub = "Harga pokok penjualan",
            Kpi3Title = "Laba Kotor",
            Kpi3Value = Rp(totalLaba),
            Kpi3Sub = $"Margin {Pct(margin)}",
            Kpi4Title = "Kelompok Aktif",
            Kpi4Value = Num(summary.Items.Count),
            Kpi4Sub = top is not null ? $"Top: {top.NamaKelompok}" : "-",
            Footnote = footnote
        };
        return new ReportDataset(rows, meta);
    }

    public async Task<ReportDataset> GetSalesmanCommissionDatasetAsync(DateTime? from, DateTime? to)
    {
        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 29);
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var empMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_KARYAWAN) AS KODE, TRIM(NAMA_KARYAWAN) AS NAMA FROM KARYAWAN"))
        {
            string k = Convert.ToString(e.KODE)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(k)) empMap[k] = Convert.ToString(e.NAMA)?.Trim() ?? k;
        }

        var raw = (await conn.QueryAsync<dynamic>("""
            SELECT TRIM(COALESCE(KODE_KARYAWAN, '')) AS KODE_KARYAWAN,
                   COUNT(*) AS JML_KOMISI,
                   COALESCE(SUM(JML), 0) AS TOTAL_KOMISI
            FROM POIN
            WHERE TGL_TRANS >= @From AND TGL_TRANS < @ToNext
            GROUP BY TRIM(COALESCE(KODE_KARYAWAN, ''))
            ORDER BY TOTAL_KOMISI DESC
            """, new { From = dFrom, ToNext = dToNext })).ToList();

        decimal totalKomisi = raw.Sum(r => Convert.ToDecimal(r.TOTAL_KOMISI));
        int totalTx = raw.Sum(r => Convert.ToInt32(r.JML_KOMISI));
        decimal avgKomisi = raw.Count > 0 ? totalKomisi / raw.Count : 0m;

        var rows = raw.Select(r =>
        {
            string kode = Convert.ToString(r.KODE_KARYAWAN)?.Trim() ?? string.Empty;
            string nama = !string.IsNullOrEmpty(kode) && empMap.TryGetValue(kode, out var nm) ? nm : (string.IsNullOrEmpty(kode) ? "Tanpa Salesman" : kode);
            decimal kom = Convert.ToDecimal(r.TOTAL_KOMISI);
            return new Dictionary<string, object?>
            {
                ["KODE_KARYAWAN"] = string.IsNullOrEmpty(kode) ? "-" : kode,
                ["NAMA_KARYAWAN"] = nama,
                ["JML_KOMISI"] = Convert.ToInt32(r.JML_KOMISI),
                ["TOTAL_KOMISI"] = kom,
                ["PORSI"] = totalKomisi > 0 ? Math.Round(kom / totalKomisi * 100m, 1) : 0m
            };
        }).ToList();

        var topRow = rows.FirstOrDefault();
        var footnote = topRow is not null
            ? $"Kesimpulan: Pencapaian komisi tertinggi oleh {topRow["NAMA_KARYAWAN"]} sebesar {Rp(Convert.ToDecimal(topRow["TOTAL_KOMISI"]))} ({topRow["PORSI"]}% dari total)."
            : "Belum ada catatan komisi salesman pada periode ini.";

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Komisi Salesman",
            Subtitle = $"Periode {dFrom:dd MMM yyyy} – {dTo:dd MMM yyyy} · Sumber: Tabel POIN",
            Kpi1Title = "Total Komisi",
            Kpi1Value = Rp(totalKomisi),
            Kpi1Sub = "Akumulasi periode terpilih",
            Kpi2Title = "Jumlah Salesman",
            Kpi2Value = Num(rows.Count),
            Kpi2Sub = "Karyawan penerima komisi",
            Kpi3Title = "Total Transaksi",
            Kpi3Value = Num(totalTx),
            Kpi3Sub = "Entri komisi tercatat",
            Kpi4Title = "Rata-rata / Salesman",
            Kpi4Value = Rp(avgKomisi),
            Kpi4Sub = "Per karyawan aktif",
            Footnote = footnote
        };
        return new ReportDataset(rows, meta);
    }

    public async Task<ReportDataset> GetLoyaltyRedemptionsDatasetAsync(DateTime? from, DateTime? to, string? q = null)
    {
        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 29);
        var qFilter = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var custMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_PELANGGAN) AS KODE, TRIM(NAMA_PELANGGAN) AS NAMA FROM PELANGGAN"))
        {
            string k = Convert.ToString(c.KODE)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(k)) custMap[k] = Convert.ToString(c.NAMA)?.Trim() ?? k;
        }

        var points = (await conn.QueryAsync("SELECT * FROM PELANGGAN_TUKAR_POIN WHERE TGL >= @From AND TGL < @ToNext ORDER BY TGL DESC", new { From = dFrom, ToNext = dToNext })).ToList();
        var vouchers = (await conn.QueryAsync("SELECT * FROM VOUCHER_PAKAI WHERE TGL_PENUKARAN >= @From AND TGL_PENUKARAN < @ToNext ORDER BY TGL_PENUKARAN DESC", new { From = dFrom, ToNext = dToNext })).ToList();
        var gifts = (await conn.QueryAsync("SELECT * FROM PELANGGAN_HADIAH WHERE TGL >= @From AND TGL < @ToNext ORDER BY TGL DESC", new { From = dFrom, ToNext = dToNext })).ToList();

        var combined = new List<(DateTime Tgl, string Jenis, string NoTrans, string Pelanggan, string Ket, decimal Poin, decimal Nilai)>();

        string ResolveCust(string kode) => !string.IsNullOrEmpty(kode) && custMap.TryGetValue(kode, out var nm) ? $"{nm} ({kode})" : (string.IsNullOrEmpty(kode) ? "Umum" : kode);

        foreach (var p in points)
        {
            var tgl = ReadDynDate(p, "TGL") ?? dFrom;
            var kd = ReadDynStr(p, "KODE_PELANGGAN");
            combined.Add((tgl, "Tukar Poin", ReadDynStr(p, "NOTRANS"), ResolveCust(kd), ReadDynStr(p, "KETERANGAN"), ReadDynDec(p, "TOTAL_POIN"), ReadDynDec(p, "TOTAL_NILAI")));
        }
        foreach (var v in vouchers)
        {
            var tgl = ReadDynDate(v, "TGL_PENUKARAN", "TGL") ?? dFrom;
            var kd = ReadDynStr(v, "KODE_PELANGGAN");
            combined.Add((tgl, "Voucher", ReadDynStr(v, "NOTRANS"), ResolveCust(kd), ReadDynStr(v, "KODE_VOUCHER", "KETERANGAN"), 0m, ReadDynDec(v, "NILAI", "NOMINAL")));
        }
        foreach (var g in gifts)
        {
            var tgl = ReadDynDate(g, "TGL") ?? dFrom;
            var kd = ReadDynStr(g, "KODE_PELANGGAN");
            combined.Add((tgl, "Hadiah", ReadDynStr(g, "NOTRANS"), ResolveCust(kd), ReadDynStr(g, "KETERANGAN", "NAMA_HADIAH"), ReadDynDec(g, "POIN", "TOTAL_POIN"), ReadDynDec(g, "TOTAL", "TOTAL_NILAI")));
        }

        var filtered = combined
            .Where(x => qFilter is null
                || x.NoTrans.Contains(qFilter, StringComparison.OrdinalIgnoreCase)
                || x.Pelanggan.Contains(qFilter, StringComparison.OrdinalIgnoreCase)
                || x.Ket.Contains(qFilter, StringComparison.OrdinalIgnoreCase)
                || x.Jenis.Contains(qFilter, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Tgl)
            .ToList();

        decimal totalNilai = filtered.Sum(x => x.Nilai);
        decimal totalPoin = filtered.Sum(x => x.Poin);
        int cntPoin = filtered.Count(x => x.Jenis == "Tukar Poin");
        int cntVoucher = filtered.Count(x => x.Jenis == "Voucher");
        int cntHadiah = filtered.Count(x => x.Jenis == "Hadiah");

        var rows = filtered.Select(x => new Dictionary<string, object?>
        {
            ["TGL"] = x.Tgl.ToString("yyyy-MM-dd"),
            ["JENIS"] = x.Jenis,
            ["NOTRANS"] = string.IsNullOrEmpty(x.NoTrans) ? "-" : x.NoTrans,
            ["PELANGGAN"] = x.Pelanggan,
            ["KETERANGAN"] = string.IsNullOrEmpty(x.Ket) ? "-" : x.Ket,
            ["POIN"] = x.Poin,
            ["NILAI"] = x.Nilai
        }).ToList();

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Penukaran Poin, Voucher & Hadiah",
            Subtitle = $"Periode {dFrom:dd MMM yyyy} – {dTo:dd MMM yyyy}" + (qFilter is not null ? $" · Filter: \"{qFilter}\"" : ""),
            Kpi1Title = "Total Penukaran",
            Kpi1Value = Num(rows.Count),
            Kpi1Sub = $"{cntPoin} poin · {cntVoucher} voucher · {cntHadiah} hadiah",
            Kpi2Title = "Total Poin Ditukar",
            Kpi2Value = Num(totalPoin),
            Kpi2Sub = "Akumulasi poin member",
            Kpi3Title = "Voucher Digunakan",
            Kpi3Value = Num(cntVoucher),
            Kpi3Sub = "Transaksi voucher",
            Kpi4Title = "Total Nilai Benefit",
            Kpi4Value = Rp(totalNilai),
            Kpi4Sub = "Nilai rupiah penukaran",
            Footnote = $"Kesimpulan: Terdapat {Num(rows.Count)} transaksi loyalitas ({cntPoin} tukar poin, {cntVoucher} voucher, {cntHadiah} hadiah) dengan total nilai {Rp(totalNilai)}."
        };
        return new ReportDataset(rows, meta);
    }

    public async Task<ReportDataset> GetItemHistoryDatasetAsync(DateTime? from, DateTime? to, string? q = null, int limit = 200)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        limit = Math.Clamp(limit, 1, 500);
        var qFilter = string.IsNullOrWhiteSpace(q) || q.Equals("ALL", StringComparison.OrdinalIgnoreCase) ? null : q.Trim();

        var itemMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_BARANG) AS KODE, TRIM(NAMA_BARANG) AS NAMA FROM BARANG"))
        {
            string k = Convert.ToString(b.KODE)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(k)) itemMap[k] = Convert.ToString(b.NAMA)?.Trim() ?? k;
        }

        var raw = (await conn.QueryAsync($"SELECT FIRST {limit} * FROM KARTU_STOK ORDER BY TID DESC")).ToList();
        var filtered = new List<Dictionary<string, object?>>();
        decimal totMasuk = 0m, totKeluar = 0m;
        var skuSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var r in raw)
        {
            string kode = ReadDynStr(r, "KODE_BARANG");
            string nama = !string.IsNullOrEmpty(kode) && itemMap.TryGetValue(kode, out var nm) ? nm : ReadDynStr(r, "NAMA_BARANG");
            if (string.IsNullOrEmpty(nama)) nama = kode;
            string notrans = ReadDynStr(r, "NOTRANS");
            string ket = ReadDynStr(r, "KETERANGAN", "JENIS", "SUMBER");
            var tgl = ReadDynDate(r, "TGL_TRANS", "TGL");

            if (from.HasValue && tgl.HasValue && tgl.Value.Date < from.Value.Date) continue;
            if (to.HasValue && tgl.HasValue && tgl.Value.Date > to.Value.Date) continue;
            if (qFilter is not null)
            {
                bool hit = kode.Contains(qFilter, StringComparison.OrdinalIgnoreCase)
                    || nama.Contains(qFilter, StringComparison.OrdinalIgnoreCase)
                    || notrans.Contains(qFilter, StringComparison.OrdinalIgnoreCase)
                    || ket.Contains(qFilter, StringComparison.OrdinalIgnoreCase);
                if (!hit) continue;
            }

            decimal masuk = ReadDynDec(r, "MASUK");
            decimal keluar = ReadDynDec(r, "KELUAR");
            decimal saldo = ReadDynDec(r, "STOK_AKHIR", "SALDO");
            totMasuk += masuk;
            totKeluar += keluar;
            if (!string.IsNullOrEmpty(kode)) skuSet.Add(kode);

            filtered.Add(new Dictionary<string, object?>
            {
                ["TGL_TRANS"] = tgl?.ToString("yyyy-MM-dd") ?? "-",
                ["NOTRANS"] = string.IsNullOrEmpty(notrans) ? "-" : notrans,
                ["KODE_BARANG"] = kode,
                ["NAMA_BARANG"] = nama,
                ["KETERANGAN"] = string.IsNullOrEmpty(ket) ? "-" : ket,
                ["MASUK"] = masuk,
                ["KELUAR"] = keluar,
                ["STOK_AKHIR"] = saldo
            });
        }

        decimal net = totMasuk - totKeluar;
        var meta = new ReportSummaryMeta
        {
            Total = filtered.Count,
            Displayed = filtered.Count,
            ReportTitle = "Histori Transaksi Barang (Kartu Stok)",
            Subtitle = (qFilter is not null ? $"Filter: \"{qFilter}\" · " : "Semua Barang · ") + $"{Num(filtered.Count)} mutasi terbaru",
            Kpi1Title = "Total Mutasi",
            Kpi1Value = Num(filtered.Count),
            Kpi1Sub = $"{Num(skuSet.Count)} SKU terlibat",
            Kpi2Title = "Total Masuk",
            Kpi2Value = Num(totMasuk),
            Kpi2Sub = "Unit masuk gudang",
            Kpi3Title = "Total Keluar",
            Kpi3Value = Num(totKeluar),
            Kpi3Sub = "Unit keluar / terjual",
            Kpi4Title = "Selisih Bersih",
            Kpi4Value = (net >= 0 ? "+" : "") + Num(net),
            Kpi4Sub = "Masuk dikurangi keluar",
            Footnote = $"Kesimpulan: Dari {Num(filtered.Count)} mutasi kartu stok, tercatat {Num(totMasuk)} unit masuk dan {Num(totKeluar)} unit keluar (net {(net >= 0 ? "+" : "")}{Num(net)} unit)."
        };
        return new ReportDataset(filtered, meta);
    }

    public async Task<ReportDataset> GetServiceOrdersDatasetAsync(DateTime? from, DateTime? to, string? q = null)
    {
        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 29);
        var qFilter = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var raw = (await conn.QueryAsync("""
            SELECT * FROM TRANS_SERVICE
            WHERE TGL_TERIMA >= @From AND TGL_TERIMA < @ToNext
            ORDER BY TGL_TERIMA DESC, TID DESC
            """, new { From = dFrom, ToNext = dToNext })).ToList();

        var rows = new List<Dictionary<string, object?>>();
        decimal totalBiaya = 0m, totalBayar = 0m;
        int selesaiCnt = 0;

        foreach (var r in raw)
        {
            string notrans = ReadDynStr(r, "NOTRANS");
            string pel = ReadDynStr(r, "NAMA_PELANGGAN", "KODE_PELANGGAN");
            if (string.IsNullOrEmpty(pel)) pel = "Pelanggan Umum";
            string perangkat = ReadDynStr(r, "NAMA_BARANG", "PERANGKAT", "KELUHAN", "KETERANGAN");
            if (string.IsNullOrEmpty(perangkat)) perangkat = "-";
            string status = ReadDynStr(r, "STATUS");
            if (string.IsNullOrEmpty(status)) status = "Proses";

            if (qFilter is not null)
            {
                bool hit = notrans.Contains(qFilter, StringComparison.OrdinalIgnoreCase)
                    || pel.Contains(qFilter, StringComparison.OrdinalIgnoreCase)
                    || perangkat.Contains(qFilter, StringComparison.OrdinalIgnoreCase)
                    || status.Contains(qFilter, StringComparison.OrdinalIgnoreCase);
                if (!hit) continue;
            }

            decimal biaya = ReadDynDec(r, "TOTAL", "TOTAL_BIAYA", "JMLBAYAR");
            decimal bayar = ReadDynDec(r, "JMLBAYAR", "BAYAR", "DP");
            if (biaya <= 0 && bayar > 0) biaya = bayar;
            totalBiaya += biaya;
            totalBayar += bayar;
            if (status.Contains("SELESAI", StringComparison.OrdinalIgnoreCase) || status.Contains("AMBIL", StringComparison.OrdinalIgnoreCase))
                selesaiCnt++;

            var tgl = ReadDynDate(r, "TGL_TERIMA");
            rows.Add(new Dictionary<string, object?>
            {
                ["TGL_TERIMA"] = tgl?.ToString("yyyy-MM-dd") ?? "-",
                ["NOTRANS"] = notrans,
                ["PELANGGAN"] = pel,
                ["PERANGKAT"] = perangkat,
                ["STATUS"] = status,
                ["TOTAL_BIAYA"] = biaya
            });
        }

        decimal sisa = Math.Max(0m, totalBiaya - totalBayar);
        decimal pctSelesai = rows.Count > 0 ? Math.Round((decimal)selesaiCnt / rows.Count * 100m, 1) : 0m;

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Laporan Jasa / Service",
            Subtitle = $"Periode {dFrom:dd MMM yyyy} – {dTo:dd MMM yyyy}" + (qFilter is not null ? $" · Filter: \"{qFilter}\"" : ""),
            Kpi1Title = "Total Order Service",
            Kpi1Value = Num(rows.Count),
            Kpi1Sub = $"{Num(selesaiCnt)} selesai ({Pct(pctSelesai)})",
            Kpi2Title = "Total Nilai Jasa",
            Kpi2Value = Rp(totalBiaya),
            Kpi2Sub = "Akumulasi tagihan service",
            Kpi3Title = "Sudah Dibayar",
            Kpi3Value = Rp(totalBayar),
            Kpi3Sub = "DP & pelunasan diterima",
            Kpi4Title = "Sisa Tagihan",
            Kpi4Value = Rp(sisa),
            Kpi4Sub = "Belum lunas / proses",
            Footnote = $"Kesimpulan: {Num(selesaiCnt)} dari {Num(rows.Count)} order service telah selesai ({Pct(pctSelesai)}) dengan sisa tagihan belum lunas sebesar {Rp(sisa)}."
        };
        return new ReportDataset(rows, meta);
    }

    public async Task<ReportDataset> GetExpiringDatasetAsync(int days = 30, string? divisi = null, string? kelompok = null, string? q = null)
    {
        days = Math.Clamp(days, 1, 365);
        var qFilter = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var master = await LoadMasterLookupsAsync(conn);
        var cutoff = DateTime.Today.AddDays(days);
        var raw = (await conn.QueryAsync<dynamic>("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG,
                   TRIM(NAMA_BARANG) AS NAMA_BARANG,
                   COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR,
                   COALESCE(HRG_BELI, 0) AS HRG_BELI,
                   "EXP" AS EXP_DATE
            FROM BARANG
            WHERE COALESCE(AKTIF, 1) = 1 AND "EXP" IS NOT NULL AND "EXP" <= @Cutoff
            ORDER BY "EXP" ASC
            """, new { Cutoff = cutoff })).ToList();

        var rows = new List<Dictionary<string, object?>>();
        int alreadyExpired = 0, soonExpired = 0;
        decimal totalStok = 0m, totalRisiko = 0m;

        foreach (var r in raw)
        {
            if (r.EXP_DATE is null || r.EXP_DATE is DBNull) continue;
            string kode = Convert.ToString(r.KODE_BARANG)?.Trim() ?? string.Empty;
            string nama = Convert.ToString(r.KODE_BARANG) is not null ? (Convert.ToString(r.NAMA_BARANG)?.Trim() ?? kode) : kode;

            if (master.BarangMap.TryGetValue(kode, out var bm))
            {
                if (!MasterLookupCache.MatchesDivisi(bm.DivisiKode, divisi)) continue;
                if (!MasterLookupCache.MatchesKelompok(bm.KelompokKode, kelompok)) continue;
            }
            if (qFilter is not null && !kode.Contains(qFilter, StringComparison.OrdinalIgnoreCase) && !nama.Contains(qFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            DateTime expDate = Convert.ToDateTime(r.EXP_DATE);
            int sisaHari = (expDate.Date - DateTime.Today).Days;
            decimal stok = Convert.ToDecimal(r.STOK_AKHIR);
            decimal hrgBeli = Convert.ToDecimal(r.HRG_BELI);
            decimal nilaiRisiko = Math.Max(0m, stok) * hrgBeli;

            if (sisaHari < 0) alreadyExpired++; else soonExpired++;
            totalStok += stok;
            totalRisiko += nilaiRisiko;

            rows.Add(new Dictionary<string, object?>
            {
                ["KODE_BARANG"] = kode,
                ["NAMA_BARANG"] = nama,
                ["TGL_EXP"] = expDate.ToString("yyyy-MM-dd"),
                ["SISA_HARI"] = sisaHari < 0 ? $"Lewat {Math.Abs(sisaHari)} hr" : $"{sisaHari} hr",
                ["STOK_AKHIR"] = stok,
                ["NILAI_RISIKO"] = nilaiRisiko
            });
        }

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = $"Barang Akan Expired (<= {days} Hari)",
            Subtitle = $"{BuildScopeLabel(master, divisi, kelompok)} · Batas kedaluwarsa {cutoff:dd MMM yyyy}",
            Kpi1Title = "Total SKU Terdampak",
            Kpi1Value = Num(rows.Count),
            Kpi1Sub = $"{Num(totalStok)} unit fisik",
            Kpi2Title = "Sudah Expired",
            Kpi2Value = Num(alreadyExpired),
            Kpi2Sub = "Segera tarik dari rak",
            Kpi3Title = "Mendekati Expired",
            Kpi3Value = Num(soonExpired),
            Kpi3Sub = $"Dalam {days} hari ke depan",
            Kpi4Title = "Nilai Modal Berisiko",
            Kpi4Value = Rp(totalRisiko),
            Kpi4Sub = "Stok × Harga Beli",
            Footnote = $"Kesimpulan: Terdapat {Num(alreadyExpired)} SKU sudah kedaluwarsa dan {Num(soonExpired)} SKU akan kedaluwarsa dalam {days} hari, dengan total potensi risiko modal {Rp(totalRisiko)}."
        };
        return new ReportDataset(rows, meta);
    }

    public async Task<ReportDataset> GetForecastDatasetAsync(int lookbackDays = 30, int leadTimeDays = 7, string? divisi = null, string? kelompok = null, string? q = null)
    {
        lookbackDays = Math.Clamp(lookbackDays, 1, 365);
        var qFilter = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var since = DateTime.Today.AddDays(-lookbackDays);
        var master = await LoadMasterLookupsAsync(conn);

        var soldRows = await conn.QueryAsync<dynamic>("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG,
                   COALESCE(SUM(QTY), 0) AS TOTAL_QTY
            FROM TRANS_JUAL_DETIL
            WHERE TGL_JUAL >= @Since AND COALESCE(TJUAL, 1) = 1
            GROUP BY 1
            """, new { Since = since });

        var soldMap = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var sr in soldRows)
        {
            string k = Convert.ToString(sr.KODE_BARANG)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(k)) soldMap[k] = Convert.ToDecimal(sr.TOTAL_QTY);
        }

        var items = new List<(string Kode, string Nama, decimal Stok, decimal Min, decimal AvgDaily, decimal? EstDays, decimal SaranOrder, decimal EstBiaya)>();
        foreach (var b in master.ActiveItems(divisi, kelompok))
        {
            if (qFilter is not null && !b.Kode.Contains(qFilter, StringComparison.OrdinalIgnoreCase) && !b.Nama.Contains(qFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            soldMap.TryGetValue(b.Kode, out decimal soldQty);
            decimal avgDaily = Math.Round(soldQty / lookbackDays, 2);
            decimal? estDaysLeft = avgDaily > 0 ? Math.Round(b.StokAkhir / avgDaily, 1) : null;
            decimal targetStock = b.StokMaks > 0 ? b.StokMaks : Math.Max(b.StokMin * 2, avgDaily * (leadTimeDays + 14));
            decimal saranOrder = (b.StokAkhir <= b.StokMin || (estDaysLeft.HasValue && estDaysLeft.Value <= leadTimeDays))
                ? Math.Max(0, Math.Ceiling(targetStock - b.StokAkhir))
                : 0m;

            if (saranOrder > 0 || soldQty > 0 || b.StokAkhir <= b.StokMin)
                items.Add((b.Kode, b.Nama, b.StokAkhir, b.StokMin, avgDaily, estDaysLeft, saranOrder, saranOrder * b.HrgBeli));
        }

        var ordered = items
            .OrderByDescending(x => x.SaranOrder > 0)
            .ThenBy(x => x.EstDays ?? 9999m)
            .ThenByDescending(x => x.SaranOrder)
            .ToList();

        int needReorder = ordered.Count(x => x.SaranOrder > 0);
        decimal totSaran = ordered.Sum(x => x.SaranOrder);
        decimal totBiaya = ordered.Sum(x => x.EstBiaya);
        decimal totStok = ordered.Sum(x => x.Stok);

        var rows = ordered.Select(x => new Dictionary<string, object?>
        {
            ["KODE_BARANG"] = x.Kode,
            ["NAMA_BARANG"] = x.Nama,
            ["STOK_AKHIR"] = x.Stok,
            ["STOK_MIN"] = x.Min,
            ["AVG_DAILY_SALES"] = x.AvgDaily,
            ["EST_HARI_HABIS"] = x.EstDays.HasValue ? $"{x.EstDays.Value.ToString("N1", IdCulture)} hr" : "-",
            ["SUGGESTED_ORDER_QTY"] = x.SaranOrder,
            ["EST_BIAYA"] = x.EstBiaya
        }).ToList();

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Forecast & Reorder Stok",
            Subtitle = $"{BuildScopeLabel(master, divisi, kelompok)} · Analisis {lookbackDays} hari terakhir (Lead Time {leadTimeDays} hari)",
            Kpi1Title = "Item Dianalisis",
            Kpi1Value = Num(ordered.Count),
            Kpi1Sub = "SKU aktif bergerak/kritis",
            Kpi2Title = "Perlu Reorder Segera",
            Kpi2Value = Num(needReorder),
            Kpi2Sub = "Stok <= Min atau habis <= 7 hr",
            Kpi3Title = "Total Saran Order",
            Kpi3Value = Num(totSaran),
            Kpi3Sub = "Total unit disarankan",
            Kpi4Title = "Est. Biaya Order",
            Kpi4Value = Rp(totBiaya),
            Kpi4Sub = "Berdasarkan Harga Beli terakhir",
            Footnote = $"Kesimpulan: Sebanyak {Num(needReorder)} SKU perlu segera di-reorder dengan total {Num(totSaran)} unit (estimasi anggaran belanja {Rp(totBiaya)})."
        };
        return new ReportDataset(rows, meta);
    }

    public async Task<ReportDataset> GetConsignmentSalesDatasetAsync(DateTime? from = null, DateTime? to = null, string? supplier = null, string? q = null)
    {
        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 29);
        var qFilter = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        var supFilter = string.IsNullOrWhiteSpace(supplier) ? null : supplier.Trim();

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        string sqlSup = supFilter is not null ? " AND UPPER(TRIM(COALESCE(b.PEMASOK, ''))) = UPPER(@Sup)" : string.Empty;
        var items = (await conn.QueryAsync<dynamic>($"""
            SELECT TRIM(b.KODE_BARANG) AS KODE_BARANG,
                   TRIM(b.NAMA_BARANG) AS NAMA_BARANG,
                   TRIM(COALESCE(b.PEMASOK, '')) AS KODE_PEMASOK,
                   TRIM(COALESCE(p.NAMA_PEMASOK, '')) AS NAMA_PEMASOK,
                   COALESCE(b.STOK_AKHIR, 0) AS STOK_AKHIR,
                   COALESCE(b.HRG_BELI, 0) AS HRG_BELI,
                   COALESCE(b.HRG_JUAL, 0) AS HRG_JUAL
            FROM BARANG b
            LEFT JOIN PEMASOK p ON TRIM(p.KODE_PEMASOK) = TRIM(b.PEMASOK)
            WHERE COALESCE(b.KONSINYASI, 0) = 1{sqlSup}
            ORDER BY p.NAMA_PEMASOK, b.NAMA_BARANG
            """, new { Sup = supFilter })).ToList();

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

        string paidSupFilter = supFilter is not null ? " AND UPPER(TRIM(COALESCE(NOINVOICE, ''))) = UPPER(@Sup)" : string.Empty;
        var totalPaid = await conn.ExecuteScalarAsync<decimal>($"""
            SELECT COALESCE(SUM(COALESCE(KAS_KELUAR, 0)), 0)
            FROM PETTY_CASH
            WHERE UPPER(TRIM(COALESCE(JENIS_BIAYA, ''))) = 'KONSINYASI'
              AND TGL >= @From AND TGL < @ToNext{paidSupFilter}
            """, new { From = dFrom, ToNext = dToNext, Sup = supFilter });

        var rows = new List<Dictionary<string, object?>>();
        decimal totQty = 0m, totOmzet = 0m, totHak = 0m;
        foreach (var it in items)
        {
            string kd = Convert.ToString(it.KODE_BARANG)?.Trim() ?? string.Empty;
            string nm = Convert.ToString(it.NAMA_BARANG)?.Trim() ?? kd;
            string kp = Convert.ToString(it.KODE_PEMASOK)?.Trim() ?? string.Empty;
            string np = Convert.ToString(it.NAMA_PEMASOK)?.Trim() ?? kp;
            if (qFilter is not null &&
                !kd.Contains(qFilter, StringComparison.OrdinalIgnoreCase) &&
                !nm.Contains(qFilter, StringComparison.OrdinalIgnoreCase) &&
                !np.Contains(qFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            decimal stok = Convert.ToDecimal(it.STOK_AKHIR);
            decimal hrgBeli = Convert.ToDecimal(it.HRG_BELI);
            soldMap.TryGetValue(kd, out var sold);
            decimal hak = Math.Max(0m, sold.Qty) * hrgBeli;

            totQty += sold.Qty;
            totOmzet += sold.Nilai;
            totHak += hak;

            rows.Add(new Dictionary<string, object?>
            {
                ["KODE_BARANG"] = kd,
                ["NAMA_BARANG"] = nm,
                ["KODE_PEMASOK"] = kp,
                ["NAMA_PEMASOK"] = string.IsNullOrWhiteSpace(np) ? "-" : np,
                ["STOK_AKHIR"] = stok,
                ["QTY_TERJUAL"] = sold.Qty,
                ["NILAI_TERJUAL"] = sold.Nilai,
                ["HRG_BELI"] = hrgBeli,
                ["HAK_PEMASOK"] = hak
            });
        }

        decimal sisa = Math.Max(0m, totHak - totalPaid);
        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Laporan Penjualan & Settlement Konsinyasi",
            Subtitle = $"{(supFilter is null ? "Semua Pemasok" : $"Pemasok: {supFilter}")} · Periode {FormatRange(dFrom, dTo)}",
            Kpi1Title = "Total Qty Terjual",
            Kpi1Value = Num(totQty),
            Kpi1Sub = $"{Num(rows.Count)} SKU konsinyasi",
            Kpi2Title = "Omzet Konsinyasi",
            Kpi2Value = Rp(totOmzet),
            Kpi2Sub = "Penjualan bersih periode",
            Kpi3Title = "Hak Pemasok (Modal)",
            Kpi3Value = Rp(totHak),
            Kpi3Sub = "Qty terjual × Harga Beli",
            Kpi4Title = "Sudah Dibayar / Sisa",
            Kpi4Value = Rp(sisa),
            Kpi4Sub = $"Dibayar: {Rp(totalPaid)}",
            Footnote = $"Kesimpulan: Dari total hak pemasok {Rp(totHak)}, telah dibayarkan {Rp(totalPaid)} melalui Buku Kas (Konsinyasi) sehingga sisa yang belum diselesaikan sebesar {Rp(sisa)}."
        };
        return new ReportDataset(rows, meta);
    }

    public async Task<ReportDataset> GetProfitLossMonthlyReportAsync(
        DateTime? from = null,
        DateTime? to = null,
        string? divisi = null,
        string? kelompok = null)
    {
        var (cutoffDay, _) = GetPeriodConfig();
        var daily = await GetProfitLossReportAsync(from, to, divisi, kelompok);
        var groups = new SortedDictionary<string, (int Tx, int Ret, decimal Omzet, decimal Hpp, decimal Laba)>(StringComparer.Ordinal);
        foreach (var r in daily.Rows)
        {
            string tgl = r.TryGetValue("TGL_TRANS", out var t) ? Convert.ToString(t) ?? "" : "";
            string monthKey;
            if (DateTime.TryParseExact(tgl, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dtExact) ||
                DateTime.TryParse(tgl, CultureInfo.InvariantCulture, DateTimeStyles.None, out dtExact))
            {
                monthKey = FinancialPeriodHelper.ResolveClosingMonthKey(dtExact, cutoffDay);
            }
            else
            {
                monthKey = tgl.Length >= 7 ? tgl[..7] : "Lainnya";
            }
            groups.TryGetValue(monthKey, out var cur);
            int tx = r.TryGetValue("JML_TRANSAKSI", out var txv) && txv is not null ? Convert.ToInt32(txv) : 0;
            int ret = r.TryGetValue("JML_RETUR", out var rtv) && rtv is not null ? Convert.ToInt32(rtv) : 0;
            decimal omz = r.TryGetValue("OMZET_BERSIH", out var ov) && ov is not null ? Convert.ToDecimal(ov) : 0m;
            decimal hpp = r.TryGetValue("TOTAL_HPP", out var hv) && hv is not null ? Convert.ToDecimal(hv) : 0m;
            decimal laba = r.TryGetValue("LABA_KOTOR", out var lv) && lv is not null ? Convert.ToDecimal(lv) : (omz - hpp);
            groups[monthKey] = (cur.Tx + tx, cur.Ret + ret, cur.Omzet + omz, cur.Hpp + hpp, cur.Laba + laba);
        }

        var rows = new List<Dictionary<string, object?>>();
        var chartPoints = new List<ReportChartPointDto>();
        foreach (var kv in groups)
        {
            decimal margin = kv.Value.Omzet > 0 ? Math.Round(kv.Value.Laba / kv.Value.Omzet * 100m, 1) : 0m;
            string label = DateTime.TryParseExact(kv.Key + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var mdt)
                ? FinancialPeriodHelper.FormatClosingMonthLabel(mdt.Year, mdt.Month, cutoffDay)
                : kv.Key;
            rows.Add(new Dictionary<string, object?>
            {
                ["TGL_TRANS"] = label,
                ["MONTH_KEY"] = kv.Key,
                ["JML_TRANSAKSI"] = kv.Value.Tx,
                ["JML_RETUR"] = kv.Value.Ret,
                ["MARGIN_PERSEN"] = margin,
                ["OMZET_BERSIH"] = kv.Value.Omzet,
                ["TOTAL_HPP"] = kv.Value.Hpp,
                ["LABA_KOTOR"] = kv.Value.Laba
            });
            chartPoints.Add(new ReportChartPointDto(label, kv.Value.Omzet, kv.Value.Laba));
        }

        var dm = daily.Meta;
        var cutoffNote = cutoffDay > 1 ? $"Cutoff Tgl {cutoffDay} • {dm.Subtitle}" : dm.Subtitle;
        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Laba / Rugi Bulanan",
            Subtitle = cutoffNote,
            Kpi1Title = dm.Kpi1Title,
            Kpi1Value = dm.Kpi1Value,
            Kpi1Sub = dm.Kpi1Sub,
            Kpi2Title = dm.Kpi2Title,
            Kpi2Value = dm.Kpi2Value,
            Kpi2Sub = dm.Kpi2Sub,
            Kpi3Title = dm.Kpi3Title,
            Kpi3Value = dm.Kpi3Value,
            Kpi3Sub = dm.Kpi3Sub,
            Kpi3Progress = dm.Kpi3Progress,
            ShowKpi3Progress = dm.ShowKpi3Progress,
            Kpi4Title = dm.Kpi4Title,
            Kpi4Value = dm.Kpi4Value,
            Kpi4Sub = dm.Kpi4Sub,
            ChartTitle = "Tren Omzet & Laba Bulanan",
            ChartSubtitle = dm.ChartSubtitle,
            PrimarySeriesLabel = dm.PrimarySeriesLabel,
            SecondarySeriesLabel = dm.SecondarySeriesLabel,
            ShowLineSeries = dm.ShowLineSeries,
            IsCurrencyChart = true,
            ChartPoints = chartPoints,
            BreakdownTitle = dm.BreakdownTitle,
            Breakdowns = dm.Breakdowns,
            CategoryPieTitle = dm.CategoryPieTitle,
            CategoryPie = dm.CategoryPie,
            Footnote = dm.Footnote
        };
        return new ReportDataset(rows, meta);
    }

    public async Task<ReportDataset> GetProfitLossYearlyReportAsync(
        DateTime? from = null,
        DateTime? to = null,
        string? divisi = null,
        string? kelompok = null)
    {
        var (cutoffDay, fiscalStartMonth) = GetPeriodConfig();
        var effectiveFrom = from ?? new DateTime(2015, 1, 1);
        var effectiveTo = to ?? DateTime.Today;
        var daily = await GetProfitLossReportAsync(effectiveFrom, effectiveTo, divisi, kelompok);
        var groups = new SortedDictionary<int, (int Tx, int Ret, decimal Omzet, decimal Hpp, decimal Laba)>();

        foreach (var r in daily.Rows)
        {
            string tgl = r.TryGetValue("TGL_TRANS", out var t) ? Convert.ToString(t) ?? "" : "";
            int fy;
            if (DateTime.TryParseExact(tgl, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dtExact) ||
                DateTime.TryParse(tgl, CultureInfo.InvariantCulture, DateTimeStyles.None, out dtExact))
            {
                fy = FinancialPeriodHelper.ResolveFiscalYear(dtExact, cutoffDay, fiscalStartMonth);
            }
            else if (tgl.Length >= 4 && int.TryParse(tgl[..4], out var parsedYear))
            {
                fy = parsedYear;
            }
            else
            {
                continue;
            }

            groups.TryGetValue(fy, out var cur);
            int tx = r.TryGetValue("JML_TRANSAKSI", out var txv) && txv is not null ? Convert.ToInt32(txv) : 0;
            int ret = r.TryGetValue("JML_RETUR", out var rtv) && rtv is not null ? Convert.ToInt32(rtv) : 0;
            decimal omz = r.TryGetValue("OMZET_BERSIH", out var ov) && ov is not null ? Convert.ToDecimal(ov) : 0m;
            decimal hpp = r.TryGetValue("TOTAL_HPP", out var hv) && hv is not null ? Convert.ToDecimal(hv) : 0m;
            decimal laba = r.TryGetValue("LABA_KOTOR", out var lv) && lv is not null ? Convert.ToDecimal(lv) : (omz - hpp);
            groups[fy] = (cur.Tx + tx, cur.Ret + ret, cur.Omzet + omz, cur.Hpp + hpp, cur.Laba + laba);
        }

        var rows = new List<Dictionary<string, object?>>();
        var chartPoints = new List<ReportChartPointDto>();
        foreach (var kv in groups)
        {
            decimal margin = kv.Value.Omzet > 0 ? Math.Round(kv.Value.Laba / kv.Value.Omzet * 100m, 1) : 0m;
            string label = FinancialPeriodHelper.FormatFiscalYearLabel(kv.Key, fiscalStartMonth);
            rows.Add(new Dictionary<string, object?>
            {
                ["TGL_TRANS"] = label,
                ["YEAR_KEY"] = kv.Key.ToString("D4"),
                ["JML_TRANSAKSI"] = kv.Value.Tx,
                ["JML_RETUR"] = kv.Value.Ret,
                ["MARGIN_PERSEN"] = margin,
                ["OMZET_BERSIH"] = kv.Value.Omzet,
                ["TOTAL_HPP"] = kv.Value.Hpp,
                ["LABA_KOTOR"] = kv.Value.Laba
            });
            chartPoints.Add(new ReportChartPointDto(label, kv.Value.Omzet, kv.Value.Laba));
        }

        var dm = daily.Meta;
        var extraNote = (cutoffDay > 1 || fiscalStartMonth > 1)
            ? $"Cutoff Tgl {cutoffDay} (Awal Tahun Buku: {new DateTime(2026, fiscalStartMonth, 1).ToString("MMM", IdCulture)}) • {dm.Subtitle}"
            : dm.Subtitle;

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Laba / Rugi Tahunan",
            Subtitle = extraNote,
            Kpi1Title = dm.Kpi1Title,
            Kpi1Value = dm.Kpi1Value,
            Kpi1Sub = dm.Kpi1Sub,
            Kpi2Title = dm.Kpi2Title,
            Kpi2Value = dm.Kpi2Value,
            Kpi2Sub = dm.Kpi2Sub,
            Kpi3Title = dm.Kpi3Title,
            Kpi3Value = dm.Kpi3Value,
            Kpi3Sub = dm.Kpi3Sub,
            Kpi3Progress = dm.Kpi3Progress,
            ShowKpi3Progress = dm.ShowKpi3Progress,
            Kpi4Title = dm.Kpi4Title,
            Kpi4Value = dm.Kpi4Value,
            Kpi4Sub = dm.Kpi4Sub,
            ChartTitle = "Tren Omzet & Laba Tahunan",
            ChartSubtitle = dm.ChartSubtitle,
            PrimarySeriesLabel = dm.PrimarySeriesLabel,
            SecondarySeriesLabel = dm.SecondarySeriesLabel,
            ShowLineSeries = dm.ShowLineSeries,
            IsCurrencyChart = true,
            ChartPoints = chartPoints,
            BreakdownTitle = dm.BreakdownTitle,
            Breakdowns = dm.Breakdowns,
            CategoryPieTitle = dm.CategoryPieTitle,
            CategoryPie = dm.CategoryPie,
            Footnote = dm.Footnote
        };
        return new ReportDataset(rows, meta);
    }

    public async Task<ReportDataset> GetSalesTransactionsDatasetAsync(
        DateTime? from = null,
        DateTime? to = null,
        string? q = null)
    {
        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 6);
        var qFilter = string.IsNullOrWhiteSpace(q) ? null : q.Trim().ToUpperInvariant();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var itemCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in await conn.QueryAsync<dynamic>("""
            SELECT TRIM(NOTRANS) AS NOTRANS, COUNT(*) AS CNT
            FROM TRANS_JUAL_DETIL
            WHERE TGL_JUAL >= @From AND TGL_JUAL < @ToNext
            GROUP BY 1
            """, new { From = dFrom, ToNext = dToNext }))
        {
            string nt = Convert.ToString(c.NOTRANS)?.Trim() ?? "";
            if (!string.IsNullOrEmpty(nt)) itemCounts[nt] = Convert.ToInt32(c.CNT);
        }

        var custMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_PELANGGAN) AS KODE, TRIM(NAMA_PELANGGAN) AS NAMA FROM PELANGGAN"))
        {
            string k = Convert.ToString(p.KODE)?.Trim() ?? "";
            if (!string.IsNullOrEmpty(k)) custMap[k] = Convert.ToString(p.NAMA)?.Trim() ?? k;
        }

        var sql = """
            SELECT TRIM(j.NOTRANS) AS NOTRANS,
                   j.TGL_TRANS,
                   TRIM(COALESCE(j.KODE, 'TS')) AS KODE_TRX,
                   TRIM(COALESCE(j.KODE_PELANGGAN, '')) AS KODE_PELANGGAN,
                   TRIM(COALESCE(j.NAMA_PELANGGAN, '')) AS NAMA_PELANGGAN,
                   TRIM(COALESCE(j.CARA_BAYAR, 'Tunai')) AS CARA_BAYAR,
                   COALESCE(j.TOTAL_TRANS, 0) AS TOTAL_TRANS,
                   COALESCE(j.POTONGAN, 0) AS POTONGAN
            FROM TRANS_JUAL j
            WHERE j.TGL_TRANS >= @From AND j.TGL_TRANS < @ToNext
            ORDER BY j.TGL_TRANS DESC, j.NOTRANS DESC
            """;
        var raw = (await conn.QueryAsync<dynamic>(sql, new { From = dFrom, ToNext = dToNext })).ToList();

        var rows = new List<Dictionary<string, object?>>();
        var dailyMap = new SortedDictionary<DateTime, decimal>();
        var payMap = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        decimal totalNet = 0m, totalRetur = 0m, totalDisc = 0m;
        int trxCnt = 0, retCnt = 0;

        foreach (var r in raw)
        {
            string nt = Convert.ToString(r.NOTRANS)?.Trim() ?? "";
            string kt = Convert.ToString(r.KODE_TRX)?.Trim().ToUpperInvariant() ?? "TS";
            bool isRet = kt == "TR" || nt.StartsWith("TR", StringComparison.OrdinalIgnoreCase);
            string kdPel = Convert.ToString(r.KODE_PELANGGAN)?.Trim() ?? "";
            string nmPel = Convert.ToString(r.NAMA_PELANGGAN)?.Trim() ?? "";
            if (string.IsNullOrEmpty(nmPel) && !string.IsNullOrEmpty(kdPel) && custMap.TryGetValue(kdPel, out var mappedPel))
                nmPel = mappedPel;
            if (string.IsNullOrEmpty(nmPel)) nmPel = "Umum (Tunai)";

            string pay = Convert.ToString(r.CARA_BAYAR)?.Trim() ?? "Tunai";
            if (string.IsNullOrEmpty(pay)) pay = "Tunai";

            if (qFilter is not null &&
                !nt.ToUpperInvariant().Contains(qFilter) &&
                !nmPel.ToUpperInvariant().Contains(qFilter) &&
                !pay.ToUpperInvariant().Contains(qFilter))
                continue;

            decimal tot = Convert.ToDecimal(r.TOTAL_TRANS);
            decimal disc = Convert.ToDecimal(r.POTONGAN);
            decimal net = isRet ? -Math.Abs(tot) : tot;
            DateTime dt = r.TGL_TRANS is DateTime dtv ? dtv : dFrom;
            itemCounts.TryGetValue(nt, out int cnt);

            if (isRet) { retCnt++; totalRetur += Math.Abs(tot); }
            else { trxCnt++; totalDisc += disc; }
            totalNet += net;

            dailyMap[dt.Date] = dailyMap.GetValueOrDefault(dt.Date) + net;
            payMap[pay] = payMap.GetValueOrDefault(pay) + net;

            rows.Add(new Dictionary<string, object?>
            {
                ["NOTRANS"] = nt,
                ["TGL_TRANS"] = dt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                ["NAMA_PELANGGAN"] = nmPel,
                ["CARA_BAYAR"] = pay,
                ["JML_ITEM"] = cnt,
                ["TOTAL_TRANS"] = net,
                ["POTONGAN"] = disc,
                ["STATUS"] = isRet ? "Retur" : "Penjualan"
            });
        }

        decimal avg = trxCnt > 0 ? (totalNet + totalRetur) / trxCnt : 0m;
        var chartPoints = dailyMap.Select(kv => new ReportChartPointDto(kv.Key.ToString("dd/MM"), kv.Value, 0m)).ToList();
        decimal payAbsTotal = payMap.Values.Where(v => v > 0).Sum();
        var breakdowns = payMap.OrderByDescending(kv => kv.Value).Take(6).Select(kv =>
        {
            decimal pct = payAbsTotal > 0 ? Math.Round(Math.Max(0m, kv.Value) / payAbsTotal * 100m, 1) : 0m;
            return new ReportBreakdownDto(kv.Key, "Metode bayar", kv.Value, Rp(kv.Value), Pct(pct), (double)pct);
        }).ToList();

        var meta = new ReportSummaryMeta
        {
            Total = rows.Count,
            Displayed = rows.Count,
            ReportTitle = "Detail Transaksi Penjualan",
            Subtitle = $"Periode {FormatRange(dFrom, dTo)} · Klik panah baris untuk rincian barang",
            Kpi1Title = "Penjualan Bersih",
            Kpi1Value = Rp(totalNet),
            Kpi1Sub = "Setelah dikurangi retur",
            Kpi2Title = "Total Transaksi",
            Kpi2Value = Num(trxCnt),
            Kpi2Sub = $"{Num(retCnt)} retur tercatat",
            Kpi3Title = "Rata-rata Nota",
            Kpi3Value = Rp(avg),
            Kpi3Sub = "Per transaksi jual",
            Kpi4Title = "Total Diskon",
            Kpi4Value = Rp(totalDisc),
            Kpi4Sub = "Diskon faktur jual",
            ChartTitle = "Tren Penjualan Bersih Harian",
            PrimarySeriesLabel = "Omzet Bersih",
            ShowLineSeries = false,
            IsCurrencyChart = true,
            ChartPoints = chartPoints,
            BreakdownTitle = "Komposisi Cara Bayar",
            Breakdowns = breakdowns
        };
        return new ReportDataset(rows, meta);
    }

    public async Task<ReportDataset> GetPurchasingAnalyticsDatasetAsync(
        DateTime? from = null,
        DateTime? to = null,
        string? subMode = "transactions",
        string? supplier = null,
        string? q = null)
    {
        var (dFrom, dTo, dToNext) = NormalizeRange(from, to, 29);
        var mode = (subMode ?? "transactions").Trim().ToLowerInvariant();
        var supFilter = string.IsNullOrWhiteSpace(supplier) ? null : supplier.Trim().ToUpperInvariant();
        var qFilter = string.IsNullOrWhiteSpace(q) ? null : q.Trim().ToUpperInvariant();

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var supMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_PEMASOK) AS KODE, TRIM(NAMA_PEMASOK) AS NAMA FROM PEMASOK"))
        {
            string k = Convert.ToString(s.KODE)?.Trim() ?? "";
            if (!string.IsNullOrEmpty(k)) supMap[k] = Convert.ToString(s.NAMA)?.Trim() ?? k;
        }

        var raw = (await conn.QueryAsync<dynamic>("""
            SELECT TRIM(b.NOTRANS) AS NOTRANS,
                   TRIM(COALESCE(b.NOREF, '')) AS NOREF,
                   b.TGL_TRANS,
                   TRIM(COALESCE(b.KODE, '')) AS KODE_TRX,
                   TRIM(COALESCE(b.KODE_PEMASOK, '')) AS KODE_PEMASOK,
                   TRIM(COALESCE(b.NAMA_PEMASOK, '')) AS NAMA_PEMASOK,
                   TRIM(COALESCE(b.CARA_BAYAR, 'Tunai')) AS CARA_BAYAR,
                   COALESCE(b.STATUS_TERBAYAR, 1) AS STATUS_TERBAYAR,
                   (SELECT COUNT(*) FROM TRANS_BELI_DETIL d WHERE d.NOTRANS = b.NOTRANS) AS JML_ITEM,
                   CASE
                       WHEN COALESCE(b.JML_BAYAR, 0) > 0 THEN COALESCE(b.JML_BAYAR, 0)
                       ELSE COALESCE((
                           SELECT SUM(COALESCE(d.SUBTOTAL, COALESCE(d.QTY, 0) * COALESCE(d.HRG_BELI, 0)))
                           FROM TRANS_BELI_DETIL d
                           WHERE d.NOTRANS = b.NOTRANS
                       ), 0) - COALESCE(b.POTONGAN, 0) + COALESCE(b.BIAYA_LAIN, 0)
                   END AS TOTAL_TRANS
            FROM TRANS_BELI b
            WHERE b.TGL_TRANS >= @From AND b.TGL_TRANS < @ToNext
            ORDER BY b.TGL_TRANS DESC, b.NOTRANS DESC
            """, new { From = dFrom, ToNext = dToNext })).ToList();

        decimal totalBelanja = 0m, totalRetur = 0m, totalHutang = 0m;
        int cntBeli = 0, cntRetur = 0;
        var dailyMap = new SortedDictionary<DateTime, decimal>();
        var bySup = new Dictionary<string, (string Nama, int Tx, decimal Total, decimal Hutang)>(StringComparer.OrdinalIgnoreCase);
        var txRows = new List<Dictionary<string, object?>>();
        var retRows = new List<Dictionary<string, object?>>();

        foreach (var r in raw)
        {
            string nt = Convert.ToString(r.NOTRANS)?.Trim() ?? "";
            string noref = Convert.ToString(r.NOREF)?.Trim() ?? "";
            string kt = Convert.ToString(r.KODE_TRX)?.Trim().ToUpperInvariant() ?? "";
            bool isRet = kt == "PR" || nt.StartsWith("PR", StringComparison.OrdinalIgnoreCase) || nt.StartsWith("RB", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(noref);

            string kdSup = Convert.ToString(r.KODE_PEMASOK)?.Trim() ?? "";
            string nmSup = Convert.ToString(r.NAMA_PEMASOK)?.Trim() ?? "";
            if (string.IsNullOrEmpty(nmSup) && !string.IsNullOrEmpty(kdSup) && supMap.TryGetValue(kdSup, out var mapped))
                nmSup = mapped;
            if (string.IsNullOrEmpty(nmSup)) nmSup = string.IsNullOrEmpty(kdSup) ? "Pemasok Umum" : kdSup;

            if (supFilter is not null && !kdSup.Equals(supFilter, StringComparison.OrdinalIgnoreCase)) continue;
            if (qFilter is not null &&
                !nt.ToUpperInvariant().Contains(qFilter) &&
                !nmSup.ToUpperInvariant().Contains(qFilter) &&
                !noref.ToUpperInvariant().Contains(qFilter))
                continue;

            decimal tot = Convert.ToDecimal(r.TOTAL_TRANS);
            string pay = Convert.ToString(r.CARA_BAYAR)?.Trim() ?? "Tunai";
            int statusTerbayar = Convert.ToInt32(r.STATUS_TERBAYAR);
            decimal sisa = (!isRet && statusTerbayar == 0) ? tot : 0m;
            DateTime dt = r.TGL_TRANS is DateTime dtv ? dtv : dFrom;
            int cnt = Convert.ToInt32(r.JML_ITEM);

            if (isRet)
            {
                cntRetur++;
                totalRetur += Math.Abs(tot);
                retRows.Add(new Dictionary<string, object?>
                {
                    ["NOTRANS"] = nt,
                    ["NOREF"] = string.IsNullOrEmpty(noref) ? "-" : noref,
                    ["TGL_TRANS"] = dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["NAMA_PEMASOK"] = nmSup,
                    ["JML_ITEM"] = cnt,
                    ["TOTAL_TRANS"] = tot,
                    ["STATUS"] = "Retur"
                });
            }
            else
            {
                cntBeli++;
                totalBelanja += tot;
                totalHutang += sisa;
                dailyMap[dt.Date] = dailyMap.GetValueOrDefault(dt.Date) + tot;

                string supKey = string.IsNullOrEmpty(kdSup) ? nmSup : kdSup;
                bySup.TryGetValue(supKey, out var sc);
                bySup[supKey] = (nmSup, sc.Tx + 1, sc.Total + tot, sc.Hutang + sisa);

                txRows.Add(new Dictionary<string, object?>
                {
                    ["NOTRANS"] = nt,
                    ["TGL_TRANS"] = dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["KODE_PEMASOK"] = kdSup,
                    ["NAMA_PEMASOK"] = nmSup,
                    ["CARA_BAYAR"] = pay,
                    ["JML_ITEM"] = cnt,
                    ["TOTAL_TRANS"] = tot,
                    ["SISA_HUTANG"] = sisa,
                    ["STATUS"] = sisa > 0 ? "Hutang" : "Lunas"
                });
            }
        }

        var supRows = bySup
            .OrderByDescending(kv => kv.Value.Total)
            .Select(kv => new Dictionary<string, object?>
            {
                ["KODE_PEMASOK"] = kv.Key,
                ["NAMA_PEMASOK"] = kv.Value.Nama,
                ["JML_TRANS"] = kv.Value.Tx,
                ["TOTAL_BELANJA"] = kv.Value.Total,
                ["TOTAL_HUTANG"] = kv.Value.Hutang,
                ["PORSI_PERSEN"] = totalBelanja > 0 ? Math.Round(kv.Value.Total / totalBelanja * 100m, 1) : 0m
            }).ToList();

        var breakdowns = supRows.Take(6).Select(sr =>
        {
            decimal totVal = Convert.ToDecimal(sr["TOTAL_BELANJA"]);
            decimal pct = Convert.ToDecimal(sr["PORSI_PERSEN"]);
            return new ReportBreakdownDto(
                Convert.ToString(sr["NAMA_PEMASOK"]) ?? "-",
                $"{sr["JML_TRANS"]} transaksi",
                totVal,
                Rp(totVal),
                Pct(pct),
                (double)pct);
        }).ToList();

        var chartPoints = dailyMap.Select(kv => new ReportChartPointDto(kv.Key.ToString("dd/MM"), kv.Value, 0m)).ToList();

        var resultRows = mode switch
        {
            "by-supplier" or "supplier" => supRows,
            "returns" or "retur" => retRows,
            _ => txRows
        };

        string title = mode switch
        {
            "by-supplier" or "supplier" => "Belanja per Pemasok",
            "returns" or "retur" => "Laporan Retur Pembelian",
            _ => "Transaksi Pembelian & Belanja"
        };

        var meta = new ReportSummaryMeta
        {
            Total = resultRows.Count,
            Displayed = resultRows.Count,
            ReportTitle = title,
            Subtitle = $"Periode {FormatRange(dFrom, dTo)} · {Num(bySup.Count)} pemasok",
            Kpi1Title = "Total Belanja",
            Kpi1Value = Rp(totalBelanja),
            Kpi1Sub = $"{Num(cntBeli)} transaksi pembelian",
            Kpi2Title = "Belanja Bersih",
            Kpi2Value = Rp(totalBelanja - totalRetur),
            Kpi2Sub = "Setelah dikurangi retur",
            Kpi3Title = "Retur Pembelian",
            Kpi3Value = Rp(totalRetur),
            Kpi3Sub = $"{Num(cntRetur)} nota retur",
            Kpi4Title = "Sisa Hutang Periode",
            Kpi4Value = Rp(totalHutang),
            Kpi4Sub = "Pembelian kredit belum lunas",
            ChartTitle = "Tren Belanja Harian",
            PrimarySeriesLabel = "Total Belanja",
            ShowLineSeries = false,
            IsCurrencyChart = true,
            ChartPoints = chartPoints,
            BreakdownTitle = "Top Pemasok",
            Breakdowns = breakdowns
        };
        return new ReportDataset(resultRows, meta);
    }
}
