using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using KasirApiService.Core.Services;
using KasirApiService.Host.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KasirApiService.Host.Controllers;

[ApiController]
[Route("api/master")]
[Authorize]
public sealed class MasterController : ControllerBase
{
    private readonly IFirebirdDbFactory _db;
    private readonly MasterCatalogService _catalog;

    public MasterController(IFirebirdDbFactory db, MasterCatalogService catalog)
    {
        _db = db;
        _catalog = catalog;
    }

    private sealed class BarcodeConflictException(string message) : Exception(message);

    private static readonly HashSet<string> ValidItemTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Barang", "BHP", "Barang Gabungan", "Jasa"
    };

    // ==================== LOOKUPS & SCANNER (Android / Desktop Ready) ====================
    [HttpGet("lookups")]
    public async Task<IActionResult> GetLookups([FromQuery] bool refresh = false)
    {
        var data = await _catalog.GetLookupsAsync(refresh);
        return Ok(ApiResponse<MasterLookupsResponse>.Ok(data));
    }

    [HttpGet("items/scan/{code}")]
    public async Task<IActionResult> ScanItem(string code, [FromQuery] bool refresh = false)
    {
        var item = await _catalog.ScanByCodeAsync(code, refresh);
        if (item is null)
            return NotFound(ApiResponse<object>.Fail($"Barang dengan kode/barcode '{code.Trim()}' tidak ditemukan."));
        return Ok(ApiResponse<ScannedItemResponse>.Ok(item));
    }

    // ==================== BARANG (MN0066) ====================
    [HttpGet("items")]
    public async Task<IActionResult> GetItems(
        [FromQuery] string? q = null,
        [FromQuery] int limit = 50,
        [FromQuery] int offset = 0,
        [FromQuery] int? page = null,
        [FromQuery] bool includeInactive = false,
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] string? jenis = null,
        [FromQuery] string? konsinyasi = null,
        [FromQuery] string? stockStatus = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false)
    {
        var (rows, meta) = await _catalog.QueryItemsAsync(
            q, limit, offset, page, includeInactive, divisi, kelompok, jenis, konsinyasi, stockStatus, sortBy, sortDir, refresh);
        return Ok(ApiResponse<object>.Ok(rows, meta));
    }

    [HttpGet("items/summary")]
    public async Task<IActionResult> GetItemsSummary(
        [FromQuery] string? q = null,
        [FromQuery] bool includeInactive = false,
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] string? jenis = null,
        [FromQuery] string? konsinyasi = null,
        [FromQuery] string? stockStatus = null,
        [FromQuery] bool refresh = false)
    {
        var summary = await _catalog.GetSummaryAsync(
            q, includeInactive, divisi, kelompok, jenis, konsinyasi, stockStatus, refresh);
        return Ok(ApiResponse<ItemsSummaryResponse>.Ok(summary));
    }

    [HttpGet("items/next-plu")]
    public async Task<IActionResult> GetNextPlu(
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var next = await ComputeNextPluAsync(conn, divisi, kelompok);
        return Ok(ApiResponse<NextPluResponse>.Ok(next));
    }

    [HttpGet("items/{kode}")]
    public async Task<IActionResult> GetItemByCode(string kode)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var raw = await conn.QueryFirstOrDefaultAsync<dynamic>("""
            SELECT FIRST 1 * FROM BARANG
            WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)
               OR UPPER(TRIM(BARCODE)) = UPPER(@K)
               OR UPPER(TRIM(BARCODE2)) = UPPER(@K)
            """, new { K = kode.Trim() });

        if (raw is null) return NotFound(ApiResponse<object>.Fail("Barang tidak ditemukan."));
        var dict = new Dictionary<string, object?>((IDictionary<string, object?>)raw, StringComparer.OrdinalIgnoreCase);
        string kb = Convert.ToString(dict.GetValueOrDefault("KODE_BARANG"))?.Trim() ?? kode.Trim();
        // Hindari serialisasi BLOB binary mentah ke JSON string (ItemDto.Gambar bertipe string?)
        bool hasGambar = dict.TryGetValue("GAMBAR", out var gbrVal) && gbrVal is not null && gbrVal is not DBNull
            && (gbrVal is not byte[] b || b.Length > 0)
            && (gbrVal is not string s || !string.IsNullOrWhiteSpace(s));
        dict["GAMBAR"] = hasGambar ? $"/api/master/items/{Uri.EscapeDataString(kb)}/image" : null;

        var konversi = await conn.QueryAsync("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(KODE_SATUAN) AS KODE_SATUAN,
                   COALESCE(JML_KONVERSI, 1) AS JML_KONVERSI,
                   COALESCE(HRG_PERSATUAN, 0) AS HRG_PERSATUAN,
                   TRIM(SBARCODE) AS SBARCODE
            FROM KONVERSI_SATUAN
            WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)
            ORDER BY JML_KONVERSI
            """, new { K = kb });

        var bundle = await conn.QueryAsync("""
            SELECT TRIM(bg.KODE_GABUNGAN) AS KODE_GABUNGAN,
                   TRIM(bg.KODE_BARANG) AS KODE_BARANG,
                   COALESCE(bg.JML, 1) AS JML,
                   TRIM(b.NAMA_BARANG) AS NAMA_BARANG,
                   TRIM(b.SATUAN) AS SATUAN,
                   COALESCE(b.HRG_JUAL, 0) AS HRG_JUAL
            FROM BARANG_GABUNGAN bg
            LEFT JOIN BARANG b ON UPPER(TRIM(b.KODE_BARANG)) = UPPER(TRIM(bg.KODE_BARANG))
            WHERE UPPER(TRIM(bg.KODE_GABUNGAN)) = UPPER(@K)
            ORDER BY bg.KODE_BARANG
            """, new { K = kb });

        var promos = await conn.QueryAsync("""
            SELECT TID, TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(OPERATOR) AS OPERATOR,
                   COALESCE(JUMLAH, 0) AS JUMLAH, TRIM(JENIS_DISKON) AS JENIS_DISKON,
                   COALESCE(POTONGAN_RP, 0) AS POTONGAN_RP, TRIM(POTONGAN_PERSEN) AS POTONGAN_PERSEN,
                   COALESCE(HARGA_SATUAN, 0) AS HARGA_SATUAN, TRIM(JENIS_PERIODE) AS JENIS_PERIODE,
                   DARI_TGL, SAMPAI_TGL, DARI_JAM, SAMPAI_JAM, COALESCE(STATUS, 1) AS STATUS
            FROM BARANG_DISKON_JUMLAH
            WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)
            ORDER BY TID DESC
            """, new { K = kb });

        return Ok(ApiResponse<object>.Ok(new
        {
            Item = dict,
            KonversiSatuan = konversi,
            BundleComponents = bundle,
            ActivePromos = promos
        }));
    }

    [HttpPost("items")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> UpsertItem([FromBody] UpsertItemRequest req)
    {
        if (req.HrgBeli < 0 || req.HrgJual < 0)
            return BadRequest(ApiResponse<object>.Fail("Harga beli dan harga jual tidak boleh bernilai negatif."));
        if (req.StokMin < 0 || req.StokMaks < 0)
            return BadRequest(ApiResponse<object>.Fail("Stok minimal dan maksimal tidak boleh bernilai negatif."));

        string jenis = string.IsNullOrWhiteSpace(req.Jenis) ? "Barang" : req.Jenis.Trim();
        if (!ValidItemTypes.Contains(jenis))
            return BadRequest(ApiResponse<object>.Fail("Jenis barang tidak valid (gunakan Barang, BHP, Barang Gabungan, atau Jasa)."));
        jenis = ValidItemTypes.First(t => string.Equals(t, jenis, StringComparison.OrdinalIgnoreCase));

        try
        {
            var result = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
            {
                string divisi = req.Divisi?.Trim() ?? "";
                string kelompok = req.Kelompok?.Trim() ?? "";
                string kode = req.KodeBarang?.Trim() ?? "";
                string kodeCari = req.KodeCari?.Trim() ?? "";

                if (string.IsNullOrWhiteSpace(kode))
                {
                    var next = await ComputeNextPluAsync(conn, divisi, kelompok, tx);
                    kode = next.KodeBarang;
                    kodeCari = next.KodeCari;
                    if (string.IsNullOrWhiteSpace(divisi)) divisi = next.Divisi;
                    if (string.IsNullOrWhiteSpace(kelompok)) kelompok = next.Kelompok;
                }
                else if (string.IsNullOrWhiteSpace(kodeCari))
                {
                    kodeCari = kode.Length >= 5 ? kode[^5..] : kode;
                }

                int barcodeSameAsCode = await conn.ExecuteScalarAsync<int?>(
                    "SELECT FIRST 1 COALESCE(BARCODE_SM_KODE, 1) FROM SETING", transaction: tx) ?? 1;

                string nama = string.IsNullOrWhiteSpace(req.NamaBarang) ? kode : req.NamaBarang.Trim();
                string alias = string.IsNullOrWhiteSpace(req.Alias) ? nama : req.Alias.Trim();
                if (alias.Length > 30) alias = alias[..30];
                string barcode = string.IsNullOrWhiteSpace(req.Barcode)
                    ? (barcodeSameAsCode == 1 ? kode : "")
                    : req.Barcode.Trim();
                if (string.IsNullOrEmpty(barcode)) barcode = kode;
                string barcode2 = req.Barcode2?.Trim() ?? "";
                string satuan = string.IsNullOrWhiteSpace(req.Satuan) ? "PCS" : req.Satuan.Trim();
                string pemasok = req.Pemasok?.Trim() ?? "";
                string rak = req.KodeRak?.Trim() ?? "";
                string thnProd = req.ThnProduksi?.Trim() ?? DateTime.Today.Year.ToString();
                if (thnProd.Length > 4) thnProd = thnProd[..4];
                string keterangan = req.Keterangan?.Trim() ?? "";

                decimal margin = req.Margin ?? (req.HrgBeli > 0
                    ? Math.Round((req.HrgJual - req.HrgBeli) / req.HrgBeli * 100m, 2)
                    : 0m);

                // Validasi keunikan BARCODE & BARCODE2 lintas BARANG dan KONVERSI_SATUAN.SBARCODE
                var conflict = await FindBarcodeConflictAsync(conn, kode, barcode, barcode2, tx);
                if (conflict is not null)
                    throw new BarcodeConflictException(conflict);

                DateTime? expDate = DateTime.TryParse(req.Exp, out var parsedExp) ? parsedExp.Date : null;

                var exists = await conn.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM BARANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)",
                    new { K = kode }, tx);

                if (exists > 0)
                {
                    // Paritas KASIR.exe: UPDATE tidak boleh menimpa STOK_AWAL/MASUK/KELUAR/OPNAME/AKHIR, HPP, atau TGL_BELI_AKHIR
                    await conn.ExecuteAsync("""
                        UPDATE BARANG SET
                            KODE_CARI = @Kc, NAMA_BARANG = @Nm, ALIAS = @Alias,
                            BARCODE = @Bc, BARCODE2 = @Bc2, SATUAN = @Sat,
                            DIVISI = @Div, KELOMPOK = @Kel, PEMASOK = @Pem, KODE_RAK = @Rak,
                            JENIS = @Jenis, THN_PRODUKSI = @Thn, JML_REORDER = @Reorder,
                            HRG_BELI = @Hb, MARGIN = @Margin, HRG_JUAL = @Hj,
                            STOK_MIN = @Min, STOK_MAKS = @Max, "EXP" = @Exp, KETERANGAN = @Ket,
                            CEKFISIK = @CekFisik, DPT_VOUCHER = @DptVcr, STPOIN = @StPoin,
                            POIN = @Poin, POIN_PENUKARAN = @PoinTukar, KOMISI = @Komisi,
                            KONSINYASI = @Konsi, AKTIF = @Aktif,
                            TGLUPDATE = CURRENT_DATE, JAMUPDATE = CURRENT_TIME
                        WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)
                        """, new
                    {
                        K = kode, Kc = kodeCari, Nm = nama, Alias = alias, Bc = barcode, Bc2 = barcode2,
                        Sat = satuan, Div = divisi, Kel = kelompok, Pem = pemasok, Rak = rak,
                        Jenis = jenis, Thn = thnProd, Reorder = req.JmlReorder,
                        Hb = req.HrgBeli, Margin = margin, Hj = req.HrgJual,
                        Min = req.StokMin, Max = (int)Math.Round(req.StokMaks), Exp = expDate, Ket = keterangan,
                        CekFisik = req.CekFisik != 0 ? 1 : 0,
                        DptVcr = req.DptVoucher != 0 ? 1 : 0,
                        StPoin = req.StPoin != 0 ? 1 : 0,
                        req.Poin, PoinTukar = req.PoinPenukaran, req.Komisi,
                        Konsi = req.Konsinyasi != 0 ? 1 : 0,
                        Aktif = req.Aktif != 0 ? 1 : 0
                    }, tx);
                }
                else
                {
                    // Kirim BID = NULL agar trigger BARANG_BI mengisi dari GEN_BARANG_ID (bukan DEFAULT 0)
                    decimal hppInit = req.Hpp.HasValue && req.Hpp.Value > 0 ? req.Hpp.Value : req.HrgBeli;
                    await conn.ExecuteAsync("""
                        INSERT INTO BARANG (
                            BID, KODE_BARANG, KODE_CARI, BARCODE, BARCODE2, NAMA_BARANG, ALIAS,
                            SATUAN, DIVISI, KELOMPOK, PEMASOK, KODE_RAK, JENIS, THN_PRODUKSI, JML_REORDER,
                            HRG_BELI, MARGIN, HRG_JUAL, HPP,
                            STOK_MIN, STOK_MAKS, STOK_AWAL, STOK_MASUK, STOK_KELUAR, STOK_OPNAME, STOK_AKHIR,
                            "EXP", KETERANGAN, CEKFISIK, DPT_VOUCHER, STPOIN, POIN, POIN_PENUKARAN, KOMISI,
                            KONSINYASI, STATUS_TRANS, AKTIF, TGLUPDATE, JAMUPDATE
                        ) VALUES (
                            NULL, @K, @Kc, @Bc, @Bc2, @Nm, @Alias,
                            @Sat, @Div, @Kel, @Pem, @Rak, @Jenis, @Thn, @Reorder,
                            @Hb, @Margin, @Hj, @Hpp,
                            @Min, @Max, 0, 0, 0, 0, 0,
                            @Exp, @Ket, @CekFisik, @DptVcr, @StPoin, @Poin, @PoinTukar, @Komisi,
                            @Konsi, 0, @Aktif, CURRENT_DATE, CURRENT_TIME
                        )
                        """, new
                    {
                        K = kode, Kc = kodeCari, Bc = barcode, Bc2 = barcode2, Nm = nama, Alias = alias,
                        Sat = satuan, Div = divisi, Kel = kelompok, Pem = pemasok, Rak = rak,
                        Jenis = jenis, Thn = thnProd, Reorder = req.JmlReorder,
                        Hb = req.HrgBeli, Margin = margin, Hj = req.HrgJual, Hpp = hppInit,
                        Min = req.StokMin, Max = (int)Math.Round(req.StokMaks), Exp = expDate, Ket = keterangan,
                        CekFisik = req.CekFisik != 0 ? 1 : 0,
                        DptVcr = req.DptVoucher != 0 ? 1 : 0,
                        StPoin = req.StPoin != 0 ? 1 : 0,
                        req.Poin, PoinTukar = req.PoinPenukaran, req.Komisi,
                        Konsi = req.Konsinyasi != 0 ? 1 : 0,
                        Aktif = req.Aktif != 0 ? 1 : 0
                    }, tx);
                }

                // Opsional simpan atomik Level Harga 1-5 & Harga Bertingkat 1-5
                if (req.Pricing is { } p)
                {
                    await conn.ExecuteAsync("""
                        UPDATE BARANG SET
                            MARGIN1 = @M1, MARGIN2 = @M2, MARGIN3 = @M3, MARGIN4 = @M4, MARGIN5 = @M5,
                            LEVELHRG1 = @L1, LEVELHRG2 = @L2, LEVELHRG3 = @L3, LEVELHRG4 = @L4, LEVELHRG5 = @L5,
                            HTINGKAT1MIN = @T1Min, HTINGKAT1MAX = @T1Max, HRGTINGKAT1 = @T1,
                            HTINGKAT2MIN = @T2Min, HTINGKAT2MAX = @T2Max, HRGTINGKAT2 = @T2,
                            HTINGKAT3MIN = @T3Min, HTINGKAT3MAX = @T3Max, HRGTINGKAT3 = @T3,
                            HTINGKAT4MIN = @T4Min, HTINGKAT4MAX = @T4Max, HRGTINGKAT4 = @T4,
                            HTINGKAT5MIN = @T5Min, HTINGKAT5MAX = @T5Max, HRGTINGKAT5 = @T5
                        WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)
                        """, new
                    {
                        K = kode,
                        M1 = p.Margin1, M2 = p.Margin2, M3 = p.Margin3, M4 = p.Margin4, M5 = p.Margin5,
                        L1 = p.LevelHrg1, L2 = p.LevelHrg2, L3 = p.LevelHrg3, L4 = p.LevelHrg4, L5 = p.LevelHrg5,
                        T1Min = (int)Math.Round(p.HrgTingkat1Min), T1Max = (int)Math.Round(p.HrgTingkat1Max), T1 = (int)Math.Round(p.HrgTingkat1),
                        T2Min = (int)Math.Round(p.HrgTingkat2Min), T2Max = (int)Math.Round(p.HrgTingkat2Max), T2 = (int)Math.Round(p.HrgTingkat2),
                        T3Min = (int)Math.Round(p.HrgTingkat3Min), T3Max = (int)Math.Round(p.HrgTingkat3Max), T3 = (int)Math.Round(p.HrgTingkat3),
                        T4Min = (int)Math.Round(p.HrgTingkat4Min), T4Max = (int)Math.Round(p.HrgTingkat4Max), T4 = (int)Math.Round(p.HrgTingkat4),
                        T5Min = (int)Math.Round(p.HrgTingkat5Min), T5Max = (int)Math.Round(p.HrgTingkat5Max), T5 = (int)Math.Round(p.HrgTingkat5)
                    }, tx);
                }

                // Opsional simpan atomik Multi Satuan (KONVERSI_SATUAN)
                if (req.Units is not null)
                {
                    await conn.ExecuteAsync(
                        "DELETE FROM KONVERSI_SATUAN WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)",
                        new { K = kode }, tx);

                    var seenBarcodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var u in req.Units)
                    {
                        string uSat = u.KodeSatuan?.Trim() ?? "";
                        if (string.IsNullOrEmpty(uSat)) continue;
                        int uKonv = Math.Max(1, u.JmlKonversi);
                        string uBc = u.SBarcode?.Trim() ?? "";
                        if (!string.IsNullOrEmpty(uBc))
                        {
                            if (!seenBarcodes.Add(uBc))
                                throw new BarcodeConflictException($"Barcode satuan '{uBc}' duplikat dalam daftar satuan.");
                            var uConflict = await FindUnitBarcodeConflictAsync(conn, kode, uSat, uBc, tx);
                            if (uConflict is not null)
                                throw new BarcodeConflictException(uConflict);
                        }
                        await conn.ExecuteAsync("""
                            INSERT INTO KONVERSI_SATUAN (KODE_BARANG, KODE_SATUAN, JML_KONVERSI, HRG_PERSATUAN, SBARCODE)
                            VALUES (@K, @S, @Jml, @Hrg, @Bc)
                            """, new { K = kode, S = uSat, Jml = uKonv, Hrg = u.HrgPersatuan, Bc = uBc }, tx);
                    }
                }

                // Opsional simpan atomik Barang Gabungan (BARANG_GABUNGAN)
                if (req.BundleComponents is not null)
                {
                    await conn.ExecuteAsync(
                        "DELETE FROM BARANG_GABUNGAN WHERE UPPER(TRIM(KODE_GABUNGAN)) = UPPER(@K)",
                        new { K = kode }, tx);
                    foreach (var c in req.BundleComponents)
                    {
                        if (string.IsNullOrWhiteSpace(c.KodeBarang)) continue;
                        await conn.ExecuteAsync(
                            "INSERT INTO BARANG_GABUNGAN (KODE_GABUNGAN, KODE_BARANG, JML) VALUES (@G, @B, @J)",
                            new { G = kode, B = c.KodeBarang.Trim(), J = c.Jml }, tx);
                    }
                }

                return new { KodeBarang = kode, KodeCari = kodeCari, Barcode = barcode, Saved = true, Created = exists == 0 };
            });

            _catalog.Invalidate();
            return Ok(ApiResponse<object>.Ok(result));
        }
        catch (BarcodeConflictException ex)
        {
            return Conflict(ApiResponse<object>.Fail(ex.Message));
        }
    }

    [HttpDelete("items/{kode}")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> DeleteItem(string kode)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        string k = kode.Trim();
        var used = await conn.ExecuteScalarAsync<int>("""
            SELECT (SELECT COUNT(*) FROM TRANS_JUAL_DETIL WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)) +
                   (SELECT COUNT(*) FROM TRANS_BELI_DETIL WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)) +
                   (SELECT COUNT(*) FROM BARANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K) AND COALESCE(STATUS_TRANS, 0) = 1)
            FROM RDB$DATABASE
            """, new { K = k });

        if (used > 0)
        {
            await conn.ExecuteAsync(
                "UPDATE BARANG SET AKTIF = 0, TGLUPDATE = CURRENT_DATE, JAMUPDATE = CURRENT_TIME WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)",
                new { K = k });
            _catalog.Invalidate();
            return Ok(ApiResponse<object>.Ok(new { KodeBarang = k, SoftDeleted = true }));
        }

        await _db.ExecuteInTransactionAsync(async (txConn, tx) =>
        {
            await txConn.ExecuteAsync("DELETE FROM KONVERSI_SATUAN WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)", new { K = k }, tx);
            await txConn.ExecuteAsync("DELETE FROM BARANG_GABUNGAN WHERE UPPER(TRIM(KODE_GABUNGAN)) = UPPER(@K)", new { K = k }, tx);
            await txConn.ExecuteAsync("DELETE FROM STOK_BARANG_GUDANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)", new { K = k }, tx);
            await txConn.ExecuteAsync("DELETE FROM BARANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)", new { K = k }, tx);
        });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { KodeBarang = k, SoftDeleted = false }));
    }

    [HttpPut("items/{kode}/pricing")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> UpdateItemPricing(string kode, [FromBody] ItemPricingRequest req)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            UPDATE BARANG SET
                MARGIN1 = @M1, MARGIN2 = @M2, MARGIN3 = @M3, MARGIN4 = @M4, MARGIN5 = @M5,
                LEVELHRG1 = @L1, LEVELHRG2 = @L2, LEVELHRG3 = @L3, LEVELHRG4 = @L4, LEVELHRG5 = @L5,
                HTINGKAT1MIN = @T1Min, HTINGKAT1MAX = @T1Max, HRGTINGKAT1 = @T1,
                HTINGKAT2MIN = @T2Min, HTINGKAT2MAX = @T2Max, HRGTINGKAT2 = @T2,
                HTINGKAT3MIN = @T3Min, HTINGKAT3MAX = @T3Max, HRGTINGKAT3 = @T3,
                HTINGKAT4MIN = @T4Min, HTINGKAT4MAX = @T4Max, HRGTINGKAT4 = @T4,
                HTINGKAT5MIN = @T5Min, HTINGKAT5MAX = @T5Max, HRGTINGKAT5 = @T5,
                TGLUPDATE = CURRENT_DATE, JAMUPDATE = CURRENT_TIME
            WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)
            """, new
        {
            K = kode.Trim(),
            M1 = req.Margin1, M2 = req.Margin2, M3 = req.Margin3, M4 = req.Margin4, M5 = req.Margin5,
            L1 = req.LevelHrg1, L2 = req.LevelHrg2, L3 = req.LevelHrg3, L4 = req.LevelHrg4, L5 = req.LevelHrg5,
            T1Min = (int)Math.Round(req.HrgTingkat1Min), T1Max = (int)Math.Round(req.HrgTingkat1Max), T1 = (int)Math.Round(req.HrgTingkat1),
            T2Min = (int)Math.Round(req.HrgTingkat2Min), T2Max = (int)Math.Round(req.HrgTingkat2Max), T2 = (int)Math.Round(req.HrgTingkat2),
            T3Min = (int)Math.Round(req.HrgTingkat3Min), T3Max = (int)Math.Round(req.HrgTingkat3Max), T3 = (int)Math.Round(req.HrgTingkat3),
            T4Min = (int)Math.Round(req.HrgTingkat4Min), T4Max = (int)Math.Round(req.HrgTingkat4Max), T4 = (int)Math.Round(req.HrgTingkat4),
            T5Min = (int)Math.Round(req.HrgTingkat5Min), T5Max = (int)Math.Round(req.HrgTingkat5Max), T5 = (int)Math.Round(req.HrgTingkat5)
        });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { KodeBarang = kode.Trim(), Updated = true }));
    }

    [HttpPost("items/{kode}/units")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> UpsertItemUnit(string kode, [FromBody] UnitConversionRequest req)
    {
        string cleanKode = kode.Trim();
        string cleanSat = req.KodeSatuan?.Trim() ?? "";
        string cleanBc = req.SBarcode?.Trim() ?? "";
        if (string.IsNullOrEmpty(cleanSat))
            return BadRequest(ApiResponse<object>.Fail("Kode satuan wajib diisi."));
        if (req.JmlKonversi < 1)
            return BadRequest(ApiResponse<object>.Fail("Isi konversi minimal 1."));

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        if (!string.IsNullOrEmpty(cleanBc))
        {
            var conflict = await FindUnitBarcodeConflictAsync(conn, cleanKode, cleanSat, cleanBc);
            if (conflict is not null)
                return Conflict(ApiResponse<object>.Fail(conflict));
        }

        await conn.ExecuteAsync(
            "DELETE FROM KONVERSI_SATUAN WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K) AND UPPER(TRIM(KODE_SATUAN)) = UPPER(@S)",
            new { K = cleanKode, S = cleanSat });
        await conn.ExecuteAsync("""
            INSERT INTO KONVERSI_SATUAN (KODE_BARANG, KODE_SATUAN, JML_KONVERSI, HRG_PERSATUAN, SBARCODE)
            VALUES (@K, @S, @Jml, @Hrg, @Bc)
            """, new { K = cleanKode, S = cleanSat, Jml = req.JmlKonversi, Hrg = req.HrgPersatuan, Bc = cleanBc });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { KodeBarang = cleanKode, KodeSatuan = cleanSat }));
    }

    [HttpDelete("items/{kode}/units/{satuan}")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> DeleteItemUnit(string kode, string satuan)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync(
            "DELETE FROM KONVERSI_SATUAN WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K) AND UPPER(TRIM(KODE_SATUAN)) = UPPER(@S)",
            new { K = kode.Trim(), S = satuan.Trim() });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { KodeBarang = kode.Trim(), KodeSatuan = satuan.Trim(), Deleted = true }));
    }

    [HttpDelete("items/{kode}/image")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> DeleteItemImage(string kode)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync(
            "UPDATE BARANG SET GAMBAR = NULL, TGLUPDATE = CURRENT_DATE, JAMUPDATE = CURRENT_TIME WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)",
            new { K = kode.Trim() });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { KodeBarang = kode.Trim(), Deleted = true }));
    }

    private static (string Where, object Param) BuildItemFilter(
        string? q,
        bool includeInactive,
        string? divisi,
        string? kelompok,
        string? jenis,
        string? konsinyasi,
        string? stockStatus)
    {
        var st = string.IsNullOrWhiteSpace(stockStatus) ? "all" : stockStatus.Trim().ToLowerInvariant();
        var stockClause = st switch
        {
            "low" => "AND COALESCE(STOK_MIN, 0) > 0 AND COALESCE(STOK_AKHIR, 0) > 0 AND COALESCE(STOK_AKHIR, 0) <= COALESCE(STOK_MIN, 0)",
            "zero" => "AND COALESCE(STOK_AKHIR, 0) <= 0",
            "over" => "AND COALESCE(STOK_MAKS, 0) > 0 AND COALESCE(STOK_AKHIR, 0) > COALESCE(STOK_MAKS, 0)",
            "expiring" => "AND \"EXP\" IS NOT NULL AND \"EXP\" <= DATEADD(60 DAY TO CURRENT_DATE)",
            _ => ""
        };

        var konsiFilter = konsinyasi?.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "konsinyasi" => (int?)1,
            "0" or "false" or "bukan" => (int?)0,
            _ => null
        };

        var where = $"""
            (@Inc = 1 OR COALESCE(AKTIF, 1) = 1)
            AND (@Q IS NULL
                 OR UPPER(NAMA_BARANG) CONTAINING UPPER(@Q)
                 OR UPPER(KODE_BARANG) CONTAINING UPPER(@Q)
                 OR UPPER(BARCODE) CONTAINING UPPER(@Q)
                 OR UPPER(COALESCE(BARCODE2, '')) CONTAINING UPPER(@Q))
            AND (@Div IS NULL OR TRIM(DIVISI) = @Div)
            AND (@Kel IS NULL OR TRIM(KELOMPOK) = @Kel)
            AND (@Jns IS NULL OR UPPER(COALESCE(NULLIF(TRIM(JENIS), ''), 'Barang')) = UPPER(@Jns))
            AND (@Konsi IS NULL OR COALESCE(KONSINYASI, 0) = @Konsi)
            {stockClause}
            """;

        var param = new
        {
            Q = string.IsNullOrWhiteSpace(q) ? null : q.Trim(),
            Inc = includeInactive ? 1 : 0,
            Div = string.IsNullOrWhiteSpace(divisi) ? null : divisi.Trim(),
            Kel = string.IsNullOrWhiteSpace(kelompok) ? null : kelompok.Trim(),
            Jns = string.IsNullOrWhiteSpace(jenis) || string.Equals(jenis.Trim(), "all", StringComparison.OrdinalIgnoreCase) ? null : jenis.Trim(),
            Konsi = konsiFilter
        };

        return (where, param);
    }

    private static async Task<NextPluResponse> ComputeNextPluAsync(System.Data.Common.DbConnection conn, string? divisi, string? kelompok, System.Data.Common.DbTransaction? tx = null)
    {
        string divKode = string.IsNullOrWhiteSpace(divisi)
            ? (await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_DIVISI) FROM DIVISI ORDER BY KODE_DIVISI", transaction: tx) ?? "01")
            : divisi.Trim();
        string kelKode = string.IsNullOrWhiteSpace(kelompok)
            ? (await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_KELOMPOK) FROM KELOMPOK WHERE TRIM(KODE_DIVISI) = @D ORDER BY KODE_KELOMPOK", new { D = divKode }, tx)
                ?? await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_KELOMPOK) FROM KELOMPOK ORDER BY KODE_KELOMPOK", transaction: tx)
                ?? "001")
            : kelompok.Trim();

        string divIdx = (await conn.ExecuteScalarAsync<string?>(
            "SELECT FIRST 1 COALESCE(NULLIF(TRIM(KODE_INDEX), ''), TRIM(KODE_DIVISI)) FROM DIVISI WHERE TRIM(KODE_DIVISI) = @D",
            new { D = divKode }, tx)) ?? divKode;
        string kelIdx = (await conn.ExecuteScalarAsync<string?>(
            "SELECT FIRST 1 COALESCE(NULLIF(TRIM(KODE_INDEX), ''), TRIM(KODE_KELOMPOK)) FROM KELOMPOK WHERE TRIM(KODE_KELOMPOK) = @K",
            new { K = kelKode }, tx)) ?? kelKode;

        divIdx = divIdx.Trim().PadLeft(2, '0');
        if (divIdx.Length > 2) divIdx = divIdx[^2..];
        kelIdx = kelIdx.Trim().PadLeft(3, '0');
        if (kelIdx.Length > 3) kelIdx = kelIdx[^3..];

        string prefix = $"{divIdx}{kelIdx}";
        var existingCodes = await conn.QueryAsync<string>(
            "SELECT TRIM(KODE_BARANG) FROM BARANG WHERE KODE_BARANG STARTING WITH @P",
            new { P = prefix }, tx);

        int maxSeq = 0;
        foreach (var c in existingCodes)
        {
            if (c.Length >= prefix.Length + 1 && int.TryParse(c[prefix.Length..], out int seq) && seq > maxSeq)
                maxSeq = seq;
        }

        var existingCari = await conn.QueryAsync<string?>(
            "SELECT TRIM(KODE_CARI) FROM BARANG WHERE TRIM(DIVISI) = @D AND TRIM(KELOMPOK) = @K AND KODE_CARI IS NOT NULL",
            new { D = divKode, K = kelKode }, tx);
        foreach (var c in existingCari)
        {
            if (!string.IsNullOrWhiteSpace(c) && int.TryParse(c, out int seq) && seq > maxSeq)
                maxSeq = seq;
        }

        int nextSeq = maxSeq + 1;
        string kodeCari = nextSeq.ToString("D5");
        string kodeBarang = $"{prefix}{kodeCari}";

        int barcodeSameAsCode = await conn.ExecuteScalarAsync<int?>(
            "SELECT FIRST 1 COALESCE(BARCODE_SM_KODE, 1) FROM SETING", transaction: tx) ?? 1;

        return new NextPluResponse(kodeBarang, kodeCari, barcodeSameAsCode == 1 ? kodeBarang : "", divKode, kelKode);
    }

    private static async Task<string?> FindBarcodeConflictAsync(System.Data.Common.DbConnection conn, string selfKode, string barcode, string barcode2, System.Data.Common.DbTransaction? tx = null)
    {
        var checks = new List<string>();
        if (!string.IsNullOrWhiteSpace(barcode)) checks.Add(barcode.Trim());
        if (!string.IsNullOrWhiteSpace(barcode2) && !string.Equals(barcode2.Trim(), barcode.Trim(), StringComparison.OrdinalIgnoreCase))
            checks.Add(barcode2.Trim());

        foreach (var bc in checks)
        {
            var otherBarang = await conn.ExecuteScalarAsync<string?>("""
                SELECT FIRST 1 TRIM(KODE_BARANG) || ' (' || TRIM(COALESCE(NAMA_BARANG, '')) || ')'
                FROM BARANG
                WHERE UPPER(TRIM(KODE_BARANG)) <> UPPER(@Self)
                  AND (UPPER(TRIM(COALESCE(BARCODE, ''))) = UPPER(@Bc)
                    OR UPPER(TRIM(COALESCE(BARCODE2, ''))) = UPPER(@Bc))
                """, new { Self = selfKode, Bc = bc }, tx);

            if (!string.IsNullOrWhiteSpace(otherBarang))
                return $"Barcode '{bc}' sudah digunakan oleh barang {otherBarang}.";

            var otherUnit = await conn.ExecuteScalarAsync<string?>("""
                SELECT FIRST 1 TRIM(KODE_BARANG) || ' [' || TRIM(KODE_SATUAN) || ']'
                FROM KONVERSI_SATUAN
                WHERE UPPER(TRIM(COALESCE(SBARCODE, ''))) = UPPER(@Bc)
                """, new { Bc = bc }, tx);

            if (!string.IsNullOrWhiteSpace(otherUnit))
                return $"Barcode '{bc}' sudah digunakan pada satuan konversi barang {otherUnit}.";
        }
        return null;
    }

    private static async Task<string?> FindUnitBarcodeConflictAsync(System.Data.Common.DbConnection conn, string selfKode, string selfSatuan, string sBarcode, System.Data.Common.DbTransaction? tx = null)
    {
        var otherBarang = await conn.ExecuteScalarAsync<string?>("""
            SELECT FIRST 1 TRIM(KODE_BARANG) || ' (' || TRIM(COALESCE(NAMA_BARANG, '')) || ')'
            FROM BARANG
            WHERE UPPER(TRIM(COALESCE(BARCODE, ''))) = UPPER(@Bc)
               OR UPPER(TRIM(COALESCE(BARCODE2, ''))) = UPPER(@Bc)
            """, new { Bc = sBarcode }, tx);

        if (!string.IsNullOrWhiteSpace(otherBarang))
            return $"Barcode satuan '{sBarcode}' sudah digunakan oleh barang {otherBarang}.";

        var otherUnit = await conn.ExecuteScalarAsync<string?>("""
            SELECT FIRST 1 TRIM(KODE_BARANG) || ' [' || TRIM(KODE_SATUAN) || ']'
            FROM KONVERSI_SATUAN
            WHERE UPPER(TRIM(COALESCE(SBARCODE, ''))) = UPPER(@Bc)
              AND NOT (UPPER(TRIM(KODE_BARANG)) = UPPER(@Self) AND UPPER(TRIM(KODE_SATUAN)) = UPPER(@Sat))
            """, new { Bc = sBarcode, Self = selfKode, Sat = selfSatuan }, tx);

        if (!string.IsNullOrWhiteSpace(otherUnit))
            return $"Barcode satuan '{sBarcode}' sudah digunakan pada satuan konversi barang {otherUnit}.";

        return null;
    }

    [HttpPut("items/{kode}/bundle")]
    [RequireMenu("MN0046")]
    public async Task<IActionResult> SetBundleComponents(string kode, [FromBody] List<BundleComponentRequest> components)
    {
        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("DELETE FROM BARANG_GABUNGAN WHERE TRIM(KODE_GABUNGAN) = @K", new { K = kode.Trim() }, tx);
            foreach (var c in components)
            {
                await conn.ExecuteAsync("INSERT INTO BARANG_GABUNGAN (KODE_GABUNGAN, KODE_BARANG, JML) VALUES (@G, @B, @J)",
                    new { G = kode.Trim(), B = c.KodeBarang.Trim(), J = c.Jml }, tx);
            }
        });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { KodeGabungan = kode.Trim(), Count = components.Count }));
    }

    [HttpPost("items/{kode}/image")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> UploadItemImage(string kode, IFormFile file)
    {
        if (file is null || file.Length == 0)
            return BadRequest(ApiResponse<object>.Fail("File gambar kosong."));
        if (file.Length > 10 * 1024 * 1024)
            return BadRequest(ApiResponse<object>.Fail("Ukuran gambar maksimal 10 MB."));

        string cleanKode = kode.Trim();
        await using var ms = new MemoryStream();
        await file.CopyToAsync(ms);
        var bytes = ms.ToArray();

        string? contentType = DetectImageContentType(bytes);
        if (contentType is null)
            return BadRequest(ApiResponse<object>.Fail("Format gambar tidak didukung (gunakan JPG, PNG, GIF, BMP, atau WEBP)."));

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        int updated = await conn.ExecuteAsync(
            "UPDATE BARANG SET GAMBAR = @Img WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)",
            new { Img = bytes, K = cleanKode });
        if (updated == 0)
            return NotFound(ApiResponse<object>.Fail("Barang tidak ditemukan."));

        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new
        {
            KodeBarang = cleanKode,
            Bytes = bytes.Length,
            ContentType = contentType,
            ImageUrl = $"/api/master/items/{Uri.EscapeDataString(cleanKode)}/image"
        }));
    }

    [HttpGet("items/{kode}/image")]
    [AllowAnonymous]
    public async Task<IActionResult> GetItemImage(string kode)
    {
        string cleanKode = kode.Trim();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        // Baca BARANG.GAMBAR sebagai BLOB binary mentah (tanpa TRIM agar tidak merusak data gambar)
        var blob = await conn.ExecuteScalarAsync<byte[]?>(
            "SELECT FIRST 1 GAMBAR FROM BARANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)",
            new { K = cleanKode });

        if (blob is { Length: > 0 })
        {
            var detected = DetectImageContentType(blob);
            if (detected is not null)
            {
                string etag = ComputeETag(blob);
                Response.Headers.ETag = etag;
                Response.Headers.CacheControl = "public, max-age=60";
                if (Request.Headers.IfNoneMatch.Any(v => string.Equals(v?.Trim(), etag, StringComparison.Ordinal)))
                    return StatusCode(StatusCodes.Status304NotModified);
                return File(blob, detected);
            }

            // Kompatibilitas mundur jika baris lama berisi teks nama file
            if (blob.Length <= 260)
            {
                var text = System.Text.Encoding.UTF8.GetString(blob).Trim('\0', ' ', '\r', '\n', '\t');
                var safeName = Path.GetFileName(text);
                if (!string.IsNullOrWhiteSpace(safeName))
                {
                    var legacyPath = FindImageFile(safeName);
                    if (legacyPath is not null)
                        return PhysicalFile(legacyPath, GetContentTypeByExtension(legacyPath));
                }
            }
        }

        // Fallback file di folder _image berdasarkan kode barang
        foreach (var ext in new[] { ".jpg", ".jpeg", ".png", ".webp", ".bmp" })
        {
            var byCode = FindImageFile($"{cleanKode}{ext}");
            if (byCode is not null)
                return PhysicalFile(byCode, GetContentTypeByExtension(byCode));
        }

        var noPic = FindImageFile("NoPic.JPG") ?? FindImageFile("NoPic.jpg") ?? FindImageFile("nopic.png");
        if (noPic is not null)
            return PhysicalFile(noPic, GetContentTypeByExtension(noPic));

        return NotFound();
    }

    private string? FindImageFile(string fileName)
    {
        string[] candidateDirs =
        [
            _db.Settings.LokasiGbrProduk,
            Path.Combine(AppContext.BaseDirectory, "_image"),
            Path.Combine(Directory.GetCurrentDirectory(), "_image"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "_image"))
        ];

        foreach (var dir in candidateDirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            var candidate = Path.Combine(dir, fileName);
            if (System.IO.File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static string? DetectImageContentType(byte[] data)
    {
        if (data.Length >= 8 &&
            data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
            return "image/png";

        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return "image/jpeg";

        if (data.Length >= 6 &&
            data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x38)
            return "image/gif";

        if (data.Length >= 2 && data[0] == 0x42 && data[1] == 0x4D)
            return "image/bmp";

        if (data.Length >= 12 &&
            data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46 &&
            data[8] == 0x57 && data[9] == 0x45 && data[10] == 0x42 && data[11] == 0x50)
            return "image/webp";

        return null;
    }

    private static string ComputeETag(byte[] data)
    {
        uint hash = 2166136261u;
        for (int i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= 16777619u;
        }
        return $"\"{data.Length:X}-{hash:X8}\"";
    }

    private static string GetContentTypeByExtension(string filePath) => Path.GetExtension(filePath).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".webp" => "image/webp",
        _ => "image/jpeg"
    };

    // ==================== PEMASOK (MN0067) ====================
    [HttpGet("suppliers")]
    public async Task<IActionResult> GetSuppliers([FromQuery] string? q = null) =>
        await QueryLookupAsync("SELECT PID, TRIM(KODE_PEMASOK) AS KODE_PEMASOK, TRIM(NAMA_PEMASOK) AS NAMA_PEMASOK, ALAMAT, KOTA, NO_TLP, NO_HP, EMAIL, AKTIF FROM PEMASOK WHERE (@Q IS NULL OR UPPER(NAMA_PEMASOK) CONTAINING UPPER(@Q)) ORDER BY NAMA_PEMASOK", q);

    [HttpPost("suppliers")]
    [RequireMenu("MN0067")]
    public async Task<IActionResult> UpsertSupplier([FromBody] Dictionary<string, string?> body)
    {
        string kode = (body.GetValueOrDefault("kodePemasok") ?? "").Trim();
        if (string.IsNullOrEmpty(kode)) return BadRequest(ApiResponse<object>.Fail("kodePemasok wajib diisi."));
        string nama = body.GetValueOrDefault("namaPemasok") ?? kode;
        string alamat = body.GetValueOrDefault("alamat") ?? "";
        string kota = body.GetValueOrDefault("kota") ?? "";
        string hp = body.GetValueOrDefault("noHp") ?? "";

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            UPDATE OR INSERT INTO PEMASOK (KODE_PEMASOK, NAMA_PEMASOK, ALAMAT, KOTA, NO_HP, AKTIF)
            VALUES (@K, @Nm, @Alm, @Kt, @Hp, 1)
            MATCHING (KODE_PEMASOK)
            """, new { K = kode, Nm = nama, Alm = alamat, Kt = kota, Hp = hp });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { KodePemasok = kode }));
    }

    [HttpDelete("suppliers/{kode}")]
    [RequireMenu("MN0067")]
    public async Task<IActionResult> DeleteSupplier(string kode)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var used = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM TRANS_BELI WHERE TRIM(KODE_PEMASOK) = @K", new { K = kode.Trim() });
        if (used > 0)
        {
            await conn.ExecuteAsync("UPDATE PEMASOK SET AKTIF = 0 WHERE TRIM(KODE_PEMASOK) = @K", new { K = kode.Trim() });
            _catalog.Invalidate();
            return Ok(ApiResponse<object>.Ok(new { SoftDeleted = true }));
        }
        await conn.ExecuteAsync("DELETE FROM PEMASOK WHERE TRIM(KODE_PEMASOK) = @K", new { K = kode.Trim() });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { SoftDeleted = false }));
    }

    // ==================== PELANGGAN (MN0068) ====================
    [HttpGet("customers")]
    public async Task<IActionResult> GetCustomers([FromQuery] string? q = null) =>
        await QueryLookupAsync("SELECT PID, TRIM(KODE_PELANGGAN) AS KODE_PELANGGAN, TRIM(NAMA_PELANGGAN) AS NAMA_PELANGGAN, ALAMAT, KOTA, NO_HP, PLEVEL, POIN, AKTIF FROM PELANGGAN WHERE (@Q IS NULL OR UPPER(NAMA_PELANGGAN) CONTAINING UPPER(@Q)) ORDER BY NAMA_PELANGGAN", q);

    [HttpPost("customers")]
    [RequireMenu("MN0068")]
    public async Task<IActionResult> UpsertCustomer([FromBody] Dictionary<string, string?> body)
    {
        string kode = (body.GetValueOrDefault("kodePelanggan") ?? "").Trim();
        if (string.IsNullOrEmpty(kode)) return BadRequest(ApiResponse<object>.Fail("kodePelanggan wajib diisi."));
        string nama = body.GetValueOrDefault("namaPelanggan") ?? kode;
        string alamat = body.GetValueOrDefault("alamat") ?? "";
        string kota = body.GetValueOrDefault("kota") ?? "";
        string hp = body.GetValueOrDefault("noHp") ?? "";
        int.TryParse(body.GetValueOrDefault("plevel") ?? "1", out int plevel);

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            UPDATE OR INSERT INTO PELANGGAN (KODE_PELANGGAN, NAMA_PELANGGAN, ALAMAT, KOTA, NO_HP, PLEVEL, AKTIF)
            VALUES (@K, @Nm, @Alm, @Kt, @Hp, @Lvl, 1)
            MATCHING (KODE_PELANGGAN)
            """, new { K = kode, Nm = nama, Alm = alamat, Kt = kota, Hp = hp, Lvl = plevel });
        return Ok(ApiResponse<object>.Ok(new { KodePelanggan = kode }));
    }

    [HttpDelete("customers/{kode}")]
    [RequireMenu("MN0068")]
    public async Task<IActionResult> DeleteCustomer(string kode)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var used = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM TRANS_JUAL WHERE TRIM(KODE_PELANGGAN) = @K", new { K = kode.Trim() });
        if (used > 0)
        {
            await conn.ExecuteAsync("UPDATE PELANGGAN SET AKTIF = 0 WHERE TRIM(KODE_PELANGGAN) = @K", new { K = kode.Trim() });
            return Ok(ApiResponse<object>.Ok(new { SoftDeleted = true }));
        }
        await conn.ExecuteAsync("DELETE FROM PELANGGAN WHERE TRIM(KODE_PELANGGAN) = @K", new { K = kode.Trim() });
        return Ok(ApiResponse<object>.Ok(new { SoftDeleted = false }));
    }

    // ==================== KARYAWAN (MN0069) ====================
    [HttpGet("employees")]
    public async Task<IActionResult> GetEmployees() =>
        await QueryLookupAsync("SELECT TRIM(KODE_KARYAWAN) AS KODE_KARYAWAN, TRIM(NAMA_KARYAWAN) AS NAMA_KARYAWAN, JABATAN, NO_HP, AKTIF FROM KARYAWAN ORDER BY NAMA_KARYAWAN", null);

    [HttpPost("employees")]
    [RequireMenu("MN0069")]
    public async Task<IActionResult> UpsertEmployee([FromBody] Dictionary<string, string?> body)
    {
        string kode = (body.GetValueOrDefault("kodeKaryawan") ?? "").Trim();
        if (string.IsNullOrEmpty(kode)) return BadRequest(ApiResponse<object>.Fail("kodeKaryawan wajib diisi."));
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            UPDATE OR INSERT INTO KARYAWAN (KODE_KARYAWAN, NAMA_KARYAWAN, JABATAN, NO_HP, AKTIF)
            VALUES (@K, @Nm, @Jab, @Hp, 1)
            MATCHING (KODE_KARYAWAN)
            """, new { K = kode, Nm = body.GetValueOrDefault("namaKaryawan") ?? kode, Jab = body.GetValueOrDefault("jabatan") ?? "Kasir", Hp = body.GetValueOrDefault("noHp") ?? "" });
        return Ok(ApiResponse<object>.Ok(new { KodeKaryawan = kode }));
    }

    // ==================== SERVICE (MN0070) ====================
    [HttpGet("services")]
    public async Task<IActionResult> GetServices() =>
        await QueryLookupAsync("SELECT TRIM(KODE_SERVICE) AS KODE_SERVICE, TRIM(NAMA_SERVICE) AS NAMA_SERVICE, BIAYA, AKTIF FROM SERVICE ORDER BY NAMA_SERVICE", null);

    [HttpPost("services")]
    [RequireMenu("MN0070")]
    public async Task<IActionResult> UpsertService([FromBody] Dictionary<string, string?> body)
    {
        string kode = (body.GetValueOrDefault("kodeService") ?? "").Trim();
        if (string.IsNullOrEmpty(kode)) return BadRequest(ApiResponse<object>.Fail("kodeService wajib diisi."));
        decimal.TryParse(body.GetValueOrDefault("biaya") ?? "0", out decimal biaya);
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            UPDATE OR INSERT INTO SERVICE (KODE_SERVICE, NAMA_SERVICE, BIAYA, AKTIF)
            VALUES (@K, @Nm, @Biaya, 1)
            MATCHING (KODE_SERVICE)
            """, new { K = kode, Nm = body.GetValueOrDefault("namaService") ?? kode, Biaya = biaya });
        return Ok(ApiResponse<object>.Ok(new { KodeService = kode }));
    }

    // ==================== REFERENSI LAINNYA (MN0071–MN0077) ====================
    [HttpGet("divisions")]
    public async Task<IActionResult> GetDivisions() =>
        await QueryLookupAsync("SELECT TRIM(KODE_DIVISI) AS KODE_DIVISI, TRIM(NAMA_DIVISI) AS NAMA_DIVISI FROM DIVISI ORDER BY NAMA_DIVISI", null);

    [HttpPost("divisions")]
    [RequireMenu("MN0071")]
    public async Task<IActionResult> UpsertDivision([FromBody] Dictionary<string, string?> body) =>
        await ExecUpsertAsync("UPDATE OR INSERT INTO DIVISI (KODE_DIVISI, NAMA_DIVISI, KODE_INDEX) VALUES (@K, @Nm, @K) MATCHING (KODE_DIVISI)",
            body.GetValueOrDefault("kodeDivisi"), body.GetValueOrDefault("namaDivisi"));

    [HttpDelete("divisions/{kode}")]
    [RequireMenu("MN0071")]
    public async Task<IActionResult> DeleteDivision(string kode) =>
        await DeleteRefWithBarangGuardAsync("DIVISI", "KODE_DIVISI", "DIVISI", "Divisi", kode);

    [HttpGet("groups")]
    public async Task<IActionResult> GetGroups() =>
        await QueryLookupAsync("SELECT TRIM(KODE_KELOMPOK) AS KODE_KELOMPOK, TRIM(NAMA_KELOMPOK) AS NAMA_KELOMPOK, TRIM(KODE_DIVISI) AS KODE_DIVISI FROM KELOMPOK ORDER BY NAMA_KELOMPOK", null);

    [HttpPost("groups")]
    [RequireMenu("MN0072")]
    public async Task<IActionResult> UpsertGroup([FromBody] Dictionary<string, string?> body)
    {
        string k = (body.GetValueOrDefault("kodeKelompok") ?? "").Trim();
        if (string.IsNullOrEmpty(k)) return BadRequest(ApiResponse<object>.Fail("kodeKelompok wajib diisi."));
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("UPDATE OR INSERT INTO KELOMPOK (KODE_KELOMPOK, NAMA_KELOMPOK, KODE_INDEX, KODE_DIVISI) VALUES (@K, @Nm, @K, @Div) MATCHING (KODE_KELOMPOK)",
            new { K = k, Nm = body.GetValueOrDefault("namaKelompok") ?? k, Div = body.GetValueOrDefault("kodeDivisi") ?? "" });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { Kode = k }));
    }

    [HttpDelete("groups/{kode}")]
    [RequireMenu("MN0072")]
    public async Task<IActionResult> DeleteGroup(string kode) =>
        await DeleteRefWithBarangGuardAsync("KELOMPOK", "KODE_KELOMPOK", "KELOMPOK", "Kelompok", kode);

    [HttpGet("units")]
    public async Task<IActionResult> GetUnits() =>
        await QueryLookupAsync("SELECT TRIM(KODE_SATUAN) AS KODE_SATUAN, TRIM(NAMA_SATUAN) AS NAMA_SATUAN FROM SATUAN ORDER BY NAMA_SATUAN", null);

    [HttpPost("units")]
    [RequireMenu("MN0073")]
    public async Task<IActionResult> UpsertUnit([FromBody] Dictionary<string, string?> body) =>
        await ExecUpsertAsync("UPDATE OR INSERT INTO SATUAN (KODE_SATUAN, NAMA_SATUAN) VALUES (@K, @Nm) MATCHING (KODE_SATUAN)",
            body.GetValueOrDefault("kodeSatuan"), body.GetValueOrDefault("namaSatuan"));

    [HttpDelete("units/{kode}")]
    [RequireMenu("MN0073")]
    public async Task<IActionResult> DeleteUnit(string kode) =>
        await DeleteRefWithBarangGuardAsync("SATUAN", "KODE_SATUAN", "SATUAN", "Satuan", kode);

    [HttpGet("warehouses")]
    public async Task<IActionResult> GetWarehouses() =>
        await QueryLookupAsync("SELECT TRIM(KODE_GUDANG) AS KODE_GUDANG, TRIM(NAMA_GUDANG) AS NAMA_GUDANG, GUDANG_JUAL FROM GUDANG ORDER BY NAMA_GUDANG", null);

    [HttpPost("warehouses")]
    [RequireMenu("MN0074")]
    public async Task<IActionResult> UpsertWarehouse([FromBody] Dictionary<string, string?> body) =>
        await ExecUpsertAsync("UPDATE OR INSERT INTO GUDANG (KODE_GUDANG, NAMA_GUDANG, GUDANG_JUAL) VALUES (@K, @Nm, 1) MATCHING (KODE_GUDANG)",
            body.GetValueOrDefault("kodeGudang"), body.GetValueOrDefault("namaGudang"));

    [HttpGet("racks")]
    public async Task<IActionResult> GetRacks() =>
        await QueryLookupAsync("SELECT TRIM(KODE_RAK) AS KODE_RAK, TRIM(NAMA_RAK) AS NAMA_RAK FROM RAK ORDER BY NAMA_RAK", null);

    [HttpPost("racks")]
    [RequireMenu("MN0075")]
    public async Task<IActionResult> UpsertRack([FromBody] Dictionary<string, string?> body) =>
        await ExecUpsertAsync("UPDATE OR INSERT INTO RAK (KODE_RAK, NAMA_RAK) VALUES (@K, @Nm) MATCHING (KODE_RAK)",
            body.GetValueOrDefault("kodeRak"), body.GetValueOrDefault("namaRak"));

    [HttpDelete("racks/{kode}")]
    [RequireMenu("MN0075")]
    public async Task<IActionResult> DeleteRack(string kode) =>
        await DeleteRefWithBarangGuardAsync("RAK", "KODE_RAK", "KODE_RAK", "Rak", kode);

    [HttpGet("banks")]
    public async Task<IActionResult> GetBanks() =>
        await QueryLookupAsync("SELECT TRIM(KODE_BANK) AS KODE_BANK, TRIM(NAMA_BANK) AS NAMA_BANK, BIAYA_ADMIN FROM BANK ORDER BY NAMA_BANK", null);

    [HttpPost("banks")]
    [RequireMenu("MN0076")]
    public async Task<IActionResult> UpsertBank([FromBody] Dictionary<string, string?> body) =>
        await ExecUpsertAsync("UPDATE OR INSERT INTO BANK (KODE_BANK, NAMA_BANK, BIAYA_ADMIN) VALUES (@K, @Nm, 0) MATCHING (KODE_BANK)",
            body.GetValueOrDefault("kodeBank"), body.GetValueOrDefault("namaBank"));

    [HttpGet("branches")]
    public async Task<IActionResult> GetBranches() =>
        await QueryLookupAsync("SELECT TRIM(KODE_CABANG) AS KODE_CABANG, TRIM(NAMA_CABANG) AS NAMA_CABANG, ALAMAT, AKTIF FROM CABANG ORDER BY NAMA_CABANG", null);

    [HttpPost("branches")]
    [RequireMenu("MN0077")]
    public async Task<IActionResult> UpsertBranch([FromBody] Dictionary<string, string?> body) =>
        await ExecUpsertAsync("UPDATE OR INSERT INTO CABANG (KODE_CABANG, NAMA_CABANG, AKTIF) VALUES (@K, @Nm, 1) MATCHING (KODE_CABANG)",
            body.GetValueOrDefault("kodeCabang"), body.GetValueOrDefault("namaCabang"));

    private async Task<IActionResult> QueryLookupAsync(string sql, string? q)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var rows = await conn.QueryAsync(sql, new { Q = string.IsNullOrWhiteSpace(q) ? null : q.Trim() });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    private async Task<IActionResult> ExecUpsertAsync(string sql, string? kode, string? nama)
    {
        if (string.IsNullOrWhiteSpace(kode))
            return BadRequest(ApiResponse<object>.Fail("Kode wajib diisi."));
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync(sql, new { K = kode.Trim(), Nm = string.IsNullOrWhiteSpace(nama) ? kode.Trim() : nama.Trim() });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { Kode = kode.Trim(), Saved = true }));
    }

    private async Task<IActionResult> DeleteRefWithBarangGuardAsync(string table, string pkCol, string barangCol, string label, string kode)
    {
        string k = kode.Trim();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var used = await conn.ExecuteScalarAsync<int>(
            $"SELECT COUNT(*) FROM BARANG WHERE UPPER(TRIM({barangCol})) = UPPER(@K)",
            new { K = k });
        if (used > 0)
            return Conflict(ApiResponse<object>.Fail($"Maaf {label} [{k}] tidak dapat dihapus karena masih terpakai pada {used} item barang."));

        await conn.ExecuteAsync($"DELETE FROM {table} WHERE UPPER(TRIM({pkCol})) = UPPER(@K)", new { K = k });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { Kode = k, Deleted = true }));
    }
}
