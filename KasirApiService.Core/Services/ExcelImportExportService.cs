using System.Globalization;
using Dapper;
using FirebirdSql.Data.FirebirdClient;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using NPOI.HSSF.UserModel;
using NPOI.SS.UserModel;
using NPOI.XSSF.UserModel;

namespace KasirApiService.Core.Services;

/// <summary>
/// Layanan Export & Import Excel 8-sheet yang 100% kompatibel dengan format
/// Template Grosir.xls milik Utility Administrator KASIR.exe (SIMPOS).
/// Mendukung format .xlsx (modern/Android) maupun .xls (BIFF8 legacy KASIR.exe).
/// </summary>
public sealed class ExcelImportExportService
{
    private readonly IFirebirdDbFactory _db;
    private readonly MasterCatalogService _catalog;

    // Urutan sheet saat export mengikuti persis urutan Template Grosir.xls
    public static readonly string[] ExportSheetOrder =
    [
        "Barang", "Konversi", "Divisi", "Satuan", "Kelompok", "Pemasok", "Karyawan", "Pelanggan"
    ];

    // Urutan sheet saat import mengikuti urutan dependensi master data
    public static readonly string[] ImportDependencyOrder =
    [
        "Divisi", "Satuan", "Kelompok", "Pemasok", "Karyawan", "Pelanggan", "Barang", "Konversi"
    ];

    private static readonly string[] BarangHeaders =
    [
        "KODE", "NAMA", "ALIAS", "BARCODE", "BARCODE PABRIK", "SATUAN", "DIVISI", "KELOMPOK", "PEMASOK", "KODE RAK",
        "HRGBELI", "MARGIN", "HRGJUAL", "STOK MIN", "STOK MAX", "STOK OPNAME", "JML REORDER", "JML REORDER",
        "MARGIN1", "HRGLEVEL1", "MARGIN2", "HRGLEVEL2", "MARGIN3", "HRGLEVEL3",
        "HTINGAT1MIN", "HTINGKAT1MAX", "HRGTINGKAT1",
        "HTINGAT2MIN", "HTINGKAT 2mAX", "HRGTINGKAT 2",
        "HTINGAT3MIN", "HTINGKAT3MAX", "HRGTINGKAT3"
    ];

    private static readonly string[] KonversiHeaders =
        ["KODE BARANG", "SATUAN KONVERSI", "JML KONVERSI", "HRG SATUAN", "SBARCODE"];

    private static readonly string[] DivisiHeaders =
        ["KODE", "NAMA", "INDEX"];

    private static readonly string[] SatuanHeaders =
        ["KODE", "NAMA"];

    private static readonly string[] KelompokHeaders =
        ["KODE", "NAMA", "INDEX", "KODE DIVISI"];

    private static readonly string[] PemasokHeaders =
        ["KODE", "NAMA", "ALAMAT", "KOTA", "TLP", "HP", "EMAIL", "TGL", "BATAS KREDIT"];

    private static readonly string[] KaryawanHeaders =
        ["KODE", "NAMA", "ALAMAT", "KOTA", "TLP", "HP", "EMAIL", "TGLLHR", "BATAS KREDIT"];

    private static readonly string[] PelangganHeaders =
        ["KODE", "NAMA", "ALAMAT", "KOTA", "TLP", "HP", "EMAIL", "TGLLHR", "BATAS KREDIT",
         "LEVEL", "POIN", "TGLDAFTAR", "EXPIRED", "DPT_POIN", "DPT_DISKON"];

    public ExcelImportExportService(IFirebirdDbFactory db, MasterCatalogService catalog)
    {
        _db = db;
        _catalog = catalog;
    }

    public static ExcelExportMetadataDto GetMetadata() => new(
        SupportedFormats: ["xlsx", "xls"],
        Sheets:
        [
            new("Barang", "BARANG", 7, BarangHeaders),
            new("Konversi", "KONVERSI_SATUAN", 8, KonversiHeaders),
            new("Divisi", "DIVISI", 1, DivisiHeaders),
            new("Satuan", "SATUAN", 2, SatuanHeaders),
            new("Kelompok", "KELOMPOK", 3, KelompokHeaders),
            new("Pemasok", "PEMASOK", 4, PemasokHeaders),
            new("Karyawan", "KARYAWAN", 5, KaryawanHeaders),
            new("Pelanggan", "PELANGGAN", 6, PelangganHeaders)
        ]);

    private static HashSet<string> ParseSelectedSheets(string? sheetsParam)
    {
        if (string.IsNullOrWhiteSpace(sheetsParam) ||
            sheetsParam.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return new HashSet<string>(ExportSheetOrder, StringComparer.OrdinalIgnoreCase);
        }

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in sheetsParam.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var matched = ExportSheetOrder.FirstOrDefault(s => s.Equals(raw, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
                result.Add(matched);
        }

        if (result.Count == 0)
            throw new ArgumentException($"Parameter sheets tidak valid. Pilihan: {string.Join(", ", ExportSheetOrder)} atau 'all'.");

        return result;
    }

    // ==================== EXPORT ====================

    public async Task<(byte[] Bytes, string ContentType, string FileName)> ExportWorkbookAsync(
        string? sheets = null,
        string format = "xlsx",
        bool templateOnly = false,
        bool includeInactive = false)
    {
        var fmt = (format ?? "xlsx").Trim().ToLowerInvariant();
        if (fmt is not ("xlsx" or "xls"))
            throw new ArgumentException("Format harus 'xlsx' atau 'xls'.");

        var selected = ParseSelectedSheets(sheets);

        using IWorkbook wb = fmt == "xls" ? new HSSFWorkbook() : new XSSFWorkbook();
        var styles = CreateStyles(wb);

        await using var conn = _db.CreateConnection();
        if (!templateOnly)
            await conn.OpenAsync();

        foreach (var sheetName in ExportSheetOrder)
        {
            if (!selected.Contains(sheetName))
                continue;

            switch (sheetName)
            {
                case "Barang":
                    await WriteBarangSheetAsync(wb, styles, conn, templateOnly, includeInactive);
                    break;
                case "Konversi":
                    await WriteKonversiSheetAsync(wb, styles, conn, templateOnly);
                    break;
                case "Divisi":
                    await WriteDivisiSheetAsync(wb, styles, conn, templateOnly);
                    break;
                case "Satuan":
                    await WriteSatuanSheetAsync(wb, styles, conn, templateOnly);
                    break;
                case "Kelompok":
                    await WriteKelompokSheetAsync(wb, styles, conn, templateOnly);
                    break;
                case "Pemasok":
                    await WritePemasokSheetAsync(wb, styles, conn, templateOnly, includeInactive);
                    break;
                case "Karyawan":
                    await WriteKaryawanSheetAsync(wb, styles, conn, templateOnly, includeInactive);
                    break;
                case "Pelanggan":
                    await WritePelangganSheetAsync(wb, styles, conn, templateOnly, includeInactive);
                    break;
            }
        }

        using var ms = new MemoryStream();
        wb.Write(ms, leaveOpen: true);
        var bytes = ms.ToArray();

        string contentType = fmt == "xls"
            ? "application/vnd.ms-excel"
            : "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
        string prefix = templateOnly ? "Template_SIMPOS" : "Export_Master_SIMPOS";
        string fileName = $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}.{fmt}";

        return (bytes, contentType, fileName);
    }

    private sealed record WorkbookStyles(
        ICellStyle Header,
        ICellStyle Text,
        ICellStyle Integer,
        ICellStyle Decimal2,
        ICellStyle Date);

    private static WorkbookStyles CreateStyles(IWorkbook wb)
    {
        var dataFormat = wb.CreateDataFormat();

        var headerFont = wb.CreateFont();
        headerFont.IsBold = true;

        var header = wb.CreateCellStyle();
        header.SetFont(headerFont);
        header.FillForegroundColor = IndexedColors.Grey25Percent.Index;
        header.FillPattern = FillPattern.SolidForeground;
        header.BorderBottom = BorderStyle.Thin;
        header.BorderTop = BorderStyle.Thin;
        header.BorderLeft = BorderStyle.Thin;
        header.BorderRight = BorderStyle.Thin;

        var text = wb.CreateCellStyle();
        text.DataFormat = dataFormat.GetFormat("@");

        var integer = wb.CreateCellStyle();
        integer.DataFormat = dataFormat.GetFormat("#,##0");

        var dec2 = wb.CreateCellStyle();
        dec2.DataFormat = dataFormat.GetFormat("#,##0.00");

        var date = wb.CreateCellStyle();
        date.DataFormat = dataFormat.GetFormat("yyyy-MM-dd");

        return new WorkbookStyles(header, text, integer, dec2, date);
    }

    private static ISheet CreateSheetWithHeaders(IWorkbook wb, string name, string[] headers, WorkbookStyles styles)
    {
        var sheet = wb.CreateSheet(name);
        var headerRow = sheet.CreateRow(0);
        for (int i = 0; i < headers.Length; i++)
        {
            var cell = headerRow.CreateCell(i);
            cell.SetCellValue(headers[i]);
            cell.CellStyle = styles.Header;
        }
        sheet.CreateFreezePane(0, 1);
        return sheet;
    }

    private static void SetText(IRow row, int col, string? value, ICellStyle style)
    {
        var c = row.CreateCell(col, CellType.String);
        c.SetCellValue((value ?? string.Empty).Trim());
        c.CellStyle = style;
    }

    private static void SetNum(IRow row, int col, double value, ICellStyle style)
    {
        var c = row.CreateCell(col, CellType.Numeric);
        c.SetCellValue(value);
        c.CellStyle = style;
    }

    private static void SetDate(IRow row, int col, DateTime? value, ICellStyle style)
    {
        if (value is null || value.Value.Year < 1900)
        {
            var empty = row.CreateCell(col, CellType.String);
            empty.SetCellValue(string.Empty);
            return;
        }
        var c = row.CreateCell(col);
        c.SetCellValue(value.Value.Date);
        c.CellStyle = style;
    }

    private async Task WriteBarangSheetAsync(IWorkbook wb, WorkbookStyles styles, FbConnection conn, bool templateOnly, bool includeInactive)
    {
        var sheet = CreateSheetWithHeaders(wb, "Barang", BarangHeaders, styles);
        if (templateOnly)
        {
            var sample = sheet.CreateRow(1);
            SetText(sample, 0, "0100100001", styles.Text);
            SetText(sample, 1, "CONTOH BARANG", styles.Text);
            SetText(sample, 2, "250 GR", styles.Text);
            SetText(sample, 3, "0100100001", styles.Text);
            SetText(sample, 4, "8990000000001", styles.Text);
            SetText(sample, 5, "PCS", styles.Text);
            SetText(sample, 6, "01", styles.Text);
            SetText(sample, 7, "001", styles.Text);
            SetText(sample, 8, "S0001", styles.Text);
            SetText(sample, 9, "R1", styles.Text);
            SetNum(sample, 10, 10000, styles.Integer);
            SetNum(sample, 11, 20, styles.Decimal2);
            SetNum(sample, 12, 12000, styles.Integer);
            for (int c = 13; c < BarangHeaders.Length; c++) SetNum(sample, c, 0, styles.Integer);
            return;
        }

        string sql = $@"
            SELECT
                TRIM(KODE_BARANG) AS KODE_BARANG,
                TRIM(COALESCE(NAMA_BARANG, '')) AS NAMA_BARANG,
                TRIM(COALESCE(ALIAS, '')) AS ALIAS,
                TRIM(COALESCE(BARCODE, '')) AS BARCODE,
                TRIM(COALESCE(BARCODE2, '')) AS BARCODE2,
                TRIM(COALESCE(SATUAN, '')) AS SATUAN,
                TRIM(COALESCE(DIVISI, '')) AS DIVISI,
                TRIM(COALESCE(KELOMPOK, '')) AS KELOMPOK,
                TRIM(COALESCE(PEMASOK, '')) AS PEMASOK,
                TRIM(COALESCE(KODE_RAK, '')) AS KODE_RAK,
                COALESCE(HRG_BELI, 0) AS HRG_BELI,
                COALESCE(MARGIN, 0) AS MARGIN,
                COALESCE(HRG_JUAL, 0) AS HRG_JUAL,
                COALESCE(STOK_MIN, 0) AS STOK_MIN,
                COALESCE(STOK_MAKS, 0) AS STOK_MAKS,
                COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR,
                COALESCE(JML_REORDER, 0) AS JML_REORDER,
                COALESCE(MARGIN1, 0) AS MARGIN1,
                COALESCE(LEVELHRG1, 0) AS LEVELHRG1,
                COALESCE(MARGIN2, 0) AS MARGIN2,
                COALESCE(LEVELHRG2, 0) AS LEVELHRG2,
                COALESCE(MARGIN3, 0) AS MARGIN3,
                COALESCE(LEVELHRG3, 0) AS LEVELHRG3,
                COALESCE(HTINGKAT1MIN, 0) AS HTINGKAT1MIN,
                COALESCE(HTINGKAT1MAX, 0) AS HTINGKAT1MAX,
                COALESCE(HRGTINGKAT1, 0) AS HRGTINGKAT1,
                COALESCE(HTINGKAT2MIN, 0) AS HTINGKAT2MIN,
                COALESCE(HTINGKAT2MAX, 0) AS HTINGKAT2MAX,
                COALESCE(HRGTINGKAT2, 0) AS HRGTINGKAT2,
                COALESCE(HTINGKAT3MIN, 0) AS HTINGKAT3MIN,
                COALESCE(HTINGKAT3MAX, 0) AS HTINGKAT3MAX,
                COALESCE(HRGTINGKAT3, 0) AS HRGTINGKAT3
            FROM BARANG
            {(includeInactive ? "" : "WHERE COALESCE(AKTIF, 1) = 1")}
            ORDER BY KODE_BARANG";

        var rows = await conn.QueryAsync<dynamic>(sql);
        int r = 1;
        foreach (var item in rows)
        {
            var row = sheet.CreateRow(r++);
            SetText(row, 0, (string?)item.KODE_BARANG, styles.Text);
            SetText(row, 1, (string?)item.NAMA_BARANG, styles.Text);
            SetText(row, 2, (string?)item.ALIAS, styles.Text);
            SetText(row, 3, (string?)item.BARCODE, styles.Text);
            SetText(row, 4, (string?)item.BARCODE2, styles.Text);
            SetText(row, 5, (string?)item.SATUAN, styles.Text);
            SetText(row, 6, (string?)item.DIVISI, styles.Text);
            SetText(row, 7, (string?)item.KELOMPOK, styles.Text);
            SetText(row, 8, (string?)item.PEMASOK, styles.Text);
            SetText(row, 9, (string?)item.KODE_RAK, styles.Text);
            SetNum(row, 10, Convert.ToDouble(item.HRG_BELI), styles.Integer);
            SetNum(row, 11, Convert.ToDouble(item.MARGIN), styles.Decimal2);
            SetNum(row, 12, Convert.ToDouble(item.HRG_JUAL), styles.Integer);
            SetNum(row, 13, Convert.ToDouble(item.STOK_MIN), styles.Integer);
            SetNum(row, 14, Convert.ToDouble(item.STOK_MAKS), styles.Integer);
            SetNum(row, 15, Convert.ToDouble(item.STOK_AKHIR), styles.Integer);
            SetNum(row, 16, Convert.ToDouble(item.JML_REORDER), styles.Integer);
            SetNum(row, 17, Convert.ToDouble(item.JML_REORDER), styles.Integer);
            SetNum(row, 18, Convert.ToDouble(item.MARGIN1), styles.Decimal2);
            SetNum(row, 19, Convert.ToDouble(item.LEVELHRG1), styles.Integer);
            SetNum(row, 20, Convert.ToDouble(item.MARGIN2), styles.Decimal2);
            SetNum(row, 21, Convert.ToDouble(item.LEVELHRG2), styles.Integer);
            SetNum(row, 22, Convert.ToDouble(item.MARGIN3), styles.Decimal2);
            SetNum(row, 23, Convert.ToDouble(item.LEVELHRG3), styles.Integer);
            SetNum(row, 24, Convert.ToDouble(item.HTINGKAT1MIN), styles.Integer);
            SetNum(row, 25, Convert.ToDouble(item.HTINGKAT1MAX), styles.Integer);
            SetNum(row, 26, Convert.ToDouble(item.HRGTINGKAT1), styles.Integer);
            SetNum(row, 27, Convert.ToDouble(item.HTINGKAT2MIN), styles.Integer);
            SetNum(row, 28, Convert.ToDouble(item.HTINGKAT2MAX), styles.Integer);
            SetNum(row, 29, Convert.ToDouble(item.HRGTINGKAT2), styles.Integer);
            SetNum(row, 30, Convert.ToDouble(item.HTINGKAT3MIN), styles.Integer);
            SetNum(row, 31, Convert.ToDouble(item.HTINGKAT3MAX), styles.Integer);
            SetNum(row, 32, Convert.ToDouble(item.HRGTINGKAT3), styles.Integer);
        }
    }

    private async Task WriteKonversiSheetAsync(IWorkbook wb, WorkbookStyles styles, FbConnection conn, bool templateOnly)
    {
        var sheet = CreateSheetWithHeaders(wb, "Konversi", KonversiHeaders, styles);
        if (templateOnly) return;

        var rows = await conn.QueryAsync<dynamic>(@"
            SELECT TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(KODE_SATUAN) AS KODE_SATUAN,
                   COALESCE(JML_KONVERSI, 1) AS JML_KONVERSI, COALESCE(HRG_PERSATUAN, 0) AS HRG_PERSATUAN,
                   TRIM(COALESCE(SBARCODE, '')) AS SBARCODE
            FROM KONVERSI_SATUAN
            ORDER BY KODE_BARANG, KODE_SATUAN");

        int r = 1;
        foreach (var item in rows)
        {
            var row = sheet.CreateRow(r++);
            SetText(row, 0, (string?)item.KODE_BARANG, styles.Text);
            SetText(row, 1, (string?)item.KODE_SATUAN, styles.Text);
            SetNum(row, 2, Convert.ToDouble(item.JML_KONVERSI), styles.Integer);
            SetNum(row, 3, Convert.ToDouble(item.HRG_PERSATUAN), styles.Integer);
            SetText(row, 4, (string?)item.SBARCODE, styles.Text);
        }
    }

    private async Task WriteDivisiSheetAsync(IWorkbook wb, WorkbookStyles styles, FbConnection conn, bool templateOnly)
    {
        var sheet = CreateSheetWithHeaders(wb, "Divisi", DivisiHeaders, styles);
        if (templateOnly) return;

        var rows = await conn.QueryAsync<dynamic>(@"
            SELECT TRIM(KODE_DIVISI) AS KODE_DIVISI, TRIM(COALESCE(NAMA_DIVISI, '')) AS NAMA_DIVISI,
                   TRIM(COALESCE(KODE_INDEX, '')) AS KODE_INDEX
            FROM DIVISI ORDER BY KODE_DIVISI");

        int r = 1;
        foreach (var item in rows)
        {
            var row = sheet.CreateRow(r++);
            SetText(row, 0, (string?)item.KODE_DIVISI, styles.Text);
            SetText(row, 1, (string?)item.NAMA_DIVISI, styles.Text);
            SetText(row, 2, (string?)item.KODE_INDEX, styles.Text);
        }
    }

    private async Task WriteSatuanSheetAsync(IWorkbook wb, WorkbookStyles styles, FbConnection conn, bool templateOnly)
    {
        var sheet = CreateSheetWithHeaders(wb, "Satuan", SatuanHeaders, styles);
        if (templateOnly) return;

        var rows = await conn.QueryAsync<dynamic>(@"
            SELECT TRIM(KODE_SATUAN) AS KODE_SATUAN, TRIM(COALESCE(NAMA_SATUAN, '')) AS NAMA_SATUAN
            FROM SATUAN ORDER BY KODE_SATUAN");

        int r = 1;
        foreach (var item in rows)
        {
            var row = sheet.CreateRow(r++);
            SetText(row, 0, (string?)item.KODE_SATUAN, styles.Text);
            SetText(row, 1, (string?)item.NAMA_SATUAN, styles.Text);
        }
    }

    private async Task WriteKelompokSheetAsync(IWorkbook wb, WorkbookStyles styles, FbConnection conn, bool templateOnly)
    {
        var sheet = CreateSheetWithHeaders(wb, "Kelompok", KelompokHeaders, styles);
        if (templateOnly) return;

        var rows = await conn.QueryAsync<dynamic>(@"
            SELECT TRIM(KODE_KELOMPOK) AS KODE_KELOMPOK, TRIM(COALESCE(NAMA_KELOMPOK, '')) AS NAMA_KELOMPOK,
                   TRIM(COALESCE(KODE_INDEX, '')) AS KODE_INDEX, TRIM(COALESCE(KODE_DIVISI, '')) AS KODE_DIVISI
            FROM KELOMPOK ORDER BY KODE_KELOMPOK");

        int r = 1;
        foreach (var item in rows)
        {
            var row = sheet.CreateRow(r++);
            SetText(row, 0, (string?)item.KODE_KELOMPOK, styles.Text);
            SetText(row, 1, (string?)item.NAMA_KELOMPOK, styles.Text);
            SetText(row, 2, (string?)item.KODE_INDEX, styles.Text);
            SetText(row, 3, (string?)item.KODE_DIVISI, styles.Text);
        }
    }

    private async Task WritePemasokSheetAsync(IWorkbook wb, WorkbookStyles styles, FbConnection conn, bool templateOnly, bool includeInactive)
    {
        var sheet = CreateSheetWithHeaders(wb, "Pemasok", PemasokHeaders, styles);
        if (templateOnly) return;

        var rows = await conn.QueryAsync<dynamic>($@"
            SELECT TRIM(KODE_PEMASOK) AS KODE_PEMASOK, TRIM(COALESCE(NAMA_PEMASOK, '')) AS NAMA_PEMASOK,
                   TRIM(COALESCE(ALAMAT, '')) AS ALAMAT, TRIM(COALESCE(KOTA, '')) AS KOTA,
                   TRIM(COALESCE(NO_TLP, '')) AS NO_TLP, TRIM(COALESCE(NO_HP, '')) AS NO_HP,
                   TRIM(COALESCE(EMAIL, '')) AS EMAIL, TGL_LAHIR, COALESCE(BATAS_KREDIT, 0) AS BATAS_KREDIT
            FROM PEMASOK
            {(includeInactive ? "" : "WHERE COALESCE(AKTIF, 1) = 1")}
            ORDER BY KODE_PEMASOK");

        int r = 1;
        foreach (var item in rows)
        {
            var row = sheet.CreateRow(r++);
            SetText(row, 0, (string?)item.KODE_PEMASOK, styles.Text);
            SetText(row, 1, (string?)item.NAMA_PEMASOK, styles.Text);
            SetText(row, 2, (string?)item.ALAMAT, styles.Text);
            SetText(row, 3, (string?)item.KOTA, styles.Text);
            SetText(row, 4, (string?)item.NO_TLP, styles.Text);
            SetText(row, 5, (string?)item.NO_HP, styles.Text);
            SetText(row, 6, (string?)item.EMAIL, styles.Text);
            SetDate(row, 7, item.TGL_LAHIR as DateTime?, styles.Date);
            SetNum(row, 8, Convert.ToDouble(item.BATAS_KREDIT), styles.Integer);
        }
    }

    private async Task WriteKaryawanSheetAsync(IWorkbook wb, WorkbookStyles styles, FbConnection conn, bool templateOnly, bool includeInactive)
    {
        var sheet = CreateSheetWithHeaders(wb, "Karyawan", KaryawanHeaders, styles);
        if (templateOnly) return;

        var rows = await conn.QueryAsync<dynamic>($@"
            SELECT TRIM(KODE_KARYAWAN) AS KODE_KARYAWAN, TRIM(COALESCE(NAMA_KARYAWAN, '')) AS NAMA_KARYAWAN,
                   TRIM(COALESCE(ALAMAT, '')) AS ALAMAT, TRIM(COALESCE(KOTA, '')) AS KOTA,
                   TRIM(COALESCE(NO_TLP, '')) AS NO_TLP, TRIM(COALESCE(NO_HP, '')) AS NO_HP,
                   TRIM(COALESCE(EMAIL, '')) AS EMAIL, TGL_LAHIR
            FROM KARYAWAN
            {(includeInactive ? "" : "WHERE COALESCE(AKTIF, 1) = 1")}
            ORDER BY KODE_KARYAWAN");

        int r = 1;
        foreach (var item in rows)
        {
            var row = sheet.CreateRow(r++);
            SetText(row, 0, (string?)item.KODE_KARYAWAN, styles.Text);
            SetText(row, 1, (string?)item.NAMA_KARYAWAN, styles.Text);
            SetText(row, 2, (string?)item.ALAMAT, styles.Text);
            SetText(row, 3, (string?)item.KOTA, styles.Text);
            SetText(row, 4, (string?)item.NO_TLP, styles.Text);
            SetText(row, 5, (string?)item.NO_HP, styles.Text);
            SetText(row, 6, (string?)item.EMAIL, styles.Text);
            SetDate(row, 7, item.TGL_LAHIR as DateTime?, styles.Date);
            SetNum(row, 8, 0, styles.Integer);
        }
    }

    private async Task WritePelangganSheetAsync(IWorkbook wb, WorkbookStyles styles, FbConnection conn, bool templateOnly, bool includeInactive)
    {
        var sheet = CreateSheetWithHeaders(wb, "Pelanggan", PelangganHeaders, styles);
        if (templateOnly) return;

        var rows = await conn.QueryAsync<dynamic>($@"
            SELECT TRIM(KODE_PELANGGAN) AS KODE_PELANGGAN, TRIM(COALESCE(NAMA_PELANGGAN, '')) AS NAMA_PELANGGAN,
                   TRIM(COALESCE(ALAMAT, '')) AS ALAMAT, TRIM(COALESCE(KOTA, '')) AS KOTA,
                   TRIM(COALESCE(NO_TLP, '')) AS NO_TLP, TRIM(COALESCE(NO_HP, '')) AS NO_HP,
                   TRIM(COALESCE(EMAIL, '')) AS EMAIL, TGL_LAHIR, COALESCE(BATAS_KREDIT, 0) AS BATAS_KREDIT,
                   TRIM(COALESCE(PLEVEL, '')) AS PLEVEL, COALESCE(POIN, 0) AS POIN,
                   TGL_DAFTAR, EXPIRED, COALESCE(STPOIN, 0) AS STPOIN, COALESCE(STDISKON, 0) AS STDISKON
            FROM PELANGGAN
            {(includeInactive ? "" : "WHERE COALESCE(AKTIF, 1) = 1")}
            ORDER BY KODE_PELANGGAN");

        int r = 1;
        foreach (var item in rows)
        {
            var row = sheet.CreateRow(r++);
            SetText(row, 0, (string?)item.KODE_PELANGGAN, styles.Text);
            SetText(row, 1, (string?)item.NAMA_PELANGGAN, styles.Text);
            SetText(row, 2, (string?)item.ALAMAT, styles.Text);
            SetText(row, 3, (string?)item.KOTA, styles.Text);
            SetText(row, 4, (string?)item.NO_TLP, styles.Text);
            SetText(row, 5, (string?)item.NO_HP, styles.Text);
            SetText(row, 6, (string?)item.EMAIL, styles.Text);
            SetDate(row, 7, item.TGL_LAHIR as DateTime?, styles.Date);
            SetNum(row, 8, Convert.ToDouble(item.BATAS_KREDIT), styles.Integer);
            SetText(row, 9, (string?)item.PLEVEL, styles.Text);
            SetNum(row, 10, Convert.ToDouble(item.POIN), styles.Integer);
            SetDate(row, 11, item.TGL_DAFTAR as DateTime?, styles.Date);
            SetDate(row, 12, item.EXPIRED as DateTime?, styles.Date);
            SetNum(row, 13, Convert.ToDouble(item.STPOIN), styles.Integer);
            SetNum(row, 14, Convert.ToDouble(item.STDISKON), styles.Integer);
        }
    }

    // ==================== IMPORT (SAFE UPSERT + DRY-RUN) ====================

    public async Task<ExcelImportResultDto> ImportWorkbookAsync(
        Stream fileStream,
        string fileName,
        bool dryRun = true,
        string? sheets = null,
        bool updateExisting = true,
        bool updateStock = false,
        string userId = "ADMIN")
    {
        var selected = ParseSelectedSheets(sheets);
        var ext = Path.GetExtension(fileName ?? string.Empty).TrimStart('.').ToLowerInvariant();

        using var mem = new MemoryStream();
        await fileStream.CopyToAsync(mem);
        mem.Position = 0;

        IWorkbook wb;
        string detectedFormat;
        if (ext == "xls")
        {
            wb = new HSSFWorkbook(mem);
            detectedFormat = "xls";
        }
        else if (ext == "xlsx")
        {
            wb = new XSSFWorkbook(mem);
            detectedFormat = "xlsx";
        }
        else
        {
            wb = WorkbookFactory.Create(mem);
            detectedFormat = wb is HSSFWorkbook ? "xls" : "xlsx";
        }

        using (wb)
        {
            var summaries = new List<ExcelSheetImportSummary>();

            await using var conn = _db.CreateConnection();
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();

            try
            {
                foreach (var sheetName in ImportDependencyOrder)
                {
                    if (!selected.Contains(sheetName))
                        continue;

                    var sheet = FindSheetCaseInsensitive(wb, sheetName);
                    if (sheet is null)
                        continue;

                    var summary = sheetName switch
                    {
                        "Divisi" => await ImportDivisiAsync(sheet, conn, tx, dryRun, updateExisting),
                        "Satuan" => await ImportSatuanAsync(sheet, conn, tx, dryRun, updateExisting),
                        "Kelompok" => await ImportKelompokAsync(sheet, conn, tx, dryRun, updateExisting),
                        "Pemasok" => await ImportPemasokAsync(sheet, conn, tx, dryRun, updateExisting),
                        "Karyawan" => await ImportKaryawanAsync(sheet, conn, tx, dryRun, updateExisting),
                        "Pelanggan" => await ImportPelangganAsync(sheet, conn, tx, dryRun, updateExisting),
                        "Barang" => await ImportBarangAsync(sheet, conn, tx, dryRun, updateExisting, updateStock),
                        "Konversi" => await ImportKonversiAsync(sheet, conn, tx, dryRun, updateExisting),
                        _ => null
                    };

                    if (summary is not null)
                        summaries.Add(summary);
                }

                int totalIns = summaries.Sum(s => s.Inserted);
                int totalUpd = summaries.Sum(s => s.Updated);
                int totalSkip = summaries.Sum(s => s.Skipped);
                int totalErr = summaries.Sum(s => s.Errors);

                if (dryRun)
                {
                    await tx.RollbackAsync();
                }
                else
                {
                    var logDesc = $"Import Excel ({fileName}): +{totalIns} baru, ~{totalUpd} diubah, {totalSkip} dilewati, {totalErr} error";
                    await UserLogService.WriteAsync(conn, tx, userId, "EXCEL_IMP", Trunc(logDesc, 250), "IMPORT");
                    await tx.CommitAsync();
                    _catalog.Invalidate();
                }

                return new ExcelImportResultDto(
                    DryRun: dryRun,
                    FileName: fileName ?? "upload.xlsx",
                    Format: detectedFormat,
                    UpdateExisting: updateExisting,
                    UpdateStock: updateStock,
                    TotalRows: summaries.Sum(s => s.TotalRows),
                    TotalInserted: totalIns,
                    TotalUpdated: totalUpd,
                    TotalSkipped: totalSkip,
                    TotalErrors: totalErr,
                    Sheets: summaries);
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        }
    }

    private static ISheet? FindSheetCaseInsensitive(IWorkbook wb, string targetName)
    {
        for (int i = 0; i < wb.NumberOfSheets; i++)
        {
            var s = wb.GetSheetAt(i);
            if (s.SheetName.Trim().Equals(targetName, StringComparison.OrdinalIgnoreCase))
                return s;
        }
        return null;
    }

    // ==================== CELL PARSING HELPERS ====================

    private static string GetStr(IRow row, int col, int maxLen = 300)
    {
        var cell = row.GetCell(col);
        if (cell is null) return string.Empty;

        string raw = cell.CellType switch
        {
            CellType.String => cell.StringCellValue ?? string.Empty,
            CellType.Numeric => DateUtil.IsCellDateFormatted(cell)
                ? (cell.DateCellValue?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty)
                : FormatNumericAsString(cell.NumericCellValue),
            CellType.Boolean => cell.BooleanCellValue ? "1" : "0",
            CellType.Formula => cell.CachedFormulaResultType switch
            {
                CellType.String => cell.StringCellValue ?? string.Empty,
                CellType.Numeric => FormatNumericAsString(cell.NumericCellValue),
                CellType.Boolean => cell.BooleanCellValue ? "1" : "0",
                _ => string.Empty
            },
            _ => string.Empty
        };

        raw = raw.Trim();
        return raw.Length > maxLen ? raw[..maxLen] : raw;
    }

    private static string FormatNumericAsString(double val)
    {
        if (double.IsNaN(val) || double.IsInfinity(val)) return string.Empty;
        if (Math.Abs(val - Math.Truncate(val)) < 1e-9)
            return ((long)Math.Truncate(val)).ToString(CultureInfo.InvariantCulture);
        return val.ToString(CultureInfo.InvariantCulture);
    }

    private static double GetDouble(IRow row, int col, double defaultVal = 0)
    {
        var cell = row.GetCell(col);
        if (cell is null) return defaultVal;

        try
        {
            double val = cell.CellType switch
            {
                CellType.Numeric => cell.NumericCellValue,
                CellType.Formula => cell.CachedFormulaResultType == CellType.Numeric
                    ? cell.NumericCellValue
                    : ParseDoubleSafe(cell.CachedFormulaResultType == CellType.String ? cell.StringCellValue : null, defaultVal),
                CellType.String => ParseDoubleSafe(cell.StringCellValue, defaultVal),
                CellType.Boolean => cell.BooleanCellValue ? 1 : 0,
                _ => defaultVal
            };

            return double.IsNaN(val) || double.IsInfinity(val) ? defaultVal : val;
        }
        catch
        {
            return defaultVal;
        }
    }

    private static int GetInt(IRow row, int col, int defaultVal = 0) =>
        (int)Math.Round(GetDouble(row, col, defaultVal));

    private static double ParseDoubleSafe(string? text, double defaultVal)
    {
        if (string.IsNullOrWhiteSpace(text)) return defaultVal;
        var clean = text.Trim().Replace("Rp", "", StringComparison.OrdinalIgnoreCase).Replace(" ", "");
        if (double.TryParse(clean, NumberStyles.Any, CultureInfo.InvariantCulture, out var d))
            return d;
        if (double.TryParse(clean, NumberStyles.Any, new CultureInfo("id-ID"), out d))
            return d;
        return defaultVal;
    }

    private static DateTime? GetDate(IRow row, int col)
    {
        var cell = row.GetCell(col);
        if (cell is null) return null;

        try
        {
            if (cell.CellType == CellType.Numeric && DateUtil.IsCellDateFormatted(cell))
            {
                var dt = cell.DateCellValue;
                return dt is not null && dt.Value.Year >= 1900 ? dt.Value.Date : null;
            }

            var str = GetStr(row, col, 40);
            if (string.IsNullOrWhiteSpace(str)) return null;

            string[] formats = ["yyyy-MM-dd", "dd/MM/yyyy", "MM/dd/yyyy", "dd-MM-yyyy", "M/d/yyyy", "d/M/yyyy"];
            if (DateTime.TryParseExact(str, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) && parsed.Year >= 1900)
                return parsed.Date;
            if (DateTime.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed) && parsed.Year >= 1900)
                return parsed.Date;
        }
        catch
        {
            // Abaikan tanggal tidak valid
        }
        return null;
    }

    private static string Trunc(string? s, int maxLen)
    {
        var v = (s ?? string.Empty).Trim();
        return v.Length <= maxLen ? v : v[..maxLen];
    }

    // ==================== PER-SHEET IMPORTERS ====================

    private static async Task<ExcelSheetImportSummary> ImportDivisiAsync(ISheet sheet, FbConnection conn, FbTransaction tx, bool dryRun, bool updateExisting)
    {
        var existing = (await conn.QueryAsync<string>("SELECT TRIM(KODE_DIVISI) FROM DIVISI", transaction: tx))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int total = 0, ins = 0, upd = 0, skip = 0, err = 0;
        var issues = new List<ExcelImportRowIssue>();

        for (int r = 1; r <= sheet.LastRowNum; r++)
        {
            var row = sheet.GetRow(r);
            if (row is null) continue;
            var kode = GetStr(row, 0, 20);
            var nama = GetStr(row, 1, 50);
            var idx = GetStr(row, 2, 10);
            if (string.IsNullOrWhiteSpace(kode) && string.IsNullOrWhiteSpace(nama)) continue;

            total++;
            if (string.IsNullOrWhiteSpace(kode))
            {
                err++;
                issues.Add(new(r + 1, null, "error", "KODE divisi kosong."));
                continue;
            }
            if (string.IsNullOrWhiteSpace(nama)) nama = kode;
            if (string.IsNullOrWhiteSpace(idx)) idx = Trunc(kode, 10);

            bool exists = existing.Contains(kode);
            if (exists)
            {
                if (!updateExisting) { skip++; continue; }
                if (!dryRun)
                {
                    await conn.ExecuteAsync(
                        "UPDATE DIVISI SET NAMA_DIVISI = @Nama, KODE_INDEX = @Idx WHERE TRIM(KODE_DIVISI) = @Kode",
                        new { Kode = kode, Nama = nama, Idx = idx }, tx);
                }
                upd++;
            }
            else
            {
                if (!dryRun)
                {
                    await conn.ExecuteAsync(
                        "INSERT INTO DIVISI (KODE_DIVISI, NAMA_DIVISI, KODE_INDEX) VALUES (@Kode, @Nama, @Idx)",
                        new { Kode = kode, Nama = nama, Idx = idx }, tx);
                }
                existing.Add(kode);
                ins++;
            }
        }

        return new("Divisi", total, ins, upd, skip, err, issues);
    }

    private static async Task<ExcelSheetImportSummary> ImportSatuanAsync(ISheet sheet, FbConnection conn, FbTransaction tx, bool dryRun, bool updateExisting)
    {
        var existing = (await conn.QueryAsync<string>("SELECT TRIM(KODE_SATUAN) FROM SATUAN", transaction: tx))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int total = 0, ins = 0, upd = 0, skip = 0, err = 0;
        var issues = new List<ExcelImportRowIssue>();

        for (int r = 1; r <= sheet.LastRowNum; r++)
        {
            var row = sheet.GetRow(r);
            if (row is null) continue;
            var kode = GetStr(row, 0, 20);
            var nama = GetStr(row, 1, 50);
            if (string.IsNullOrWhiteSpace(kode) && string.IsNullOrWhiteSpace(nama)) continue;

            total++;
            if (string.IsNullOrWhiteSpace(kode))
            {
                err++;
                issues.Add(new(r + 1, null, "error", "KODE satuan kosong."));
                continue;
            }
            if (string.IsNullOrWhiteSpace(nama)) nama = kode;

            if (existing.Contains(kode))
            {
                if (!updateExisting) { skip++; continue; }
                if (!dryRun)
                {
                    await conn.ExecuteAsync(
                        "UPDATE SATUAN SET NAMA_SATUAN = @Nama WHERE TRIM(KODE_SATUAN) = @Kode",
                        new { Kode = kode, Nama = nama }, tx);
                }
                upd++;
            }
            else
            {
                if (!dryRun)
                {
                    await conn.ExecuteAsync(
                        "INSERT INTO SATUAN (KODE_SATUAN, NAMA_SATUAN) VALUES (@Kode, @Nama)",
                        new { Kode = kode, Nama = nama }, tx);
                }
                existing.Add(kode);
                ins++;
            }
        }

        return new("Satuan", total, ins, upd, skip, err, issues);
    }

    private static async Task<ExcelSheetImportSummary> ImportKelompokAsync(ISheet sheet, FbConnection conn, FbTransaction tx, bool dryRun, bool updateExisting)
    {
        var existing = (await conn.QueryAsync<string>("SELECT TRIM(KODE_KELOMPOK) FROM KELOMPOK", transaction: tx))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int total = 0, ins = 0, upd = 0, skip = 0, err = 0;
        var issues = new List<ExcelImportRowIssue>();

        for (int r = 1; r <= sheet.LastRowNum; r++)
        {
            var row = sheet.GetRow(r);
            if (row is null) continue;
            var kode = GetStr(row, 0, 20);
            var nama = GetStr(row, 1, 50);
            var idx = GetStr(row, 2, 10);
            var divisi = GetStr(row, 3, 20);
            if (string.IsNullOrWhiteSpace(kode) && string.IsNullOrWhiteSpace(nama)) continue;

            total++;
            if (string.IsNullOrWhiteSpace(kode))
            {
                err++;
                issues.Add(new(r + 1, null, "error", "KODE kelompok kosong."));
                continue;
            }
            if (string.IsNullOrWhiteSpace(nama)) nama = kode;
            if (string.IsNullOrWhiteSpace(idx)) idx = Trunc(kode, 10);

            if (existing.Contains(kode))
            {
                if (!updateExisting) { skip++; continue; }
                if (!dryRun)
                {
                    await conn.ExecuteAsync(
                        "UPDATE KELOMPOK SET NAMA_KELOMPOK = @Nama, KODE_INDEX = @Idx, KODE_DIVISI = @Divisi WHERE TRIM(KODE_KELOMPOK) = @Kode",
                        new { Kode = kode, Nama = nama, Idx = idx, Divisi = divisi }, tx);
                }
                upd++;
            }
            else
            {
                if (!dryRun)
                {
                    await conn.ExecuteAsync(
                        "INSERT INTO KELOMPOK (KODE_KELOMPOK, NAMA_KELOMPOK, KODE_INDEX, KODE_DIVISI) VALUES (@Kode, @Nama, @Idx, @Divisi)",
                        new { Kode = kode, Nama = nama, Idx = idx, Divisi = divisi }, tx);
                }
                existing.Add(kode);
                ins++;
            }
        }

        return new("Kelompok", total, ins, upd, skip, err, issues);
    }

    private static async Task<ExcelSheetImportSummary> ImportPemasokAsync(ISheet sheet, FbConnection conn, FbTransaction tx, bool dryRun, bool updateExisting)
    {
        var existing = (await conn.QueryAsync<string>("SELECT TRIM(KODE_PEMASOK) FROM PEMASOK", transaction: tx))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int total = 0, ins = 0, upd = 0, skip = 0, err = 0;
        var issues = new List<ExcelImportRowIssue>();

        for (int r = 1; r <= sheet.LastRowNum; r++)
        {
            var row = sheet.GetRow(r);
            if (row is null) continue;
            var kode = GetStr(row, 0, 20);
            var nama = GetStr(row, 1, 100);
            if (string.IsNullOrWhiteSpace(kode) && string.IsNullOrWhiteSpace(nama)) continue;

            total++;
            if (string.IsNullOrWhiteSpace(kode))
            {
                err++;
                issues.Add(new(r + 1, null, "error", "KODE pemasok kosong."));
                continue;
            }
            if (string.IsNullOrWhiteSpace(nama)) nama = kode;

            var p = new
            {
                Kode = kode,
                Nama = nama,
                Alamat = GetStr(row, 2, 100),
                Kota = GetStr(row, 3, 50),
                Tlp = GetStr(row, 4, 15),
                Hp = GetStr(row, 5, 15),
                Email = GetStr(row, 6, 50),
                Tgl = GetDate(row, 7),
                Batas = (decimal)GetDouble(row, 8, 0)
            };

            if (existing.Contains(kode))
            {
                if (!updateExisting) { skip++; continue; }
                if (!dryRun)
                {
                    await conn.ExecuteAsync(@"
                        UPDATE PEMASOK SET
                            NAMA_PEMASOK = @Nama, ALAMAT = @Alamat, KOTA = @Kota,
                            NO_TLP = @Tlp, NO_HP = @Hp, EMAIL = @Email,
                            TGL_LAHIR = @Tgl, BATAS_KREDIT = @Batas
                        WHERE TRIM(KODE_PEMASOK) = @Kode", p, tx);
                }
                upd++;
            }
            else
            {
                if (!dryRun)
                {
                    await conn.ExecuteAsync(@"
                        INSERT INTO PEMASOK (KODE_PEMASOK, NAMA_PEMASOK, ALAMAT, KOTA, NO_TLP, NO_HP, EMAIL, TGL_LAHIR, BATAS_KREDIT, AKTIF)
                        VALUES (@Kode, @Nama, @Alamat, @Kota, @Tlp, @Hp, @Email, @Tgl, @Batas, 1)", p, tx);
                }
                existing.Add(kode);
                ins++;
            }
        }

        return new("Pemasok", total, ins, upd, skip, err, issues);
    }

    private static async Task<ExcelSheetImportSummary> ImportKaryawanAsync(ISheet sheet, FbConnection conn, FbTransaction tx, bool dryRun, bool updateExisting)
    {
        var existing = (await conn.QueryAsync<string>("SELECT TRIM(KODE_KARYAWAN) FROM KARYAWAN", transaction: tx))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int total = 0, ins = 0, upd = 0, skip = 0, err = 0;
        var issues = new List<ExcelImportRowIssue>();

        for (int r = 1; r <= sheet.LastRowNum; r++)
        {
            var row = sheet.GetRow(r);
            if (row is null) continue;
            var kode = GetStr(row, 0, 20);
            var nama = GetStr(row, 1, 100);
            if (string.IsNullOrWhiteSpace(kode) && string.IsNullOrWhiteSpace(nama)) continue;

            total++;
            if (string.IsNullOrWhiteSpace(kode))
            {
                err++;
                issues.Add(new(r + 1, null, "error", "KODE karyawan kosong."));
                continue;
            }
            if (string.IsNullOrWhiteSpace(nama)) nama = kode;

            var p = new
            {
                Kode = kode,
                Nama = nama,
                Alamat = GetStr(row, 2, 100),
                Kota = GetStr(row, 3, 50),
                Tlp = GetStr(row, 4, 15),
                Hp = GetStr(row, 5, 15),
                Email = GetStr(row, 6, 50),
                Tgl = GetDate(row, 7)
            };

            if (existing.Contains(kode))
            {
                if (!updateExisting) { skip++; continue; }
                if (!dryRun)
                {
                    await conn.ExecuteAsync(@"
                        UPDATE KARYAWAN SET
                            NAMA_KARYAWAN = @Nama, ALAMAT = @Alamat, KOTA = @Kota,
                            NO_TLP = @Tlp, NO_HP = @Hp, EMAIL = @Email, TGL_LAHIR = @Tgl
                        WHERE TRIM(KODE_KARYAWAN) = @Kode", p, tx);
                }
                upd++;
            }
            else
            {
                if (!dryRun)
                {
                    await conn.ExecuteAsync(@"
                        INSERT INTO KARYAWAN (KODE_KARYAWAN, NAMA_KARYAWAN, ALAMAT, KOTA, NO_TLP, NO_HP, EMAIL, TGL_LAHIR, AKTIF)
                        VALUES (@Kode, @Nama, @Alamat, @Kota, @Tlp, @Hp, @Email, @Tgl, 1)", p, tx);
                }
                existing.Add(kode);
                ins++;
            }
        }

        return new("Karyawan", total, ins, upd, skip, err, issues);
    }

    private static async Task<ExcelSheetImportSummary> ImportPelangganAsync(ISheet sheet, FbConnection conn, FbTransaction tx, bool dryRun, bool updateExisting)
    {
        var existing = (await conn.QueryAsync<string>("SELECT TRIM(KODE_PELANGGAN) FROM PELANGGAN", transaction: tx))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int total = 0, ins = 0, upd = 0, skip = 0, err = 0;
        var issues = new List<ExcelImportRowIssue>();

        for (int r = 1; r <= sheet.LastRowNum; r++)
        {
            var row = sheet.GetRow(r);
            if (row is null) continue;
            var kode = GetStr(row, 0, 20);
            var nama = GetStr(row, 1, 100);
            if (string.IsNullOrWhiteSpace(kode) && string.IsNullOrWhiteSpace(nama)) continue;

            total++;
            if (string.IsNullOrWhiteSpace(kode))
            {
                err++;
                issues.Add(new(r + 1, null, "error", "KODE pelanggan kosong."));
                continue;
            }
            if (string.IsNullOrWhiteSpace(nama)) nama = kode;

            var p = new
            {
                Kode = kode,
                Nama = nama,
                Alamat = GetStr(row, 2, 100),
                Kota = GetStr(row, 3, 50),
                Tlp = GetStr(row, 4, 15),
                Hp = GetStr(row, 5, 15),
                Email = GetStr(row, 6, 50),
                TglLahir = GetDate(row, 7),
                Batas = (decimal)GetDouble(row, 8, 0),
                Level = GetStr(row, 9, 20),
                Poin = GetInt(row, 10, 0),
                TglDaftar = GetDate(row, 11),
                Expired = GetDate(row, 12),
                StPoin = GetInt(row, 13, 0),
                StDiskon = GetInt(row, 14, 0)
            };

            if (existing.Contains(kode))
            {
                if (!updateExisting) { skip++; continue; }
                if (!dryRun)
                {
                    await conn.ExecuteAsync(@"
                        UPDATE PELANGGAN SET
                            NAMA_PELANGGAN = @Nama, ALAMAT = @Alamat, KOTA = @Kota,
                            NO_TLP = @Tlp, NO_HP = @Hp, EMAIL = @Email,
                            TGL_LAHIR = @TglLahir, BATAS_KREDIT = @Batas,
                            PLEVEL = @Level, POIN = @Poin, TGL_DAFTAR = @TglDaftar,
                            EXPIRED = @Expired, STPOIN = @StPoin, STDISKON = @StDiskon
                        WHERE TRIM(KODE_PELANGGAN) = @Kode", p, tx);
                }
                upd++;
            }
            else
            {
                if (!dryRun)
                {
                    await conn.ExecuteAsync(@"
                        INSERT INTO PELANGGAN (
                            KODE_PELANGGAN, NAMA_PELANGGAN, ALAMAT, KOTA, NO_TLP, NO_HP, EMAIL,
                            TGL_LAHIR, BATAS_KREDIT, AKTIF, PLEVEL, POIN, TGL_DAFTAR, EXPIRED, STPOIN, STDISKON
                        ) VALUES (
                            @Kode, @Nama, @Alamat, @Kota, @Tlp, @Hp, @Email,
                            @TglLahir, @Batas, 1, @Level, @Poin, @TglDaftar, @Expired, @StPoin, @StDiskon
                        )", p, tx);
                }
                existing.Add(kode);
                ins++;
            }
        }

        return new("Pelanggan", total, ins, upd, skip, err, issues);
    }

    private static async Task<ExcelSheetImportSummary> ImportBarangAsync(
        ISheet sheet, FbConnection conn, FbTransaction tx, bool dryRun, bool updateExisting, bool updateStock)
    {
        var existing = (await conn.QueryAsync<string>("SELECT TRIM(KODE_BARANG) FROM BARANG", transaction: tx))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int total = 0, ins = 0, upd = 0, skip = 0, err = 0;
        var issues = new List<ExcelImportRowIssue>();
        var now = DateTime.Now;

        for (int r = 1; r <= sheet.LastRowNum; r++)
        {
            var row = sheet.GetRow(r);
            if (row is null) continue;

            var kode = GetStr(row, 0, 50);
            var nama = GetStr(row, 1, 300);
            if (string.IsNullOrWhiteSpace(kode) && string.IsNullOrWhiteSpace(nama)) continue;

            total++;
            if (string.IsNullOrWhiteSpace(kode))
            {
                err++;
                if (issues.Count < 100) issues.Add(new(r + 1, null, "error", "KODE barang kosong."));
                continue;
            }
            if (string.IsNullOrWhiteSpace(nama))
            {
                err++;
                if (issues.Count < 100) issues.Add(new(r + 1, kode, "error", "NAMA barang kosong."));
                continue;
            }

            var barcode = GetStr(row, 3, 50);
            if (string.IsNullOrWhiteSpace(barcode)) barcode = kode;

            double hrgBeli = GetDouble(row, 10, 0);
            double margin = GetDouble(row, 11, 0);
            double hrgJual = GetDouble(row, 12, 0);
            if (hrgBeli < 0 || hrgJual < 0)
            {
                err++;
                if (issues.Count < 100) issues.Add(new(r + 1, kode, "error", "Harga beli atau harga jual bernilai negatif."));
                continue;
            }

            var p = new
            {
                Kode = kode,
                Nama = nama,
                Alias = GetStr(row, 2, 30),
                Barcode = barcode,
                Barcode2 = GetStr(row, 4, 50),
                Satuan = GetStr(row, 5, 10),
                Divisi = GetStr(row, 6, 20),
                Kelompok = GetStr(row, 7, 20),
                Pemasok = GetStr(row, 8, 20),
                KodeRak = GetStr(row, 9, 10),
                HrgBeli = hrgBeli,
                Margin = (decimal)Math.Round(margin, 2),
                HrgJual = hrgJual,
                StokMin = (decimal)Math.Round(GetDouble(row, 13, 0), 2),
                StokMaks = GetInt(row, 14, 0),
                StokOpname = (decimal)Math.Round(GetDouble(row, 15, 0), 2),
                JmlReorder = (decimal)Math.Round(GetDouble(row, 16, 0), 2),
                Margin1 = (decimal)Math.Round(GetDouble(row, 18, 0), 2),
                LevelHrg1 = GetDouble(row, 19, 0),
                Margin2 = (decimal)Math.Round(GetDouble(row, 20, 0), 2),
                LevelHrg2 = GetDouble(row, 21, 0),
                Margin3 = (decimal)Math.Round(GetDouble(row, 22, 0), 2),
                LevelHrg3 = GetDouble(row, 23, 0),
                HT1Min = GetInt(row, 24, 0),
                HT1Max = GetInt(row, 25, 0),
                HrgT1 = GetInt(row, 26, 0),
                HT2Min = GetInt(row, 27, 0),
                HT2Max = GetInt(row, 28, 0),
                HrgT2 = GetInt(row, 29, 0),
                HT3Min = GetInt(row, 30, 0),
                HT3Max = GetInt(row, 31, 0),
                HrgT3 = GetInt(row, 32, 0),
                TglUpdate = now.Date,
                JamUpdate = now.TimeOfDay
            };

            if (existing.Contains(kode))
            {
                if (!updateExisting) { skip++; continue; }
                if (!dryRun)
                {
                    string stockClause = updateStock
                        ? ", STOK_OPNAME = @StokOpname, STOK_AKHIR = @StokOpname"
                        : string.Empty;

                    await conn.ExecuteAsync($@"
                        UPDATE BARANG SET
                            NAMA_BARANG = @Nama, ALIAS = @Alias, BARCODE = @Barcode, BARCODE2 = @Barcode2,
                            SATUAN = @Satuan, DIVISI = @Divisi, KELOMPOK = @Kelompok, PEMASOK = @Pemasok, KODE_RAK = @KodeRak,
                            HRG_BELI = @HrgBeli, MARGIN = @Margin, HRG_JUAL = @HrgJual,
                            STOK_MIN = @StokMin, STOK_MAKS = @StokMaks, JML_REORDER = @JmlReorder,
                            MARGIN1 = @Margin1, LEVELHRG1 = @LevelHrg1,
                            MARGIN2 = @Margin2, LEVELHRG2 = @LevelHrg2,
                            MARGIN3 = @Margin3, LEVELHRG3 = @LevelHrg3,
                            HTINGKAT1MIN = @HT1Min, HTINGKAT1MAX = @HT1Max, HRGTINGKAT1 = @HrgT1,
                            HTINGKAT2MIN = @HT2Min, HTINGKAT2MAX = @HT2Max, HRGTINGKAT2 = @HrgT2,
                            HTINGKAT3MIN = @HT3Min, HTINGKAT3MAX = @HT3Max, HRGTINGKAT3 = @HrgT3,
                            TGLUPDATE = @TglUpdate, JAMUPDATE = @JamUpdate
                            {stockClause}
                        WHERE TRIM(KODE_BARANG) = @Kode", p, tx);
                }
                upd++;
            }
            else
            {
                if (!dryRun)
                {
                    await conn.ExecuteAsync(@"
                        INSERT INTO BARANG (
                            KODE_BARANG, NAMA_BARANG, ALIAS, BARCODE, BARCODE2,
                            SATUAN, DIVISI, KELOMPOK, PEMASOK, KODE_RAK,
                            HRG_BELI, HPP, MARGIN, HRG_JUAL,
                            STOK_MASUK, STOK_KELUAR, AKTIF, JENIS,
                            STOK_MIN, STOK_MAKS, JML_REORDER, STOK_AWAL, STOK_OPNAME, STOK_AKHIR,
                            MARGIN1, LEVELHRG1, MARGIN2, LEVELHRG2, MARGIN3, LEVELHRG3,
                            HTINGKAT1MIN, HTINGKAT1MAX, HRGTINGKAT1,
                            HTINGKAT2MIN, HTINGKAT2MAX, HRGTINGKAT2,
                            HTINGKAT3MIN, HTINGKAT3MAX, HRGTINGKAT3,
                            TGLUPDATE, JAMUPDATE
                        ) VALUES (
                            @Kode, @Nama, @Alias, @Barcode, @Barcode2,
                            @Satuan, @Divisi, @Kelompok, @Pemasok, @KodeRak,
                            @HrgBeli, @HrgBeli, @Margin, @HrgJual,
                            0, 0, 1, 'Barang',
                            @StokMin, @StokMaks, @JmlReorder, @StokOpname, 0, @StokOpname,
                            @Margin1, @LevelHrg1, @Margin2, @LevelHrg2, @Margin3, @LevelHrg3,
                            @HT1Min, @HT1Max, @HrgT1,
                            @HT2Min, @HT2Max, @HrgT2,
                            @HT3Min, @HT3Max, @HrgT3,
                            @TglUpdate, @JamUpdate
                        )", p, tx);
                }
                existing.Add(kode);
                ins++;
            }
        }

        return new("Barang", total, ins, upd, skip, err, issues);
    }

    private static async Task<ExcelSheetImportSummary> ImportKonversiAsync(ISheet sheet, FbConnection conn, FbTransaction tx, bool dryRun, bool updateExisting)
    {
        var existingRows = await conn.QueryAsync<(string KodeBarang, string KodeSatuan)>(
            "SELECT TRIM(KODE_BARANG), TRIM(KODE_SATUAN) FROM KONVERSI_SATUAN", transaction: tx);
        var existing = existingRows
            .Select(x => $"{x.KodeBarang}|{x.KodeSatuan}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int total = 0, ins = 0, upd = 0, skip = 0, err = 0;
        var issues = new List<ExcelImportRowIssue>();

        for (int r = 1; r <= sheet.LastRowNum; r++)
        {
            var row = sheet.GetRow(r);
            if (row is null) continue;
            var kodeBarang = GetStr(row, 0, 20);
            var kodeSatuan = GetStr(row, 1, 20);
            if (string.IsNullOrWhiteSpace(kodeBarang) && string.IsNullOrWhiteSpace(kodeSatuan)) continue;

            total++;
            if (string.IsNullOrWhiteSpace(kodeBarang) || string.IsNullOrWhiteSpace(kodeSatuan))
            {
                err++;
                if (issues.Count < 100) issues.Add(new(r + 1, kodeBarang, "error", "KODE BARANG dan SATUAN KONVERSI wajib diisi."));
                continue;
            }

            int jml = GetInt(row, 2, 1);
            if (jml <= 0) jml = 1;
            double hrg = GetDouble(row, 3, 0);
            var sbarcode = GetStr(row, 4, 30);

            var key = $"{kodeBarang}|{kodeSatuan}";
            if (existing.Contains(key))
            {
                if (!updateExisting) { skip++; continue; }
                if (!dryRun)
                {
                    await conn.ExecuteAsync(@"
                        UPDATE KONVERSI_SATUAN
                        SET JML_KONVERSI = @Jml, HRG_PERSATUAN = @Hrg, SBARCODE = @SBarcode
                        WHERE TRIM(KODE_BARANG) = @KodeBarang AND TRIM(KODE_SATUAN) = @KodeSatuan",
                        new { KodeBarang = kodeBarang, KodeSatuan = kodeSatuan, Jml = jml, Hrg = hrg, SBarcode = sbarcode }, tx);
                }
                upd++;
            }
            else
            {
                if (!dryRun)
                {
                    await conn.ExecuteAsync(@"
                        INSERT INTO KONVERSI_SATUAN (KODE_BARANG, KODE_SATUAN, JML_KONVERSI, HRG_PERSATUAN, SBARCODE)
                        VALUES (@KodeBarang, @KodeSatuan, @Jml, @Hrg, @SBarcode)",
                        new { KodeBarang = kodeBarang, KodeSatuan = kodeSatuan, Jml = jml, Hrg = hrg, SBarcode = sbarcode }, tx);
                }
                existing.Add(key);
                ins++;
            }
        }

        return new("Konversi", total, ins, upd, skip, err, issues);
    }
}
