using System.Security.Claims;
using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using KasirApiService.Core.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KasirApiService.Host.Controllers;

/// <summary>
/// Endpoint Export & Import Master Data Excel (8-sheet format identik dengan
/// Template Grosir.xls milik Utility Administrator KASIR.exe).
/// Bisa dipakai dari BackOffice Desktop, Android, maupun dibuka langsung di Excel / KASIR.exe.
/// </summary>
[ApiController]
[Route("api/admin/excel")]
[Authorize]
public sealed class ExcelTransferController : ControllerBase
{
    private readonly ExcelImportExportService _excel;
    private readonly IFirebirdDbFactory _db;

    public ExcelTransferController(ExcelImportExportService excel, IFirebirdDbFactory db)
    {
        _excel = excel;
        _db = db;
    }

    /// <summary>
    /// Mengembalikan jumlah baris terkini pada masing-masing 8 tabel master untuk badge Ekspor Excel.
    /// </summary>
    [HttpGet("counts")]
    public async Task<IActionResult> GetSheetCounts()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var counts = await conn.QueryFirstAsync<dynamic>("""
            SELECT FIRST 1
                (SELECT COUNT(*) FROM BARANG) AS BARANG,
                (SELECT COUNT(*) FROM KONVERSI_SATUAN) AS KONVERSI,
                (SELECT COUNT(*) FROM DIVISI) AS DIVISI,
                (SELECT COUNT(*) FROM SATUAN) AS SATUAN,
                (SELECT COUNT(*) FROM KELOMPOK) AS KELOMPOK,
                (SELECT COUNT(*) FROM PEMASOK) AS PEMASOK,
                (SELECT COUNT(*) FROM KARYAWAN) AS KARYAWAN,
                (SELECT COUNT(*) FROM PELANGGAN) AS PELANGGAN
            FROM RDB$DATABASE
            """);
        return Ok(ApiResponse<object>.Ok(new
        {
            barang = Convert.ToInt32(counts.BARANG ?? 0),
            konversi = Convert.ToInt32(counts.KONVERSI ?? 0),
            divisi = Convert.ToInt32(counts.DIVISI ?? 0),
            satuan = Convert.ToInt32(counts.SATUAN ?? 0),
            kelompok = Convert.ToInt32(counts.KELOMPOK ?? 0),
            pemasok = Convert.ToInt32(counts.PEMASOK ?? 0),
            karyawan = Convert.ToInt32(counts.KARYAWAN ?? 0),
            pelanggan = Convert.ToInt32(counts.PELANGGAN ?? 0)
        }));
    }

    /// <summary>
    /// Mengembalikan daftar 8 sheet, urutan dependensi, dan susunan kolom resmi Template SIMPOS.
    /// </summary>
    [HttpGet("metadata")]
    [ProducesResponseType(typeof(ApiResponse<ExcelExportMetadataDto>), StatusCodes.Status200OK)]
    public IActionResult GetMetadata() =>
        Ok(ApiResponse<ExcelExportMetadataDto>.Ok(ExcelImportExportService.GetMetadata()));

    /// <summary>
    /// Ekspor master data dari DATA.FDB ke file Excel (.xlsx atau .xls) dengan format 8-sheet
    /// identik Template Grosir.xls agar mudah diedit massal di Excel lalu diimpor kembali.
    /// </summary>
    /// <param name="sheets">Daftar sheet dipisah koma (mis. Barang,Konversi) atau 'all' (default).</param>
    /// <param name="format">Format file: 'xlsx' (default, modern/Android) atau 'xls' (kompatibel KASIR.exe).</param>
    /// <param name="includeInactive">Sertakan data non-aktif (default false).</param>
    [HttpGet("export")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> Export(
        [FromQuery] string? sheets = "all",
        [FromQuery] string format = "xlsx",
        [FromQuery] bool includeInactive = false)
    {
        try
        {
            var (bytes, contentType, fileName) = await _excel.ExportWorkbookAsync(
                sheets: sheets,
                format: format,
                templateOnly: false,
                includeInactive: includeInactive);

            return File(bytes, contentType, fileName);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ApiResponse<object>.Fail(ex.Message));
        }
    }

    /// <summary>
    /// Unduh template Excel kosong (.xlsx atau .xls) berformat 8-sheet siap isi.
    /// </summary>
    [HttpGet("template")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> DownloadTemplate(
        [FromQuery] string? sheets = "all",
        [FromQuery] string format = "xlsx")
    {
        try
        {
            var (bytes, contentType, fileName) = await _excel.ExportWorkbookAsync(
                sheets: sheets,
                format: format,
                templateOnly: true,
                includeInactive: false);

            return File(bytes, contentType, fileName);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ApiResponse<object>.Fail(ex.Message));
        }
    }

    /// <summary>
    /// Impor master data dari file Excel (.xlsx atau .xls) berformat 8-sheet (Safe Upsert).
    /// Gunakan dryRun=true terlebih dahulu untuk pratinjau jumlah tambah/ubah/error tanpa mengubah database.
    /// </summary>
    /// <param name="file">File Excel (.xlsx atau .xls) dalam multipart/form-data.</param>
    /// <param name="dryRun">Jika true (default), hanya validasi & pratinjau tanpa menyimpan ke DATA.FDB.</param>
    /// <param name="sheets">Daftar sheet dipisah koma atau 'all' (default).</param>
    /// <param name="updateExisting">Jika true (default), kode yang sudah ada akan diperbarui; jika false, dilewati.</param>
    /// <param name="updateStock">Jika false (default), kolom STOK OPNAME tidak menimpa stok berjalan barang eksisting agar aman dari transaksi kasir.</param>
    [HttpPost("import")]
    [RequestSizeLimit(52_428_800)] // 50 MB
    [Consumes("multipart/form-data")]
    [ProducesResponseType(typeof(ApiResponse<ExcelImportResultDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Import(
        IFormFile? file,
        [FromQuery] bool dryRun = true,
        [FromQuery] string? sheets = "all",
        [FromQuery] bool updateExisting = true,
        [FromQuery] bool updateStock = false)
    {
        if (file is null || file.Length == 0)
            return BadRequest(ApiResponse<object>.Fail("File Excel wajib diunggah (field 'file')."));

        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (ext is not (".xlsx" or ".xls"))
            return BadRequest(ApiResponse<object>.Fail("Ekstensi file tidak didukung. Gunakan .xlsx atau .xls."));

        try
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier)
                         ?? User.FindFirstValue(ClaimTypes.Name)
                         ?? "ADMIN";

            await using var stream = file.OpenReadStream();
            var result = await _excel.ImportWorkbookAsync(
                fileStream: stream,
                fileName: file.FileName,
                dryRun: dryRun,
                sheets: sheets,
                updateExisting: updateExisting,
                updateStock: updateStock,
                userId: userId);

            return Ok(ApiResponse<ExcelImportResultDto>.Ok(result));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ApiResponse<object>.Fail(ex.Message));
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError,
                ApiResponse<object>.Fail($"Gagal memproses file Excel: {ex.Message}"));
        }
    }
}

