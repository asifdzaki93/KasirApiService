using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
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

    public MasterController(IFirebirdDbFactory db) => _db = db;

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
        [FromQuery] string? stockStatus = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        limit = Math.Clamp(limit, 1, 200);
        int currentPage = page.HasValue ? Math.Max(1, page.Value) : (offset / limit) + 1;
        int skip = page.HasValue ? (currentPage - 1) * limit : Math.Max(0, offset);

        string orderCol = sortBy?.ToLowerInvariant() switch
        {
            "kode" or "col1" => "KODE_BARANG",
            "barcode" or "col2" => "COALESCE(BARCODE, '')",
            "nama" or "col3" => "NAMA_BARANG",
            "divisi" or "col4" => "COALESCE(DIVISI, '')",
            "satuan" or "col5" => "COALESCE(SATUAN, '')",
            "stok" or "col6" => "COALESCE(STOK_AKHIR, 0)",
            "harga" or "col7" => "COALESCE(HRG_JUAL, 0)",
            "status" or "col8" => "COALESCE(AKTIF, 1)",
            _ => "NAMA_BARANG"
        };
        string dir = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase) ? "DESC" : "ASC";

        var st = string.IsNullOrWhiteSpace(stockStatus) ? "all" : stockStatus.Trim().ToLowerInvariant();
        var stockClause = st switch
        {
            "low" => "AND COALESCE(STOK_MIN, 0) > 0 AND COALESCE(STOK_AKHIR, 0) > 0 AND COALESCE(STOK_AKHIR, 0) <= COALESCE(STOK_MIN, 0)",
            "zero" => "AND COALESCE(STOK_AKHIR, 0) <= 0",
            "over" => "AND COALESCE(STOK_MAKS, 0) > 0 AND COALESCE(STOK_AKHIR, 0) > COALESCE(STOK_MAKS, 0)",
            "expiring" => "AND \"EXP\" IS NOT NULL AND \"EXP\" <= DATEADD(60 DAY TO CURRENT_DATE)",
            _ => ""
        };

        var where = $"""
            (@Inc = 1 OR COALESCE(AKTIF, 1) = 1)
            AND (@Q IS NULL
                 OR UPPER(NAMA_BARANG) CONTAINING UPPER(@Q)
                 OR UPPER(KODE_BARANG) CONTAINING UPPER(@Q)
                 OR UPPER(BARCODE) = UPPER(@Q))
            AND (@Div IS NULL OR TRIM(DIVISI) = @Div)
            AND (@Kel IS NULL OR TRIM(KELOMPOK) = @Kel)
            {stockClause}
            """;

        var param = new
        {
            Q = string.IsNullOrWhiteSpace(q) ? null : q.Trim(),
            Inc = includeInactive ? 1 : 0,
            Div = string.IsNullOrWhiteSpace(divisi) ? null : divisi.Trim(),
            Kel = string.IsNullOrWhiteSpace(kelompok) ? null : kelompok.Trim()
        };

        int total = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM BARANG WHERE {where}", param);

        var sql = $"""
            SELECT FIRST {limit} SKIP {skip}
                BID, TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(BARCODE) AS BARCODE, TRIM(BARCODE2) AS BARCODE2,
                TRIM(NAMA_BARANG) AS NAMA_BARANG, TRIM(ALIAS) AS ALIAS, TRIM(SATUAN) AS SATUAN,
                TRIM(DIVISI) AS DIVISI, TRIM(KELOMPOK) AS KELOMPOK, TRIM(PEMASOK) AS PEMASOK,
                COALESCE(STOK_MIN, 0) AS STOK_MIN, COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR,
                COALESCE(HRG_BELI, 0) AS HRG_BELI, COALESCE(HRG_JUAL, 0) AS HRG_JUAL,
                COALESCE(AKTIF, 1) AS AKTIF,
                CASE WHEN GAMBAR IS NOT NULL THEN '/api/master/items/' || TRIM(KODE_BARANG) || '/image' ELSE NULL END AS GAMBAR,
                "EXP" AS EXP_DATE
            FROM BARANG
            WHERE {where}
            ORDER BY {orderCol} {dir}
            """;

        var rows = await conn.QueryAsync(sql, param);
        return Ok(ApiResponse<object>.Ok(rows, PagedMeta.Create(total, currentPage, limit)));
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

        var konversi = await conn.QueryAsync("SELECT * FROM KONVERSI_SATUAN WHERE TRIM(KODE_BARANG) = @K", new { K = kb });
        var bundle = await conn.QueryAsync("SELECT * FROM BARANG_GABUNGAN WHERE TRIM(KODE_GABUNGAN) = @K", new { K = kb });
        return Ok(ApiResponse<object>.Ok(new { Item = dict, KonversiSatuan = konversi, BundleComponents = bundle }));
    }

    [HttpPost("items")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> UpsertItem([FromBody] UpsertItemRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.KodeBarang))
            return BadRequest(ApiResponse<object>.Fail("kodeBarang wajib diisi."));

        string kode = req.KodeBarang.Trim();
        string nama = string.IsNullOrWhiteSpace(req.NamaBarang) ? kode : req.NamaBarang.Trim();
        string alias = string.IsNullOrWhiteSpace(req.Alias) ? nama : req.Alias.Trim();
        string barcode = string.IsNullOrWhiteSpace(req.Barcode) ? kode : req.Barcode.Trim();
        string barcode2 = req.Barcode2?.Trim() ?? "";
        string satuan = string.IsNullOrWhiteSpace(req.Satuan) ? "PCS" : req.Satuan.Trim();
        string divisi = req.Divisi?.Trim() ?? "";
        string kelompok = req.Kelompok?.Trim() ?? "";
        string pemasok = req.Pemasok?.Trim() ?? "";
        string rak = req.KodeRak?.Trim() ?? "";

        DateTime? expDate = DateTime.TryParse(req.Exp, out var parsedExp) ? parsedExp.Date : null;
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var exists = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BARANG WHERE TRIM(KODE_BARANG) = @K", new { K = kode });
        if (exists > 0)
        {
            await conn.ExecuteAsync("""
                UPDATE BARANG SET NAMA_BARANG = @Nm, ALIAS = @Alias, BARCODE = @Bc, BARCODE2 = @Bc2,
                    SATUAN = @Sat, DIVISI = @Div, KELOMPOK = @Kel, PEMASOK = @Pem, KODE_RAK = @Rak,
                    HRG_BELI = @Hb, HRG_JUAL = @Hj, STOK_MIN = @Min, STOK_MAKS = @Max, "EXP" = @Exp, AKTIF = @Aktif, TGLUPDATE = CURRENT_DATE
                WHERE TRIM(KODE_BARANG) = @K
                """, new { K = kode, Nm = nama, Alias = alias, Bc = barcode, Bc2 = barcode2, Sat = satuan, Div = divisi, Kel = kelompok, Pem = pemasok, Rak = rak, Hb = req.HrgBeli, Hj = req.HrgJual, Min = req.StokMin, Max = req.StokMaks, Exp = expDate, req.Aktif });
        }
        else
        {
            await conn.ExecuteAsync("""
                INSERT INTO BARANG (KODE_BARANG, BARCODE, BARCODE2, NAMA_BARANG, ALIAS, SATUAN, DIVISI, KELOMPOK, PEMASOK, KODE_RAK, HRG_BELI, HRG_JUAL, STOK_MIN, STOK_MAKS, "EXP", STOK_AWAL, STOK_MASUK, STOK_KELUAR, STOK_OPNAME, STOK_AKHIR, AKTIF)
                VALUES (@K, @Bc, @Bc2, @Nm, @Alias, @Sat, @Div, @Kel, @Pem, @Rak, @Hb, @Hj, @Min, @Max, @Exp, 0, 0, 0, 0, 0, @Aktif)
                """, new { K = kode, Bc = barcode, Bc2 = barcode2, Nm = nama, Alias = alias, Sat = satuan, Div = divisi, Kel = kelompok, Pem = pemasok, Rak = rak, Hb = req.HrgBeli, Hj = req.HrgJual, Min = req.StokMin, Max = req.StokMaks, Exp = expDate, req.Aktif });
        }

        return Ok(ApiResponse<object>.Ok(new { KodeBarang = kode, Saved = true }));
    }

    [HttpDelete("items/{kode}")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> DeleteItem(string kode)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        string k = kode.Trim();
        var used = await conn.ExecuteScalarAsync<int>("""
            SELECT (SELECT COUNT(*) FROM TRANS_JUAL_DETIL WHERE TRIM(KODE_BARANG) = @K) +
                   (SELECT COUNT(*) FROM TRANS_BELI_DETIL WHERE TRIM(KODE_BARANG) = @K) +
                   (SELECT COUNT(*) FROM BARANG WHERE TRIM(KODE_BARANG) = @K AND COALESCE(STATUS_TRANS, 0) = 1)
            FROM RDB$DATABASE
            """, new { K = k });

        if (used > 0)
        {
            await conn.ExecuteAsync("UPDATE BARANG SET AKTIF = 0 WHERE TRIM(KODE_BARANG) = @K", new { K = k });
            return Ok(ApiResponse<object>.Ok(new { KodeBarang = k, SoftDeleted = true }));
        }

        await conn.ExecuteAsync("DELETE FROM KONVERSI_SATUAN WHERE TRIM(KODE_BARANG) = @K", new { K = k });
        await conn.ExecuteAsync("DELETE FROM BARANG WHERE TRIM(KODE_BARANG) = @K", new { K = k });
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
                LEVELHRG1 = @L1, LEVELHRG2 = @L2, LEVELHRG3 = @L3, LEVELHRG4 = @L4, LEVELHRG5 = @L5,
                HTINGKAT1MIN = @T1Min, HTINGKAT1MAX = @T1Max, HRGTINGKAT1 = @T1,
                HTINGKAT2MIN = @T2Min, HTINGKAT2MAX = @T2Max, HRGTINGKAT2 = @T2,
                HTINGKAT3MIN = @T3Min, HTINGKAT3MAX = @T3Max, HRGTINGKAT3 = @T3
            WHERE TRIM(KODE_BARANG) = @K
            """, new
        {
            K = kode.Trim(),
            L1 = req.LevelHrg1, L2 = req.LevelHrg2, L3 = req.LevelHrg3, L4 = req.LevelHrg4, L5 = req.LevelHrg5,
            T1Min = req.HrgTingkat1Min, T1Max = req.HrgTingkat1Max, T1 = req.HrgTingkat1,
            T2Min = req.HrgTingkat2Min, T2Max = req.HrgTingkat2Max, T2 = req.HrgTingkat2,
            T3Min = req.HrgTingkat3Min, T3Max = req.HrgTingkat3Max, T3 = req.HrgTingkat3
        });
        return Ok(ApiResponse<object>.Ok(new { KodeBarang = kode.Trim(), Updated = true }));
    }

    [HttpPost("items/{kode}/units")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> UpsertItemUnit(string kode, [FromBody] UnitConversionRequest req)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("DELETE FROM KONVERSI_SATUAN WHERE TRIM(KODE_BARANG) = @K AND UPPER(TRIM(KODE_SATUAN)) = UPPER(@S)",
            new { K = kode.Trim(), S = req.KodeSatuan.Trim() });
        await conn.ExecuteAsync("""
            INSERT INTO KONVERSI_SATUAN (KODE_BARANG, KODE_SATUAN, JML_KONVERSI, HRG_PERSATUAN, SBARCODE)
            VALUES (@K, @S, @Jml, @Hrg, @Bc)
            """, new { K = kode.Trim(), S = req.KodeSatuan.Trim(), Jml = req.JmlKonversi, Hrg = req.HrgPersatuan, Bc = req.SBarcode ?? "" });
        return Ok(ApiResponse<object>.Ok(new { KodeBarang = kode.Trim(), req.KodeSatuan }));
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
                return File(blob, detected);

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
            return Ok(ApiResponse<object>.Ok(new { SoftDeleted = true }));
        }
        await conn.ExecuteAsync("DELETE FROM PEMASOK WHERE TRIM(KODE_PEMASOK) = @K", new { K = kode.Trim() });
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
        await ExecUpsertAsync("UPDATE OR INSERT INTO DIVISI (KODE_DIVISI, NAMA_DIVISI) VALUES (@K, @Nm) MATCHING (KODE_DIVISI)",
            body.GetValueOrDefault("kodeDivisi"), body.GetValueOrDefault("namaDivisi"));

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
        await conn.ExecuteAsync("UPDATE OR INSERT INTO KELOMPOK (KODE_KELOMPOK, NAMA_KELOMPOK, KODE_DIVISI) VALUES (@K, @Nm, @Div) MATCHING (KODE_KELOMPOK)",
            new { K = k, Nm = body.GetValueOrDefault("namaKelompok") ?? k, Div = body.GetValueOrDefault("kodeDivisi") ?? "" });
        return Ok(ApiResponse<object>.Ok(new { Kode = k }));
    }

    [HttpGet("units")]
    public async Task<IActionResult> GetUnits() =>
        await QueryLookupAsync("SELECT TRIM(KODE_SATUAN) AS KODE_SATUAN, TRIM(NAMA_SATUAN) AS NAMA_SATUAN FROM SATUAN ORDER BY NAMA_SATUAN", null);

    [HttpPost("units")]
    [RequireMenu("MN0073")]
    public async Task<IActionResult> UpsertUnit([FromBody] Dictionary<string, string?> body) =>
        await ExecUpsertAsync("UPDATE OR INSERT INTO SATUAN (KODE_SATUAN, NAMA_SATUAN) VALUES (@K, @Nm) MATCHING (KODE_SATUAN)",
            body.GetValueOrDefault("kodeSatuan"), body.GetValueOrDefault("namaSatuan"));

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
        return Ok(ApiResponse<object>.Ok(new { Kode = kode.Trim(), Saved = true }));
    }
}
