namespace KasirApiService.Core.Models;

public sealed record CompanyProfileDto(
    string Name,
    string Address,
    string Phone,
    byte[]? LogoBytes);

public sealed record SalesItemDto(
    DateTime Tanggal,
    string NoInvoice,
    string NamaPelanggan,
    string Kategori,
    decimal Qty,
    decimal HargaSatuan,
    decimal Diskon,
    decimal Subtotal,
    string KodeBarang = "",
    string NamaBarang = "",
    string Satuan = "PCS",
    string CaraBayar = "Tunai");

public sealed record SalesReportDto(
    CompanyProfileDto Company,
    string JudulLaporan,
    DateTime StartDate,
    DateTime EndDate,
    string? ScopeLabel,
    string DicetakOleh,
    DateTime WaktuCetak,
    int TotalTransaksi,
    decimal TotalDiskon,
    decimal TotalPenjualanBersih,
    decimal RataRataTransaksi,
    IReadOnlyList<SalesItemDto> Items);

public enum PdfCellAlign
{
    Left,
    Center,
    Right
}

public sealed record ReportPdfColumnDto(
    string Header,
    float RelativeWidth,
    PdfCellAlign Align = PdfCellAlign.Left,
    bool IsConstantWidth = false);

public sealed record ReportPdfKpiDto(
    string Title,
    string Value,
    string Subtitle);

public sealed record ReportPdfTableDto(
    CompanyProfileDto Company,
    string JudulLaporan,
    string PeriodeLabel,
    string? ScopeLabel,
    string DicetakOleh,
    DateTime WaktuCetak,
    IReadOnlyList<ReportPdfKpiDto> Kpis,
    IReadOnlyList<ReportPdfColumnDto> Columns,
    IReadOnlyList<IReadOnlyList<string>> Rows,
    IReadOnlyList<string>? GrandTotalRow,
    string? Footnote);

