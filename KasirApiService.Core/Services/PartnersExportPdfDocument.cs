using System.Globalization;
using KasirApiService.Core.Models;
using KasirApiService.Core.Reports;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace KasirApiService.Core.Services;

public sealed class SuppliersExportPdfDocument : IDocument
{
    private static readonly CultureInfo IdCulture = CultureInfo.GetCultureInfo("id-ID");
    private readonly string _title;
    private readonly string _printedBy;
    private readonly List<SupplierListItemDto> _rows;
    private readonly CompanyProfileDto _company;

    public SuppliersExportPdfDocument(string title, string printedBy, List<SupplierListItemDto> rows, CompanyProfileDto? company = null)
    {
        _title = string.IsNullOrWhiteSpace(title) ? "Daftar Pemasok Terpilih" : title;
        _printedBy = string.IsNullOrWhiteSpace(printedBy) ? "Admin" : printedBy;
        _rows = rows;
        _company = company ?? new CompanyProfileDto("SIMPOS BackOffice", "", "", null);
        PdfDocumentStyles.EnsureLicenseConfigured();
    }

    public DocumentMetadata GetMetadata() => new() { Title = _title, Author = _company.Name };

    public void Compose(IDocumentContainer container)
    {
        decimal totalLimit = _rows.Sum(r => r.BatasKredit);
        decimal totalHutang = _rows.Sum(r => r.SisaHutang);
        int totalSku = _rows.Sum(r => r.SkuCount);

        container.Page(page =>
        {
            page.Size(PageSizes.A4.Landscape());
            page.Margin(24);
            page.DefaultTextStyle(x => x.FontFamily("Arial").FontSize(7.5f).FontColor(PdfDocumentStyles.TextDark));

            page.Header().Element(c =>
                PdfDocumentStyles.ComposeHeader(c, _company, _title, $"Dicetak {PdfDocumentStyles.FormatDateLong(DateTime.Today)}", $"{_rows.Count:N0} pemasok · A4 Landscape"));

            page.Content().Table(table =>
            {
                table.ColumnsDefinition(c =>
                {
                    c.ConstantColumn(24);
                    c.ConstantColumn(58);
                    c.RelativeColumn(1.8f);
                    c.RelativeColumn(1.4f);
                    c.ConstantColumn(72);
                    c.ConstantColumn(80);
                    c.ConstantColumn(72);
                    c.ConstantColumn(72);
                    c.ConstantColumn(40);
                    c.ConstantColumn(46);
                });

                table.Header(h =>
                {
                    CellH(h.Cell(), "No", "center");
                    CellH(h.Cell(), "Kode");
                    CellH(h.Cell(), "Nama Pemasok");
                    CellH(h.Cell(), "Alamat");
                    CellH(h.Cell(), "Kota");
                    CellH(h.Cell(), "Telp / HP");
                    CellH(h.Cell(), "Batas Kredit", "right");
                    CellH(h.Cell(), "Sisa Hutang", "right");
                    CellH(h.Cell(), "SKU", "right");
                    CellH(h.Cell(), "Status", "center");
                });

                for (int i = 0; i < _rows.Count; i++)
                {
                    var r = _rows[i];
                    var bg = i % 2 == 1 ? Colors.Grey.Lighten4 : Colors.White;
                    var kontak = !string.IsNullOrWhiteSpace(r.NoHp) ? r.NoHp : r.NoTlp;
                    CellB(table.Cell().Background(bg), (i + 1).ToString(), "center");
                    CellB(table.Cell().Background(bg), r.KodePemasok);
                    CellB(table.Cell().Background(bg), r.NamaPemasok);
                    CellB(table.Cell().Background(bg), r.Alamat);
                    CellB(table.Cell().Background(bg), r.Kota);
                    CellB(table.Cell().Background(bg), kontak);
                    CellB(table.Cell().Background(bg), $"Rp {r.BatasKredit.ToString("N0", IdCulture)}", "right");
                    CellB(table.Cell().Background(bg), $"Rp {r.SisaHutang.ToString("N0", IdCulture)}", "right");
                    CellB(table.Cell().Background(bg), r.SkuCount.ToString("N0", IdCulture), "right");
                    CellB(table.Cell().Background(bg), r.Aktif == 1 ? "Aktif" : "Nonaktif", "center");
                }

                table.Cell().ColumnSpan(6).Background(Colors.Grey.Lighten3).BorderTop(1).BorderColor(Colors.Grey.Darken1).Padding(4).AlignRight().Text("GRAND TOTAL").Bold();
                table.Cell().Background(Colors.Grey.Lighten3).BorderTop(1).BorderColor(Colors.Grey.Darken1).Padding(4).AlignRight().Text($"Rp {totalLimit.ToString("N0", IdCulture)}").Bold();
                table.Cell().Background(Colors.Grey.Lighten3).BorderTop(1).BorderColor(Colors.Grey.Darken1).Padding(4).AlignRight().Text($"Rp {totalHutang.ToString("N0", IdCulture)}").Bold();
                table.Cell().Background(Colors.Grey.Lighten3).BorderTop(1).BorderColor(Colors.Grey.Darken1).Padding(4).AlignRight().Text(totalSku.ToString("N0", IdCulture)).Bold();
                table.Cell().Background(Colors.Grey.Lighten3).BorderTop(1).BorderColor(Colors.Grey.Darken1).Padding(4);
            });

            page.Footer().PaddingTop(4).Row(r =>
            {
                r.RelativeItem().Text($"Dicetak oleh {_printedBy} pada {DateTime.Now:dd/MM/yyyy HH:mm}").FontSize(7).FontColor(Colors.Grey.Darken1);
                r.AutoItem().Text(t =>
                {
                    t.DefaultTextStyle(x => x.FontSize(7).FontColor(Colors.Grey.Darken1));
                    t.Span("Halaman "); t.CurrentPageNumber(); t.Span(" dari "); t.TotalPages();
                });
            });
        });
    }

    private static void CellH(IContainer c, string text, string align = "left")
    {
        var box = c.Background(Colors.Grey.Darken3).Padding(4);
        (align switch { "right" => box.AlignRight(), "center" => box.AlignCenter(), _ => box.AlignLeft() })
            .Text(text).FontSize(7.5f).Bold().FontColor(Colors.White);
    }

    private static void CellB(IContainer c, string text, string align = "left")
    {
        var box = c.BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten2).Padding(3);
        (align switch { "right" => box.AlignRight(), "center" => box.AlignCenter(), _ => box.AlignLeft() })
            .Text(text).FontSize(7.5f).ClampLines(2);
    }
}

public sealed class CustomersExportPdfDocument : IDocument
{
    private static readonly CultureInfo IdCulture = CultureInfo.GetCultureInfo("id-ID");
    private readonly string _title;
    private readonly string _printedBy;
    private readonly List<CustomerListItemDto> _rows;
    private readonly CompanyProfileDto _company;

    public CustomersExportPdfDocument(string title, string printedBy, List<CustomerListItemDto> rows, CompanyProfileDto? company = null)
    {
        _title = string.IsNullOrWhiteSpace(title) ? "Daftar Pelanggan Terpilih" : title;
        _printedBy = string.IsNullOrWhiteSpace(printedBy) ? "Admin" : printedBy;
        _rows = rows;
        _company = company ?? new CompanyProfileDto("SIMPOS BackOffice", "", "", null);
        PdfDocumentStyles.EnsureLicenseConfigured();
    }

    public DocumentMetadata GetMetadata() => new() { Title = _title, Author = _company.Name };

    public void Compose(IDocumentContainer container)
    {
        long totalPoin = _rows.Sum(r => (long)r.Poin);
        decimal totalPiutang = _rows.Sum(r => r.SisaPiutang);
        decimal totalBelanja = _rows.Sum(r => r.TotalBelanja);

        container.Page(page =>
        {
            page.Size(PageSizes.A4.Landscape());
            page.Margin(24);
            page.DefaultTextStyle(x => x.FontFamily("Arial").FontSize(7.5f).FontColor(PdfDocumentStyles.TextDark));

            page.Header().Element(c =>
                PdfDocumentStyles.ComposeHeader(c, _company, _title, $"Dicetak {PdfDocumentStyles.FormatDateLong(DateTime.Today)}", $"{_rows.Count:N0} pelanggan · A4 Landscape"));

            page.Content().Table(table =>
            {
                table.ColumnsDefinition(c =>
                {
                    c.ConstantColumn(24);
                    c.ConstantColumn(56);
                    c.RelativeColumn(1.8f);
                    c.ConstantColumn(68);
                    c.ConstantColumn(74);
                    c.ConstantColumn(52);
                    c.ConstantColumn(44);
                    c.ConstantColumn(58);
                    c.ConstantColumn(72);
                    c.ConstantColumn(72);
                    c.ConstantColumn(46);
                });

                table.Header(h =>
                {
                    CellH(h.Cell(), "No", "center");
                    CellH(h.Cell(), "Kode");
                    CellH(h.Cell(), "Nama Pelanggan");
                    CellH(h.Cell(), "Kota");
                    CellH(h.Cell(), "No. HP");
                    CellH(h.Cell(), "Level", "center");
                    CellH(h.Cell(), "Poin", "right");
                    CellH(h.Cell(), "Expired", "center");
                    CellH(h.Cell(), "Total Belanja", "right");
                    CellH(h.Cell(), "Piutang", "right");
                    CellH(h.Cell(), "Status", "center");
                });

                for (int i = 0; i < _rows.Count; i++)
                {
                    var r = _rows[i];
                    var bg = i % 2 == 1 ? Colors.Grey.Lighten4 : Colors.White;
                    CellB(table.Cell().Background(bg), (i + 1).ToString(), "center");
                    CellB(table.Cell().Background(bg), r.KodePelanggan);
                    CellB(table.Cell().Background(bg), r.NamaPelanggan);
                    CellB(table.Cell().Background(bg), r.Kota);
                    CellB(table.Cell().Background(bg), !string.IsNullOrWhiteSpace(r.NoHp) ? r.NoHp : r.NoTlp);
                    CellB(table.Cell().Background(bg), r.Plevel, "center");
                    CellB(table.Cell().Background(bg), r.Poin.ToString("N0", IdCulture), "right");
                    CellB(table.Cell().Background(bg), r.Expired.HasValue ? r.Expired.Value.ToString("dd/MM/yy") : "-", "center");
                    CellB(table.Cell().Background(bg), $"Rp {r.TotalBelanja.ToString("N0", IdCulture)}", "right");
                    CellB(table.Cell().Background(bg), $"Rp {r.SisaPiutang.ToString("N0", IdCulture)}", "right");
                    CellB(table.Cell().Background(bg), r.Aktif == 1 ? "Aktif" : "Nonaktif", "center");
                }

                table.Cell().ColumnSpan(6).Background(Colors.Grey.Lighten3).BorderTop(1).BorderColor(Colors.Grey.Darken1).Padding(4).AlignRight().Text("GRAND TOTAL").Bold();
                table.Cell().Background(Colors.Grey.Lighten3).BorderTop(1).BorderColor(Colors.Grey.Darken1).Padding(4).AlignRight().Text(totalPoin.ToString("N0", IdCulture)).Bold();
                table.Cell().Background(Colors.Grey.Lighten3).BorderTop(1).BorderColor(Colors.Grey.Darken1).Padding(4);
                table.Cell().Background(Colors.Grey.Lighten3).BorderTop(1).BorderColor(Colors.Grey.Darken1).Padding(4).AlignRight().Text($"Rp {totalBelanja.ToString("N0", IdCulture)}").Bold();
                table.Cell().Background(Colors.Grey.Lighten3).BorderTop(1).BorderColor(Colors.Grey.Darken1).Padding(4).AlignRight().Text($"Rp {totalPiutang.ToString("N0", IdCulture)}").Bold();
                table.Cell().Background(Colors.Grey.Lighten3).BorderTop(1).BorderColor(Colors.Grey.Darken1).Padding(4);
            });

            page.Footer().PaddingTop(4).Row(r =>
            {
                r.RelativeItem().Text($"Dicetak oleh {_printedBy} pada {DateTime.Now:dd/MM/yyyy HH:mm}").FontSize(7).FontColor(Colors.Grey.Darken1);
                r.AutoItem().Text(t =>
                {
                    t.DefaultTextStyle(x => x.FontSize(7).FontColor(Colors.Grey.Darken1));
                    t.Span("Halaman "); t.CurrentPageNumber(); t.Span(" dari "); t.TotalPages();
                });
            });
        });
    }

    private static void CellH(IContainer c, string text, string align = "left")
    {
        var box = c.Background(Colors.Grey.Darken3).Padding(4);
        (align switch { "right" => box.AlignRight(), "center" => box.AlignCenter(), _ => box.AlignLeft() })
            .Text(text).FontSize(7.5f).Bold().FontColor(Colors.White);
    }

    private static void CellB(IContainer c, string text, string align = "left")
    {
        var box = c.BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten2).Padding(3);
        (align switch { "right" => box.AlignRight(), "center" => box.AlignCenter(), _ => box.AlignLeft() })
            .Text(text).FontSize(7.5f).ClampLines(2);
    }
}

