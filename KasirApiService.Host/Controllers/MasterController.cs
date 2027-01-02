using System.Security.Claims;
using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using KasirApiService.Core.Services;
using KasirApiService.Host.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using QuestPDF.Fluent;

namespace KasirApiService.Host.Controllers;

[ApiController]
[Route("api/master")]
[Authorize]
public sealed class MasterController : ControllerBase
{
    private readonly IFirebirdDbFactory _db;
    private readonly MasterCatalogService _catalog;
    private readonly ProductImageService _productImages;

    public MasterController(IFirebirdDbFactory db, MasterCatalogService catalog, ProductImageService productImages)
    {
        _db = db;
        _catalog = catalog;
        _productImages = productImages;
    }

    public sealed record ImageFromUrlRequest(string ImageUrl, string? Barcode = null);

    private sealed class BarcodeConflictException(string message) : Exception(message);

    private static readonly HashSet<string> ValidItemTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Barang", "BHP", "Barang Gabungan", "Jasa"
    };

    // ==================== LOOKUPS & SCANNER (Android / Desktop Ready) ====================
    private bool TryMatchETag(string seed)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed)))[..16];
        string etag = $"\"{hash}\"";
        Response.Headers.ETag = etag;
        Response.Headers.CacheControl = "private, must-revalidate";
        var inm = Request.Headers.IfNoneMatch.ToString();
        return !string.IsNullOrWhiteSpace(inm) &&
               inm.Split(',').Any(v => v.Trim().TrimStart('W', '/') == etag);
    }

    [HttpGet("lookups")]
    [ProducesResponseType(typeof(ApiResponse<MasterLookupsResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetLookups([FromQuery] bool refresh = false)
    {
        var data = await _catalog.GetLookupsAsync(refresh);
        if (!refresh && TryMatchETag($"lookups|{data.CatalogTimestampUtc.Ticks}"))
            return StatusCode(StatusCodes.Status304NotModified);
        return Ok(ApiResponse<MasterLookupsResponse>.Ok(data));
    }

    [HttpGet("enums")]
    [ProducesResponseType(typeof(ApiResponse<MasterEnumsResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetEnums([FromQuery] bool refresh = false)
    {
        var lookups = await _catalog.GetLookupsAsync(refresh);
        if (!refresh && TryMatchETag($"enums|{lookups.CatalogTimestampUtc.Ticks}"))
            return StatusCode(StatusCodes.Status304NotModified);
        return Ok(ApiResponse<MasterEnumsResponse>.Ok(lookups.Enums!));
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
        [FromQuery] string? satuan = null,
        [FromQuery] string? rak = null,
        [FromQuery] string? pemasok = null,
        [FromQuery] string? jenis = null,
        [FromQuery] string? konsinyasi = null,
        [FromQuery] string? stockStatus = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false,
        [FromQuery] string? searchBy = null)
    {
        var (rows, meta) = await _catalog.QueryItemsAsync(
            q, limit, offset, page, includeInactive, divisi, kelompok, jenis, konsinyasi, stockStatus, sortBy, sortDir, refresh, satuan, rak, pemasok, searchBy);
        return Ok(ApiResponse<object>.Ok(rows, meta));
    }

    [HttpGet("items/all-filtered")]
    public async Task<IActionResult> GetAllFilteredItems(
        [FromQuery] string? q = null,
        [FromQuery] bool includeInactive = false,
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] string? satuan = null,
        [FromQuery] string? rak = null,
        [FromQuery] string? pemasok = null,
        [FromQuery] string? jenis = null,
        [FromQuery] string? konsinyasi = null,
        [FromQuery] string? stockStatus = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] bool refresh = false)
    {
        var lookups = await _catalog.GetLookupsAsync(refresh);
        var etagSeed = $"items-all|{lookups.CatalogTimestampUtc.Ticks}|{q}|{includeInactive}|{divisi}|{kelompok}|{satuan}|{rak}|{pemasok}|{jenis}|{konsinyasi}|{stockStatus}|{sortBy}|{sortDir}";
        if (!refresh && TryMatchETag(etagSeed))
            return StatusCode(StatusCodes.Status304NotModified);

        var rows = await _catalog.QueryAllFilteredItemsAsync(
            q, includeInactive, divisi, kelompok, jenis, konsinyasi, stockStatus, sortBy, sortDir, false, satuan, rak, pemasok);
        return Ok(ApiResponse<object>.Ok(rows, new { Total = rows.Count }));
    }

    [HttpGet("items/summary")]
    public async Task<IActionResult> GetItemsSummary(
        [FromQuery] string? q = null,
        [FromQuery] bool includeInactive = false,
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null,
        [FromQuery] string? satuan = null,
        [FromQuery] string? rak = null,
        [FromQuery] string? pemasok = null,
        [FromQuery] string? jenis = null,
        [FromQuery] string? konsinyasi = null,
        [FromQuery] string? stockStatus = null,
        [FromQuery] bool refresh = false)
    {
        var summary = await _catalog.GetSummaryAsync(
            q, includeInactive, divisi, kelompok, jenis, konsinyasi, stockStatus, refresh, satuan, rak, pemasok);
        return Ok(ApiResponse<ItemsSummaryResponse>.Ok(summary));
    }

    // ==================== BULK OPERATIONS & CETAK LABEL RETAIL (MN0066) ====================
    [HttpPost("items/bulk-status")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> BulkUpdateItemStatus([FromBody] BulkItemStatusRequest req)
    {
        var codes = NormalizeCodes(req.Codes);
        if (codes.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 barang."));

        var userId = User.Identity?.Name ?? "API";
        int aktifVal = req.Aktif ? 1 : 0;
        var label = req.Aktif ? "Aktifkan Barang" : "Nonaktifkan Barang";

        int affected = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int count = 0;
            foreach (var kode in codes)
            {
                int updated = await conn.ExecuteAsync("""
                    UPDATE BARANG
                    SET AKTIF = @Aktif, TGLUPDATE = CURRENT_DATE, JAMUPDATE = CURRENT_TIME
                    WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)
                    """, new { Aktif = aktifVal, K = kode }, tx);
                if (updated > 0)
                {
                    count++;
                    await UserLogService.WriteAsync(conn, tx, userId, kode, $"{label} : {kode}", "Update");
                }
            }
            return count;
        });

        return Ok(ApiResponse<BulkOperationResult>.Ok(new BulkOperationResult(Affected: affected, Deactivated: req.Aktif ? 0 : affected)));
    }

    [HttpPost("items/bulk-attributes")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> BulkUpdateItemAttributes([FromBody] BulkItemAttributesRequest req)
    {
        var codes = NormalizeCodes(req.Codes);
        if (codes.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 barang."));

        var sets = new List<string>();
        var p = new DynamicParameters();
        var summaryParts = new List<string>();

        if (req.Divisi is not null) { sets.Add("DIVISI = @Divisi"); p.Add("Divisi", req.Divisi.Trim()); summaryParts.Add($"Div={req.Divisi.Trim()}"); }
        if (req.Kelompok is not null) { sets.Add("KELOMPOK = @Kelompok"); p.Add("Kelompok", req.Kelompok.Trim()); summaryParts.Add($"Kel={req.Kelompok.Trim()}"); }
        if (req.KodeRak is not null) { sets.Add("KODE_RAK = @Rak"); p.Add("Rak", req.KodeRak.Trim()); summaryParts.Add($"Rak={req.KodeRak.Trim()}"); }
        if (req.Pemasok is not null) { sets.Add("PEMASOK = @Pemasok"); p.Add("Pemasok", req.Pemasok.Trim()); summaryParts.Add($"Sup={req.Pemasok.Trim()}"); }
        if (req.Satuan is not null) { sets.Add("SATUAN = @Satuan"); p.Add("Satuan", req.Satuan.Trim()); summaryParts.Add($"Sat={req.Satuan.Trim()}"); }
        if (req.Jenis is not null)
        {
            var j = req.Jenis.Trim();
            if (!ValidItemTypes.Contains(j))
                return BadRequest(ApiResponse<object>.Fail($"Jenis barang tidak valid: {j}"));
            sets.Add("JENIS = @Jenis"); p.Add("Jenis", j); summaryParts.Add($"Jns={j}");
        }
        if (req.Konsinyasi.HasValue) { sets.Add("KONSINYASI = @Konsi"); p.Add("Konsi", req.Konsinyasi.Value != 0 ? 1 : 0); summaryParts.Add($"Konsi={(req.Konsinyasi.Value != 0 ? 1 : 0)}"); }
        if (req.CekFisik.HasValue) { sets.Add("CEKFISIK = @Cek"); p.Add("Cek", req.CekFisik.Value != 0 ? 1 : 0); summaryParts.Add($"Cek={(req.CekFisik.Value != 0 ? 1 : 0)}"); }
        if (req.StPoin.HasValue) { sets.Add("STPOIN = @Poin"); p.Add("Poin", req.StPoin.Value != 0 ? 1 : 0); summaryParts.Add($"Poin={(req.StPoin.Value != 0 ? 1 : 0)}"); }
        if (req.DptVoucher.HasValue) { sets.Add("DPT_VOUCHER = @Vch"); p.Add("Vch", req.DptVoucher.Value != 0 ? 1 : 0); summaryParts.Add($"Vch={(req.DptVoucher.Value != 0 ? 1 : 0)}"); }

        if (sets.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 atribut yang ingin diubah."));

        sets.Add("TGLUPDATE = CURRENT_DATE");
        sets.Add("JAMUPDATE = CURRENT_TIME");
        var setClause = string.Join(", ", sets);
        var logSummary = string.Join(", ", summaryParts);
        var userId = User.Identity?.Name ?? "API";

        int affected = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int count = 0;
            foreach (var kode in codes)
            {
                var itemParams = new DynamicParameters(p);
                itemParams.Add("K", kode);
                int updated = await conn.ExecuteAsync($"UPDATE BARANG SET {setClause} WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)", itemParams, tx);
                if (updated > 0)
                {
                    count++;
                    await UserLogService.WriteAsync(conn, tx, userId, kode, $"Edit Atribut Massal {kode} : {logSummary}", "Update");
                }
            }
            return count;
        });

        return Ok(ApiResponse<BulkOperationResult>.Ok(new BulkOperationResult(Affected: affected)));
    }

    [HttpPost("items/bulk-pricing")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> BulkUpdateItemPricing([FromBody] BulkItemPricingRequest req)
    {
        var codes = NormalizeCodes(req.Codes);
        if (codes.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 barang."));

        var validModes = new[] { "pct_jual", "rp_jual", "pct_beli", "set_margin" };
        if (!validModes.Contains(req.Mode?.Trim().ToLowerInvariant()))
            return BadRequest(ApiResponse<object>.Fail("Mode perubahan harga tidak valid."));

        await using var readConn = _db.CreateConnection();
        await readConn.OpenAsync();
        var previews = new List<BulkPricingPreviewItem>();

        foreach (var kode in codes)
        {
            var row = await readConn.QueryFirstOrDefaultAsync<dynamic>("""
                SELECT FIRST 1 TRIM(KODE_BARANG) AS KODE_BARANG,
                       TRIM(COALESCE(NAMA_BARANG, '')) AS NAMA_BARANG,
                       COALESCE(HRG_BELI, 0) AS HRG_BELI,
                       COALESCE(HRG_JUAL, 0) AS HRG_JUAL
                FROM BARANG
                WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)
                """, new { K = kode });
            if (row is null) continue;

            string kb = Convert.ToString(row.KODE_BARANG)?.Trim() ?? kode;
            string nm = Convert.ToString(row.NAMA_BARANG)?.Trim() ?? kb;
            decimal beli = Convert.ToDecimal(row.HRG_BELI);
            decimal jual = Convert.ToDecimal(row.HRG_JUAL);
            previews.Add(BulkPricingCalculator.Calculate(kb, nm, beli, jual, req.Mode!, req.Value, req.RoundingStep));
        }

        if (req.PreviewOnly)
        {
            return Ok(ApiResponse<BulkOperationResult>.Ok(new BulkOperationResult(
                Affected: previews.Count,
                Preview: previews)));
        }

        var userId = User.Identity?.Name ?? "API";
        int affected = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int count = 0;
            foreach (var item in previews)
            {
                if (item.NewHrgJual == item.OldHrgJual) continue;
                int updated = await conn.ExecuteAsync("""
                    UPDATE BARANG
                    SET HRG_JUAL = @NewJual,
                        MARGIN = @NewMargin,
                        TGLUPDATE = CURRENT_DATE,
                        JAMUPDATE = CURRENT_TIME
                    WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)
                    """, new { NewJual = item.NewHrgJual, NewMargin = item.NewMargin, K = item.KodeBarang }, tx);
                if (updated > 0)
                {
                    count++;
                    await UserLogService.WriteAsync(
                        conn,
                        tx,
                        userId,
                        item.KodeBarang,
                        $"Edit Harga Massal {item.KodeBarang} : {item.OldHrgJual:N0} -> {item.NewHrgJual:N0} ({req.Mode})",
                        "Update");
                }
            }
            return count;
        });

        return Ok(ApiResponse<BulkOperationResult>.Ok(new BulkOperationResult(
            Affected: affected,
            Skipped: previews.Count - affected,
            Preview: previews)));
    }

    [HttpPost("items/bulk-delete")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> BulkDeleteItems([FromBody] BulkDeleteRequest req)
    {
        var codes = NormalizeCodes(req.Codes);
        if (codes.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 barang."));

        var userId = User.Identity?.Name ?? "API";
        var result = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int deleted = 0, deactivated = 0, skipped = 0;
            var errors = new List<string>();
            foreach (var kode in codes)
            {
                try
                {
                    int refJual = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM TRANS_JUAL_DETIL WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)", new { K = kode }, tx);
                    int refBeli = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM TRANS_BELI_DETIL WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)", new { K = kode }, tx);

                    if (refJual > 0 || refBeli > 0)
                    {
                        int upd = await conn.ExecuteAsync("""
                            UPDATE BARANG SET AKTIF = 0, TGLUPDATE = CURRENT_DATE, JAMUPDATE = CURRENT_TIME
                            WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)
                            """, new { K = kode }, tx);
                        if (upd > 0)
                        {
                            deactivated++;
                            await UserLogService.WriteAsync(conn, tx, userId, kode, $"Nonaktifkan Barang : {kode} (punya riwayat transaksi)", "Update");
                        }
                        else skipped++;
                    }
                    else
                    {
                        await conn.ExecuteAsync("DELETE FROM KONVERSI_SATUAN WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)", new { K = kode }, tx);
                        await conn.ExecuteAsync("DELETE FROM BARANG_GABUNGAN WHERE UPPER(TRIM(KODE_GABUNGAN)) = UPPER(@K) OR UPPER(TRIM(KODE_BARANG)) = UPPER(@K)", new { K = kode }, tx);
                        int del = await conn.ExecuteAsync("DELETE FROM BARANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)", new { K = kode }, tx);
                        if (del > 0)
                        {
                            deleted++;
                            await UserLogService.WriteAsync(conn, tx, userId, kode, $"Delete Barang : {kode}", "Delete");
                        }
                        else skipped++;
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"{kode}: {ex.Message}");
                }
            }
            return new BulkOperationResult(Affected: deleted + deactivated, Deleted: deleted, Deactivated: deactivated, Skipped: skipped, Errors: errors.Count > 0 ? errors : null);
        });

        return Ok(ApiResponse<BulkOperationResult>.Ok(result));
    }

    [HttpPost("items/barcode-pdf")]
    [RequireMenu("MN0066", "MN0019")]
    public async Task<IActionResult> GenerateBarcodePdf([FromBody] BarcodePdfRequest req)
    {
        if (req.Items is null || req.Items.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 barang untuk dicetak."));

        var (expanded, companyName) = await _catalog.GetLabelItemsAsync(req.Items);
        if (expanded.Count == 0)
            return NotFound(ApiResponse<object>.Fail("Data barang terpilih tidak ditemukan."));

        // Otomatis pakai SETING.NAMA_PERUSAHAAN bila StoreName kosong atau masih default "TOKO"
        var effectiveReq = (string.IsNullOrWhiteSpace(req.StoreName) || string.Equals(req.StoreName.Trim(), "TOKO", StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrWhiteSpace(companyName)
            ? req with { StoreName = companyName }
            : req;

        var doc = new BarcodeLabelPdfDocument(effectiveReq, expanded);
        var pdfBytes = doc.GeneratePdf();
        var prefix = effectiveReq.Template?.ToLowerInvariant() switch
        {
            "barcode_label" => "label_barcode",
            "pricetag_promo" => "pricetag_promo",
            "pricetag_compact" => "pricetag_ringkas",
            _ => "pricetag_rak"
        };
        return File(pdfBytes, "application/pdf", $"{prefix}_{DateTime.Now:yyyyMMdd_HHmm}.pdf");
    }

    [HttpPost("items/export-pdf")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> ExportSelectedItemsPdf([FromBody] ItemsExportPdfRequest req)
    {
        var codes = NormalizeCodes(req.Codes);
        if (codes.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 barang untuk diekspor."));

        var rows = await _catalog.GetExportRowsAsync(codes);
        if (rows.Count == 0)
            return NotFound(ApiResponse<object>.Fail("Data barang terpilih tidak ditemukan."));

        var company = await HttpContext.RequestServices.GetRequiredService<CompanyProfileService>().LoadCompanyProfileAsync();
        var doc = new SelectedItemsCatalogPdfDocument(req.Title ?? "Daftar Barang Terpilih", User.Identity?.Name ?? "Admin", rows, company);
        var pdfBytes = doc.GeneratePdf();
        return File(pdfBytes, "application/pdf", $"katalog_terpilih_{DateTime.Now:yyyyMMdd_HHmm}.pdf");
    }

    private static List<string> NormalizeCodes(IEnumerable<string>? raw)
    {
        if (raw is null) return [];
        return raw.Select(c => c?.Trim() ?? string.Empty)
                  .Where(c => !string.IsNullOrEmpty(c))
                  .Distinct(StringComparer.OrdinalIgnoreCase)
                  .ToList();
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
        string bc = Convert.ToString(dict.GetValueOrDefault("BARCODE"))?.Trim() ?? string.Empty;
        string bc2 = Convert.ToString(dict.GetValueOrDefault("BARCODE2"))?.Trim() ?? string.Empty;
        // Hindari serialisasi BLOB binary mentah ke JSON string (ItemDto.Gambar bertipe string?)
        bool hasGambar = dict.TryGetValue("GAMBAR", out var gbrVal) && gbrVal is not null && gbrVal is not DBNull
            && (gbrVal is not byte[] b || b.Length > 0)
            && (gbrVal is not string s || !string.IsNullOrWhiteSpace(s));
        bool hasCustom = _productImages.HasCustomImage(kb);
        bool hasBarcode = ProductImageService.IsCandidateFactoryBarcode(bc, kb)
            || ProductImageService.IsCandidateFactoryBarcode(bc2, kb);
        if (hasCustom || hasGambar || hasBarcode)
        {
            long ver = hasCustom ? _productImages.GetCustomImageVersion(kb) : 0;
            dict["GAMBAR"] = ver > 0
                ? $"/api/master/items/{Uri.EscapeDataString(kb)}/image?fallback=none&v={ver}"
                : $"/api/master/items/{Uri.EscapeDataString(kb)}/image?fallback=none";
        }
        else
        {
            dict["GAMBAR"] = null;
        }

        var konversi = await conn.QueryAsync("""
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(KODE_SATUAN) AS KODE_SATUAN,
                   COALESCE(JML_KONVERSI, 1) AS JML_KONVERSI,
                   COALESCE(HRG_PERSATUAN, 0) AS HRG_PERSATUAN,
                   TRIM(SBARCODE) AS SBARCODE
            FROM KONVERSI_SATUAN
            WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)
            ORDER BY JML_KONVERSI
            """, new { K = kb });

        var rawBundle = (await conn.QueryAsync<dynamic>("""
            SELECT TRIM(bg.KODE_GABUNGAN) AS KODE_GABUNGAN,
                   TRIM(bg.KODE_BARANG) AS KODE_BARANG,
                   COALESCE(bg.JML, 1) AS JML,
                   TRIM(COALESCE(b.NAMA_BARANG, '')) AS NAMA_BARANG,
                   TRIM(COALESCE(b.SATUAN, 'PCS')) AS SATUAN,
                   COALESCE(b.HRG_BELI, 0) AS HRG_BELI,
                   COALESCE(b.HPP, b.HRG_BELI, 0) AS HPP,
                   COALESCE(b.HRG_JUAL, 0) AS HRG_JUAL,
                   COALESCE(b.STOK_AKHIR, 0) AS STOK_AKHIR,
                   TRIM(COALESCE(b.JENIS, 'Barang')) AS JENIS
            FROM BARANG_GABUNGAN bg
            LEFT JOIN BARANG b ON UPPER(TRIM(b.KODE_BARANG)) = UPPER(TRIM(bg.KODE_BARANG))
            WHERE UPPER(TRIM(bg.KODE_GABUNGAN)) = UPPER(@K)
            ORDER BY bg.KODE_BARANG
            """, new { K = kb })).ToList();

        decimal totalEstHpp = 0m;
        int? minPackages = null;
        string? bottleneckKode = null;
        string? bottleneckNama = null;
        var bundle = new List<Dictionary<string, object?>>(rawBundle.Count);

        foreach (var comp in rawBundle)
        {
            decimal jml = Convert.ToDecimal(comp.JML ?? 1m);
            decimal hrgBeli = Convert.ToDecimal(comp.HRG_BELI ?? 0m);
            decimal hpp = Convert.ToDecimal(comp.HPP ?? 0m);
            if (hpp <= 0m) hpp = hrgBeli;
            decimal stok = Convert.ToDecimal(comp.STOK_AKHIR ?? 0m);
            decimal subtotalHpp = Math.Round(jml * hpp, 2);
            int maxPkg = jml > 0m ? (int)Math.Floor(Math.Max(0m, stok) / jml) : 0;

            totalEstHpp += subtotalHpp;
            if (minPackages is null || maxPkg < minPackages.Value)
            {
                minPackages = maxPkg;
                bottleneckKode = (string)comp.KODE_BARANG;
                bottleneckNama = (string)comp.NAMA_BARANG;
            }

            bundle.Add(new Dictionary<string, object?>
            {
                ["KODE_GABUNGAN"] = (string)comp.KODE_GABUNGAN,
                ["KODE_BARANG"] = (string)comp.KODE_BARANG,
                ["JML"] = jml,
                ["NAMA_BARANG"] = (string)comp.NAMA_BARANG,
                ["SATUAN"] = (string)comp.SATUAN,
                ["HRG_BELI"] = hrgBeli,
                ["HPP"] = hpp,
                ["HRG_JUAL"] = Convert.ToDecimal(comp.HRG_JUAL ?? 0m),
                ["STOK_AKHIR"] = stok,
                // Alias camelCase terstandar
                ["kodeBarang"] = (string)comp.KODE_BARANG,
                ["namaBarang"] = (string)comp.NAMA_BARANG,
                ["jml"] = jml,
                ["satuan"] = (string)comp.SATUAN,
                ["hrgBeli"] = hpp,
                ["stok"] = stok,
                ["subtotalHpp"] = subtotalHpp,
                ["maxPackages"] = maxPkg,
                ["jenis"] = (string)comp.JENIS
            });
        }

        decimal hargaJualInduk = dict.TryGetValue("HRG_JUAL", out var hjObj) && hjObj is not null && hjObj is not DBNull
            ? Convert.ToDecimal(hjObj) : 0m;
        decimal estProfit = hargaJualInduk - totalEstHpp;
        decimal estMargin = totalEstHpp > 0m ? Math.Round(estProfit / totalEstHpp * 100m, 2) : 0m;
        int effectiveBundleStock = minPackages ?? 0;

        foreach (var bItem in bundle)
            bItem["isStockBottleneck"] = bundle.Count > 0 && string.Equals(bItem["kodeBarang"]?.ToString(), bottleneckKode, StringComparison.OrdinalIgnoreCase);

        var bundleSummary = bundle.Count > 0 ? new
        {
            ComponentCount = bundle.Count,
            TotalEstimatedHpp = totalEstHpp,
            HargaJual = hargaJualInduk,
            EstimatedProfit = estProfit,
            EstimatedMarginPercent = estMargin,
            EffectiveBundleStock = effectiveBundleStock,
            BottleneckKode = bottleneckKode,
            BottleneckNama = bottleneckNama
        } : null;

        dict["effectiveBundleStock"] = bundle.Count > 0 ? effectiveBundleStock : (int?)null;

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
            BundleSummary = bundleSummary,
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
        string cleanKode = kode.Trim();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var barcode = await conn.ExecuteScalarAsync<string?>(
            "SELECT FIRST 1 TRIM(BARCODE) FROM BARANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)",
            new { K = cleanKode });

        bool fileDeleted = _productImages.DeleteCustomImage(cleanKode, barcode);
        await conn.ExecuteAsync(
            "UPDATE BARANG SET GAMBAR = NULL, TGLUPDATE = CURRENT_DATE, JAMUPDATE = CURRENT_TIME WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)",
            new { K = cleanKode });
        _catalog.Invalidate();
        bool fallbackAvailable = ProductImageService.IsCandidateFactoryBarcode(barcode, cleanKode);
        return Ok(ApiResponse<object>.Ok(new { KodeBarang = cleanKode, Deleted = true, CustomFileDeleted = fileDeleted, FallbackAvailable = fallbackAvailable }));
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
        var r = await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextPluAsync(conn, divisi, kelompok, tx);
        return new NextPluResponse(r.KodeBarang, r.KodeCari, r.Barcode, r.Divisi, r.Kelompok);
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
    public async Task<IActionResult> SetBundleComponents(
        string kode,
        [FromBody] List<BundleComponentRequest> components,
        [FromQuery] bool syncHpp = false)
    {
        var parentKode = (kode ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(parentKode))
            return BadRequest(ApiResponse<object>.Fail("Kode barang gabungan tidak boleh kosong."));
        if (components is null)
            return BadRequest(ApiResponse<object>.Fail("Daftar komponen tidak valid."));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in components)
        {
            var ck = (c.KodeBarang ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(ck))
                return BadRequest(ApiResponse<object>.Fail("Kode barang komponen tidak boleh kosong."));
            if (ck.Equals(parentKode, StringComparison.OrdinalIgnoreCase))
                return BadRequest(ApiResponse<object>.Fail($"Komponen '{ck}' tidak boleh merujuk ke paket itu sendiri (self-reference)."));
            if (c.Jml <= 0)
                return BadRequest(ApiResponse<object>.Fail($"Qty komponen '{ck}' harus lebih dari 0."));
            if (!seen.Add(ck))
                return BadRequest(ApiResponse<object>.Fail($"Komponen '{ck}' duplikat dalam daftar."));
        }

        decimal totalEstHpp = 0m;
        try
        {
            await _db.ExecuteInTransactionAsync(async (conn, tx) =>
            {
                var parentExists = await conn.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM BARANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)",
                    new { K = parentKode }, tx);
                if (parentExists == 0)
                    throw new KeyNotFoundException($"Barang induk '{parentKode}' tidak ditemukan.");

                foreach (var c in components)
                {
                    var ck = c.KodeBarang.Trim();
                    var row = await conn.QueryFirstOrDefaultAsync<dynamic>(
                        "SELECT FIRST 1 TRIM(COALESCE(JENIS, 'Barang')) AS JENIS, COALESCE(HPP, HRG_BELI, 0) AS HPP, COALESCE(HRG_BELI, 0) AS HB FROM BARANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)",
                        new { K = ck }, tx)
                        ?? throw new KeyNotFoundException($"Barang komponen '{ck}' tidak ditemukan di katalog.");

                    string jenis = Convert.ToString(row.JENIS) ?? "Barang";
                    if (jenis.Contains("Gabungan", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Barang '{ck}' bertipe Barang Gabungan dan tidak boleh dijadikan komponen paket lain (mencegah referensi melingkar).");

                    decimal hpp = Convert.ToDecimal(row.HPP ?? 0m);
                    if (hpp <= 0m) hpp = Convert.ToDecimal(row.HB ?? 0m);
                    totalEstHpp += c.Jml * hpp;
                }

                await conn.ExecuteAsync("DELETE FROM BARANG_GABUNGAN WHERE UPPER(TRIM(KODE_GABUNGAN)) = UPPER(@K)", new { K = parentKode }, tx);
                foreach (var c in components)
                {
                    await conn.ExecuteAsync("INSERT INTO BARANG_GABUNGAN (KODE_GABUNGAN, KODE_BARANG, JML) VALUES (@G, @B, @J)",
                        new { G = parentKode, B = c.KodeBarang.Trim(), J = c.Jml }, tx);
                }

                if (syncHpp && totalEstHpp > 0m)
                {
                    await conn.ExecuteAsync(
                        "UPDATE BARANG SET HRG_BELI = @Hpp, HPP = @Hpp, TGLUPDATE = CURRENT_DATE, JAMUPDATE = CURRENT_TIME WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)",
                        new { Hpp = Math.Round(totalEstHpp, 2), K = parentKode }, tx);
                }

                var usrId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "ADMIN";
                await UserLogService.WriteAsync(conn, tx, usrId, parentKode,
                    $"Update Komponen Paket {parentKode} ({components.Count} komponen{(syncHpp ? ", sync HPP" : "")})", "UPDATE");
            });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(ApiResponse<object>.Fail(ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ApiResponse<object>.Fail(ex.Message));
        }

        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new
        {
            KodeGabungan = parentKode,
            Count = components.Count,
            TotalEstimatedHpp = Math.Round(totalEstHpp, 2),
            SyncedHpp = syncHpp && totalEstHpp > 0m
        }));
    }

    [HttpPost("items/{kode}/image")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> UploadItemImage(string kode, IFormFile file, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            return BadRequest(ApiResponse<object>.Fail("File gambar kosong."));
        if (file.Length > 10 * 1024 * 1024)
            return BadRequest(ApiResponse<object>.Fail("Ukuran gambar maksimal 10 MB."));

        string cleanKode = kode.Trim();
        await using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();

        string? contentType = DetectImageContentType(bytes);
        if (contentType is null)
            return BadRequest(ApiResponse<object>.Fail("Format gambar tidak didukung (gunakan JPG, PNG, GIF, BMP, atau WEBP)."));

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        var row = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(COALESCE(BARCODE, '')) AS BARCODE FROM BARANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)",
            new { K = cleanKode });
        if (row is null)
            return NotFound(ApiResponse<object>.Fail("Barang tidak ditemukan."));

        string barcode = (string?)row.BARCODE ?? string.Empty;
        ResolvedProductImage saved;
        try
        {
            saved = await _productImages.SaveCustomImageAsync(cleanKode, barcode, bytes, ct);
        }
        catch (Exception ex)
        {
            return BadRequest(ApiResponse<object>.Fail($"Gagal memproses gambar: {ex.Message}"));
        }

        _catalog.Invalidate();
        long ver = _productImages.GetCustomImageVersion(cleanKode);
        return Ok(ApiResponse<object>.Ok(new
        {
            KodeBarang = cleanKode,
            Bytes = saved.Bytes.Length,
            ContentType = saved.ContentType,
            Source = saved.Source,
            ImageUrl = $"/api/master/items/{Uri.EscapeDataString(cleanKode)}/image?fallback=none&v={ver}"
        }));
    }

    [HttpPost("items/{kode}/image-from-url")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> UploadItemImageFromUrl(string kode, [FromBody] ImageFromUrlRequest body, CancellationToken ct)
    {
        if (body is null || string.IsNullOrWhiteSpace(body.ImageUrl))
            return BadRequest(ApiResponse<object>.Fail("URL gambar wajib diisi."));

        string cleanKode = kode.Trim();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        var row = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(COALESCE(BARCODE, '')) AS BARCODE FROM BARANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)",
            new { K = cleanKode });
        if (row is null)
            return NotFound(ApiResponse<object>.Fail("Barang tidak ditemukan."));

        string barcode = !string.IsNullOrWhiteSpace(body.Barcode)
            ? body.Barcode.Trim()
            : ((string?)row.BARCODE ?? string.Empty);

        try
        {
            var saved = await _productImages.DownloadAndSaveCustomImageFromUrlAsync(cleanKode, barcode, body.ImageUrl, ct);
            _catalog.Invalidate();
            long ver = _productImages.GetCustomImageVersion(cleanKode);
            return Ok(ApiResponse<object>.Ok(new
            {
                KodeBarang = cleanKode,
                Bytes = saved.Bytes.Length,
                ContentType = saved.ContentType,
                Source = saved.Source,
                ImageUrl = $"/api/master/items/{Uri.EscapeDataString(cleanKode)}/image?fallback=none&v={ver}"
            }));
        }
        catch (Exception ex)
        {
            return BadRequest(ApiResponse<object>.Fail($"Gagal menyimpan gambar dari URL: {ex.Message}"));
        }
    }

    [HttpGet("items/barcode-lookup/{barcode}")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> LookupBarcodeCatalog(string barcode, [FromQuery] string? kodeBarang = null, CancellationToken ct = default)
    {
        var result = await _productImages.LookupProductByBarcodeAsync(barcode, kodeBarang, ct);
        return Ok(ApiResponse<BarcodeCatalogLookupResult>.Ok(result));
    }

    [HttpGet("items/image-search")]
    [RequireMenu("MN0066")]
    public async Task<IActionResult> SearchProductImages(
        [FromQuery] string? barcode = null,
        [FromQuery] string? name = null,
        [FromQuery] string provider = "catalog",
        CancellationToken ct = default)
    {
        var result = await _productImages.SearchImagesAsync(barcode, name, provider, ct);
        return Ok(ApiResponse<ProductImageSearchResult>.Ok(result));
    }

    [HttpGet("items/image-by-barcode/{barcode}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetItemImageByBarcode(string barcode, [FromQuery] string? size = null, CancellationToken ct = default)
    {
        var resolved = await _productImages.GetOrFetchCachedBarcodeImageAsync(barcode, ct);
        if (resolved is null)
            return NotFound();

        if (string.Equals(size, "thumb", StringComparison.OrdinalIgnoreCase))
            resolved = await _productImages.GetThumbnailVariantAsync(resolved, $"bc_{barcode}", ct);

        Response.Headers.ETag = resolved.ETag;
        Response.Headers.CacheControl = "public, max-age=86400";
        Response.Headers["X-Image-Source"] = resolved.Source;
        if (Request.Headers.IfNoneMatch.Any(v => string.Equals(v?.Trim(), resolved.ETag, StringComparison.Ordinal)))
            return StatusCode(StatusCodes.Status304NotModified);
        return File(resolved.Bytes, resolved.ContentType);
    }

    [HttpGet("items/cse-embed")]
    [AllowAnonymous]
    public IActionResult GetGoogleCseEmbedPage([FromQuery] string? q, [FromQuery] string? fallback = null)
    {
        var rawCx = _productImages.GetEffectiveConfig().GoogleCseCx;
        var cx = !string.IsNullOrWhiteSpace(rawCx) && rawCx.All(c => char.IsLetterOrDigit(c) || c is '-' or '_')
            ? rawCx.Trim()
            : KasirApiService.Core.Config.ProductImageDefaultConstants.DefaultGoogleCseCx;

        var primaryQuery = (q ?? string.Empty).Trim();
        var fallbackQuery = ProductImageService.CleanProductSearchName(fallback);
        if (!string.IsNullOrEmpty(primaryQuery) && !ProductImageService.IsAllAsciiDigits(primaryQuery))
            primaryQuery = ProductImageService.CleanProductSearchName(primaryQuery);
        if (string.IsNullOrEmpty(primaryQuery))
        {
            primaryQuery = fallbackQuery;
            fallbackQuery = string.Empty;
        }

        var primaryJson = System.Text.Json.JsonSerializer.Serialize(primaryQuery);
        var fallbackJson = System.Text.Json.JsonSerializer.Serialize(fallbackQuery);
        var cxEscaped = Uri.EscapeDataString(cx);

        var html = $$"""
            <!DOCTYPE html>
            <html lang="id">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1.0" />
              <link rel="icon" href="data:," />
              <title>Google CSE Image Picker</title>
              <style>
                html, body { margin: 0; padding: 4px; background: #181818; color: #eee; font-family: system-ui, sans-serif; font-size: 12px; }
                #cse-host { min-height: 120px; }
              </style>
              <script>
                (function () {
                  var primaryQuery = {{primaryJson}};
                  var fallbackQuery = {{fallbackJson}};
                  var currentQuery = primaryQuery;
                  var didFallback = false;
                  var gotResultsForCurrent = false;
                  var finished = false;
                  var observer = null;

                  function sendPayload(payload) {
                    if (finished) return;
                    finished = true;
                    try { if (observer) observer.disconnect(); } catch (e) {}
                    var json = JSON.stringify(payload);
                    try {
                      if (window.chrome && window.chrome.webview && window.chrome.webview.postMessage) {
                        window.chrome.webview.postMessage(json);
                      }
                    } catch (e) {}
                    try {
                      if (window.AndroidCseBridge && window.AndroidCseBridge.onResults) {
                        window.AndroidCseBridge.onResults(json);
                      }
                    } catch (e) {}
                  }

                  function triggerFallbackOrFinish(qLabel) {
                    if (finished) return;
                    var effectiveQ = String(qLabel || currentQuery || '').trim();
                    if (!didFallback && fallbackQuery && fallbackQuery.toLowerCase() !== effectiveQ.toLowerCase()) {
                      didFallback = true;
                      gotResultsForCurrent = false;
                      currentQuery = fallbackQuery;
                      try {
                        var el = google.search.cse.element.getElement('imgpicker');
                        if (el) {
                          el.execute(fallbackQuery);
                          return true;
                        }
                      } catch (e) {}
                    }
                    sendPayload({
                      type: 'cse-results',
                      query: effectiveQ,
                      fallbackUsed: didFallback,
                      items: []
                    });
                    return true;
                  }

                  setTimeout(function () {
                    if (!finished) {
                      sendPayload({ type: 'cse-error', message: 'Waktu pencarian Google CSE habis (12 detik). Coba ubah kata kunci atau gunakan Katalog Global.' });
                    }
                  }, 12000);

                  function handleReady(gname, query, promos, results, div) {
                    try {
                      var mapped = [];
                      if (Array.isArray(results)) {
                        for (var i = 0; i < results.length && mapped.length < 3; i++) {
                          var r = results[i] || {};
                          var src = r.url || r.unescapedUrl || '';
                          var thumbObj = r.thumbnailImage || r.image || {};
                          var thumb = r.tbLargeUrl || r.tbMedUrl || r.tbUrl || thumbObj.url || thumbObj.thumbnailLink || src;
                          if (!src) continue;
                          mapped.push({
                            title: String(r.titleNoFormatting || r.title || query || 'Produk').replace(/<[^>]+>/g, '').trim(),
                            thumbnailUrl: thumb,
                            sourceUrl: src,
                            provider: 'google',
                            width: Number(r.width || thumbObj.width || 0) || null,
                            height: Number(r.height || thumbObj.height || 0) || null
                          });
                        }
                      }

                      if (mapped.length === 0) {
                        return triggerFallbackOrFinish(query);
                      }

                      gotResultsForCurrent = true;
                      sendPayload({
                        type: 'cse-results',
                        query: query || currentQuery,
                        fallbackUsed: didFallback,
                        items: mapped
                      });
                    } catch (err) {
                      sendPayload({ type: 'cse-error', message: 'Gagal memproses hasil Google CSE: ' + (err && err.message ? err.message : String(err)) });
                    }
                    return true;
                  }

                  function handleRendered(gname, query, promoElts, resultElts) {
                    if (finished || gotResultsForCurrent) return;
                    if (!resultElts || resultElts.length === 0) {
                      triggerFallbackOrFinish(query);
                    }
                  }

                  function watchNoResults() {
                    var host = document.getElementById('cse-host');
                    if (!host || !window.MutationObserver) return;
                    observer = new MutationObserver(function () {
                      if (finished || gotResultsForCurrent) return;
                      if (host.querySelector('.gs-no-results-result')) {
                        triggerFallbackOrFinish(currentQuery);
                      }
                    });
                    observer.observe(host, { childList: true, subtree: true });
                  }

                  function renderAndRun() {
                    try {
                      if (!primaryQuery) {
                        sendPayload({ type: 'cse-results', query: '', fallbackUsed: false, items: [] });
                        return;
                      }
                      watchNoResults();
                      google.search.cse.element.render({
                        div: 'cse-host',
                        tag: 'searchresults-only',
                        gname: 'imgpicker',
                        attributes: {
                          disableWebSearch: true,
                          defaultToImageSearch: true
                        }
                      });
                      var el = google.search.cse.element.getElement('imgpicker');
                      if (el) el.execute(primaryQuery);
                      else sendPayload({ type: 'cse-error', message: 'Elemen Google CSE gagal diinisialisasi.' });
                    } catch (err) {
                      sendPayload({ type: 'cse-error', message: 'Inisialisasi Google CSE gagal: ' + (err && err.message ? err.message : String(err)) });
                    }
                  }

                  function initCse() {
                    if (document.readyState !== 'complete' && window.google && google.setOnLoadCallback) {
                      google.setOnLoadCallback(renderAndRun, true);
                    } else {
                      renderAndRun();
                    }
                  }

                  window.__gcse = {
                    parsetags: 'explicit',
                    initializationCallback: initCse,
                    searchCallbacks: {
                      image: {
                        ready: handleReady,
                        rendered: handleRendered
                      }
                    }
                  };
                })();
              </script>
              <script async src="https://cse.google.com/cse.js?cx={{cxEscaped}}"></script>
            </head>
            <body>
              <div id="cse-host"></div>
            </body>
            </html>
            """;

        return Content(html, "text/html; charset=utf-8");
    }

    [HttpGet("items/proxy-preview")]
    [AllowAnonymous]
    public async Task<IActionResult> ProxyExternalProductImage([FromQuery] string path, CancellationToken ct = default)
    {
        var proxied = await _productImages.DownloadExternalProxyImageAsync(path, ct);
        if (proxied is null)
            return NotFound();
        Response.Headers.CacheControl = "public, max-age=3600";
        return File(proxied.Value.Bytes, proxied.Value.ContentType);
    }

    [HttpGet("items/{kode}/image")]
    [AllowAnonymous]
    public async Task<IActionResult> GetItemImage(
        string kode,
        [FromQuery] string? fallback = null,
        [FromQuery] string? size = null,
        CancellationToken ct = default)
    {
        string cleanKode = kode.Trim();
        bool wantsThumb = string.Equals(size, "thumb", StringComparison.OrdinalIgnoreCase);
        bool isVersioned = Request.Query.ContainsKey("v");
        string cacheHeader = isVersioned ? "public, max-age=604800" : "public, max-age=86400";

        // 1. Prioritas tertinggi: foto custom di disk (_image/products/{kode}.jpg)
        var custom = _productImages.TryGetCustomImage(cleanKode);
        if (custom is not null)
        {
            if (wantsThumb)
                custom = await _productImages.GetThumbnailVariantAsync(custom, cleanKode, ct);
            Response.Headers.ETag = custom.ETag;
            Response.Headers.CacheControl = cacheHeader;
            Response.Headers["X-Image-Source"] = custom.Source;
            if (Request.Headers.IfNoneMatch.Any(v => string.Equals(v?.Trim(), custom.ETag, StringComparison.Ordinal)))
                return StatusCode(StatusCodes.Status304NotModified);
            return File(custom.Bytes, custom.ContentType);
        }

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        // 2. Fallback BLOB BARANG.GAMBAR lama (read-only backward compatibility)
        var meta = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 GAMBAR, TRIM(COALESCE(BARCODE, '')) AS BARCODE, TRIM(COALESCE(BARCODE2, '')) AS BARCODE2 FROM BARANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)",
            new { K = cleanKode });

        byte[]? blob = meta?.GAMBAR as byte[];
        string barcode = (string?)meta?.BARCODE ?? string.Empty;
        string barcode2 = (string?)meta?.BARCODE2 ?? string.Empty;

        if (blob is { Length: > 0 })
        {
            var detected = DetectImageContentType(blob);
            if (detected is not null)
            {
                var blobImg = new ResolvedProductImage(blob, detected, "blob", ComputeETag(blob));
                if (wantsThumb)
                    blobImg = await _productImages.GetThumbnailVariantAsync(blobImg, cleanKode, ct);
                Response.Headers.ETag = blobImg.ETag;
                Response.Headers.CacheControl = cacheHeader;
                Response.Headers["X-Image-Source"] = blobImg.Source;
                if (Request.Headers.IfNoneMatch.Any(v => string.Equals(v?.Trim(), blobImg.ETag, StringComparison.Ordinal)))
                    return StatusCode(StatusCodes.Status304NotModified);
                return File(blobImg.Bytes, blobImg.ContentType);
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

        // 3. Fallback pos-product-api: prioritaskan BARCODE2 (EAN/UPC pabrik) sebelum BARCODE/KODE_BARANG (skip PLU internal 10 digit)
        var seenBc = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawBc in new[] { barcode2, barcode, cleanKode })
        {
            var candidateBc = (rawBc ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(candidateBc) || !seenBc.Add(candidateBc))
                continue;

            bool isValidCandidate = string.Equals(candidateBc, cleanKode, StringComparison.OrdinalIgnoreCase)
                ? ProductImageService.IsStandardRetailBarcode(cleanKode)
                : ProductImageService.IsCandidateFactoryBarcode(candidateBc, cleanKode);
            if (!isValidCandidate)
                continue;

            var fetched = await _productImages.GetOrFetchCachedBarcodeImageAsync(candidateBc, ct);
            if (fetched is not null)
            {
                if (wantsThumb)
                    fetched = await _productImages.GetThumbnailVariantAsync(fetched, candidateBc, ct);
                Response.Headers.ETag = fetched.ETag;
                Response.Headers.CacheControl = cacheHeader;
                Response.Headers["X-Image-Source"] = fetched.Source;
                if (Request.Headers.IfNoneMatch.Any(v => string.Equals(v?.Trim(), fetched.ETag, StringComparison.Ordinal)))
                    return StatusCode(StatusCodes.Status304NotModified);
                return File(fetched.Bytes, fetched.ContentType);
            }
        }

        // 4. Fallback file di folder _image berdasarkan kode barang
        foreach (var ext in new[] { ".jpg", ".jpeg", ".png", ".webp", ".bmp" })
        {
            var byCode = FindImageFile($"{cleanKode}{ext}");
            if (byCode is not null)
                return PhysicalFile(byCode, GetContentTypeByExtension(byCode));
        }

        if (string.Equals(fallback, "nopic", StringComparison.OrdinalIgnoreCase))
        {
            var noPic = FindImageFile("NoPic.JPG") ?? FindImageFile("NoPic.jpg") ?? FindImageFile("nopic.png");
            if (noPic is not null)
                return PhysicalFile(noPic, GetContentTypeByExtension(noPic));
        }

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
    private async Task<List<SupplierListItemDto>> LoadSuppliersInternalAsync()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var raw = (await conn.QueryAsync<dynamic>("""
            SELECT PID,
                   TRIM(COALESCE(KODE_PEMASOK, '')) AS KODE_PEMASOK,
                   TRIM(COALESCE(NAMA_PEMASOK, '')) AS NAMA_PEMASOK,
                   TRIM(COALESCE(ALAMAT, '')) AS ALAMAT,
                   TRIM(COALESCE(KOTA, '')) AS KOTA,
                   TRIM(COALESCE(NO_TLP, '')) AS NO_TLP,
                   TRIM(COALESCE(NO_HP, '')) AS NO_HP,
                   TRIM(COALESCE(EMAIL, '')) AS EMAIL,
                   TGL_LAHIR,
                   COALESCE(BATAS_KREDIT, 0) AS BATAS_KREDIT,
                   COALESCE(AKTIF, 1) AS AKTIF
            FROM PEMASOK
            ORDER BY NAMA_PEMASOK
            """)).ToList();

        var skuCounts = (await conn.QueryAsync<dynamic>("""
            SELECT UPPER(TRIM(COALESCE(PEMASOK, ''))) AS K, COUNT(*) AS CNT
            FROM BARANG
            WHERE COALESCE(AKTIF, 1) = 1 AND TRIM(COALESCE(PEMASOK, '')) <> ''
            GROUP BY 1
            """)).ToDictionary(r => (string)r.K, r => Convert.ToInt32(r.CNT), StringComparer.OrdinalIgnoreCase);

        var txStats = (await conn.QueryAsync<dynamic>("""
            SELECT UPPER(TRIM(COALESCE(KODE_PEMASOK, ''))) AS K,
                   COUNT(*) AS PO_CNT,
                   MAX(TGL_TRANS) AS LAST_DT,
                   SUM(CASE WHEN COALESCE(STATUS_TERBAYAR, 1) = 0 AND COALESCE(TOTAL_KREDIT, 0) > COALESCE(JML_BAYAR, 0)
                            THEN COALESCE(TOTAL_KREDIT, 0) - COALESCE(JML_BAYAR, 0) ELSE 0 END) AS SISA_HUTANG
            FROM TRANS_BELI
            WHERE TRIM(COALESCE(KODE_PEMASOK, '')) <> ''
            GROUP BY 1
            """)).ToDictionary(
                r => (string)r.K,
                r => (Po: Convert.ToInt32(r.PO_CNT), LastDt: r.LAST_DT is null or DBNull ? (DateTime?)null : Convert.ToDateTime(r.LAST_DT), Hutang: r.SISA_HUTANG is null or DBNull ? 0m : Convert.ToDecimal(r.SISA_HUTANG)),
                StringComparer.OrdinalIgnoreCase);

        var list = new List<SupplierListItemDto>(raw.Count);
        foreach (var r in raw)
        {
            string k = Convert.ToString(r.KODE_PEMASOK)?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(k)) continue;
            int sku = skuCounts.TryGetValue(k, out var sc) ? sc : 0;
            var tx = txStats.TryGetValue(k, out var st) ? st : (Po: 0, LastDt: (DateTime?)null, Hutang: 0m);
            list.Add(new SupplierListItemDto(
                Pid: Convert.ToInt64(r.PID),
                KodePemasok: k,
                NamaPemasok: Convert.ToString(r.NAMA_PEMASOK)?.Trim() ?? k,
                Alamat: Convert.ToString(r.ALAMAT)?.Trim() ?? string.Empty,
                Kota: Convert.ToString(r.KOTA)?.Trim() ?? string.Empty,
                NoTlp: Convert.ToString(r.NO_TLP)?.Trim() ?? string.Empty,
                NoHp: Convert.ToString(r.NO_HP)?.Trim() ?? string.Empty,
                Email: Convert.ToString(r.EMAIL)?.Trim() ?? string.Empty,
                TglLahir: r.TGL_LAHIR is null or DBNull ? null : Convert.ToDateTime(r.TGL_LAHIR),
                BatasKredit: r.BATAS_KREDIT is null or DBNull ? 0m : Convert.ToDecimal(r.BATAS_KREDIT),
                Aktif: r.AKTIF is null or DBNull ? 1 : Convert.ToInt32(r.AKTIF),
                SkuCount: sku,
                TotalPoCount: tx.Po,
                SisaHutang: tx.Hutang,
                TglBeliAkhir: tx.LastDt));
        }
        return list;
    }

    [HttpGet("suppliers")]
    public async Task<IActionResult> GetSuppliers(
        [FromQuery] string? q = null,
        [FromQuery] string? kota = null,
        [FromQuery] string? status = null, // all | active | inactive
        [FromQuery] string? debt = null,   // all | debt | clear | limit
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null)
    {
        var items = await LoadSuppliersInternalAsync();
        IEnumerable<SupplierListItemDto> f = items;

        if (!string.IsNullOrWhiteSpace(q))
        {
            var t = q.Trim();
            f = f.Where(s =>
                s.KodePemasok.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                s.NamaPemasok.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                s.Alamat.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                s.Kota.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                s.NoHp.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                s.NoTlp.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                s.Email.Contains(t, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(kota))
            f = f.Where(s => string.Equals(s.Kota, kota.Trim(), StringComparison.OrdinalIgnoreCase));

        f = (status?.Trim().ToLowerInvariant()) switch
        {
            "active" => f.Where(s => s.Aktif == 1),
            "inactive" => f.Where(s => s.Aktif == 0),
            _ => f
        };

        f = (debt?.Trim().ToLowerInvariant()) switch
        {
            "debt" => f.Where(s => s.SisaHutang > 0m),
            "clear" => f.Where(s => s.SisaHutang <= 0m),
            "limit" => f.Where(s => s.BatasKredit > 0m),
            _ => f
        };

        bool desc = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);
        var sorted = (sortBy?.Trim().ToLowerInvariant()) switch
        {
            "kode" => desc ? f.OrderByDescending(s => s.KodePemasok, StringComparer.OrdinalIgnoreCase) : f.OrderBy(s => s.KodePemasok, StringComparer.OrdinalIgnoreCase),
            "kota" => desc ? f.OrderByDescending(s => s.Kota, StringComparer.OrdinalIgnoreCase) : f.OrderBy(s => s.Kota, StringComparer.OrdinalIgnoreCase),
            "limit" => desc ? f.OrderByDescending(s => s.BatasKredit) : f.OrderBy(s => s.BatasKredit),
            "hutang" => desc ? f.OrderByDescending(s => s.SisaHutang) : f.OrderBy(s => s.SisaHutang),
            "sku" => desc ? f.OrderByDescending(s => s.SkuCount) : f.OrderBy(s => s.SkuCount),
            "status" => desc ? f.OrderByDescending(s => s.Aktif) : f.OrderBy(s => s.Aktif),
            _ => desc ? f.OrderByDescending(s => s.NamaPemasok, StringComparer.OrdinalIgnoreCase) : f.OrderBy(s => s.NamaPemasok, StringComparer.OrdinalIgnoreCase)
        };

        return Ok(ApiResponse<List<SupplierListItemDto>>.Ok(sorted.ToList()));
    }

    [HttpGet("suppliers/summary")]
    public async Task<IActionResult> GetSuppliersSummary()
    {
        var items = await LoadSuppliersInternalAsync();
        var cities = items.Select(s => s.Kota).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c).ToList();
        return Ok(ApiResponse<SupplierSummaryDto>.Ok(new SupplierSummaryDto(
            Total: items.Count,
            Aktif: items.Count(s => s.Aktif == 1),
            Nonaktif: items.Count(s => s.Aktif == 0),
            WithDebt: items.Count(s => s.SisaHutang > 0m),
            TotalHutang: items.Sum(s => s.SisaHutang),
            TotalCreditLimit: items.Sum(s => s.BatasKredit),
            DistinctCities: cities.Count,
            TotalSkuSupplied: items.Sum(s => s.SkuCount),
            Cities: cities)));
    }

    [HttpGet("suppliers/next-code")]
    public async Task<IActionResult> GetNextSupplierCode()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<NextCodeResponse>.Ok(new NextCodeResponse(await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextSupplierCodeAsync(conn))));
    }

    [HttpGet("suppliers/{kode}")]
    public async Task<IActionResult> GetSupplierDetail(string kode)
    {
        var all = await LoadSuppliersInternalAsync();
        var profile = all.FirstOrDefault(s => string.Equals(s.KodePemasok, kode.Trim(), StringComparison.OrdinalIgnoreCase));
        if (profile is null) return NotFound(ApiResponse<object>.Fail("Pemasok tidak ditemukan."));

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var recent = (await conn.QueryAsync<dynamic>("""
            SELECT FIRST 5 TRIM(NOTRANS) AS NOTRANS, TGL_TRANS,
                   TRIM(COALESCE(CARA_BAYAR, '')) AS CARA_BAYAR,
                   COALESCE(JML_BAYAR, 0) AS JML_BAYAR,
                   COALESCE(STATUS_TERBAYAR, 1) AS STATUS_TERBAYAR
            FROM TRANS_BELI
            WHERE UPPER(TRIM(KODE_PEMASOK)) = UPPER(@K)
            ORDER BY TGL_TRANS DESC, TID DESC
            """, new { K = profile.KodePemasok }))
            .Select(r => new SupplierRecentTxDto(
                Convert.ToString(r.NOTRANS)?.Trim() ?? "",
                r.TGL_TRANS is null or DBNull ? null : Convert.ToDateTime(r.TGL_TRANS),
                Convert.ToString(r.CARA_BAYAR)?.Trim() ?? "",
                r.JML_BAYAR is null or DBNull ? 0m : Convert.ToDecimal(r.JML_BAYAR),
                r.STATUS_TERBAYAR is null or DBNull ? 1 : Convert.ToInt32(r.STATUS_TERBAYAR)))
            .ToList();

        return Ok(ApiResponse<SupplierDetailDto>.Ok(new SupplierDetailDto(profile, recent)));
    }

    [HttpPost("suppliers")]
    [RequireMenu("MN0067")]
    public async Task<IActionResult> UpsertSupplier([FromBody] UpsertSupplierRequest req)
    {
        string kode = (req.KodePemasok ?? "").Trim();
        var userId = User.Identity?.Name ?? "API";

        bool isInsert = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            if (string.IsNullOrEmpty(kode))
                kode = await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextSupplierCodeAsync(conn, tx);
            string nama = string.IsNullOrWhiteSpace(req.NamaPemasok) ? kode : req.NamaPemasok.Trim();
            var exists = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PEMASOK WHERE UPPER(TRIM(KODE_PEMASOK)) = UPPER(@K)", new { K = kode }, tx) > 0;
            if (exists)
            {
                await conn.ExecuteAsync("""
                    UPDATE PEMASOK SET
                        NAMA_PEMASOK = @Nm, ALAMAT = @Alm, KOTA = @Kt,
                        NO_TLP = @Tlp, NO_HP = @Hp, EMAIL = @Email,
                        TGL_LAHIR = @Lhr, BATAS_KREDIT = @Lim, AKTIF = @Aktif
                    WHERE UPPER(TRIM(KODE_PEMASOK)) = UPPER(@K)
                    """, new
                {
                    K = kode, Nm = nama, Alm = req.Alamat?.Trim() ?? "", Kt = req.Kota?.Trim() ?? "",
                    Tlp = req.NoTlp?.Trim() ?? "", Hp = req.NoHp?.Trim() ?? "", Email = req.Email?.Trim() ?? "",
                    Lhr = req.TglLahir?.Date, Lim = req.BatasKredit, Aktif = req.Aktif != 0 ? 1 : 0
                }, tx);
                await UserLogService.WriteAsync(conn, tx, userId, kode, $"Edit Pemasok : {kode} - {nama}", "Update");
                return false;
            }
            else
            {
                await conn.ExecuteAsync("""
                    INSERT INTO PEMASOK (PID, KODE_PEMASOK, NAMA_PEMASOK, ALAMAT, KOTA, NO_TLP, NO_HP, EMAIL, TGL_LAHIR, BATAS_KREDIT, AKTIF)
                    VALUES (NULL, @K, @Nm, @Alm, @Kt, @Tlp, @Hp, @Email, @Lhr, @Lim, @Aktif)
                    """, new
                {
                    K = kode, Nm = nama, Alm = req.Alamat?.Trim() ?? "", Kt = req.Kota?.Trim() ?? "",
                    Tlp = req.NoTlp?.Trim() ?? "", Hp = req.NoHp?.Trim() ?? "", Email = req.Email?.Trim() ?? "",
                    Lhr = req.TglLahir?.Date, Lim = req.BatasKredit, Aktif = req.Aktif != 0 ? 1 : 0
                }, tx);
                await UserLogService.WriteAsync(conn, tx, userId, kode, $"Add Data Pemasok : {kode}", "Insert");
                return true;
            }
        });

        return Ok(ApiResponse<object>.Ok(new { KodePemasok = kode, Inserted = isInsert }));
    }

    [HttpDelete("suppliers/{kode}")]
    [RequireMenu("MN0067")]
    public async Task<IActionResult> DeleteSupplier(string kode)
    {
        var k = kode.Trim();
        var userId = User.Identity?.Name ?? "API";
        bool softDeleted = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var usedTx = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM TRANS_BELI WHERE UPPER(TRIM(KODE_PEMASOK)) = UPPER(@K)", new { K = k }, tx);
            var usedBrg = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BARANG WHERE UPPER(TRIM(PEMASOK)) = UPPER(@K)", new { K = k }, tx);
            if (usedTx > 0 || usedBrg > 0)
            {
                await conn.ExecuteAsync("UPDATE PEMASOK SET AKTIF = 0 WHERE UPPER(TRIM(KODE_PEMASOK)) = UPPER(@K)", new { K = k }, tx);
                await UserLogService.WriteAsync(conn, tx, userId, k, $"Nonaktifkan Pemasok : {k}", "Update");
                return true;
            }
            await conn.ExecuteAsync("DELETE FROM PEMASOK WHERE UPPER(TRIM(KODE_PEMASOK)) = UPPER(@K)", new { K = k }, tx);
            await UserLogService.WriteAsync(conn, tx, userId, k, $"Delete Pemasok : {k}", "Delete");
            return false;
        });
        return Ok(ApiResponse<object>.Ok(new { SoftDeleted = softDeleted }));
    }

    [HttpPost("suppliers/bulk-status")]
    [RequireMenu("MN0067")]
    public async Task<IActionResult> BulkSupplierStatus([FromBody] PartnerBulkStatusRequest req)
    {
        var codes = NormalizeCodes(req.Codes);
        if (codes.Count == 0) return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 pemasok."));
        var userId = User.Identity?.Name ?? "API";
        int aktif = req.Aktif ? 1 : 0;
        var label = req.Aktif ? "Aktifkan Pemasok" : "Nonaktifkan Pemasok";
        int affected = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int c = 0;
            foreach (var k in codes)
            {
                int upd = await conn.ExecuteAsync("UPDATE PEMASOK SET AKTIF = @A WHERE UPPER(TRIM(KODE_PEMASOK)) = UPPER(@K)", new { A = aktif, K = k }, tx);
                if (upd > 0) { c++; await UserLogService.WriteAsync(conn, tx, userId, k, $"{label} : {k}", "Update"); }
            }
            return c;
        });
        return Ok(ApiResponse<BulkOperationResult>.Ok(new BulkOperationResult(Affected: affected, Deactivated: req.Aktif ? 0 : affected)));
    }

    [HttpPost("suppliers/bulk-delete")]
    [RequireMenu("MN0067")]
    public async Task<IActionResult> BulkDeleteSuppliers([FromBody] PartnerBulkDeleteRequest req)
    {
        var codes = NormalizeCodes(req.Codes);
        if (codes.Count == 0) return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 pemasok."));
        var userId = User.Identity?.Name ?? "API";
        var result = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int deleted = 0, deactivated = 0;
            foreach (var k in codes)
            {
                var usedTx = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM TRANS_BELI WHERE UPPER(TRIM(KODE_PEMASOK)) = UPPER(@K)", new { K = k }, tx);
                var usedBrg = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BARANG WHERE UPPER(TRIM(PEMASOK)) = UPPER(@K)", new { K = k }, tx);
                if (usedTx > 0 || usedBrg > 0)
                {
                    if (await conn.ExecuteAsync("UPDATE PEMASOK SET AKTIF = 0 WHERE UPPER(TRIM(KODE_PEMASOK)) = UPPER(@K)", new { K = k }, tx) > 0)
                    { deactivated++; await UserLogService.WriteAsync(conn, tx, userId, k, $"Nonaktifkan Pemasok : {k}", "Update"); }
                }
                else
                {
                    if (await conn.ExecuteAsync("DELETE FROM PEMASOK WHERE UPPER(TRIM(KODE_PEMASOK)) = UPPER(@K)", new { K = k }, tx) > 0)
                    { deleted++; await UserLogService.WriteAsync(conn, tx, userId, k, $"Delete Pemasok : {k}", "Delete"); }
                }
            }
            return new BulkOperationResult(deleted + deactivated, deleted, deactivated);
        });
        return Ok(ApiResponse<BulkOperationResult>.Ok(result));
    }

    [HttpPost("suppliers/export-pdf")]
    [RequireMenu("MN0067")]
    public async Task<IActionResult> ExportSuppliersPdf([FromBody] PartnersExportPdfRequest req)
    {
        var codes = NormalizeCodes(req.Codes).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var all = await LoadSuppliersInternalAsync();
        var rows = codes.Count == 0 ? all : all.Where(s => codes.Contains(s.KodePemasok)).ToList();
        var company = await HttpContext.RequestServices.GetRequiredService<CompanyProfileService>().LoadCompanyProfileAsync();
        var pdf = new SuppliersExportPdfDocument(req.Title ?? "Daftar Pemasok Terpilih", User.Identity?.Name ?? "Admin", rows, company).GeneratePdf();
        return File(pdf, "application/pdf", $"pemasok_{DateTime.Now:yyyyMMdd_HHmm}.pdf");
    }

    // ==================== PELANGGAN (MN0068) ====================
    private async Task<List<CustomerListItemDto>> LoadCustomersInternalAsync()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var raw = (await conn.QueryAsync<dynamic>("""
            SELECT PID,
                   TRIM(COALESCE(KODE_PELANGGAN, '')) AS KODE_PELANGGAN,
                   TRIM(COALESCE(KODE_PELANGGAN2, '')) AS KODE_PELANGGAN2,
                   TRIM(COALESCE(NAMA_PELANGGAN, '')) AS NAMA_PELANGGAN,
                   TRIM(COALESCE(ALAMAT, '')) AS ALAMAT,
                   TRIM(COALESCE(KOTA, '')) AS KOTA,
                   TRIM(COALESCE(NO_TLP, '')) AS NO_TLP,
                   TRIM(COALESCE(NO_HP, '')) AS NO_HP,
                   TRIM(COALESCE(EMAIL, '')) AS EMAIL,
                   TGL_LAHIR,
                   COALESCE(BATAS_KREDIT, 0) AS BATAS_KREDIT,
                   COALESCE(AKTIF, 1) AS AKTIF,
                   TRIM(COALESCE(JENIS_PELANGGAN, '')) AS JENIS_PELANGGAN,
                   TRIM(COALESCE(PLEVEL, 'Level 1')) AS PLEVEL,
                   COALESCE(POIN, 0) AS POIN,
                   TGL_DAFTAR,
                   EXPIRED,
                   COALESCE(STPOIN, 0) AS STPOIN,
                   COALESCE(STDISKON, 0) AS STDISKON,
                   CASE WHEN GAMBAR IS NOT NULL THEN 1 ELSE 0 END AS HAS_GAMBAR
            FROM PELANGGAN
            ORDER BY NAMA_PELANGGAN
            """)).ToList();

        var txStats = (await conn.QueryAsync<dynamic>("""
            SELECT UPPER(TRIM(COALESCE(KODE_PELANGGAN, ''))) AS K,
                   COUNT(*) AS CNT,
                   SUM(COALESCE(TOTAL_TRANS, 0)) AS TOTAL_BELANJA,
                   SUM(CASE WHEN COALESCE(STATUS_TERBAYAR, 1) = 0 AND COALESCE(TOTAL_KREDIT, 0) > COALESCE(JML_BAYAR, 0)
                            THEN COALESCE(TOTAL_KREDIT, 0) - COALESCE(JML_BAYAR, 0) ELSE 0 END) AS SISA_PIUTANG
            FROM TRANS_JUAL
            WHERE TRIM(COALESCE(KODE_PELANGGAN, '')) <> ''
            GROUP BY 1
            """)).ToDictionary(
                r => (string)r.K,
                r => (Cnt: Convert.ToInt32(r.CNT), Belanja: r.TOTAL_BELANJA is null or DBNull ? 0m : Convert.ToDecimal(r.TOTAL_BELANJA), Piutang: r.SISA_PIUTANG is null or DBNull ? 0m : Convert.ToDecimal(r.SISA_PIUTANG)),
                StringComparer.OrdinalIgnoreCase);

        var today = DateTime.Today;
        var soon = today.AddDays(30);
        var list = new List<CustomerListItemDto>(raw.Count);
        foreach (var r in raw)
        {
            string k = Convert.ToString(r.KODE_PELANGGAN)?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(k)) continue;
            var tx = txStats.TryGetValue(k, out var st) ? st : (Cnt: 0, Belanja: 0m, Piutang: 0m);
            DateTime? exp = r.EXPIRED is null or DBNull ? null : Convert.ToDateTime(r.EXPIRED);
            bool isExp = exp.HasValue && exp.Value.Date < today;
            bool isSoon = exp.HasValue && !isExp && exp.Value.Date <= soon;

            list.Add(new CustomerListItemDto(
                Pid: Convert.ToInt32(r.PID),
                KodePelanggan: k,
                KodePelanggan2: Convert.ToString(r.KODE_PELANGGAN2)?.Trim() ?? string.Empty,
                NamaPelanggan: Convert.ToString(r.NAMA_PELANGGAN)?.Trim() ?? k,
                Alamat: Convert.ToString(r.ALAMAT)?.Trim() ?? string.Empty,
                Kota: Convert.ToString(r.KOTA)?.Trim() ?? string.Empty,
                NoTlp: Convert.ToString(r.NO_TLP)?.Trim() ?? string.Empty,
                NoHp: Convert.ToString(r.NO_HP)?.Trim() ?? string.Empty,
                Email: Convert.ToString(r.EMAIL)?.Trim() ?? string.Empty,
                TglLahir: r.TGL_LAHIR is null or DBNull ? null : Convert.ToDateTime(r.TGL_LAHIR),
                BatasKredit: r.BATAS_KREDIT is null or DBNull ? 0m : Convert.ToDecimal(r.BATAS_KREDIT),
                Aktif: r.AKTIF is null or DBNull ? 1 : Convert.ToInt32(r.AKTIF),
                JenisPelanggan: Convert.ToString(r.JENIS_PELANGGAN)?.Trim() ?? string.Empty,
                Plevel: string.IsNullOrWhiteSpace(Convert.ToString(r.PLEVEL)) ? "Level 1" : Convert.ToString(r.PLEVEL)!.Trim(),
                Poin: r.POIN is null or DBNull ? 0 : Convert.ToInt32(r.POIN),
                TglDaftar: r.TGL_DAFTAR is null or DBNull ? null : Convert.ToDateTime(r.TGL_DAFTAR),
                Expired: exp,
                StPoin: r.STPOIN is null or DBNull ? 0 : Convert.ToInt32(r.STPOIN),
                StDiskon: r.STDISKON is null or DBNull ? 0 : Convert.ToInt32(r.STDISKON),
                HasGambar: Convert.ToInt32(r.HAS_GAMBAR) == 1,
                TotalTransCount: tx.Cnt,
                TotalBelanja: tx.Belanja,
                SisaPiutang: tx.Piutang,
                IsExpired: isExp,
                IsExpiringSoon: isSoon));
        }
        return list;
    }

    [HttpGet("customers")]
    public async Task<IActionResult> GetCustomers(
        [FromQuery] string? q = null,
        [FromQuery] string? kota = null,
        [FromQuery] string? plevel = null,
        [FromQuery] string? memberStatus = null, // all | active | expiring | expired | points | debt
        [FromQuery] string? status = null,       // all | active | inactive
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null)
    {
        var items = await LoadCustomersInternalAsync();
        IEnumerable<CustomerListItemDto> f = items;

        if (!string.IsNullOrWhiteSpace(q))
        {
            var t = q.Trim();
            f = f.Where(c =>
                c.KodePelanggan.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                c.KodePelanggan2.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                c.NamaPelanggan.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                c.Kota.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                c.NoHp.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                c.NoTlp.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                c.Email.Contains(t, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(kota))
            f = f.Where(c => string.Equals(c.Kota, kota.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(plevel))
            f = f.Where(c => string.Equals(c.Plevel, plevel.Trim(), StringComparison.OrdinalIgnoreCase));

        f = (status?.Trim().ToLowerInvariant()) switch
        {
            "active" => f.Where(c => c.Aktif == 1),
            "inactive" => f.Where(c => c.Aktif == 0),
            _ => f
        };

        f = (memberStatus?.Trim().ToLowerInvariant()) switch
        {
            "active" => f.Where(c => !c.IsExpired),
            "expiring" => f.Where(c => c.IsExpiringSoon),
            "expired" => f.Where(c => c.IsExpired),
            "points" => f.Where(c => c.Poin > 0),
            "debt" => f.Where(c => c.SisaPiutang > 0m),
            _ => f
        };

        bool desc = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);
        var sorted = (sortBy?.Trim().ToLowerInvariant()) switch
        {
            "kode" => desc ? f.OrderByDescending(c => c.KodePelanggan, StringComparer.OrdinalIgnoreCase) : f.OrderBy(c => c.KodePelanggan, StringComparer.OrdinalIgnoreCase),
            "kota" => desc ? f.OrderByDescending(c => c.Kota, StringComparer.OrdinalIgnoreCase) : f.OrderBy(c => c.Kota, StringComparer.OrdinalIgnoreCase),
            "level" => desc ? f.OrderByDescending(c => c.Plevel, StringComparer.OrdinalIgnoreCase) : f.OrderBy(c => c.Plevel, StringComparer.OrdinalIgnoreCase),
            "poin" => desc ? f.OrderByDescending(c => c.Poin) : f.OrderBy(c => c.Poin),
            "expired" => desc ? f.OrderByDescending(c => c.Expired) : f.OrderBy(c => c.Expired),
            "limit" => desc ? f.OrderByDescending(c => c.BatasKredit) : f.OrderBy(c => c.BatasKredit),
            "belanja" => desc ? f.OrderByDescending(c => c.TotalBelanja) : f.OrderBy(c => c.TotalBelanja),
            "status" => desc ? f.OrderByDescending(c => c.Aktif) : f.OrderBy(c => c.Aktif),
            _ => desc ? f.OrderByDescending(c => c.NamaPelanggan, StringComparer.OrdinalIgnoreCase) : f.OrderBy(c => c.NamaPelanggan, StringComparer.OrdinalIgnoreCase)
        };

        return Ok(ApiResponse<List<CustomerListItemDto>>.Ok(sorted.ToList()));
    }

    [HttpGet("customers/summary")]
    public async Task<IActionResult> GetCustomersSummary()
    {
        var items = await LoadCustomersInternalAsync();
        var cities = items.Select(c => c.Kota).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
        var levels = new[] { "Level 1", "Level 2", "Level 3", "Level 4", "Level 5" }
            .Union(items.Select(c => c.Plevel).Where(x => !string.IsNullOrWhiteSpace(x)), StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x).ToList();

        return Ok(ApiResponse<CustomerSummaryDto>.Ok(new CustomerSummaryDto(
            Total: items.Count,
            Aktif: items.Count(c => c.Aktif == 1),
            Nonaktif: items.Count(c => c.Aktif == 0),
            WithPoints: items.Count(c => c.Poin > 0),
            TotalPoints: items.Sum(c => (long)c.Poin),
            ExpiringSoon: items.Count(c => c.IsExpiringSoon),
            Expired: items.Count(c => c.IsExpired),
            WithReceivable: items.Count(c => c.SisaPiutang > 0m),
            TotalPiutang: items.Sum(c => c.SisaPiutang),
            Cities: cities,
            Levels: levels)));
    }

    [HttpGet("customers/next-code")]
    public async Task<IActionResult> GetNextCustomerCode()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<NextCodeResponse>.Ok(new NextCodeResponse(await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextCustomerCodeAsync(conn))));
    }

    [HttpGet("customers/{kode}")]
    public async Task<IActionResult> GetCustomerDetail(string kode)
    {
        var all = await LoadCustomersInternalAsync();
        var profile = all.FirstOrDefault(c => string.Equals(c.KodePelanggan, kode.Trim(), StringComparison.OrdinalIgnoreCase));
        if (profile is null) return NotFound(ApiResponse<object>.Fail("Pelanggan tidak ditemukan."));

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var recent = (await conn.QueryAsync<dynamic>("""
            SELECT FIRST 5 TRIM(NOTRANS) AS NOTRANS, TGL_TRANS,
                   TRIM(COALESCE(CARA_BAYAR, '')) AS CARA_BAYAR,
                   COALESCE(TOTAL_TRANS, 0) AS TOTAL_TRANS,
                   COALESCE(STATUS_TERBAYAR, 1) AS STATUS_TERBAYAR
            FROM TRANS_JUAL
            WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)
            ORDER BY TGL_TRANS DESC, TID DESC
            """, new { K = profile.KodePelanggan }))
            .Select(r => new CustomerRecentTxDto(
                Convert.ToString(r.NOTRANS)?.Trim() ?? "",
                r.TGL_TRANS is null or DBNull ? null : Convert.ToDateTime(r.TGL_TRANS),
                Convert.ToString(r.CARA_BAYAR)?.Trim() ?? "",
                r.TOTAL_TRANS is null or DBNull ? 0m : Convert.ToDecimal(r.TOTAL_TRANS),
                r.STATUS_TERBAYAR is null or DBNull ? 1 : Convert.ToInt32(r.STATUS_TERBAYAR)))
            .ToList();

        return Ok(ApiResponse<CustomerDetailDto>.Ok(new CustomerDetailDto(profile, recent)));
    }

    [HttpPost("customers")]
    [RequireMenu("MN0068")]
    public async Task<IActionResult> UpsertCustomer(
        [FromBody] UpsertCustomerRequest req,
        [FromServices] KasirApiService.Host.Services.ExtendedSettingsStore extStore)
    {
        string kode = (req.KodePelanggan ?? "").Trim();
        var userId = User.Identity?.Name ?? "API";
        int activeMonths = Math.Max(1, (int)extStore.GetDecimal("masaAktifMemberBulan", 12m));

        bool isInsert = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            if (string.IsNullOrEmpty(kode))
                kode = await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextCustomerCodeAsync(conn, tx);
            string nama = string.IsNullOrWhiteSpace(req.NamaPelanggan) ? kode : req.NamaPelanggan.Trim();
            var exists = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PELANGGAN WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)", new { K = kode }, tx) > 0;
            if (exists)
            {
                await conn.ExecuteAsync("""
                    UPDATE PELANGGAN SET
                        KODE_PELANGGAN2 = COALESCE(@K2, KODE_PELANGGAN2), NAMA_PELANGGAN = @Nm,
                        ALAMAT = COALESCE(@Alm, ALAMAT), KOTA = COALESCE(@Kt, KOTA),
                        NO_TLP = COALESCE(@Tlp, NO_TLP), NO_HP = COALESCE(@Hp, NO_HP),
                        EMAIL = COALESCE(@Email, EMAIL), TGL_LAHIR = COALESCE(@Lhr, TGL_LAHIR),
                        BATAS_KREDIT = @Lim, JENIS_PELANGGAN = COALESCE(@Jns, JENIS_PELANGGAN),
                        PLEVEL = @Lvl, POIN = COALESCE(@Poin, POIN),
                        TGL_DAFTAR = COALESCE(@Daftar, TGL_DAFTAR), EXPIRED = COALESCE(@Exp, EXPIRED),
                        STPOIN = @StPoin, STDISKON = @StDiskon, AKTIF = @Aktif
                    WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)
                    """, new
                {
                    K = kode,
                    K2 = req.KodePelanggan2?.Trim(),
                    Nm = nama,
                    Alm = req.Alamat is null ? null : req.Alamat.Trim(),
                    Kt = req.Kota is null ? null : req.Kota.Trim(),
                    Tlp = req.NoTlp is null ? null : req.NoTlp.Trim(),
                    Hp = req.NoHp is null ? null : req.NoHp.Trim(),
                    Email = req.Email is null ? null : req.Email.Trim(),
                    Lhr = req.TglLahir?.Date,
                    Lim = req.BatasKredit,
                    Jns = req.JenisPelanggan?.Trim(),
                    Lvl = string.IsNullOrWhiteSpace(req.Plevel) ? "Level 1" : req.Plevel.Trim(),
                    Poin = req.Poin,
                    Daftar = req.TglDaftar?.Date,
                    Exp = req.Expired?.Date,
                    StPoin = req.StPoin != 0 ? 1 : 0,
                    StDiskon = req.StDiskon != 0 ? 1 : 0,
                    Aktif = req.Aktif != 0 ? 1 : 0
                }, tx);
                await UserLogService.WriteAsync(conn, tx, userId, kode, $"Edit Pelanggan : {kode} - {nama}", "Update");
                return false;
            }
            else
            {
                await conn.ExecuteAsync("""
                    INSERT INTO PELANGGAN (PID, KODE_PELANGGAN, KODE_PELANGGAN2, NAMA_PELANGGAN, ALAMAT, KOTA, NO_TLP, NO_HP, EMAIL, TGL_LAHIR, BATAS_KREDIT, JENIS_PELANGGAN, PLEVEL, POIN, TGL_DAFTAR, EXPIRED, STPOIN, STDISKON, AKTIF)
                    VALUES (NULL, @K, @K2, @Nm, @Alm, @Kt, @Tlp, @Hp, @Email, @Lhr, @Lim, @Jns, @Lvl, @Poin, @Daftar, @Exp, @StPoin, @StDiskon, @Aktif)
                    """, new
                {
                    K = kode, K2 = req.KodePelanggan2?.Trim() ?? "", Nm = nama, Alm = req.Alamat?.Trim() ?? "", Kt = req.Kota?.Trim() ?? "",
                    Tlp = req.NoTlp?.Trim() ?? "", Hp = req.NoHp?.Trim() ?? "", Email = req.Email?.Trim() ?? "", Lhr = req.TglLahir?.Date,
                    Lim = req.BatasKredit, Jns = req.JenisPelanggan?.Trim() ?? "", Lvl = string.IsNullOrWhiteSpace(req.Plevel) ? "Level 1" : req.Plevel.Trim(),
                    Poin = req.Poin ?? 0, Daftar = req.TglDaftar?.Date ?? DateTime.Today, Exp = req.Expired?.Date ?? DateTime.Today.AddMonths(activeMonths),
                    StPoin = req.StPoin != 0 ? 1 : 0, StDiskon = req.StDiskon != 0 ? 1 : 0, Aktif = req.Aktif != 0 ? 1 : 0
                }, tx);
                await UserLogService.WriteAsync(conn, tx, userId, kode, $"Add Data Pelanggan : {kode}", "Insert");
                return true;
            }
        });

        return Ok(ApiResponse<object>.Ok(new { KodePelanggan = kode, Inserted = isInsert }));
    }

    [HttpGet("customers/{kode}/image")]
    [AllowAnonymous]
    public async Task<IActionResult> GetCustomerImage(string kode)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var blob = await conn.QueryFirstOrDefaultAsync<byte[]>(
            "SELECT FIRST 1 GAMBAR FROM PELANGGAN WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)",
            new { K = kode.Trim() });
        if (blob is null || blob.Length == 0) return NotFound();
        string ct = blob.Length > 3 && blob[0] == 0x89 && blob[1] == 0x50 ? "image/png" : "image/jpeg";
        return File(blob, ct);
    }

    [HttpPost("customers/{kode}/image")]
    [RequireMenu("MN0068")]
    public async Task<IActionResult> UploadCustomerImage(string kode, IFormFile file)
    {
        if (file is null || file.Length == 0) return BadRequest(ApiResponse<object>.Fail("File gambar kosong."));
        if (file.Length > 3 * 1024 * 1024) return BadRequest(ApiResponse<object>.Fail("Ukuran gambar maksimal 3 MB."));
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms);
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("UPDATE PELANGGAN SET GAMBAR = @Img WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)", new { Img = ms.ToArray(), K = kode.Trim() });
        return Ok(ApiResponse<object>.Ok(new { Uploaded = true }));
    }

    [HttpDelete("customers/{kode}/image")]
    [RequireMenu("MN0068")]
    public async Task<IActionResult> DeleteCustomerImage(string kode)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("UPDATE PELANGGAN SET GAMBAR = NULL WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)", new { K = kode.Trim() });
        return Ok(ApiResponse<object>.Ok(new { Deleted = true }));
    }

    [HttpDelete("customers/{kode}")]
    [RequireMenu("MN0068")]
    public async Task<IActionResult> DeleteCustomer(string kode)
    {
        var k = kode.Trim();
        var userId = User.Identity?.Name ?? "API";
        bool softDeleted = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var used = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM TRANS_JUAL WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)", new { K = k }, tx);
            if (used > 0)
            {
                await conn.ExecuteAsync("UPDATE PELANGGAN SET AKTIF = 0 WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)", new { K = k }, tx);
                await UserLogService.WriteAsync(conn, tx, userId, k, $"Nonaktifkan Pelanggan : {k}", "Update");
                return true;
            }
            await conn.ExecuteAsync("DELETE FROM PELANGGAN WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)", new { K = k }, tx);
            await UserLogService.WriteAsync(conn, tx, userId, k, $"Delete Pelanggan : {k}", "Delete");
            return false;
        });
        return Ok(ApiResponse<object>.Ok(new { SoftDeleted = softDeleted }));
    }

    [HttpPost("customers/bulk-status")]
    [RequireMenu("MN0068")]
    public async Task<IActionResult> BulkCustomerStatus([FromBody] PartnerBulkStatusRequest req)
    {
        var codes = NormalizeCodes(req.Codes);
        if (codes.Count == 0) return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 pelanggan."));
        var userId = User.Identity?.Name ?? "API";
        int aktif = req.Aktif ? 1 : 0;
        var label = req.Aktif ? "Aktifkan Pelanggan" : "Nonaktifkan Pelanggan";
        int affected = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int c = 0;
            foreach (var k in codes)
            {
                if (await conn.ExecuteAsync("UPDATE PELANGGAN SET AKTIF = @A WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)", new { A = aktif, K = k }, tx) > 0)
                { c++; await UserLogService.WriteAsync(conn, tx, userId, k, $"{label} : {k}", "Update"); }
            }
            return c;
        });
        return Ok(ApiResponse<BulkOperationResult>.Ok(new BulkOperationResult(Affected: affected, Deactivated: req.Aktif ? 0 : affected)));
    }

    [HttpPost("customers/bulk-options")]
    [RequireMenu("MN0068")]
    public async Task<IActionResult> BulkCustomerOptions([FromBody] CustomerBulkOptionsRequest req)
    {
        var codes = NormalizeCodes(req.Codes);
        if (codes.Count == 0) return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 pelanggan."));
        var sets = new List<string>();
        var p = new DynamicParameters();
        var log = new List<string>();
        if (!string.IsNullOrWhiteSpace(req.Plevel)) { sets.Add("PLEVEL = @Lvl"); p.Add("Lvl", req.Plevel.Trim()); log.Add($"Lvl={req.Plevel.Trim()}"); }
        if (req.StPoin.HasValue) { sets.Add("STPOIN = @Poin"); p.Add("Poin", req.StPoin.Value != 0 ? 1 : 0); log.Add($"Poin={req.StPoin.Value}"); }
        if (req.StDiskon.HasValue) { sets.Add("STDISKON = @Dsk"); p.Add("Dsk", req.StDiskon.Value != 0 ? 1 : 0); log.Add($"Diskon={req.StDiskon.Value}"); }
        if (sets.Count == 0) return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 opsi untuk diubah."));

        var userId = User.Identity?.Name ?? "API";
        var setClause = string.Join(", ", sets);
        var summary = string.Join(", ", log);
        int affected = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int c = 0;
            foreach (var k in codes)
            {
                var ip = new DynamicParameters(p);
                ip.Add("K", k);
                if (await conn.ExecuteAsync($"UPDATE PELANGGAN SET {setClause} WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)", ip, tx) > 0)
                { c++; await UserLogService.WriteAsync(conn, tx, userId, k, $"Edit Massal Pelanggan {k} : {summary}", "Update"); }
            }
            return c;
        });
        return Ok(ApiResponse<BulkOperationResult>.Ok(new BulkOperationResult(Affected: affected)));
    }

    [HttpPost("customers/bulk-delete")]
    [RequireMenu("MN0068")]
    public async Task<IActionResult> BulkDeleteCustomers([FromBody] PartnerBulkDeleteRequest req)
    {
        var codes = NormalizeCodes(req.Codes);
        if (codes.Count == 0) return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 pelanggan."));
        var userId = User.Identity?.Name ?? "API";
        var result = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int deleted = 0, deactivated = 0;
            foreach (var k in codes)
            {
                var used = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM TRANS_JUAL WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)", new { K = k }, tx);
                if (used > 0)
                {
                    if (await conn.ExecuteAsync("UPDATE PELANGGAN SET AKTIF = 0 WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)", new { K = k }, tx) > 0)
                    { deactivated++; await UserLogService.WriteAsync(conn, tx, userId, k, $"Nonaktifkan Pelanggan : {k}", "Update"); }
                }
                else
                {
                    if (await conn.ExecuteAsync("DELETE FROM PELANGGAN WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)", new { K = k }, tx) > 0)
                    { deleted++; await UserLogService.WriteAsync(conn, tx, userId, k, $"Delete Pelanggan : {k}", "Delete"); }
                }
            }
            return new BulkOperationResult(deleted + deactivated, deleted, deactivated);
        });
        return Ok(ApiResponse<BulkOperationResult>.Ok(result));
    }

    [HttpPost("customers/member-cards-pdf")]
    [RequireMenu("MN0068")]
    public async Task<IActionResult> GenerateMemberCardsPdf([FromBody] MemberCardPdfRequest req)
    {
        var codes = NormalizeCodes(req.Codes).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (codes.Count == 0) return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 pelanggan."));
        var all = await LoadCustomersInternalAsync();
        var rows = all.Where(c => codes.Contains(c.KodePelanggan)).ToList();
        if (rows.Count == 0) return NotFound(ApiResponse<object>.Fail("Pelanggan tidak ditemukan."));

        string store = req.StoreName?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(store) || string.Equals(store, "TOKO", StringComparison.OrdinalIgnoreCase))
        {
            await using var conn = _db.CreateConnection();
            await conn.OpenAsync();
            store = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(COALESCE(NAMA_PERUSAHAAN, '')) FROM SETING") ?? "MARIZ";
        }
        var pdf = new MemberCardPdfDocument(store, rows).GeneratePdf();
        return File(pdf, "application/pdf", $"kartu_member_{DateTime.Now:yyyyMMdd_HHmm}.pdf");
    }

    [HttpPost("customers/export-pdf")]
    [RequireMenu("MN0068")]
    public async Task<IActionResult> ExportCustomersPdf([FromBody] PartnersExportPdfRequest req)
    {
        var codes = NormalizeCodes(req.Codes).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var all = await LoadCustomersInternalAsync();
        var rows = codes.Count == 0 ? all : all.Where(c => codes.Contains(c.KodePelanggan)).ToList();
        var company = await HttpContext.RequestServices.GetRequiredService<CompanyProfileService>().LoadCompanyProfileAsync();
        var pdf = new CustomersExportPdfDocument(req.Title ?? "Daftar Pelanggan Terpilih", User.Identity?.Name ?? "Admin", rows, company).GeneratePdf();
        return File(pdf, "application/pdf", $"pelanggan_{DateTime.Now:yyyyMMdd_HHmm}.pdf");
    }

    // ==================== KARYAWAN (MN0069) ====================
    private async Task<List<EmployeeListItemDto>> LoadEmployeesInternalAsync()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var raw = await conn.QueryAsync<dynamic>("""
            SELECT TRIM(COALESCE(KODE_KARYAWAN, '')) AS KODE_KARYAWAN,
                   TRIM(COALESCE(NAMA_KARYAWAN, '')) AS NAMA_KARYAWAN,
                   TRIM(COALESCE(ALAMAT, '')) AS ALAMAT,
                   TRIM(COALESCE(KOTA, '')) AS KOTA,
                   TRIM(COALESCE(JABATAN, '')) AS JABATAN,
                   TRIM(COALESCE(NO_TLP, '')) AS NO_TLP,
                   TRIM(COALESCE(NO_HP, '')) AS NO_HP,
                   TRIM(COALESCE(EMAIL, '')) AS EMAIL,
                   TGL_LAHIR,
                   COALESCE(AKTIF, 1) AS AKTIF,
                   TRIM(COALESCE(JNS_KOMISI, '')) AS JNS_KOMISI,
                   COALESCE(KOMISI, 0) AS KOMISI,
                   CASE WHEN GAMBAR IS NOT NULL THEN 1 ELSE 0 END AS HAS_GAMBAR
            FROM KARYAWAN
            ORDER BY NAMA_KARYAWAN
            """);

        return raw.Select(r => new EmployeeListItemDto(
            KodeKaryawan: Convert.ToString(r.KODE_KARYAWAN)?.Trim() ?? "",
            NamaKaryawan: Convert.ToString(r.NAMA_KARYAWAN)?.Trim() ?? "",
            Alamat: Convert.ToString(r.ALAMAT)?.Trim() ?? "",
            Kota: Convert.ToString(r.KOTA)?.Trim() ?? "",
            Jabatan: Convert.ToString(r.JABATAN)?.Trim() ?? "",
            NoTlp: Convert.ToString(r.NO_TLP)?.Trim() ?? "",
            NoHp: Convert.ToString(r.NO_HP)?.Trim() ?? "",
            Email: Convert.ToString(r.EMAIL)?.Trim() ?? "",
            TglLahir: r.TGL_LAHIR is null or DBNull ? null : Convert.ToDateTime(r.TGL_LAHIR),
            Aktif: r.AKTIF is null or DBNull ? 1 : Convert.ToInt32(r.AKTIF),
            JnsKomisi: Convert.ToString(r.JNS_KOMISI)?.Trim() ?? "",
            Komisi: r.KOMISI is null or DBNull ? 0m : Convert.ToDecimal(r.KOMISI),
            HasGambar: Convert.ToInt32(r.HAS_GAMBAR) == 1))
            .Where(e => !string.IsNullOrEmpty(e.KodeKaryawan))
            .ToList();
    }

    [HttpGet("employees")]
    public async Task<IActionResult> GetEmployees(
        [FromQuery] string? q = null,
        [FromQuery] string? jabatan = null,
        [FromQuery] string? status = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null)
    {
        var items = await LoadEmployeesInternalAsync();
        IEnumerable<EmployeeListItemDto> f = items;
        if (!string.IsNullOrWhiteSpace(q))
        {
            var t = q.Trim();
            f = f.Where(e =>
                e.KodeKaryawan.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                e.NamaKaryawan.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                e.Jabatan.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                e.NoHp.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                e.Kota.Contains(t, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(jabatan))
            f = f.Where(e => string.Equals(e.Jabatan, jabatan.Trim(), StringComparison.OrdinalIgnoreCase));
        f = (status?.Trim().ToLowerInvariant()) switch
        {
            "active" => f.Where(e => e.Aktif == 1),
            "inactive" => f.Where(e => e.Aktif == 0),
            _ => f
        };
        bool desc = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);
        var sorted = (sortBy?.Trim().ToLowerInvariant()) switch
        {
            "kode" => desc ? f.OrderByDescending(e => e.KodeKaryawan, StringComparer.OrdinalIgnoreCase) : f.OrderBy(e => e.KodeKaryawan, StringComparer.OrdinalIgnoreCase),
            "jabatan" => desc ? f.OrderByDescending(e => e.Jabatan, StringComparer.OrdinalIgnoreCase) : f.OrderBy(e => e.Jabatan, StringComparer.OrdinalIgnoreCase),
            "kota" => desc ? f.OrderByDescending(e => e.Kota, StringComparer.OrdinalIgnoreCase) : f.OrderBy(e => e.Kota, StringComparer.OrdinalIgnoreCase),
            "status" => desc ? f.OrderByDescending(e => e.Aktif) : f.OrderBy(e => e.Aktif),
            _ => desc ? f.OrderByDescending(e => e.NamaKaryawan, StringComparer.OrdinalIgnoreCase) : f.OrderBy(e => e.NamaKaryawan, StringComparer.OrdinalIgnoreCase)
        };
        return Ok(ApiResponse<List<EmployeeListItemDto>>.Ok(sorted.ToList()));
    }

    [HttpGet("employees/summary")]
    public async Task<IActionResult> GetEmployeesSummary()
    {
        var items = await LoadEmployeesInternalAsync();
        var roles = items.Select(e => e.Jabatan).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
        var cities = items.Select(e => e.Kota).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
        return Ok(ApiResponse<EmployeeSummaryDto>.Ok(new EmployeeSummaryDto(
            items.Count,
            items.Count(e => e.Aktif == 1),
            items.Count(e => e.Aktif == 0),
            items.Count(e => e.Komisi > 0m),
            roles,
            cities)));
    }

    [HttpGet("employees/next-code")]
    public async Task<IActionResult> GetNextEmployeeCode()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<NextCodeResponse>.Ok(new NextCodeResponse(await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextEmployeeCodeAsync(conn))));
    }

    [HttpPost("employees")]
    [RequireMenu("MN0069")]
    public async Task<IActionResult> UpsertEmployee([FromBody] UpsertEmployeeRequest req)
    {
        string kode = (req.KodeKaryawan ?? "").Trim();
        var userId = User.Identity?.Name ?? "API";

        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            if (string.IsNullOrEmpty(kode))
                kode = await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextEmployeeCodeAsync(conn, tx);
            string nama = string.IsNullOrWhiteSpace(req.NamaKaryawan) ? kode : req.NamaKaryawan.Trim();
            var exists = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM KARYAWAN WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)", new { K = kode }, tx) > 0;
            if (exists)
            {
                await conn.ExecuteAsync("""
                    UPDATE KARYAWAN SET
                        NAMA_KARYAWAN = @Nm, ALAMAT = @Alm, KOTA = @Kt, JABATAN = @Jab,
                        NO_TLP = @Tlp, NO_HP = @Hp, EMAIL = @Email, TGL_LAHIR = @Lhr,
                        JNS_KOMISI = @JnsK, KOMISI = @Kom, AKTIF = @Aktif
                    WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)
                    """, new
                {
                    K = kode, Nm = nama, Alm = req.Alamat?.Trim() ?? "", Kt = req.Kota?.Trim() ?? "", Jab = req.Jabatan?.Trim() ?? "Kasir",
                    Tlp = req.NoTlp?.Trim() ?? "", Hp = req.NoHp?.Trim() ?? "", Email = req.Email?.Trim() ?? "",
                    Lhr = req.TglLahir?.Date, JnsK = req.JnsKomisi?.Trim() ?? "", Kom = req.Komisi, Aktif = req.Aktif != 0 ? 1 : 0
                }, tx);
                await UserLogService.WriteAsync(conn, tx, userId, kode, $"Edit Karyawan : {kode} - {nama}", "Update");
            }
            else
            {
                await conn.ExecuteAsync("""
                    INSERT INTO KARYAWAN (KODE_KARYAWAN, NAMA_KARYAWAN, ALAMAT, KOTA, JABATAN, NO_TLP, NO_HP, EMAIL, TGL_LAHIR, JNS_KOMISI, KOMISI, AKTIF)
                    VALUES (@K, @Nm, @Alm, @Kt, @Jab, @Tlp, @Hp, @Email, @Lhr, @JnsK, @Kom, @Aktif)
                    """, new
                {
                    K = kode, Nm = nama, Alm = req.Alamat?.Trim() ?? "", Kt = req.Kota?.Trim() ?? "", Jab = req.Jabatan?.Trim() ?? "Kasir",
                    Tlp = req.NoTlp?.Trim() ?? "", Hp = req.NoHp?.Trim() ?? "", Email = req.Email?.Trim() ?? "",
                    Lhr = req.TglLahir?.Date, JnsK = req.JnsKomisi?.Trim() ?? "", Kom = req.Komisi, Aktif = req.Aktif != 0 ? 1 : 0
                }, tx);
                await UserLogService.WriteAsync(conn, tx, userId, kode, $"Add Data Karyawan : {kode}", "Insert");
            }
        });
        return Ok(ApiResponse<object>.Ok(new { KodeKaryawan = kode }));
    }

    [HttpGet("employees/{kode}/image")]
    [AllowAnonymous]
    public async Task<IActionResult> GetEmployeeImage(string kode)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var blob = await conn.QueryFirstOrDefaultAsync<byte[]>("SELECT FIRST 1 GAMBAR FROM KARYAWAN WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)", new { K = kode.Trim() });
        if (blob is null || blob.Length == 0) return NotFound();
        return File(blob, blob.Length > 3 && blob[0] == 0x89 && blob[1] == 0x50 ? "image/png" : "image/jpeg");
    }

    [HttpPost("employees/{kode}/image")]
    [RequireMenu("MN0069")]
    public async Task<IActionResult> UploadEmployeeImage(string kode, IFormFile file)
    {
        if (file is null || file.Length == 0) return BadRequest(ApiResponse<object>.Fail("File gambar kosong."));
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms);
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("UPDATE KARYAWAN SET GAMBAR = @Img WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)", new { Img = ms.ToArray(), K = kode.Trim() });
        return Ok(ApiResponse<object>.Ok(new { Uploaded = true }));
    }

    [HttpDelete("employees/{kode}/image")]
    [RequireMenu("MN0069")]
    public async Task<IActionResult> DeleteEmployeeImage(string kode)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("UPDATE KARYAWAN SET GAMBAR = NULL WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)", new { K = kode.Trim() });
        return Ok(ApiResponse<object>.Ok(new { Deleted = true }));
    }

    [HttpDelete("employees/{kode}")]
    [RequireMenu("MN0069")]
    public async Task<IActionResult> DeleteEmployee(string kode)
    {
        var k = kode.Trim();
        var userId = User.Identity?.Name ?? "API";
        bool softDeleted = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var usedJ = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM TRANS_JUAL WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)", new { K = k }, tx);
            var usedB = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM TRANS_BELI WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)", new { K = k }, tx);
            if (usedJ > 0 || usedB > 0)
            {
                await conn.ExecuteAsync("UPDATE KARYAWAN SET AKTIF = 0 WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)", new { K = k }, tx);
                await UserLogService.WriteAsync(conn, tx, userId, k, $"Nonaktifkan Karyawan : {k}", "Update");
                return true;
            }
            await conn.ExecuteAsync("DELETE FROM KARYAWAN WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)", new { K = k }, tx);
            await UserLogService.WriteAsync(conn, tx, userId, k, $"Delete Karyawan : {k}", "Delete");
            return false;
        });
        return Ok(ApiResponse<object>.Ok(new { SoftDeleted = softDeleted }));
    }

    [HttpGet("employees/{kode}/detail")]
    public async Task<IActionResult> GetEmployeeDetail(string kode)
    {
        var all = await LoadEmployeesInternalAsync();
        var prof = all.FirstOrDefault(e => string.Equals(e.KodeKaryawan, kode.Trim(), StringComparison.OrdinalIgnoreCase));
        if (prof is null) return NotFound(ApiResponse<object>.Fail("Karyawan tidak ditemukan."));

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var totalPoin = await conn.ExecuteScalarAsync<decimal>(
            "SELECT COALESCE(SUM(JML), 0) FROM POIN WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)",
            new { K = prof.KodeKaryawan });

        var txStat = await conn.QueryFirstOrDefaultAsync<dynamic>("""
            SELECT COUNT(*) AS CNT, COALESCE(SUM(TOTAL_TRANS), 0) AS OMZET
            FROM TRANS_JUAL
            WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K) AND NOREF IS NULL
            """, new { K = prof.KodeKaryawan });

        int txCnt = txStat?.CNT is null or DBNull ? 0 : Convert.ToInt32(txStat.CNT);
        decimal omzet = txStat?.OMZET is null or DBNull ? 0m : Convert.ToDecimal(txStat.OMZET);
        decimal estKomisi = prof.Komisi > 0m ? Math.Round(omzet * (prof.Komisi / 100m), 2) : 0m;

        var rawPts = await conn.QueryAsync("""
            SELECT FIRST 25 PID, TRIM(COALESCE(KODE_KARYAWAN, '')) AS KODE_KARYAWAN,
                   TRIM(COALESCE(KODE_SUMBER, '')) AS KODE_SUMBER,
                   TRIM(COALESCE(NOTRANS_SUMBER, '')) AS NOTRANS_SUMBER,
                   TGL_TRANS, TRIM(COALESCE(URAIAN, '')) AS URAIAN,
                   COALESCE(JML, 0) AS JML
            FROM POIN
            WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)
            ORDER BY PID DESC
            """, new { K = prof.KodeKaryawan });

        var pts = rawPts.Select(r => new EmployeePointEntryDto(
            Pid: Convert.ToInt64(r.PID ?? 0),
            KodeKaryawan: Convert.ToString(r.KODE_KARYAWAN)?.Trim() ?? "",
            KodeSumber: Convert.ToString(r.KODE_SUMBER)?.Trim() ?? "",
            NoTransSumber: Convert.ToString(r.NOTRANS_SUMBER)?.Trim() ?? "",
            TglTrans: r.TGL_TRANS is null or DBNull ? null : Convert.ToDateTime(r.TGL_TRANS),
            Uraian: Convert.ToString(r.URAIAN)?.Trim() ?? "",
            Jml: Convert.ToDecimal(r.JML ?? 0m))).ToList();

        return Ok(ApiResponse<EmployeeDetailDto>.Ok(new EmployeeDetailDto(prof, totalPoin, txCnt, omzet, estKomisi, pts)));
    }

    [HttpPost("employees/{kode}/points")]
    [RequireMenu("MN0069")]
    public async Task<IActionResult> AdjustEmployeePoints(string kode, [FromBody] EmployeePointAdjustRequest req)
    {
        var k = kode.Trim();
        var userId = User.Identity?.Name ?? "API";
        if (req.Jml == 0m) return BadRequest(ApiResponse<object>.Fail("Jumlah poin tidak boleh 0."));

        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("""
                INSERT INTO POIN (PID, POIN_ID, KODE_KARYAWAN, KODE_SUMBER, NOTRANS_SUMBER, TGL_TRANS, URAIAN, JML)
                VALUES (NULL, @PId, @K, 'MANUAL', @Ref, CURRENT_DATE, @Ur, @Jml)
                """, new
            {
                PId = $"PN{DateTime.Now:yyMMddHHmmss}",
                K = k,
                Ref = req.NoTransSumber?.Trim() ?? "",
                Ur = string.IsNullOrWhiteSpace(req.Uraian) ? "Koreksi Manual Poin" : req.Uraian.Trim(),
                Jml = req.Jml
            }, tx);
            await UserLogService.WriteAsync(conn, tx, userId, k, $"Koreksi Poin Karyawan {k}: {req.Jml:+0.##;-0.##}", "Update");
        });
        return Ok(ApiResponse<object>.Ok(new { Saved = true }));
    }

    [HttpPost("employees/points/reset")]
    [RequireMenu("MN0069")]
    public async Task<IActionResult> ResetEmployeePoints([FromBody] ResetPointsRequest req)
    {
        var codes = NormalizeCodes(req.Codes);
        if (codes.Count == 0) return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 karyawan."));
        var userId = User.Identity?.Name ?? "API";
        var alasan = string.IsNullOrWhiteSpace(req.Alasan) ? "Reset Poin Jual Manual" : req.Alasan.Trim();

        int affected = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int count = 0;
            foreach (var k in codes)
            {
                var saldo = await conn.ExecuteScalarAsync<decimal>(
                    "SELECT COALESCE(SUM(JML), 0) FROM POIN WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)",
                    new { K = k }, tx);
                if (saldo != 0m)
                {
                    await conn.ExecuteAsync("""
                        INSERT INTO POIN (PID, POIN_ID, KODE_KARYAWAN, KODE_SUMBER, NOTRANS_SUMBER, TGL_TRANS, URAIAN, JML)
                        VALUES (NULL, @PId, @K, 'RESET', '', CURRENT_DATE, @Ur, @Jml)
                        """, new { PId = $"RS{DateTime.Now:yyMMddHHmmss}", K = k, Ur = alasan, Jml = -saldo }, tx);
                    count++;
                }
                await UserLogService.WriteAsync(conn, tx, userId, k, $"Reset Poin Jual Karyawan {k} (Saldo lama: {saldo:N0}) - {alasan}", "Update");
            }
            return count;
        });
        return Ok(ApiResponse<BulkOperationResult>.Ok(new BulkOperationResult(Affected: affected)));
    }

    [HttpPost("employees/bulk-status")]
    [RequireMenu("MN0069")]
    public async Task<IActionResult> BulkUpdateEmployeeStatus([FromBody] PartnerBulkStatusRequest req)
    {
        var codes = NormalizeCodes(req.Codes);
        if (codes.Count == 0) return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 karyawan."));
        var userId = User.Identity?.Name ?? "API";
        int aktifVal = req.Aktif ? 1 : 0;
        var label = req.Aktif ? "Aktifkan Karyawan" : "Nonaktifkan Karyawan";

        int affected = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int count = 0;
            foreach (var k in codes)
            {
                int u = await conn.ExecuteAsync("UPDATE KARYAWAN SET AKTIF = @A WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)", new { A = aktifVal, K = k }, tx);
                if (u > 0) { count++; await UserLogService.WriteAsync(conn, tx, userId, k, $"{label} : {k}", "Update"); }
            }
            return count;
        });
        return Ok(ApiResponse<BulkOperationResult>.Ok(new BulkOperationResult(Affected: affected, Deactivated: req.Aktif ? 0 : affected)));
    }

    [HttpPost("employees/bulk-commission")]
    [RequireMenu("MN0069")]
    public async Task<IActionResult> BulkUpdateEmployeeCommission([FromBody] EmployeeBulkCommissionRequest req)
    {
        var codes = NormalizeCodes(req.Codes);
        if (codes.Count == 0) return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 karyawan."));
        var userId = User.Identity?.Name ?? "API";
        var jns = string.IsNullOrWhiteSpace(req.JnsKomisi) ? "Per Faktur Jual" : req.JnsKomisi.Trim();

        int affected = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int count = 0;
            foreach (var k in codes)
            {
                int u = await conn.ExecuteAsync("UPDATE KARYAWAN SET JNS_KOMISI = @J, KOMISI = @C WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)", new { J = jns, C = req.Komisi, K = k }, tx);
                if (u > 0) { count++; await UserLogService.WriteAsync(conn, tx, userId, k, $"Ubah Komisi Massal {k}: {req.Komisi}% ({jns})", "Update"); }
            }
            return count;
        });
        return Ok(ApiResponse<BulkOperationResult>.Ok(new BulkOperationResult(Affected: affected)));
    }

    [HttpPost("employees/bulk-delete")]
    [RequireMenu("MN0069")]
    public async Task<IActionResult> BulkDeleteEmployees([FromBody] PartnerBulkDeleteRequest req)
    {
        var codes = NormalizeCodes(req.Codes);
        if (codes.Count == 0) return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 karyawan."));
        var userId = User.Identity?.Name ?? "API";

        var (deleted, deactivated) = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int del = 0, deact = 0;
            foreach (var k in codes)
            {
                var usedJ = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM TRANS_JUAL WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)", new { K = k }, tx);
                var usedB = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM TRANS_BELI WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)", new { K = k }, tx);
                if (usedJ > 0 || usedB > 0)
                {
                    await conn.ExecuteAsync("UPDATE KARYAWAN SET AKTIF = 0 WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)", new { K = k }, tx);
                    await UserLogService.WriteAsync(conn, tx, userId, k, $"Nonaktifkan Karyawan (Bulk) : {k}", "Update");
                    deact++;
                }
                else
                {
                    await conn.ExecuteAsync("DELETE FROM KARYAWAN WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@K)", new { K = k }, tx);
                    await UserLogService.WriteAsync(conn, tx, userId, k, $"Delete Karyawan (Bulk) : {k}", "Delete");
                    del++;
                }
            }
            return (del, deact);
        });
        return Ok(ApiResponse<BulkOperationResult>.Ok(new BulkOperationResult(Affected: deleted + deactivated, Deleted: deleted, Deactivated: deactivated)));
    }

    // ==================== LOYALITAS PELANGGAN (POIN, VOUCHER, HADIAH, EXPIRED) ====================
    [HttpGet("customers/{kode}/loyalty-history")]
    public async Task<IActionResult> GetCustomerLoyaltyHistory(string kode)
    {
        var k = kode.Trim();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var pel = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 TRIM(KODE_PELANGGAN) AS KODE, COALESCE(POIN, 0) AS POIN, EXPIRED FROM PELANGGAN WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)",
            new { K = k });
        if (pel is null) return NotFound(ApiResponse<object>.Fail("Pelanggan tidak ditemukan."));

        decimal nilaiSatuPoin = await conn.ExecuteScalarAsync<decimal>("SELECT FIRST 1 COALESCE(NILAI_POIN, 0) FROM SETING");
        int saldo = Convert.ToInt32(pel.POIN ?? 0);
        DateTime? exp = pel.EXPIRED is null or DBNull ? null : Convert.ToDateTime(pel.EXPIRED).Date;

        var entries = new List<CustomerLoyaltyHistoryItemDto>();

        var tukar = await conn.QueryAsync("""
            SELECT FIRST 25 TRIM(NOTRANS) AS NOTRANS, TGL, TRIM(COALESCE(KETERANGAN, '')) AS KET, COALESCE(TOTAL_POIN, 0) AS POIN
            FROM PELANGGAN_TUKAR_POIN WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K) ORDER BY TGL DESC, NOTRANS DESC
            """, new { K = k });
        foreach (var r in tukar)
            entries.Add(new("Tukar Poin", Convert.ToString(r.NOTRANS) ?? "", r.TGL is null or DBNull ? null : Convert.ToDateTime(r.TGL), Convert.ToString(r.KET) ?? "Penukaran barang", -Convert.ToDecimal(r.POIN ?? 0)));

        var poinPakai = await conn.QueryAsync("""
            SELECT FIRST 25 TRIM(p.NOTRANS) AS NOTRANS, p.TGL_PENUKARAN AS TGL, COALESCE(j.POIN_TUKAR, 0) AS POIN, COALESCE(j.NILAI_POIN, 0) AS NILAI
            FROM POIN_PAKAI p LEFT JOIN TRANS_JUAL j ON TRIM(j.NOTRANS) = TRIM(p.NOTRANS)
            WHERE UPPER(TRIM(p.KODE_PELANGGAN)) = UPPER(@K) ORDER BY p.TGL_PENUKARAN DESC
            """, new { K = k });
        foreach (var r in poinPakai)
            entries.Add(new("Potong Belanja", Convert.ToString(r.NOTRANS) ?? "", r.TGL is null or DBNull ? null : Convert.ToDateTime(r.TGL), $"Senilai Rp {Convert.ToDecimal(r.NILAI ?? 0):N0}", -Convert.ToDecimal(r.POIN ?? 0)));

        var vchPakai = await conn.QueryAsync("""
            SELECT FIRST 25 TRIM(vp.NOTRANS) AS NOTRANS, vp.TGL_PENUKARAN AS TGL, TRIM(vp.KODE_VOUCHER) AS KV, COALESCE(v.NILAI, 0) AS NILAI
            FROM VOUCHER_PAKAI vp LEFT JOIN VOUCHER v ON TRIM(v.KODE_VOUCHER) = TRIM(vp.KODE_VOUCHER)
            WHERE UPPER(TRIM(vp.KODE_PELANGGAN)) = UPPER(@K) ORDER BY vp.TGL_PENUKARAN DESC
            """, new { K = k });
        foreach (var r in vchPakai)
            entries.Add(new("Voucher", Convert.ToString(r.NOTRANS) ?? "", r.TGL is null or DBNull ? null : Convert.ToDateTime(r.TGL), $"Kode: {Convert.ToString(r.KV)}", Convert.ToDecimal(r.NILAI ?? 0)));

        var hadiah = await conn.QueryAsync("""
            SELECT FIRST 25 TRIM(NOTRANS) AS NOTRANS, TGL, TRIM(COALESCE(KETERANGAN, '')) AS KET, COALESCE(TOTAL, 0) AS TOT
            FROM PELANGGAN_HADIAH WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K) ORDER BY TGL DESC
            """, new { K = k });
        foreach (var r in hadiah)
            entries.Add(new("Hadiah", Convert.ToString(r.NOTRANS) ?? "", r.TGL is null or DBNull ? null : Convert.ToDateTime(r.TGL), Convert.ToString(r.KET) ?? "Hadiah member", Convert.ToDecimal(r.TOT ?? 0)));

        var orderedEntries = entries.OrderByDescending(e => e.Tanggal ?? DateTime.MinValue).ToList();
        return Ok(ApiResponse<object>.Ok(new
        {
            KodePelanggan = Convert.ToString(pel.KODE)?.Trim() ?? k,
            SaldoPoin = saldo,
            NilaiSatuPoin = nilaiSatuPoin,
            EstimasiNilaiPoin = saldo * nilaiSatuPoin,
            Expired = exp,
            IsExpired = exp.HasValue && exp.Value < DateTime.Today,
            Entries = orderedEntries,
            Items = orderedEntries,
            History = orderedEntries
        }));
    }

    [HttpPost("customers/points/reset")]
    [RequireMenu("MN0068")]
    public async Task<IActionResult> ResetCustomerPoints([FromBody] ResetPointsRequest req)
    {
        var codes = NormalizeCodes(req.Codes);
        if (codes.Count == 0) return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 pelanggan."));
        var userId = User.Identity?.Name ?? "API";
        var alasan = string.IsNullOrWhiteSpace(req.Alasan) ? "Reset Poin Manual" : req.Alasan.Trim();

        int affected = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int count = 0;
            foreach (var k in codes)
            {
                var saldo = await conn.ExecuteScalarAsync<int>("SELECT COALESCE(POIN, 0) FROM PELANGGAN WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)", new { K = k }, tx);
                int u = await conn.ExecuteAsync("UPDATE PELANGGAN SET POIN = 0 WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)", new { K = k }, tx);
                if (u > 0)
                {
                    count++;
                    await UserLogService.WriteAsync(conn, tx, userId, k, $"Reset Poin Pelanggan {k} (Saldo lama: {saldo}) - {alasan}", "Update");
                }
            }
            return count;
        });
        return Ok(ApiResponse<BulkOperationResult>.Ok(new BulkOperationResult(Affected: affected)));
    }

    [HttpPost("customers/extend-expired")]
    [RequireMenu("MN0068")]
    public async Task<IActionResult> ExtendCustomerExpired([FromBody] ExtendExpiredRequest req)
    {
        var codes = NormalizeCodes(req.Codes);
        if (codes.Count == 0) return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 pelanggan."));
        var userId = User.Identity?.Name ?? "API";

        int affected = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int count = 0;
            foreach (var k in codes)
            {
                DateTime targetDate;
                if (req.NewExpiredDate.HasValue)
                    targetDate = req.NewExpiredDate.Value.Date;
                else
                {
                    var curExp = await conn.ExecuteScalarAsync<DateTime?>("SELECT EXPIRED FROM PELANGGAN WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)", new { K = k }, tx);
                    var baseDate = (curExp.HasValue && curExp.Value.Date >= DateTime.Today) ? curExp.Value.Date : DateTime.Today;
                    targetDate = baseDate.AddMonths(Math.Max(1, req.AddMonths ?? 12));
                }

                int u = await conn.ExecuteAsync("UPDATE PELANGGAN SET EXPIRED = @Exp WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@K)", new { Exp = targetDate, K = k }, tx);
                if (u > 0)
                {
                    count++;
                    await UserLogService.WriteAsync(conn, tx, userId, k, $"Perpanjang Expired Pelanggan {k} s/d {targetDate:dd/MM/yyyy}", "Update");
                }
            }
            return count;
        });
        return Ok(ApiResponse<BulkOperationResult>.Ok(new BulkOperationResult(Affected: affected)));
    }

    // ==================== HELPER JSON BODY REFERENSI (terima string / angka / bool) ====================
    private static string GetBodyStr(Dictionary<string, System.Text.Json.JsonElement> body, string key, int maxLen = 0)
    {
        foreach (var kv in body)
        {
            if (!kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            var s = kv.Value.ValueKind switch
            {
                System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined => string.Empty,
                System.Text.Json.JsonValueKind.String => kv.Value.GetString()?.Trim() ?? string.Empty,
                _ => kv.Value.ToString().Trim()
            };
            if (maxLen > 0 && s.Length > maxLen)
                s = s[..maxLen];
            return s;
        }
        return string.Empty;
    }

    private static decimal GetBodyDec(Dictionary<string, System.Text.Json.JsonElement> body, string key, decimal fallback = 0m)
    {
        foreach (var kv in body)
        {
            if (!kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            if (kv.Value.ValueKind == System.Text.Json.JsonValueKind.Number && kv.Value.TryGetDecimal(out var d))
                return d;
            var s = kv.Value.ValueKind == System.Text.Json.JsonValueKind.String ? kv.Value.GetString()?.Trim() : kv.Value.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(s) && decimal.TryParse(s.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var ds))
                return ds;
            return fallback;
        }
        return fallback;
    }

    private static int GetBodyInt(Dictionary<string, System.Text.Json.JsonElement> body, string key, int fallback = 0)
    {
        foreach (var kv in body)
        {
            if (!kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            if (kv.Value.ValueKind == System.Text.Json.JsonValueKind.True) return 1;
            if (kv.Value.ValueKind == System.Text.Json.JsonValueKind.False) return 0;
            if (kv.Value.ValueKind == System.Text.Json.JsonValueKind.Number && kv.Value.TryGetInt32(out var iv)) return iv;
            var s = kv.Value.ValueKind == System.Text.Json.JsonValueKind.String ? kv.Value.GetString()?.Trim() : kv.Value.ToString().Trim();
            if (int.TryParse(s, out var si)) return si;
            if (bool.TryParse(s, out var sb)) return sb ? 1 : 0;
            return fallback;
        }
        return fallback;
    }

    // ==================== SERVICE (MN0070) ====================
    [HttpGet("services")]
    public async Task<IActionResult> GetServices() =>
        await QueryLookupAsync("SELECT TRIM(KODE_SERVICE) AS KODE_SERVICE, TRIM(NAMA_SERVICE) AS NAMA_SERVICE, TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN, COALESCE(BIAYA, 0) AS BIAYA, COALESCE(AKTIF, 1) AS AKTIF FROM SERVICE ORDER BY NAMA_SERVICE", null);

    [HttpGet("services/next-code")]
    public async Task<IActionResult> GetNextServiceCode()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<NextCodeResponse>.Ok(new NextCodeResponse(await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextServiceCodeAsync(conn))));
    }

    [HttpPost("services")]
    [RequireMenu("MN0070")]
    public async Task<IActionResult> UpsertService([FromBody] Dictionary<string, System.Text.Json.JsonElement> body)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        string kode = GetBodyStr(body, "kodeService", 30);
        if (string.IsNullOrEmpty(kode))
            kode = await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextServiceCodeAsync(conn);
        string nama = GetBodyStr(body, "namaService", 300);
        if (string.IsNullOrEmpty(nama)) nama = kode;
        string ket = GetBodyStr(body, "keterangan", 300);
        decimal biaya = Math.Max(0m, GetBodyDec(body, "biaya", 0m));
        int aktif = GetBodyInt(body, "aktif", 1) == 0 ? 0 : 1;
        var userId = User.Identity?.Name ?? "API";

        await _db.ExecuteInTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync("""
                UPDATE OR INSERT INTO SERVICE (KODE_SERVICE, NAMA_SERVICE, KETERANGAN, BIAYA, AKTIF)
                VALUES (@K, @Nm, @Ket, @Biaya, @Aktif)
                MATCHING (KODE_SERVICE)
                """, new { K = kode, Nm = nama, Ket = ket, Biaya = biaya, Aktif = aktif }, tx);
            await UserLogService.WriteAsync(c, tx, userId, kode, $"Simpan Jasa : {kode} ({nama})", "Update");
        });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { KodeService = kode, Saved = true }));
    }

    // ==================== REFERENSI LAINNYA (MN0071–MN0077) ====================
    [HttpGet("divisions/next-code")]
    public async Task<IActionResult> GetNextDivisionCode()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<NextCodeResponse>.Ok(new NextCodeResponse(await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextDivisionCodeAsync(conn))));
    }

    [HttpGet("divisions")]
    public async Task<IActionResult> GetDivisions() =>
        await QueryLookupAsync("SELECT TRIM(KODE_DIVISI) AS KODE_DIVISI, TRIM(NAMA_DIVISI) AS NAMA_DIVISI, TRIM(COALESCE(KODE_INDEX, '')) AS KODE_INDEX FROM DIVISI ORDER BY NAMA_DIVISI", null);

    [HttpPost("divisions")]
    [RequireMenu("MN0071")]
    public async Task<IActionResult> UpsertDivision([FromBody] Dictionary<string, System.Text.Json.JsonElement> body)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        string k = GetBodyStr(body, "kodeDivisi", 20);
        if (string.IsNullOrEmpty(k))
            k = await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextDivisionCodeAsync(conn);
        string nm = GetBodyStr(body, "namaDivisi", 50);
        if (string.IsNullOrEmpty(nm)) nm = k;
        string idx = GetBodyStr(body, "kodeIndex", 10);
        if (string.IsNullOrEmpty(idx)) idx = k.Length > 10 ? k[..10] : k;
        var userId = User.Identity?.Name ?? "API";

        await _db.ExecuteInTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync("UPDATE OR INSERT INTO DIVISI (KODE_DIVISI, NAMA_DIVISI, KODE_INDEX) VALUES (@K, @Nm, @Idx) MATCHING (KODE_DIVISI)",
                new { K = k, Nm = nm, Idx = idx }, tx);
            await UserLogService.WriteAsync(c, tx, userId, k, $"Simpan Divisi : {k} ({nm})", "Update");
        });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { Kode = k, Saved = true }));
    }

    [HttpDelete("divisions/{kode}")]
    [RequireMenu("MN0071")]
    public async Task<IActionResult> DeleteDivision(string kode) =>
        await DeleteRefWithBarangGuardAsync("DIVISI", "KODE_DIVISI", "DIVISI", "Divisi", kode);

    [HttpGet("groups/next-code")]
    public async Task<IActionResult> GetNextGroupCode()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<NextCodeResponse>.Ok(new NextCodeResponse(await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextGroupCodeAsync(conn))));
    }

    [HttpGet("groups")]
    public async Task<IActionResult> GetGroups() =>
        await QueryLookupAsync("""
            SELECT TRIM(k.KODE_KELOMPOK) AS KODE_KELOMPOK,
                   TRIM(k.NAMA_KELOMPOK) AS NAMA_KELOMPOK,
                   TRIM(COALESCE(k.KODE_INDEX, '')) AS KODE_INDEX,
                   TRIM(COALESCE(k.KODE_DIVISI, '')) AS KODE_DIVISI,
                   TRIM(COALESCE(d.NAMA_DIVISI, '')) AS NAMA_DIVISI
            FROM KELOMPOK k
            LEFT JOIN DIVISI d ON UPPER(TRIM(d.KODE_DIVISI)) = UPPER(TRIM(k.KODE_DIVISI))
            ORDER BY k.NAMA_KELOMPOK
            """, null);

    [HttpPost("groups")]
    [RequireMenu("MN0072")]
    public async Task<IActionResult> UpsertGroup([FromBody] Dictionary<string, System.Text.Json.JsonElement> body)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        string k = GetBodyStr(body, "kodeKelompok", 20);
        if (string.IsNullOrEmpty(k))
            k = await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextGroupCodeAsync(conn);
        string nm = GetBodyStr(body, "namaKelompok", 50);
        if (string.IsNullOrEmpty(nm)) nm = k;
        string div = GetBodyStr(body, "kodeDivisi", 20);
        string idx = GetBodyStr(body, "kodeIndex", 10);
        if (string.IsNullOrEmpty(idx)) idx = k.Length > 10 ? k[..10] : k;
        var userId = User.Identity?.Name ?? "API";

        await _db.ExecuteInTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync("UPDATE OR INSERT INTO KELOMPOK (KODE_KELOMPOK, NAMA_KELOMPOK, KODE_INDEX, KODE_DIVISI) VALUES (@K, @Nm, @Idx, @Div) MATCHING (KODE_KELOMPOK)",
                new { K = k, Nm = nm, Idx = idx, Div = div }, tx);
            await UserLogService.WriteAsync(c, tx, userId, k, $"Simpan Kelompok : {k} ({nm})", "Update");
        });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { Kode = k, Saved = true }));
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
    public async Task<IActionResult> UpsertUnit([FromBody] Dictionary<string, System.Text.Json.JsonElement> body)
    {
        string k = GetBodyStr(body, "kodeSatuan", 20);
        string nm = GetBodyStr(body, "namaSatuan", 50);
        return await ExecUpsertAsync("UPDATE OR INSERT INTO SATUAN (KODE_SATUAN, NAMA_SATUAN) VALUES (@K, @Nm) MATCHING (KODE_SATUAN)", k, nm);
    }

    [HttpDelete("units/{kode}")]
    [RequireMenu("MN0073")]
    public async Task<IActionResult> DeleteUnit(string kode) =>
        await DeleteRefWithBarangGuardAsync("SATUAN", "KODE_SATUAN", "SATUAN", "Satuan", kode);

    [HttpGet("warehouses/next-code")]
    public async Task<IActionResult> GetNextWarehouseCode()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<NextCodeResponse>.Ok(new NextCodeResponse(await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextWarehouseCodeAsync(conn))));
    }

    [HttpGet("warehouses")]
    public async Task<IActionResult> GetWarehouses() =>
        await QueryLookupAsync("SELECT TRIM(KODE_GUDANG) AS KODE_GUDANG, TRIM(NAMA_GUDANG) AS NAMA_GUDANG, TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN, COALESCE(GUDANG_JUAL, 1) AS GUDANG_JUAL FROM GUDANG ORDER BY NAMA_GUDANG", null);

    [HttpPost("warehouses")]
    [RequireMenu("MN0074")]
    public async Task<IActionResult> UpsertWarehouse([FromBody] Dictionary<string, System.Text.Json.JsonElement> body)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        string k = GetBodyStr(body, "kodeGudang", 10);
        if (string.IsNullOrEmpty(k))
            k = await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextWarehouseCodeAsync(conn);
        if (k.Length > 10) k = k[..10];
        string nm = GetBodyStr(body, "namaGudang", 50);
        if (string.IsNullOrEmpty(nm)) nm = k;
        string ket = GetBodyStr(body, "keterangan", 100);
        int jual = GetBodyInt(body, "gudangJual", 1) == 0 ? 0 : 1;
        var userId = User.Identity?.Name ?? "API";

        await _db.ExecuteInTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync("UPDATE OR INSERT INTO GUDANG (KODE_GUDANG, NAMA_GUDANG, KETERANGAN, GUDANG_JUAL) VALUES (@K, @Nm, @Ket, @Jual) MATCHING (KODE_GUDANG)",
                new { K = k, Nm = nm, Ket = ket, Jual = jual }, tx);
            await UserLogService.WriteAsync(c, tx, userId, k, $"Simpan Gudang : {k} ({nm})", "Update");
        });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { Kode = k, Saved = true }));
    }

    [HttpGet("racks/next-code")]
    public async Task<IActionResult> GetNextRackCode()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<NextCodeResponse>.Ok(new NextCodeResponse(await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextRackCodeAsync(conn))));
    }

    [HttpGet("racks")]
    public async Task<IActionResult> GetRacks() =>
        await QueryLookupAsync("SELECT TRIM(KODE_RAK) AS KODE_RAK, TRIM(NAMA_RAK) AS NAMA_RAK, TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN FROM RAK ORDER BY NAMA_RAK", null);

    [HttpPost("racks")]
    [RequireMenu("MN0075")]
    public async Task<IActionResult> UpsertRack([FromBody] Dictionary<string, System.Text.Json.JsonElement> body)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        string k = GetBodyStr(body, "kodeRak", 10);
        if (string.IsNullOrEmpty(k))
            k = await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextRackCodeAsync(conn);
        if (k.Length > 10) k = k[..10];
        string nm = GetBodyStr(body, "namaRak", 50);
        if (string.IsNullOrEmpty(nm)) nm = k;
        string ket = GetBodyStr(body, "keterangan", 100);
        var userId = User.Identity?.Name ?? "API";

        await _db.ExecuteInTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync("UPDATE OR INSERT INTO RAK (KODE_RAK, NAMA_RAK, KETERANGAN) VALUES (@K, @Nm, @Ket) MATCHING (KODE_RAK)",
                new { K = k, Nm = nm, Ket = ket }, tx);
            await UserLogService.WriteAsync(c, tx, userId, k, $"Simpan Rak : {k} ({nm})", "Update");
        });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { Kode = k, Saved = true }));
    }

    [HttpDelete("racks/{kode}")]
    [RequireMenu("MN0075")]
    public async Task<IActionResult> DeleteRack(string kode) =>
        await DeleteRefWithBarangGuardAsync("RAK", "KODE_RAK", "KODE_RAK", "Rak", kode);

    [HttpGet("banks")]
    public async Task<IActionResult> GetBanks()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await EnsureDefaultQrisBankAsync(conn);
        var rows = await conn.QueryAsync("SELECT TRIM(KODE_BANK) AS KODE_BANK, TRIM(NAMA_BANK) AS NAMA_BANK, COALESCE(BIAYA_ADMIN, 0) AS BIAYA_ADMIN FROM BANK ORDER BY NAMA_BANK");
        return Ok(ApiResponse<object>.Ok(rows));
    }

    private static async Task EnsureDefaultQrisBankAsync(System.Data.Common.DbConnection conn)
    {
        var count = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM BANK WHERE UPPER(TRIM(KODE_BANK)) = 'QRIS' OR UPPER(TRIM(NAMA_BANK)) CONTAINING 'QRIS'");
        if (count > 0) return;
        try
        {
            await conn.ExecuteAsync(
                "INSERT INTO BANK (KODE_BANK, NAMA_BANK, BIAYA_ADMIN) VALUES ('QRIS', 'QRIS', 0.7)");
            MasterCatalogService.InvalidateGlobal();
        }
        catch
        {
            // Abaikan race condition bila terminal lain sudah membuat baris QRIS bersamaan
        }
    }

    [HttpPost("banks")]
    [RequireMenu("MN0076")]
    public async Task<IActionResult> UpsertBank([FromBody] Dictionary<string, System.Text.Json.JsonElement> body)
    {
        var k = GetBodyStr(body, "kodeBank", 20);
        var nm = GetBodyStr(body, "namaBank", 50);
        if (string.IsNullOrWhiteSpace(k) || string.IsNullOrWhiteSpace(nm))
            return BadRequest(ApiResponse<object>.Fail("Kode Bank dan Nama Bank wajib diisi."));
        decimal biayaAdmin = Math.Max(0m, GetBodyDec(body, "biayaAdmin", 0m));
        var userId = User.Identity?.Name ?? "API";

        await _db.ExecuteInTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(
                "UPDATE OR INSERT INTO BANK (KODE_BANK, NAMA_BANK, BIAYA_ADMIN) VALUES (@K, @Nm, @Ba) MATCHING (KODE_BANK)",
                new { K = k, Nm = nm, Ba = biayaAdmin }, tx);
            await UserLogService.WriteAsync(c, tx, userId, k, $"Simpan Bank : {k} ({nm}, Admin {biayaAdmin:0.##}%)", "Update");
        });
        MasterCatalogService.InvalidateGlobal();
        return Ok(ApiResponse<object>.Ok(new { Kode = k, Nama = nm, BiayaAdmin = biayaAdmin }));
    }

    [HttpGet("branches/next-code")]
    public async Task<IActionResult> GetNextBranchCode()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<NextCodeResponse>.Ok(new NextCodeResponse(await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextBranchCodeAsync(conn))));
    }

    [HttpGet("branches")]
    public async Task<IActionResult> GetBranches() =>
        await QueryLookupAsync("SELECT TRIM(KODE_CABANG) AS KODE_CABANG, TRIM(NAMA_CABANG) AS NAMA_CABANG, TRIM(COALESCE(ALAMAT, '')) AS ALAMAT, COALESCE(AKTIF, 1) AS AKTIF FROM CABANG ORDER BY NAMA_CABANG", null);

    [HttpPost("branches")]
    [RequireMenu("MN0077")]
    public async Task<IActionResult> UpsertBranch([FromBody] Dictionary<string, System.Text.Json.JsonElement> body)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        string k = GetBodyStr(body, "kodeCabang", 20);
        if (string.IsNullOrEmpty(k))
            k = await KasirApiService.Core.Services.MasterCodeGenerator.ComputeNextBranchCodeAsync(conn);
        string nm = GetBodyStr(body, "namaCabang", 100);
        if (string.IsNullOrEmpty(nm)) nm = k;
        string alamat = GetBodyStr(body, "alamat", 200);
        int aktif = GetBodyInt(body, "aktif", 1) == 0 ? 0 : 1;
        var userId = User.Identity?.Name ?? "API";

        await _db.ExecuteInTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync("UPDATE OR INSERT INTO CABANG (KODE_CABANG, NAMA_CABANG, ALAMAT, AKTIF) VALUES (@K, @Nm, @Alamat, @Aktif) MATCHING (KODE_CABANG)",
                new { K = k, Nm = nm, Alamat = alamat, Aktif = aktif }, tx);
            await UserLogService.WriteAsync(c, tx, userId, k, $"Simpan Cabang : {k} ({nm})", "Update");
        });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { Kode = k, Saved = true }));
    }

    [HttpDelete("branches/{kode}")]
    [RequireMenu("MN0077")]
    public async Task<IActionResult> DeleteBranch(string kode)
    {
        var k = kode.Trim();
        var userId = User.Identity?.Name ?? "API";
        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("DELETE FROM CABANG WHERE UPPER(TRIM(KODE_CABANG)) = UPPER(@K)", new { K = k }, tx);
            await UserLogService.WriteAsync(conn, tx, userId, k, $"Delete Cabang : {k}", "Delete");
        });
        return Ok(ApiResponse<object>.Ok(new { Kode = k, Deleted = true }));
    }

    [HttpDelete("warehouses/{kode}")]
    [RequireMenu("MN0074")]
    public async Task<IActionResult> DeleteWarehouse(string kode)
    {
        var k = kode.Trim();
        var userId = User.Identity?.Name ?? "API";
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var used = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM STOK_BARANG_GUDANG WHERE UPPER(TRIM(KODE_GUDANG)) = UPPER(@K) AND COALESCE(STOK_AKHIR, 0) <> 0", new { K = k });
        if (used > 0) return Conflict(ApiResponse<object>.Fail($"Gudang [{k}] masih memiliki stok aktif pada {used} item."));
        await _db.ExecuteInTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync("DELETE FROM GUDANG WHERE UPPER(TRIM(KODE_GUDANG)) = UPPER(@K)", new { K = k }, tx);
            await UserLogService.WriteAsync(c, tx, userId, k, $"Delete Gudang : {k}", "Delete");
        });
        return Ok(ApiResponse<object>.Ok(new { Kode = k, Deleted = true }));
    }

    [HttpDelete("banks/{kode}")]
    [RequireMenu("MN0076")]
    public async Task<IActionResult> DeleteBank(string kode)
    {
        var k = kode.Trim();
        var userId = User.Identity?.Name ?? "API";
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var used = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM TRANS_JUAL WHERE UPPER(TRIM(COALESCE(KODE_BANK, ''))) = UPPER(@K)", new { K = k });
        if (used > 0) return Conflict(ApiResponse<object>.Fail($"Bank [{k}] sudah terpakai pada {used} transaksi penjualan."));
        await _db.ExecuteInTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync("DELETE FROM BANK WHERE UPPER(TRIM(KODE_BANK)) = UPPER(@K)", new { K = k }, tx);
            await UserLogService.WriteAsync(c, tx, userId, k, $"Delete Bank : {k}", "Delete");
        });
        return Ok(ApiResponse<object>.Ok(new { Kode = k, Deleted = true }));
    }

    [HttpDelete("services/{kode}")]
    [RequireMenu("MN0070")]
    public async Task<IActionResult> DeleteService(string kode)
    {
        var k = kode.Trim();
        var userId = User.Identity?.Name ?? "API";
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var used = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM TRANS_SERVICE WHERE UPPER(TRIM(COALESCE(KODE_SERVICE, ''))) = UPPER(@K)", new { K = k });
        if (used > 0)
        {
            await _db.ExecuteInTransactionAsync(async (c, tx) =>
            {
                await c.ExecuteAsync("UPDATE SERVICE SET AKTIF = 0 WHERE UPPER(TRIM(KODE_SERVICE)) = UPPER(@K)", new { K = k }, tx);
                await UserLogService.WriteAsync(c, tx, userId, k, $"Nonaktifkan Jasa : {k}", "Update");
            });
            return Ok(ApiResponse<object>.Ok(new { Kode = k, SoftDeleted = true }));
        }
        await _db.ExecuteInTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync("DELETE FROM SERVICE WHERE UPPER(TRIM(KODE_SERVICE)) = UPPER(@K)", new { K = k }, tx);
            await UserLogService.WriteAsync(c, tx, userId, k, $"Delete Jasa : {k}", "Delete");
        });
        return Ok(ApiResponse<object>.Ok(new { Kode = k, Deleted = true }));
    }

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
        var userId = User.Identity?.Name ?? "API";
        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync(sql, new { K = kode.Trim(), Nm = string.IsNullOrWhiteSpace(nama) ? kode.Trim() : nama.Trim() }, tx);
            await UserLogService.WriteAsync(conn, tx, userId, kode.Trim(), $"Simpan Referensi : {kode.Trim()}", "Update");
        });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { Kode = kode.Trim(), Saved = true }));
    }

    private async Task<IActionResult> DeleteRefWithBarangGuardAsync(string table, string pkCol, string barangCol, string label, string kode)
    {
        string k = kode.Trim();
        var userId = User.Identity?.Name ?? "API";
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var used = await conn.ExecuteScalarAsync<int>(
            $"SELECT COUNT(*) FROM BARANG WHERE UPPER(TRIM({barangCol})) = UPPER(@K)",
            new { K = k });
        if (used > 0)
            return Conflict(ApiResponse<object>.Fail($"Maaf {label} [{k}] tidak dapat dihapus karena masih terpakai pada {used} item barang."));

        await _db.ExecuteInTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync($"DELETE FROM {table} WHERE UPPER(TRIM({pkCol})) = UPPER(@K)", new { K = k }, tx);
            await UserLogService.WriteAsync(c, tx, userId, k, $"Delete {label} : {k}", "Delete");
        });
        _catalog.Invalidate();
        return Ok(ApiResponse<object>.Ok(new { Kode = k, Deleted = true }));
    }
}
