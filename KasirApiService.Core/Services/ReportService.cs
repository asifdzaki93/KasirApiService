using Dapper;
using KasirApiService.Core.Data;

namespace KasirApiService.Core.Services;

public sealed class ReportService
{
    private readonly IFirebirdDbFactory _db;

    public ReportService(IFirebirdDbFactory db) => _db = db;

    public async Task<object> GetDashboardSummaryAsync(DateTime? from = null, DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var dFrom = (from ?? DateTime.Today).Date;
        var dTo = (to ?? dFrom).Date;
        if (dTo < dFrom) dTo = dFrom;

        var todaySales = await conn.QueryFirstAsync<dynamic>("""
            SELECT
                COUNT(*) AS TOTAL_TRANSAKSI,
                COALESCE(SUM(TOTAL_TRANS), 0) AS OMZET_HARI_INI,
                COALESCE(SUM(TOTALHRGBELI), 0) AS HPP_HARI_INI
            FROM TRANS_JUAL
            WHERE TGL_TRANS BETWEEN @From AND @To
            """, new { From = dFrom, To = dTo });

        var lowStockCount = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM BARANG WHERE AKTIF = 1 AND COALESCE(STOK_AKHIR, 0) <= COALESCE(STOK_MIN, 0)");

        var totalItems = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM BARANG WHERE AKTIF = 1");

        var piutangSaldo = await conn.ExecuteScalarAsync<decimal>(
            "SELECT COALESCE(SUM(JML_SALDO), 0) FROM VIEW_CICILAN");

        var hutangSaldo = await conn.ExecuteScalarAsync<decimal>(
            "SELECT COALESCE(SUM(JML_SALDO), 0) FROM VIEW_HUTANG");

        return new
        {
            Tanggal = dFrom == dTo ? dFrom.ToString("yyyy-MM-dd") : $"{dFrom:yyyy-MM-dd} s/d {dTo:yyyy-MM-dd}",
            TotalTransaksiHariIni = Convert.ToInt32(todaySales.TOTAL_TRANSAKSI),
            OmzetHariIni = Convert.ToDecimal(todaySales.OMZET_HARI_INI),
            LabaKotorHariIni = Convert.ToDecimal(todaySales.OMZET_HARI_INI) - Convert.ToDecimal(todaySales.HPP_HARI_INI),
            TotalBarangAktif = totalItems,
            BarangStokMinimum = lowStockCount,
            TotalPiutang = piutangSaldo,
            TotalHutang = hutangSaldo
        };
    }

    /// <summary>
    /// Fixed version of legacy VIEW_POSISI_STOK (guards against division by zero and fixes operator precedence).
    /// </summary>
    public async Task<IEnumerable<dynamic>> GetPosisiStokAsync(string? divisi = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var sql = """
            SELECT
                b.AKTIF,
                d.KODE_DIVISI, d.NAMA_DIVISI,
                k.KODE_KELOMPOK, k.NAMA_KELOMPOK,
                TRIM(b.KODE_BARANG) AS KODE_BARANG,
                TRIM(b.NAMA_BARANG) AS NAMA_BARANG,
                TRIM(b.SATUAN) AS SATUAN,
                COALESCE(b.STOK_AWAL, 0) AS STOK_AWAL,
                COALESCE(b.STOK_MASUK, 0) AS STOK_MASUK,
                COALESCE(b.STOK_KELUAR, 0) AS STOK_KELUAR,
                COALESCE(b.STOK_AKHIR, 0) AS STOK_AKHIR,
                COALESCE(b.HRG_BELI, 0) AS HRG_BELI,
                COALESCE(b.HRG_JUAL, 0) AS HRG_JUAL,
                CASE WHEN COALESCE(b.HRG_JUAL, 0) = 0 THEN 0
                     ELSE ((b.HRG_JUAL - COALESCE(b.HRG_BELI, 0)) / b.HRG_JUAL * 100.0)
                END AS PERSENTASE_LABA
            FROM BARANG b
            LEFT JOIN DIVISI d ON b.DIVISI = d.KODE_DIVISI
            LEFT JOIN KELOMPOK k ON b.KELOMPOK = k.KODE_KELOMPOK
            WHERE (@Divisi IS NULL OR TRIM(b.DIVISI) = @Divisi)
            ORDER BY b.NAMA_BARANG
            """;

        return await conn.QueryAsync(sql, new { Divisi = string.IsNullOrWhiteSpace(divisi) ? null : divisi.Trim() });
    }

    /// <summary>
    /// Fixed version of legacy PROC_PETTY_CASH (computes accurate running balance without 1-row lag).
    /// </summary>
    public async Task<IEnumerable<object>> GetPettyCashWithRunningBalanceAsync(string kelompok)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var rows = await conn.QueryAsync<dynamic>("""
            SELECT TID, TRIM(NOTRANS) AS NOTRANS, TGL, TRIM(JENIS) AS JENIS,
                   TRIM(KETERANGAN) AS KETERANGAN,
                   COALESCE(KAS_MASUK, 0) AS KAS_MASUK,
                   COALESCE(KAS_KELUAR, 0) AS KAS_KELUAR
            FROM PETTY_CASH
            WHERE UPPER(TRIM(KELOMPOK)) = UPPER(@Kelompok)
            ORDER BY TID
            """, new { Kelompok = kelompok.Trim() });

        decimal saldo = 0;
        var result = new List<object>();
        foreach (var r in rows)
        {
            decimal masuk = Convert.ToDecimal(r.KAS_MASUK);
            decimal keluar = Convert.ToDecimal(r.KAS_KELUAR);
            saldo += masuk - keluar;
            result.Add(new
            {
                r.TID,
                r.NOTRANS,
                r.TGL,
                r.JENIS,
                r.KETERANGAN,
                KasMasuk = masuk,
                KasKeluar = keluar,
                SaldoBerjalan = saldo
            });
        }
        return result;
    }

    public async Task<object> GetTrendsAsync(string granularity = "daily", DateTime? from = null, DateTime? to = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var dFrom = (from ?? DateTime.Today.AddDays(-30)).Date;
        var dTo = (to ?? DateTime.Today).Date;

        var sales = (await conn.QueryAsync<dynamic>("""
            SELECT TGL_TRANS,
                   COUNT(*) AS JML_JUAL,
                   COALESCE(SUM(TOTAL_TRANS), 0) AS OMZET,
                   COALESCE(SUM(TOTALHRGBELI), 0) AS HPP
            FROM TRANS_JUAL
            WHERE TGL_TRANS BETWEEN @From AND @To
            GROUP BY TGL_TRANS
            ORDER BY TGL_TRANS
            """, new { From = dFrom, To = dTo })).ToList();

        var purchases = (await conn.QueryAsync<dynamic>("""
            SELECT TGL_TRANS,
                   COUNT(*) AS JML_BELI,
                   COALESCE(SUM(JML_BAYAR), 0) AS TOTAL_BELI
            FROM TRANS_BELI
            WHERE TGL_TRANS BETWEEN @From AND @To
            GROUP BY TGL_TRANS
            ORDER BY TGL_TRANS
            """, new { From = dFrom, To = dTo })).ToList();

        string FormatBucket(DateTime dt) => granularity.ToLowerInvariant() switch
        {
            "yearly" => dt.ToString("yyyy"),
            "monthly" => dt.ToString("yyyy-MM"),
            _ => dt.ToString("yyyy-MM-dd")
        };

        var map = new SortedDictionary<string, (int JmlJual, decimal Omzet, decimal Hpp, int JmlBeli, decimal TotalBeli)>();

        foreach (var s in sales)
        {
            DateTime dt = Convert.ToDateTime(s.TGL_TRANS);
            string key = FormatBucket(dt);
            map.TryGetValue(key, out var cur);
            map[key] = (
                cur.JmlJual + Convert.ToInt32(s.JML_JUAL),
                cur.Omzet + Convert.ToDecimal(s.OMZET),
                cur.Hpp + Convert.ToDecimal(s.HPP),
                cur.JmlBeli,
                cur.TotalBeli);
        }

        foreach (var p in purchases)
        {
            DateTime dt = Convert.ToDateTime(p.TGL_TRANS);
            string key = FormatBucket(dt);
            map.TryGetValue(key, out var cur);
            map[key] = (
                cur.JmlJual,
                cur.Omzet,
                cur.Hpp,
                cur.JmlBeli + Convert.ToInt32(p.JML_BELI),
                cur.TotalBeli + Convert.ToDecimal(p.TOTAL_BELI));
        }

        return map.Select(kv => new
        {
            Periode = kv.Key,
            kv.Value.JmlJual,
            kv.Value.Omzet,
            kv.Value.Hpp,
            LabaKotor = kv.Value.Omzet - kv.Value.Hpp,
            kv.Value.JmlBeli,
            kv.Value.TotalBeli
        }).ToList();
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
            WHERE AKTIF = 1 AND "EXP" IS NOT NULL AND "EXP" <= @Cutoff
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

        var items = (await conn.QueryAsync<dynamic>("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG,
                   TRIM(NAMA_BARANG) AS NAMA_BARANG,
                   TRIM(SATUAN) AS SATUAN,
                   TRIM(PEMASOK) AS PEMASOK,
                   COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR,
                   COALESCE(STOK_MIN, 0) AS STOK_MIN,
                   COALESCE(STOK_MAKS, 0) AS STOK_MAKS,
                   COALESCE(HRG_BELI, 0) AS HRG_BELI
            FROM BARANG
            WHERE AKTIF = 1
            """)).ToList();

        var soldRows = await conn.QueryAsync<dynamic>("""
            SELECT TRIM(d.KODE_BARANG) AS KODE_BARANG,
                   COALESCE(SUM(d.QTY), 0) AS TOTAL_QTY
            FROM TRANS_JUAL_DETIL d
            JOIN TRANS_JUAL j ON j.NOTRANS = d.NOTRANS
            WHERE j.TGL_TRANS >= @Since AND d.TJUAL = 1
            GROUP BY TRIM(d.KODE_BARANG)
            """, new { Since = since });
        var soldMap = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var sr in soldRows)
            soldMap[(string)sr.KODE_BARANG] = Convert.ToDecimal(sr.TOTAL_QTY);

        var result = new List<object>();
        foreach (var b in items)
        {
            string kb = b.KODE_BARANG;
            decimal stok = Convert.ToDecimal(b.STOK_AKHIR);
            decimal stokMin = Convert.ToDecimal(b.STOK_MIN);
            decimal stokMaks = Convert.ToDecimal(b.STOK_MAKS);
            soldMap.TryGetValue(kb, out decimal soldQty);

            decimal avgDaily = Math.Round(soldQty / lookbackDays, 2);
            decimal? estDaysLeft = avgDaily > 0 ? Math.Round(stok / avgDaily, 1) : null;
            decimal targetStock = stokMaks > 0 ? stokMaks : Math.Max(stokMin * 2, avgDaily * (leadTimeDays + 14));
            decimal saranOrder = (stok <= stokMin || (estDaysLeft.HasValue && estDaysLeft.Value <= leadTimeDays))
                ? Math.Max(0, Math.Ceiling(targetStock - stok))
                : 0m;

            if (saranOrder > 0 || soldQty > 0 || stok <= stokMin)
            {
                result.Add(new
                {
                    KodeBarang = kb,
                    NamaBarang = (string)b.NAMA_BARANG,
                    Satuan = (string)(b.SATUAN ?? "PCS"),
                    Pemasok = (string)(b.PEMASOK ?? ""),
                    StokAkhir = stok,
                    StokMin = stokMin,
                    StokMaks = stokMaks,
                    HrgBeli = Convert.ToDecimal(b.HRG_BELI),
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
            WHERE AKTIF = 1 AND COALESCE(STOK_AKHIR, 0) <= COALESCE(STOK_MIN, 0)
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
}

