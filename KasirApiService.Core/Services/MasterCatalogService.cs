using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;

namespace KasirApiService.Core.Services;

/// <summary>
/// Cache katalog master barang di memori API untuk respons 1–5 ms tanpa menambah DDL index
/// ke database Firebird 2.5 milik KASIR.exe. Otomatis di-invalidate setiap kali ada mutasi via
/// API dan di-refresh berkala (TTL 3 detik) agar perubahan langsung dari KASIR.exe tetap sinkron.
/// </summary>
public sealed class MasterCatalogService
{
    private static readonly TimeSpan SnapshotTtl = TimeSpan.FromSeconds(3);
    private static long _globalEpoch = 1;

    private readonly IFirebirdDbFactory _db;
    private readonly ProductImageService? _productImages;
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private CatalogSnapshot? _snapshot;

    public MasterCatalogService(IFirebirdDbFactory db, ProductImageService? productImages = null)
    {
        _db = db;
        _productImages = productImages;
    }

    private string? ResolveCatalogImageUrl(string kodeBarang, string barcode, string barcode2, bool hasBlob)
    {
        bool hasCustom = _productImages?.HasCustomImage(kodeBarang) == true;
        bool hasBarcode = ProductImageService.IsCandidateFactoryBarcode(barcode, kodeBarang)
            || ProductImageService.IsCandidateFactoryBarcode(barcode2, kodeBarang);

        if (!hasCustom && !hasBlob && !hasBarcode)
            return null;

        long ver = 0;
        if (hasCustom)
            ver = _productImages!.GetCustomImageVersion(kodeBarang);
        else if (hasBarcode && _productImages is not null)
        {
            if (!string.IsNullOrWhiteSpace(barcode2))
                ver = _productImages.GetCatalogCacheVersion(barcode2);
            if (ver == 0 && !string.IsNullOrWhiteSpace(barcode))
                ver = _productImages.GetCatalogCacheVersion(barcode);
        }
        return ver > 0
            ? $"/api/master/items/{Uri.EscapeDataString(kodeBarang)}/image?fallback=none&v={ver}"
            : $"/api/master/items/{Uri.EscapeDataString(kodeBarang)}/image?fallback=none";
    }

    public static void InvalidateGlobal() => Interlocked.Increment(ref _globalEpoch);

    public void Invalidate() => InvalidateGlobal();

    private sealed class CatalogItem
    {
        public int Bid { get; init; }
        public string KodeBarang { get; init; } = string.Empty;
        public string KodeCari { get; init; } = string.Empty;
        public string Barcode { get; init; } = string.Empty;
        public string Barcode2 { get; init; } = string.Empty;
        public string NamaBarang { get; init; } = string.Empty;
        public string Alias { get; init; } = string.Empty;
        public string Satuan { get; init; } = string.Empty;
        public string Divisi { get; init; } = string.Empty;
        public string Kelompok { get; init; } = string.Empty;
        public string Pemasok { get; init; } = string.Empty;
        public string KodeRak { get; init; } = string.Empty;
        public string Jenis { get; init; } = "Barang";
        public string ThnProduksi { get; init; } = string.Empty;
        public decimal StokMin { get; init; }
        public decimal StokMaks { get; init; }
        public decimal JmlReorder { get; init; }
        public decimal StokAwal { get; init; }
        public decimal StokMasuk { get; init; }
        public decimal StokKeluar { get; init; }
        public decimal StokOpname { get; init; }
        public decimal StokAkhir { get; init; }
        public decimal HrgBeli { get; init; }
        public decimal Margin { get; init; }
        public decimal HrgJual { get; init; }
        public decimal Hpp { get; init; }
        public decimal HrgTingkat1 { get; init; }
        public decimal NilaiStok { get; init; }
        public int CekFisik { get; init; }
        public int DptVoucher { get; init; }
        public int StPoin { get; init; }
        public int Poin { get; init; }
        public int PoinPenukaran { get; init; }
        public int Komisi { get; init; }
        public int Konsinyasi { get; init; }
        public string Keterangan { get; init; } = string.Empty;
        public DateTime? TglBeliAkhir { get; init; }
        public DateTime? TglJualAkhir { get; init; }
        public DateTime? TglOpnameLalu { get; init; }
        public DateTime? TglOpnameAkhir { get; init; }
        public int Aktif { get; init; } = 1;
        public string? Gambar { get; init; }
        public DateTime? ExpDate { get; init; }

        public List<PriceLevelDto> Levels { get; init; } = [];
        public List<PriceTierDto> Tiers { get; init; } = [];
        public List<UnitConversionDto> Units { get; init; } = [];

        public Dictionary<string, object?> ToApiRow() => new(StringComparer.OrdinalIgnoreCase)
        {
            ["BID"] = Bid,
            ["KODE_BARANG"] = KodeBarang,
            ["KODE_CARI"] = KodeCari,
            ["BARCODE"] = Barcode,
            ["BARCODE2"] = Barcode2,
            ["NAMA_BARANG"] = NamaBarang,
            ["ALIAS"] = Alias,
            ["SATUAN"] = Satuan,
            ["DIVISI"] = Divisi,
            ["KELOMPOK"] = Kelompok,
            ["PEMASOK"] = Pemasok,
            ["KODE_RAK"] = KodeRak,
            ["JENIS"] = Jenis,
            ["THN_PRODUKSI"] = ThnProduksi,
            ["STOK_MIN"] = StokMin,
            ["STOK_MAKS"] = StokMaks,
            ["JML_REORDER"] = JmlReorder,
            ["STOK_AWAL"] = StokAwal,
            ["STOK_MASUK"] = StokMasuk,
            ["STOK_KELUAR"] = StokKeluar,
            ["STOK_OPNAME"] = StokOpname,
            ["STOK_AKHIR"] = StokAkhir,
            ["HRG_BELI"] = HrgBeli,
            ["MARGIN"] = Margin,
            ["HRG_JUAL"] = HrgJual,
            ["HPP"] = Hpp,
            ["HRGTINGKAT1"] = HrgTingkat1,
            ["NILAI_STOK"] = NilaiStok,
            ["CEKFISIK"] = CekFisik,
            ["DPT_VOUCHER"] = DptVoucher,
            ["STPOIN"] = StPoin,
            ["POIN"] = Poin,
            ["POIN_PENUKARAN"] = PoinPenukaran,
            ["KOMISI"] = Komisi,
            ["KONSINYASI"] = Konsinyasi,
            ["KETERANGAN"] = Keterangan,
            ["TGL_BELI_AKHIR"] = TglBeliAkhir,
            ["TGL_JUAL_AKHIR"] = TglJualAkhir,
            ["TGLOPNAME_LALU"] = TglOpnameLalu,
            ["TGLOPNAME_AKHIR"] = TglOpnameAkhir,
            ["AKTIF"] = Aktif,
            ["GAMBAR"] = Gambar,
            ["EXP_DATE"] = ExpDate
        };
    }

    private sealed class CatalogSnapshot
    {
        public required long Epoch { get; init; }
        public required DateTime LoadedAtUtc { get; init; }
        public required List<CatalogItem> Items { get; init; }
        public required Dictionary<string, CatalogItem> ByKode { get; init; }
        public required Dictionary<string, CatalogItem> ByBarcode { get; init; }
        public required Dictionary<string, CatalogItem> ByBarcode2 { get; init; }
        public required Dictionary<string, (CatalogItem Item, UnitConversionDto Unit)> ByUnitBarcode { get; init; }
        public required Dictionary<string, List<(string Gudang, decimal Stok)>> WarehouseStocksByItem { get; init; }
        public required MasterLookupsResponse Lookups { get; init; }
        public string NamaPerusahaan { get; init; } = string.Empty;
    }

    private async Task<CatalogSnapshot> GetSnapshotAsync(bool forceRefresh = false)
    {
        var current = Volatile.Read(ref _snapshot);
        long epoch = Volatile.Read(ref _globalEpoch);
        if (!forceRefresh && current is not null && current.Epoch == epoch && (DateTime.UtcNow - current.LoadedAtUtc) <= SnapshotTtl)
            return current;

        await _reloadLock.WaitAsync();
        try
        {
            current = _snapshot;
            epoch = Volatile.Read(ref _globalEpoch);
            if (!forceRefresh && current is not null && current.Epoch == epoch && (DateTime.UtcNow - current.LoadedAtUtc) <= SnapshotTtl)
                return current;

            var loaded = await LoadSnapshotFromDbAsync(epoch);
            Volatile.Write(ref _snapshot, loaded);
            return loaded;
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    private async Task<CatalogSnapshot> LoadSnapshotFromDbAsync(long epoch)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        // Query berurutan pada 1 koneksi Firebird (FbConnection tidak thread-safe untuk query paralel)
        var rawUnits = await conn.QueryAsync<dynamic>("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG,
                   TRIM(KODE_SATUAN) AS KODE_SATUAN,
                   COALESCE(JML_KONVERSI, 1) AS JML_KONVERSI,
                   COALESCE(HRG_PERSATUAN, 0) AS HRG_PERSATUAN,
                   TRIM(COALESCE(SBARCODE, '')) AS SBARCODE
            FROM KONVERSI_SATUAN
            ORDER BY JML_KONVERSI
            """);

        var unitsByItem = new Dictionary<string, List<UnitConversionDto>>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in rawUnits)
        {
            string kb = Str(u.KODE_BARANG);
            if (string.IsNullOrEmpty(kb)) continue;
            var dto = new UnitConversionDto(
                KodeSatuan: Str(u.KODE_SATUAN),
                JmlKonversi: Math.Max(1, Int(u.JML_KONVERSI, 1)),
                HrgPersatuan: Dec(u.HRG_PERSATUAN),
                SBarcode: Str(u.SBARCODE));
            if (!unitsByItem.TryGetValue(kb, out var list))
                unitsByItem[kb] = list = [];
            list.Add(dto);
        }

        var rawItems = await conn.QueryAsync<dynamic>("""
            SELECT
                BID, TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(COALESCE(KODE_CARI, '')) AS KODE_CARI,
                TRIM(COALESCE(BARCODE, '')) AS BARCODE, TRIM(COALESCE(BARCODE2, '')) AS BARCODE2,
                TRIM(COALESCE(NAMA_BARANG, '')) AS NAMA_BARANG, TRIM(COALESCE(ALIAS, '')) AS ALIAS,
                TRIM(COALESCE(SATUAN, '')) AS SATUAN, TRIM(COALESCE(DIVISI, '')) AS DIVISI,
                TRIM(COALESCE(KELOMPOK, '')) AS KELOMPOK, TRIM(COALESCE(PEMASOK, '')) AS PEMASOK,
                TRIM(COALESCE(KODE_RAK, '')) AS KODE_RAK,
                COALESCE(NULLIF(TRIM(JENIS), ''), 'Barang') AS JENIS,
                TRIM(COALESCE(THN_PRODUKSI, '')) AS THN_PRODUKSI,
                COALESCE(STOK_MIN, 0) AS STOK_MIN, COALESCE(STOK_MAKS, 0) AS STOK_MAKS,
                COALESCE(JML_REORDER, 0) AS JML_REORDER,
                COALESCE(STOK_AWAL, 0) AS STOK_AWAL, COALESCE(STOK_MASUK, 0) AS STOK_MASUK,
                COALESCE(STOK_KELUAR, 0) AS STOK_KELUAR, COALESCE(STOK_OPNAME, 0) AS STOK_OPNAME,
                COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR,
                COALESCE(HRG_BELI, 0) AS HRG_BELI, COALESCE(MARGIN, 0) AS MARGIN,
                COALESCE(HRG_JUAL, 0) AS HRG_JUAL, COALESCE(HPP, 0) AS HPP,
                COALESCE(MARGIN1, 0) AS MARGIN1, COALESCE(MARGIN2, 0) AS MARGIN2,
                COALESCE(MARGIN3, 0) AS MARGIN3, COALESCE(MARGIN4, 0) AS MARGIN4, COALESCE(MARGIN5, 0) AS MARGIN5,
                COALESCE(LEVELHRG1, 0) AS LEVELHRG1, COALESCE(LEVELHRG2, 0) AS LEVELHRG2,
                COALESCE(LEVELHRG3, 0) AS LEVELHRG3, COALESCE(LEVELHRG4, 0) AS LEVELHRG4, COALESCE(LEVELHRG5, 0) AS LEVELHRG5,
                COALESCE(HTINGKAT1MIN, 0) AS HTINGKAT1MIN, COALESCE(HTINGKAT1MAX, 0) AS HTINGKAT1MAX, COALESCE(HRGTINGKAT1, 0) AS HRGTINGKAT1,
                COALESCE(HTINGKAT2MIN, 0) AS HTINGKAT2MIN, COALESCE(HTINGKAT2MAX, 0) AS HTINGKAT2MAX, COALESCE(HRGTINGKAT2, 0) AS HRGTINGKAT2,
                COALESCE(HTINGKAT3MIN, 0) AS HTINGKAT3MIN, COALESCE(HTINGKAT3MAX, 0) AS HTINGKAT3MAX, COALESCE(HRGTINGKAT3, 0) AS HRGTINGKAT3,
                COALESCE(HTINGKAT4MIN, 0) AS HTINGKAT4MIN, COALESCE(HTINGKAT4MAX, 0) AS HTINGKAT4MAX, COALESCE(HRGTINGKAT4, 0) AS HRGTINGKAT4,
                COALESCE(HTINGKAT5MIN, 0) AS HTINGKAT5MIN, COALESCE(HTINGKAT5MAX, 0) AS HTINGKAT5MAX, COALESCE(HRGTINGKAT5, 0) AS HRGTINGKAT5,
                COALESCE(CEKFISIK, 0) AS CEKFISIK, COALESCE(DPT_VOUCHER, 0) AS DPT_VOUCHER,
                COALESCE(STPOIN, 0) AS STPOIN, COALESCE(POIN, 0) AS POIN,
                COALESCE(POIN_PENUKARAN, 0) AS POIN_PENUKARAN, COALESCE(KOMISI, 0) AS KOMISI,
                COALESCE(KONSINYASI, 0) AS KONSINYASI, TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN,
                TGL_BELI_AKHIR, TGL_JUAL_AKHIR,
                TGLOPNAME_LALU, TGLOPNAME_AKHIR,
                COALESCE(AKTIF, 1) AS AKTIF,
                CASE WHEN GAMBAR IS NOT NULL THEN 1 ELSE 0 END AS HAS_GAMBAR,
                "EXP" AS EXP_DATE
            FROM BARANG
            """);

        var items = new List<CatalogItem>();
        var byKode = new Dictionary<string, CatalogItem>(StringComparer.OrdinalIgnoreCase);
        var byBarcode = new Dictionary<string, CatalogItem>(StringComparer.OrdinalIgnoreCase);
        var byBarcode2 = new Dictionary<string, CatalogItem>(StringComparer.OrdinalIgnoreCase);
        var byUnitBarcode = new Dictionary<string, (CatalogItem, UnitConversionDto)>(StringComparer.OrdinalIgnoreCase);

        foreach (var r in rawItems)
        {
            string kb = Str(r.KODE_BARANG);
            if (string.IsNullOrEmpty(kb)) continue;
            string bc = Str(r.BARCODE);
            string bc2 = Str(r.BARCODE2);
            decimal stokAkhir = Dec(r.STOK_AKHIR);
            decimal hrgBeli = Dec(r.HRG_BELI);
            decimal hpp = Dec(r.HPP);
            decimal unitCost = hpp > 0m ? hpp : hrgBeli;
            bool hasGambar = Int(r.HAS_GAMBAR) == 1;

            var itemUnits = unitsByItem.TryGetValue(kb, out var ul) ? ul : [];
            var item = new CatalogItem
            {
                Bid = Int(r.BID),
                KodeBarang = kb,
                KodeCari = Str(r.KODE_CARI),
                Barcode = bc,
                Barcode2 = bc2,
                NamaBarang = Str(r.NAMA_BARANG),
                Alias = Str(r.ALIAS),
                Satuan = Str(r.SATUAN),
                Divisi = Str(r.DIVISI),
                Kelompok = Str(r.KELOMPOK),
                Pemasok = Str(r.PEMASOK),
                KodeRak = Str(r.KODE_RAK),
                Jenis = string.IsNullOrWhiteSpace(Str(r.JENIS)) ? "Barang" : Str(r.JENIS),
                ThnProduksi = Str(r.THN_PRODUKSI),
                StokMin = Dec(r.STOK_MIN),
                StokMaks = Dec(r.STOK_MAKS),
                JmlReorder = Dec(r.JML_REORDER),
                StokAwal = Dec(r.STOK_AWAL),
                StokMasuk = Dec(r.STOK_MASUK),
                StokKeluar = Dec(r.STOK_KELUAR),
                StokOpname = Dec(r.STOK_OPNAME),
                StokAkhir = stokAkhir,
                HrgBeli = hrgBeli,
                Margin = Dec(r.MARGIN),
                HrgJual = Dec(r.HRG_JUAL),
                Hpp = hpp,
                HrgTingkat1 = Dec(r.HRGTINGKAT1),
                NilaiStok = stokAkhir * unitCost,
                CekFisik = Int(r.CEKFISIK),
                DptVoucher = Int(r.DPT_VOUCHER),
                StPoin = Int(r.STPOIN),
                Poin = Int(r.POIN),
                PoinPenukaran = Int(r.POIN_PENUKARAN),
                Komisi = Int(r.KOMISI),
                Konsinyasi = Int(r.KONSINYASI),
                Keterangan = Str(r.KETERANGAN),
                TglBeliAkhir = Date(r.TGL_BELI_AKHIR),
                TglJualAkhir = Date(r.TGL_JUAL_AKHIR),
                TglOpnameLalu = Date(r.TGLOPNAME_LALU),
                TglOpnameAkhir = Date(r.TGLOPNAME_AKHIR),
                Aktif = Int(r.AKTIF, 1),
                Gambar = ResolveCatalogImageUrl(kb, bc, bc2, hasGambar),
                ExpDate = Date(r.EXP_DATE),
                Levels =
                [
                    new(1, Dec(r.MARGIN1), Dec(r.LEVELHRG1)),
                    new(2, Dec(r.MARGIN2), Dec(r.LEVELHRG2)),
                    new(3, Dec(r.MARGIN3), Dec(r.LEVELHRG3)),
                    new(4, Dec(r.MARGIN4), Dec(r.LEVELHRG4)),
                    new(5, Dec(r.MARGIN5), Dec(r.LEVELHRG5))
                ],
                Tiers =
                [
                    new(1, Int(r.HTINGKAT1MIN), Int(r.HTINGKAT1MAX), Dec(r.HRGTINGKAT1)),
                    new(2, Int(r.HTINGKAT2MIN), Int(r.HTINGKAT2MAX), Dec(r.HRGTINGKAT2)),
                    new(3, Int(r.HTINGKAT3MIN), Int(r.HTINGKAT3MAX), Dec(r.HRGTINGKAT3)),
                    new(4, Int(r.HTINGKAT4MIN), Int(r.HTINGKAT4MAX), Dec(r.HRGTINGKAT4)),
                    new(5, Int(r.HTINGKAT5MIN), Int(r.HTINGKAT5MAX), Dec(r.HRGTINGKAT5))
                ],
                Units = itemUnits
            };

            items.Add(item);
            byKode.TryAdd(kb, item);
            if (!string.IsNullOrEmpty(bc)) byBarcode.TryAdd(bc, item);
            if (!string.IsNullOrEmpty(bc2)) byBarcode2.TryAdd(bc2, item);
            foreach (var unit in itemUnits)
            {
                if (!string.IsNullOrEmpty(unit.SBarcode))
                    byUnitBarcode.TryAdd(unit.SBarcode, (item, unit));
            }
        }

        var divisions = (await conn.QueryAsync<dynamic>(
            "SELECT TRIM(KODE_DIVISI) AS KODE, TRIM(COALESCE(NAMA_DIVISI, '')) AS NAMA FROM DIVISI ORDER BY NAMA_DIVISI"))
            .Select(r => { var k = Str(r.KODE); var n = Str(r.NAMA); return new LookupRefDto(k, string.IsNullOrEmpty(n) ? k : n); })
            .Where(x => !string.IsNullOrEmpty(x.Kode))
            .ToList();

        var groups = (await conn.QueryAsync<dynamic>(
            "SELECT TRIM(KODE_KELOMPOK) AS KODE, TRIM(COALESCE(NAMA_KELOMPOK, '')) AS NAMA, TRIM(COALESCE(KODE_DIVISI, '')) AS PARENT FROM KELOMPOK ORDER BY NAMA_KELOMPOK"))
            .Select(r => { var k = Str(r.KODE); var n = Str(r.NAMA); return new LookupRefDto(k, string.IsNullOrEmpty(n) ? k : n, Str(r.PARENT)); })
            .Where(x => !string.IsNullOrEmpty(x.Kode))
            .ToList();

        var units = (await conn.QueryAsync<dynamic>(
            "SELECT TRIM(KODE_SATUAN) AS KODE, TRIM(COALESCE(NAMA_SATUAN, '')) AS NAMA FROM SATUAN ORDER BY NAMA_SATUAN"))
            .Select(r => { var k = Str(r.KODE); var n = Str(r.NAMA); return new LookupRefDto(k, string.IsNullOrEmpty(n) ? k : n); })
            .Where(x => !string.IsNullOrEmpty(x.Kode))
            .ToList();

        var racks = (await conn.QueryAsync<dynamic>(
            "SELECT TRIM(KODE_RAK) AS KODE, TRIM(COALESCE(NAMA_RAK, '')) AS NAMA FROM RAK ORDER BY NAMA_RAK"))
            .Select(r => { var k = Str(r.KODE); var n = Str(r.NAMA); return new LookupRefDto(k, string.IsNullOrEmpty(n) ? k : n); })
            .Where(x => !string.IsNullOrEmpty(x.Kode))
            .ToList();

        var suppliers = (await conn.QueryAsync<dynamic>(
            "SELECT TRIM(KODE_PEMASOK) AS KODE, TRIM(COALESCE(NAMA_PEMASOK, '')) AS NAMA FROM PEMASOK WHERE COALESCE(AKTIF, 1) = 1 ORDER BY NAMA_PEMASOK"))
            .Select(r => { var k = Str(r.KODE); var n = Str(r.NAMA); return new LookupRefDto(k, string.IsNullOrEmpty(n) ? k : n); })
            .Where(x => !string.IsNullOrEmpty(x.Kode))
            .ToList();

        var settingRow = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 COALESCE(BARCODE_SM_KODE, 1) AS BARCODE_SM_KODE, TRIM(COALESCE(NAMA_PERUSAHAAN, '')) AS NAMA_PERUSAHAAN FROM SETING");
        int barcodeSameAsCode = settingRow is null ? 1 : Int(settingRow.BARCODE_SM_KODE, 1);
        string namaPerusahaan = settingRow is null ? string.Empty : Str(settingRow.NAMA_PERUSAHAAN);

        var dbPaymentMethods = (await conn.QueryAsync<string?>(
            "SELECT DISTINCT TRIM(CARA_BAYAR) FROM TRANS_JUAL WHERE CARA_BAYAR IS NOT NULL AND TRIM(CARA_BAYAR) <> ''"))
            .Concat(await conn.QueryAsync<string?>(
                "SELECT DISTINCT TRIM(CARA_BAYAR) FROM TRANS_BELI WHERE CARA_BAYAR IS NOT NULL AND TRIM(CARA_BAYAR) <> ''"))
            .Where(x => !string.IsNullOrWhiteSpace(x) && !string.Equals(x!.Trim(), "Retur", StringComparison.OrdinalIgnoreCase))
            .Select(x => x!.Trim());

        var paymentMethods = new[] { "Tunai", "Kredit", "Kartu", "Transfer", "QRIS" }
            .Union(dbPaymentMethods, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var purchaseTerms = new List<string> { "Tunai", "Tempo 7 Hari", "Tempo 14 Hari", "Tempo 30 Hari", "Kredit" };

        var dbMemberLevels = (await conn.QueryAsync<string?>(
            "SELECT DISTINCT TRIM(PLEVEL) FROM PELANGGAN WHERE PLEVEL IS NOT NULL AND TRIM(PLEVEL) <> ''"))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!.Trim());

        var memberLevels = new[] { "Level 1", "Level 2", "Level 3", "Level 4", "Level 5" }
            .Union(dbMemberLevels, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var itemTypes = new List<string> { "Barang", "BHP", "Barang Gabungan", "Jasa" };

        var dbPositions = (await conn.QueryAsync<string?>(
            "SELECT DISTINCT TRIM(JABATAN) FROM KARYAWAN WHERE JABATAN IS NOT NULL AND TRIM(JABATAN) <> ''"))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!.Trim());

        var positions = new[] { "Kasir", "Admin", "Gudang", "Supervisor" }
            .Union(dbPositions, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var shifts = new List<string> { "Shift 1", "Shift 2", "Shift 3" };
        var cashTypes = new List<string> { "Masuk", "Keluar" };

        var dbPettyGroups = (await conn.QueryAsync<string?>(
            "SELECT DISTINCT TRIM(KELOMPOK) FROM PETTY_CASH WHERE KELOMPOK IS NOT NULL AND TRIM(KELOMPOK) <> ''"))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!.Trim());

        var pettyCashGroups = new[] { "Kasir", "Kantor", "Bank", "Operasional" }
            .Union(dbPettyGroups, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var cashGroups = new List<string>(cashTypes);

        var dbUserLevels = (await conn.QueryAsync<string?>(
            "SELECT DISTINCT TRIM(USR_LEVEL) FROM USR_DATA WHERE USR_LEVEL IS NOT NULL AND TRIM(USR_LEVEL) <> ''"))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!.Trim());

        var userLevels = new[] { "Administrator", "Kasir", "Gudang", "Supervisor" }
            .Union(dbUserLevels, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var enums = new MasterEnumsResponse(
            paymentMethods,
            purchaseTerms,
            memberLevels,
            itemTypes,
            positions,
            shifts,
            cashTypes,
            pettyCashGroups,
            cashGroups,
            userLevels);

        var now = DateTime.UtcNow;
        var lookups = new MasterLookupsResponse(divisions, groups, units, racks, suppliers, barcodeSameAsCode, now, enums);

        // Load STOK_BARANG_GUDANG once per snapshot for fast cached per-warehouse inventory queries
        var whStocksByItem = new Dictionary<string, List<(string Gudang, decimal Stok)>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var rawWh = await conn.QueryAsync<dynamic>("""
                SELECT TRIM(KODE_BARANG) AS KODE_BARANG,
                       COALESCE(NULLIF(TRIM(KODE_GUDANG), ''), 'UTAMA') AS KODE_GUDANG,
                       COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR
                FROM STOK_BARANG_GUDANG
                """);
            foreach (var r in rawWh)
            {
                var kb = Str(r.KODE_BARANG);
                if (string.IsNullOrEmpty(kb)) continue;
                var gd = Str(r.KODE_GUDANG);
                if (string.IsNullOrEmpty(gd)) gd = "UTAMA";
                var stVal = Dec(r.STOK_AKHIR);

                if (!whStocksByItem.TryGetValue(kb, out List<(string Gudang, decimal Stok)>? list))
                    whStocksByItem[kb] = list = [];

                var existingIdx = list.FindIndex(x => string.Equals(x.Gudang, gd, StringComparison.OrdinalIgnoreCase));
                if (existingIdx >= 0)
                    list[existingIdx] = (gd, list[existingIdx].Stok + stVal);
                else
                    list.Add((gd, stVal));
            }
        }
        catch { /* ignore if STOK_BARANG_GUDANG missing in legacy DB */ }

        return new CatalogSnapshot
        {
            Epoch = epoch,
            LoadedAtUtc = now,
            Items = items,
            ByKode = byKode,
            ByBarcode = byBarcode,
            ByBarcode2 = byBarcode2,
            ByUnitBarcode = byUnitBarcode,
            WarehouseStocksByItem = whStocksByItem,
            Lookups = lookups,
            NamaPerusahaan = namaPerusahaan
        };
    }

    public async Task<(List<Dictionary<string, object?>> Rows, PagedMeta Meta)> QueryItemsAsync(
        string? q,
        int limit,
        int offset,
        int? page,
        bool includeInactive,
        string? divisi,
        string? kelompok,
        string? jenis,
        string? konsinyasi,
        string? stockStatus,
        string? sortBy,
        string? sortDir,
        bool forceRefresh = false,
        string? satuan = null,
        string? rak = null,
        string? pemasok = null,
        string? searchBy = null)
    {
        var snap = await GetSnapshotAsync(forceRefresh);
        limit = Math.Clamp(limit, 1, 200);
        int currentPage = page.HasValue ? Math.Max(1, page.Value) : (offset / limit) + 1;
        int skip = page.HasValue ? (currentPage - 1) * limit : Math.Max(0, offset);

        var filtered = ApplyFilter(snap.Items, q, includeInactive, divisi, kelompok, jenis, konsinyasi, stockStatus, satuan, rak, pemasok, searchBy).ToList();
        bool desc = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);

        IOrderedEnumerable<CatalogItem> sorted = (sortBy?.ToLowerInvariant()) switch
        {
            "kode" or "col1" => desc ? filtered.OrderByDescending(i => i.KodeBarang, StringComparer.OrdinalIgnoreCase) : filtered.OrderBy(i => i.KodeBarang, StringComparer.OrdinalIgnoreCase),
            "barcode" or "col2" => desc ? filtered.OrderByDescending(i => i.Barcode, StringComparer.OrdinalIgnoreCase) : filtered.OrderBy(i => i.Barcode, StringComparer.OrdinalIgnoreCase),
            "divisi" or "col4" => desc ? filtered.OrderByDescending(i => i.Divisi, StringComparer.OrdinalIgnoreCase) : filtered.OrderBy(i => i.Divisi, StringComparer.OrdinalIgnoreCase),
            "satuan" or "col5" => desc ? filtered.OrderByDescending(i => i.Satuan, StringComparer.OrdinalIgnoreCase) : filtered.OrderBy(i => i.Satuan, StringComparer.OrdinalIgnoreCase),
            "hrg_beli" or "beli" => desc ? filtered.OrderByDescending(i => i.HrgBeli) : filtered.OrderBy(i => i.HrgBeli),
            "stok" or "col6" => desc ? filtered.OrderByDescending(i => i.StokAkhir) : filtered.OrderBy(i => i.StokAkhir),
            "harga" or "col7" => desc ? filtered.OrderByDescending(i => i.HrgJual) : filtered.OrderBy(i => i.HrgJual),
            "nilai_stok" or "nilai" => desc ? filtered.OrderByDescending(i => i.NilaiStok) : filtered.OrderBy(i => i.NilaiStok),
            "status" or "col8" => desc ? filtered.OrderByDescending(i => i.Aktif) : filtered.OrderBy(i => i.Aktif),
            _ => desc ? filtered.OrderByDescending(i => i.NamaBarang, StringComparer.OrdinalIgnoreCase) : filtered.OrderBy(i => i.NamaBarang, StringComparer.OrdinalIgnoreCase)
        };

        var pageRows = sorted.Skip(skip).Take(limit).Select(i => i.ToApiRow()).ToList();
        return (pageRows, PagedMeta.Create(filtered.Count, currentPage, limit));
    }

    public async Task<List<Dictionary<string, object?>>> QueryAllFilteredItemsAsync(
        string? q,
        bool includeInactive,
        string? divisi,
        string? kelompok,
        string? jenis,
        string? konsinyasi,
        string? stockStatus,
        string? sortBy,
        string? sortDir,
        bool forceRefresh = false,
        string? satuan = null,
        string? rak = null,
        string? pemasok = null)
    {
        var snap = await GetSnapshotAsync(forceRefresh);
        var filtered = ApplyFilter(snap.Items, q, includeInactive, divisi, kelompok, jenis, konsinyasi, stockStatus, satuan, rak, pemasok).ToList();
        bool desc = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);

        IOrderedEnumerable<CatalogItem> sorted = (sortBy?.ToLowerInvariant()) switch
        {
            "kode" or "col1" => desc ? filtered.OrderByDescending(i => i.KodeBarang, StringComparer.OrdinalIgnoreCase) : filtered.OrderBy(i => i.KodeBarang, StringComparer.OrdinalIgnoreCase),
            "barcode" or "col2" => desc ? filtered.OrderByDescending(i => i.Barcode, StringComparer.OrdinalIgnoreCase) : filtered.OrderBy(i => i.Barcode, StringComparer.OrdinalIgnoreCase),
            "divisi" or "col4" => desc ? filtered.OrderByDescending(i => i.Divisi, StringComparer.OrdinalIgnoreCase) : filtered.OrderBy(i => i.Divisi, StringComparer.OrdinalIgnoreCase),
            "satuan" or "col5" => desc ? filtered.OrderByDescending(i => i.Satuan, StringComparer.OrdinalIgnoreCase) : filtered.OrderBy(i => i.Satuan, StringComparer.OrdinalIgnoreCase),
            "hrg_beli" or "beli" => desc ? filtered.OrderByDescending(i => i.HrgBeli) : filtered.OrderBy(i => i.HrgBeli),
            "stok" or "col6" => desc ? filtered.OrderByDescending(i => i.StokAkhir) : filtered.OrderBy(i => i.StokAkhir),
            "harga" or "col7" => desc ? filtered.OrderByDescending(i => i.HrgJual) : filtered.OrderBy(i => i.HrgJual),
            "nilai_stok" or "nilai" => desc ? filtered.OrderByDescending(i => i.NilaiStok) : filtered.OrderBy(i => i.NilaiStok),
            "status" or "col8" => desc ? filtered.OrderByDescending(i => i.Aktif) : filtered.OrderBy(i => i.Aktif),
            _ => desc ? filtered.OrderByDescending(i => i.NamaBarang, StringComparer.OrdinalIgnoreCase) : filtered.OrderBy(i => i.NamaBarang, StringComparer.OrdinalIgnoreCase)
        };

        return sorted.Select(i => i.ToApiRow()).ToList();
    }

    public async Task<ItemsSummaryResponse> GetSummaryAsync(
        string? q,
        bool includeInactive,
        string? divisi,
        string? kelompok,
        string? jenis,
        string? konsinyasi,
        string? stockStatus,
        bool forceRefresh = false,
        string? satuan = null,
        string? rak = null,
        string? pemasok = null)
    {
        var snap = await GetSnapshotAsync(forceRefresh);
        int totalSku = 0, totalAktif = 0, lowStock = 0, zeroStock = 0, konsinyasiCnt = 0;
        decimal valHpp = 0m, valBeli = 0m, valPosHpp = 0m;

        foreach (var item in ApplyFilter(snap.Items, q, includeInactive, divisi, kelompok, jenis, konsinyasi, stockStatus, satuan, rak, pemasok))
        {
            totalSku++;
            if (item.Aktif == 1) totalAktif++;
            if (item.StokMin > 0m && item.StokAkhir > 0m && item.StokAkhir <= item.StokMin) lowStock++;
            if (item.StokAkhir <= 0m) zeroStock++;
            if (item.Konsinyasi == 1) konsinyasiCnt++;

            decimal unitCost = item.Hpp > 0m ? item.Hpp : item.HrgBeli;
            valHpp += item.StokAkhir * unitCost;
            valBeli += item.StokAkhir * item.HrgBeli;
            if (item.StokAkhir > 0m) valPosHpp += item.StokAkhir * unitCost;
        }

        return new ItemsSummaryResponse(totalSku, totalAktif, lowStock, zeroStock, konsinyasiCnt, valHpp, valBeli, valPosHpp);
    }

    public async Task<MasterLookupsResponse> GetLookupsAsync(bool forceRefresh = false) =>
        (await GetSnapshotAsync(forceRefresh)).Lookups;

    public async Task<MasterEnumsResponse> GetEnumsAsync(bool forceRefresh = false) =>
        (await GetSnapshotAsync(forceRefresh)).Lookups.Enums!;

    public async Task<string?> GetItemImageUrlAsync(string kodeBarang)
    {
        if (string.IsNullOrWhiteSpace(kodeBarang)) return null;
        var snap = await GetSnapshotAsync();
        return snap.ByKode.TryGetValue(kodeBarang.Trim(), out var item) ? item.Gambar : null;
    }

    public async Task<Dictionary<string, string?>> GetItemImageMapAsync()
    {
        var snap = await GetSnapshotAsync();
        var map = new Dictionary<string, string?>(snap.ByKode.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in snap.ByKode)
        {
            if (!string.IsNullOrWhiteSpace(kv.Value.Gambar))
                map[kv.Key] = kv.Value.Gambar;
        }
        return map;
    }

    public async Task<ScannedItemResponse?> ScanByCodeAsync(string code, bool forceRefresh = false)
    {
        var key = code?.Trim();
        if (string.IsNullOrEmpty(key)) return null;

        var snap = await GetSnapshotAsync(forceRefresh);
        if (snap.ByKode.TryGetValue(key, out var byKode))
            return BuildScanned(byKode, key, "PLU", byKode.Satuan, 1, byKode.HrgJual);
        if (snap.ByBarcode2.TryGetValue(key, out var byBc2))
            return BuildScanned(byBc2, key, "BARCODE2", byBc2.Satuan, 1, byBc2.HrgJual);
        if (snap.ByBarcode.TryGetValue(key, out var byBc))
            return BuildScanned(byBc, key, "BARCODE", byBc.Satuan, 1, byBc.HrgJual);
        if (snap.ByUnitBarcode.TryGetValue(key, out var byUnit))
        {
            var (item, unit) = byUnit;
            decimal unitPrice = unit.HrgPersatuan > 0m
                ? unit.HrgPersatuan * unit.JmlKonversi
                : item.HrgJual * unit.JmlKonversi;
            return BuildScanned(item, key, "SBARCODE", unit.KodeSatuan, unit.JmlKonversi, unitPrice);
        }
        if (PricingPromoService.TryParseScaleBarcode(key, out var plu5, out var pluTrim, out _))
        {
            if (snap.ByKode.TryGetValue(plu5, out var s5) || snap.ByBarcode.TryGetValue(plu5, out s5))
                return BuildScanned(s5, key, "SCALE_PLU", s5.Satuan, 1, s5.HrgJual);
            if (snap.ByKode.TryGetValue(pluTrim, out var st) || snap.ByBarcode.TryGetValue(pluTrim, out st))
                return BuildScanned(st, key, "SCALE_PLU", st.Satuan, 1, st.HrgJual);
        }

        return null;
    }

    private static ScannedItemResponse BuildScanned(
        CatalogItem item,
        string matchedCode,
        string matchSource,
        string satuanJual,
        int jmlKonversi,
        decimal hrgJualSatuan) => new(
        KodeBarang: item.KodeBarang,
        NamaBarang: item.NamaBarang,
        MatchedCode: matchedCode,
        MatchSource: matchSource,
        SatuanDasar: item.Satuan,
        SatuanJual: satuanJual,
        JmlKonversi: jmlKonversi,
        HrgBeli: item.HrgBeli,
        HrgJualDasar: item.HrgJual,
        HrgJualSatuan: hrgJualSatuan,
        StokAkhir: item.StokAkhir,
        Aktif: item.Aktif,
        Gambar: item.Gambar,
        Levels: item.Levels,
        Tiers: item.Tiers,
        Units: item.Units,
        Konsinyasi: item.Konsinyasi,
        Pemasok: item.Pemasok,
        Barcode: item.Barcode);

    public async Task<(List<LabelRenderItem> Items, string CompanyName)> GetLabelItemsAsync(IEnumerable<BarcodePdfItem> requests, bool forceRefresh = false)
    {
        var snap = await GetSnapshotAsync(forceRefresh);
        var result = new List<LabelRenderItem>();
        var groupMap = snap.Lookups.Groups.ToDictionary(g => g.Kode, g => g.Nama, StringComparer.OrdinalIgnoreCase);

        foreach (var req in requests)
        {
            var code = req.KodeBarang?.Trim();
            if (string.IsNullOrEmpty(code)) continue;
            if (!snap.ByKode.TryGetValue(code, out var item)) continue;

            // Paritas query FrmViewPriceTag di KASIR.exe: FIRST 1 konversi_satuan ORDER BY jml_konversi
            var firstUnit = item.Units.OrderBy(u => u.JmlKonversi).FirstOrDefault();
            decimal hrgKonversi = firstUnit is not null && firstUnit.JmlKonversi > 0 && firstUnit.HrgPersatuan > 0
                ? firstUnit.JmlKonversi * firstUnit.HrgPersatuan
                : 0m;
            string satuanKonversi = firstUnit is not null && firstUnit.JmlKonversi > 0
                ? $"{firstUnit.KodeSatuan} (isi {firstUnit.JmlKonversi})"
                : string.Empty;

            string namaKelompok = !string.IsNullOrWhiteSpace(item.Kelompok) && groupMap.TryGetValue(item.Kelompok, out var gn)
                ? gn
                : item.Kelompok;

            var tier1 = item.Tiers.Count > 0 ? item.Tiers[0] : null;
            int min1 = tier1?.MinQty ?? 0;
            int max1 = tier1?.MaxQty ?? 0;

            int copies = Math.Clamp(req.Copies, 1, 500);
            var labelItem = new LabelRenderItem(
                item.KodeBarang,
                item.Barcode,
                item.Barcode2,
                item.NamaBarang,
                item.Alias,
                item.Satuan,
                item.KodeRak,
                item.HrgJual,
                item.HrgTingkat1,
                min1,
                max1,
                hrgKonversi,
                satuanKonversi,
                namaKelompok);
            for (int i = 0; i < copies; i++)
                result.Add(labelItem);
        }
        return (result, snap.NamaPerusahaan);
    }

    public async Task<List<SelectedCatalogExportRow>> GetExportRowsAsync(IEnumerable<string> codes, bool forceRefresh = false)
    {
        var snap = await GetSnapshotAsync(forceRefresh);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<SelectedCatalogExportRow>();
        foreach (var raw in codes)
        {
            var code = raw?.Trim();
            if (string.IsNullOrEmpty(code) || !seen.Add(code)) continue;
            if (!snap.ByKode.TryGetValue(code, out var item)) continue;
            rows.Add(new SelectedCatalogExportRow(
                item.KodeBarang,
                item.Barcode,
                item.NamaBarang,
                item.Satuan,
                item.KodeRak,
                item.Pemasok,
                item.HrgBeli,
                item.HrgJual,
                item.StokAkhir,
                item.NilaiStok,
                item.Aktif));
        }
        return rows;
    }

    private static IEnumerable<CatalogItem> ApplyFilter(
        IEnumerable<CatalogItem> source,
        string? q,
        bool includeInactive,
        string? divisi,
        string? kelompok,
        string? jenis,
        string? konsinyasi,
        string? stockStatus,
        string? satuan = null,
        string? rak = null,
        string? pemasok = null,
        string? searchBy = null)
    {
        var query = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        var sb = string.IsNullOrWhiteSpace(searchBy) ? string.Empty : searchBy.Trim().ToUpperInvariant();
        var div = string.IsNullOrWhiteSpace(divisi) ? null : divisi.Trim();
        var kel = string.IsNullOrWhiteSpace(kelompok) ? null : kelompok.Trim();
        var sat = string.IsNullOrWhiteSpace(satuan) ? null : satuan.Trim();
        var rk = string.IsNullOrWhiteSpace(rak) ? null : rak.Trim();
        var pms = string.IsNullOrWhiteSpace(pemasok) ? null : pemasok.Trim();
        var jns = string.IsNullOrWhiteSpace(jenis) || string.Equals(jenis.Trim(), "all", StringComparison.OrdinalIgnoreCase) ? null : jenis.Trim();
        int? konsi = konsinyasi?.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "konsinyasi" => 1,
            "0" or "false" or "bukan" => 0,
            _ => null
        };
        var st = string.IsNullOrWhiteSpace(stockStatus) ? "all" : stockStatus.Trim().ToLowerInvariant();
        var expLimit = DateTime.Today.AddDays(60);

        foreach (var item in source)
        {
            if (!includeInactive && item.Aktif != 1) continue;
            if (div is not null && !string.Equals(item.Divisi, div, StringComparison.OrdinalIgnoreCase)) continue;
            if (kel is not null && !string.Equals(item.Kelompok, kel, StringComparison.OrdinalIgnoreCase)) continue;
            if (sat is not null && !string.Equals(item.Satuan, sat, StringComparison.OrdinalIgnoreCase)) continue;
            if (rk is not null && !string.Equals(item.KodeRak, rk, StringComparison.OrdinalIgnoreCase)) continue;
            if (pms is not null && !string.Equals(item.Pemasok, pms, StringComparison.OrdinalIgnoreCase)) continue;
            if (jns is not null && !string.Equals(item.Jenis, jns, StringComparison.OrdinalIgnoreCase)) continue;
            if (konsi.HasValue && item.Konsinyasi != konsi.Value) continue;

            if (query is not null)
            {
                bool matched = sb switch
                {
                    "NAMA" or "NAMA_BARANG" => item.NamaBarang.Contains(query, StringComparison.OrdinalIgnoreCase),
                    "KODE" or "KODE_BARANG" => item.KodeBarang.Contains(query, StringComparison.OrdinalIgnoreCase),
                    "BARCODE" => item.Barcode.Contains(query, StringComparison.OrdinalIgnoreCase)
                                 || item.Barcode2.Contains(query, StringComparison.OrdinalIgnoreCase),
                    _ => item.NamaBarang.Contains(query, StringComparison.OrdinalIgnoreCase)
                         || item.KodeBarang.Contains(query, StringComparison.OrdinalIgnoreCase)
                         || item.Barcode.Contains(query, StringComparison.OrdinalIgnoreCase)
                         || item.Barcode2.Contains(query, StringComparison.OrdinalIgnoreCase)
                };
                if (!matched) continue;
            }

            switch (st)
            {
                case "low":
                    if (!(item.StokMin > 0m && item.StokAkhir > 0m && item.StokAkhir <= item.StokMin)) continue;
                    break;
                case "zero":
                    if (item.StokAkhir > 0m) continue;
                    break;
                case "over":
                    if (!(item.StokMaks > 0m && item.StokAkhir > item.StokMaks)) continue;
                    break;
                case "expiring":
                    if (!item.ExpDate.HasValue || item.ExpDate.Value.Date > expLimit) continue;
                    break;
            }

            yield return item;
        }
    }

    public async Task<object> GetInventorySummaryAsync(
        string? gudang = null,
        string? q = null,
        string? divisi = null,
        string? kelompok = null,
        string? stockStatus = null,
        CancellationToken ct = default)
    {
        var snap = await GetSnapshotAsync(false);
        var g = string.IsNullOrWhiteSpace(gudang) ? null : gudang.Trim();
        var query = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        var div = string.IsNullOrWhiteSpace(divisi) ? null : divisi.Trim();
        var kel = string.IsNullOrWhiteSpace(kelompok) ? null : kelompok.Trim();
        var st = string.IsNullOrWhiteSpace(stockStatus) ? null : stockStatus.Trim().ToLowerInvariant();
        var cutoff30 = DateTime.Today.AddDays(30);

        int totalSku = 0, lowStock = 0, emptyOrMinus = 0, expiring30 = 0;
        decimal totalValue = 0m, totalValuePositive = 0m;

        foreach (var item in snap.Items)
        {
            if (item.Aktif != 1) continue;
            if (div is not null && !string.Equals(item.Divisi, div, StringComparison.OrdinalIgnoreCase)) continue;
            if (kel is not null && !string.Equals(item.Kelompok, kel, StringComparison.OrdinalIgnoreCase)) continue;

            if (query is not null &&
                !item.NamaBarang.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.KodeBarang.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.Barcode.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.Barcode2.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.KodeCari.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            decimal stok;
            if (g is not null)
            {
                if (!snap.WarehouseStocksByItem.TryGetValue(item.KodeBarang, out var whList)) continue;
                var match = whList.FirstOrDefault(w => string.Equals(w.Gudang, g, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrEmpty(match.Gudang)) continue;
                stok = match.Stok;
            }
            else
            {
                stok = item.StokAkhir;
            }

            switch (st)
            {
                case "low":
                    if (!(stok > 0m && item.StokMin > 0m && stok <= item.StokMin)) continue;
                    break;
                case "empty":
                    if (stok > 0m) continue;
                    break;
                case "over":
                    if (!(item.StokMaks > 0m && stok > item.StokMaks)) continue;
                    break;
                case "normal":
                    if (stok <= 0m || (item.StokMin > 0m && stok <= item.StokMin) || (item.StokMaks > 0m && stok > item.StokMaks)) continue;
                    break;
                case "expiring":
                    if (!item.ExpDate.HasValue || item.ExpDate.Value.Date > cutoff30) continue;
                    break;
            }

            totalSku++;
            if (stok <= 0m) emptyOrMinus++;
            else if (item.StokMin > 0m && stok <= item.StokMin) lowStock++;
            if (item.ExpDate.HasValue && item.ExpDate.Value.Date <= cutoff30) expiring30++;

            decimal unitCost = item.Hpp > 0m ? item.Hpp : item.HrgBeli;
            totalValue += stok * unitCost;
            if (stok > 0m) totalValuePositive += stok * unitCost;
        }

        return new
        {
            totalSku,
            lowStock,
            emptyOrMinusStock = emptyOrMinus,
            expiring30Days = expiring30,
            totalStockValue = totalValue,
            totalStockValuePositive = totalValuePositive
        };
    }

    private static List<(CatalogItem Item, string Gudang, decimal Stok, decimal Nilai, string Status)> FilterAndSortInventoryStock(
        CatalogSnapshot snap,
        string? gudang,
        string? q,
        string? divisi,
        string? kelompok,
        string? stockStatus,
        string? sortBy,
        string? sortDir)
    {
        var g = string.IsNullOrWhiteSpace(gudang) ? null : gudang.Trim();
        var query = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        var div = string.IsNullOrWhiteSpace(divisi) ? null : divisi.Trim();
        var kel = string.IsNullOrWhiteSpace(kelompok) ? null : kelompok.Trim();
        var st = string.IsNullOrWhiteSpace(stockStatus) ? null : stockStatus.Trim().ToLowerInvariant();
        var cutoff30 = DateTime.Today.AddDays(30);

        var candidates = new List<(CatalogItem Item, string Gudang, decimal Stok, decimal Nilai, string Status)>(snap.Items.Count);
        foreach (var item in snap.Items)
        {
            if (item.Aktif != 1) continue;
            if (div is not null && !string.Equals(item.Divisi, div, StringComparison.OrdinalIgnoreCase)) continue;
            if (kel is not null && !string.Equals(item.Kelompok, kel, StringComparison.OrdinalIgnoreCase)) continue;

            if (query is not null &&
                !item.NamaBarang.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.KodeBarang.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.Barcode.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.Barcode2.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.KodeCari.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string whLabel;
            decimal stok;
            if (g is not null)
            {
                if (!snap.WarehouseStocksByItem.TryGetValue(item.KodeBarang, out var whList)) continue;
                var match = whList.FirstOrDefault(w => string.Equals(w.Gudang, g, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrEmpty(match.Gudang)) continue;
                whLabel = match.Gudang;
                stok = match.Stok;
            }
            else
            {
                // Always show ALL active items from BARANG using authoritative STOK_AKHIR
                stok = item.StokAkhir;
                whLabel = snap.WarehouseStocksByItem.TryGetValue(item.KodeBarang, out var whList) && whList.Count > 0
                    ? string.Join(", ", whList.Select(w => w.Gudang).Distinct(StringComparer.OrdinalIgnoreCase))
                    : "UTAMA";
            }

            switch (st)
            {
                case "low":
                    if (!(stok > 0m && item.StokMin > 0m && stok <= item.StokMin)) continue;
                    break;
                case "empty":
                    if (stok > 0m) continue;
                    break;
                case "over":
                    if (!(item.StokMaks > 0m && stok > item.StokMaks)) continue;
                    break;
                case "normal":
                    if (stok <= 0m || (item.StokMin > 0m && stok <= item.StokMin) || (item.StokMaks > 0m && stok > item.StokMaks)) continue;
                    break;
                case "expiring":
                    if (!item.ExpDate.HasValue || item.ExpDate.Value.Date > cutoff30) continue;
                    break;
            }

            var status = stok <= 0m ? "Habis"
                : (item.StokMin > 0m && stok <= item.StokMin ? "Kritis"
                : (item.StokMaks > 0m && stok > item.StokMaks ? "Over" : "Aman"));
            decimal unitCost = item.Hpp > 0m ? item.Hpp : item.HrgBeli;
            var nilai = stok * unitCost;
            candidates.Add((item, whLabel, stok, nilai, status));
        }

        bool desc = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);
        IEnumerable<(CatalogItem Item, string Gudang, decimal Stok, decimal Nilai, string Status)> sorted = sortBy?.ToLowerInvariant() switch
        {
            "col1" => desc ? candidates.OrderByDescending(x => x.Item.KodeBarang, StringComparer.OrdinalIgnoreCase) : candidates.OrderBy(x => x.Item.KodeBarang, StringComparer.OrdinalIgnoreCase),
            "col3" => desc ? candidates.OrderByDescending(x => x.Gudang, StringComparer.OrdinalIgnoreCase) : candidates.OrderBy(x => x.Gudang, StringComparer.OrdinalIgnoreCase),
            "col4" => desc ? candidates.OrderByDescending(x => x.Stok) : candidates.OrderBy(x => x.Stok),
            "col5" => desc ? candidates.OrderByDescending(x => x.Item.StokMin) : candidates.OrderBy(x => x.Item.StokMin),
            "col6" => desc ? candidates.OrderByDescending(x => x.Nilai) : candidates.OrderBy(x => x.Nilai),
            "col7" => desc ? candidates.OrderByDescending(x => x.Item.ExpDate ?? DateTime.MinValue) : candidates.OrderBy(x => x.Item.ExpDate ?? DateTime.MaxValue),
            "status" => desc ? candidates.OrderByDescending(x => x.Status, StringComparer.OrdinalIgnoreCase) : candidates.OrderBy(x => x.Status, StringComparer.OrdinalIgnoreCase),
            _ => desc ? candidates.OrderByDescending(x => x.Item.NamaBarang, StringComparer.OrdinalIgnoreCase) : candidates.OrderBy(x => x.Item.NamaBarang, StringComparer.OrdinalIgnoreCase),
        };

        return sorted.ToList();
    }

    private static Dictionary<string, object?> MapInventoryStockRow(CatalogItem item, string whLabel, decimal stok, decimal nilai, string status) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["KODE_BARANG"] = item.KodeBarang,
            ["NAMA_BARANG"] = item.NamaBarang,
            ["KODE_GUDANG"] = whLabel,
            ["STOK_AKHIR"] = stok,
            ["SATUAN"] = item.Satuan,
            ["STOK_MIN"] = item.StokMin,
            ["STOK_MAKS"] = item.StokMaks,
            ["JML_REORDER"] = item.JmlReorder,
            ["HRG_BELI"] = item.HrgBeli,
            ["HPP"] = item.Hpp,
            ["UNIT_COST"] = item.Hpp > 0m ? item.Hpp : item.HrgBeli,
            ["NILAI_STOK"] = nilai,
            ["EXP_DATE"] = item.ExpDate,
            ["KODE_DIVISI"] = item.Divisi,
            ["KODE_KELOMPOK"] = item.Kelompok,
            ["STATUS_STOK"] = status,
            ["GAMBAR"] = item.Gambar
        };

    public async Task<List<Dictionary<string, object?>>> GetAllFilteredInventoryStockAsync(
        string? gudang = null,
        string? q = null,
        string? divisi = null,
        string? kelompok = null,
        string? stockStatus = null,
        string? sortBy = null,
        string? sortDir = null,
        CancellationToken ct = default)
    {
        var snap = await GetSnapshotAsync(false);
        var ordered = FilterAndSortInventoryStock(snap, gudang, q, divisi, kelompok, stockStatus, sortBy, sortDir);
        var rows = new List<Dictionary<string, object?>>(ordered.Count);
        foreach (var (item, whLabel, stok, nilai, status) in ordered)
            rows.Add(MapInventoryStockRow(item, whLabel, stok, nilai, status));
        return rows;
    }

    public async Task<(List<Dictionary<string, object?>> Rows, PagedMeta Meta)> GetInventoryStockAsync(
        string? gudang = null,
        string? q = null,
        string? divisi = null,
        string? kelompok = null,
        string? stockStatus = null,
        int page = 1,
        int limit = 60,
        string? sortBy = null,
        string? sortDir = null,
        CancellationToken ct = default)
    {
        var snap = await GetSnapshotAsync(false);
        limit = Math.Clamp(limit, 1, 500);
        page = Math.Max(1, page);

        var ordered = FilterAndSortInventoryStock(snap, gudang, q, divisi, kelompok, stockStatus, sortBy, sortDir);
        int total = ordered.Count;
        var pageItems = ordered.Skip((page - 1) * limit).Take(limit);

        var rows = new List<Dictionary<string, object?>>(limit);
        foreach (var (item, whLabel, stok, nilai, status) in pageItems)
            rows.Add(MapInventoryStockRow(item, whLabel, stok, nilai, status));

        return (rows, PagedMeta.Create(total, page, limit));
    }

    private static string Str(object? v) => v is null or DBNull ? string.Empty : Convert.ToString(v)?.Trim() ?? string.Empty;
    private static int Int(object? v, int fallback = 0) => v is null or DBNull ? fallback : Convert.ToInt32(v);
    private static decimal Dec(object? v) => v is null or DBNull ? 0m : Convert.ToDecimal(v);
    private static DateTime? Date(object? v) => v is null or DBNull ? null : Convert.ToDateTime(v);
}

