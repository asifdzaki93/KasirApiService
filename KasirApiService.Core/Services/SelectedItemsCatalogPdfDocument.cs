using System.Globalization;
using KasirApiService.Core.Models;
using KasirApiService.Core.Reports;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace KasirApiService.Core.Services;

public sealed record SelectedCatalogExportRow(
    string KodeBarang,
    string Barcode,
    string NamaBarang,
    string Satuan,
    string KodeRak,
    string Pemasok,
    decimal HrgBeli,
    decimal HrgJual,
    decimal StokAkhir,
    decimal NilaiStok,
    int Aktif);

public sealed class SelectedItemsCatalogPdfDocument : IDocument
{
    private static readonly CultureInfo IdCulture = CultureInfo.GetCultureInfo("id-ID");

    private readonly string _title;
    private readonly string _printedBy;
    private readonly List<SelectedCatalogExportRow> _rows;
    private readonly CompanyProfileDto _company;

    public SelectedItemsCatalogPdfDocument(string title, string printedBy, List<SelectedCatalogExportRow> rows, CompanyProfileDto? company = null)
    {
        _title = string.IsNullOrWhiteSpace(title) ? "Daftar Barang Terpilih" : title.Trim();
        _printedBy = string.IsNullOrWhiteSpace(printedBy) ? "Admin" : printedBy.Trim();
        _rows = rows;
        _company = company ?? new CompanyProfileDto("SIMPOS BackOffice", "", "", null);
        PdfDocumentStyles.EnsureLicenseConfigured();
    }

    public DocumentMetadata GetMetadata() => new() { Title = _title, Author = _company.Name };

    public void Compose(IDocumentContainer container)
    {
        decimal totalNilai = _rows.Sum(r => r.NilaiStok);
        decimal totalStok = _rows.Sum(r => r.StokAkhir);

        container.Page(page =>
        {
            page.Size(PageSizes.A4.Landscape());
            page.Margin(24);
            page.DefaultTextStyle(x => x.FontFamily("Arial").FontSize(7.5f).FontColor(PdfDocumentStyles.TextDark));

            page.Header().Element(c =>
                PdfDocumentStyles.ComposeHeader(c, _company, _title, $"Dicetak {PdfDocumentStyles.FormatDateLong(DateTime.Today)}", $"{_rows.Count:N0} SKU terpilih · A4 Landscape"));

            page.Content().Table(table =>
            {
                table.ColumnsDefinition(c =>
                {
                    c.ConstantColumn(24);   // No
                    c.ConstantColumn(62);   // PLU
                    c.ConstantColumn(74);   // Barcode
                    c.RelativeColumn(2.4f); // Nama
                    c.ConstantColumn(38);   // Sat
                    c.ConstantColumn(44);   // Rak
                    c.ConstantColumn(52);   // Pemasok
                    c.ConstantColumn(64);   // Hrg Beli
                    c.ConstantColumn(64);   // Hrg Jual
                    c.ConstantColumn(46);   // Stok
                    c.ConstantColumn(72);   // Nilai
                    c.ConstantColumn(44);   // Status
                });

                table.Header(h =>
                {
                    HeaderCell(h.Cell(), "No", align: "center");
                    HeaderCell(h.Cell(), "PLU");
                    HeaderCell(h.Cell(), "Barcode");
                    HeaderCell(h.Cell(), "Nama Barang");
                    HeaderCell(h.Cell(), "Sat", align: "center");
                    HeaderCell(h.Cell(), "Rak", align: "center");
                    HeaderCell(h.Cell(), "Pemasok");
                    HeaderCell(h.Cell(), "Hrg Beli", align: "right");
                    HeaderCell(h.Cell(), "Hrg Jual", align: "right");
                    HeaderCell(h.Cell(), "Stok", align: "right");
                    HeaderCell(h.Cell(), "Nilai Stok", align: "right");
                    HeaderCell(h.Cell(), "Status", align: "center");
                });

                for (int i = 0; i < _rows.Count; i++)
                {
                    var row = _rows[i];
                    var bg = i % 2 == 1 ? Colors.Grey.Lighten4 : Colors.White;

                    BodyCell(table.Cell().Background(bg), (i + 1).ToString(), "center");
                    BodyCell(table.Cell().Background(bg), row.KodeBarang);
                    BodyCell(table.Cell().Background(bg), row.Barcode);
                    BodyCell(table.Cell().Background(bg), row.NamaBarang);
                    BodyCell(table.Cell().Background(bg), row.Satuan, "center");
                    BodyCell(table.Cell().Background(bg), row.KodeRak, "center");
                    BodyCell(table.Cell().Background(bg), row.Pemasok);
                    BodyCell(table.Cell().Background(bg), $"Rp {row.HrgBeli.ToString("N0", IdCulture)}", "right");
                    BodyCell(table.Cell().Background(bg), $"Rp {row.HrgJual.ToString("N0", IdCulture)}", "right");
                    BodyCell(table.Cell().Background(bg), row.StokAkhir.ToString("N0", IdCulture), "right");
                    BodyCell(table.Cell().Background(bg), $"Rp {row.NilaiStok.ToString("N0", IdCulture)}", "right");
                    BodyCell(table.Cell().Background(bg), row.Aktif == 1 ? "Aktif" : "Nonaktif", "center");
                }

                // Grand Total
                table.Cell().ColumnSpan(9).Background(Colors.Grey.Lighten3).BorderTop(1).BorderColor(Colors.Grey.Darken1)
                     .Padding(4).AlignRight().Text("GRAND TOTAL").Bold();
                table.Cell().Background(Colors.Grey.Lighten3).BorderTop(1).BorderColor(Colors.Grey.Darken1)
                     .Padding(4).AlignRight().Text(totalStok.ToString("N0", IdCulture)).Bold();
                table.Cell().Background(Colors.Grey.Lighten3).BorderTop(1).BorderColor(Colors.Grey.Darken1)
                     .Padding(4).AlignRight().Text($"Rp {totalNilai.ToString("N0", IdCulture)}").Bold();
                table.Cell().Background(Colors.Grey.Lighten3).BorderTop(1).BorderColor(Colors.Grey.Darken1).Padding(4);
            });

            page.Footer().PaddingTop(4).Row(r =>
            {
                r.RelativeItem().Text($"Dicetak oleh {_printedBy} pada {DateTime.Now:dd/MM/yyyy HH:mm}").FontSize(7).FontColor(Colors.Grey.Darken1);
                r.AutoItem().Text(t =>
                {
                    t.DefaultTextStyle(x => x.FontSize(7).FontColor(Colors.Grey.Darken1));
                    t.Span("Halaman ");
                    t.CurrentPageNumber();
                    t.Span(" dari ");
                    t.TotalPages();
                });
            });
        });
    }

    private static void HeaderCell(IContainer c, string text, string align = "left")
    {
        var cell = c.Background(Colors.Grey.Darken3).Padding(4);
        var aligned = align switch
        {
            "right" => cell.AlignRight(),
            "center" => cell.AlignCenter(),
            _ => cell.AlignLeft()
        };
        aligned.Text(text).FontSize(7.5f).Bold().FontColor(Colors.White);
    }

    private static void BodyCell(IContainer c, string text, string align = "left")
    {
        var cell = c.BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten2).Padding(3);
        var aligned = align switch
        {
            "right" => cell.AlignRight(),
            "center" => cell.AlignCenter(),
            _ => cell.AlignLeft()
        };
        aligned.Text(text).FontSize(7.5f).ClampLines(2);
    }
}

