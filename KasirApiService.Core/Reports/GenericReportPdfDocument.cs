using KasirApiService.Core.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace KasirApiService.Core.Reports;

public sealed class GenericReportPdfDocument : IDocument
{
    public ReportPdfTableDto Model { get; }

    public GenericReportPdfDocument(ReportPdfTableDto model)
    {
        ArgumentNullException.ThrowIfNull(model);
        PdfDocumentStyles.EnsureLicenseConfigured();
        Model = model;
    }

    public DocumentMetadata GetMetadata() => new()
    {
        Title = Model.JudulLaporan,
        Author = Model.Company.Name,
        Subject = Model.PeriodeLabel,
        Creator = "SIMPOS BackOffice (QuestPDF)"
    };

    public void Compose(IDocumentContainer container)
    {
        container.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.MarginHorizontal(24);
            page.MarginVertical(24);
            page.PageColor(PdfDocumentStyles.White);
            page.DefaultTextStyle(x => x.FontFamily("Arial").FontSize(7.2f).FontColor(PdfDocumentStyles.TextDark));

            page.Header().Element(c =>
                PdfDocumentStyles.ComposeHeader(c, Model.Company, Model.JudulLaporan, Model.PeriodeLabel, Model.ScopeLabel));

            page.Content().Column(col =>
            {
                if (Model.Kpis.Count > 0)
                    col.Item().Element(c => PdfDocumentStyles.ComposeKpiStrip(c, Model.Kpis));

                if (Model.Rows.Count == 0)
                {
                    col.Item().PaddingTop(24).AlignCenter()
                        .Border(0.75f).BorderColor(PdfDocumentStyles.BorderColor)
                        .Background(PdfDocumentStyles.ZebraBg)
                        .Padding(16)
                        .Text("Tidak ada data pada filter yang dipilih.")
                        .FontSize(8.5f).FontColor(PdfDocumentStyles.TextMuted);
                    return;
                }

                col.Item().Element(ComposeTable);

                if (!string.IsNullOrWhiteSpace(Model.Footnote))
                {
                    col.Item().PaddingTop(8)
                        .Text($"Catatan: {Model.Footnote}")
                        .FontSize(6.4f).Italic().FontColor(PdfDocumentStyles.TextMuted);
                }
            });

            page.Footer().Element(c =>
                PdfDocumentStyles.ComposeFooter(c, Model.DicetakOleh, Model.WaktuCetak));
        });
    }

    private void ComposeTable(IContainer container)
    {
        int colCount = Model.Columns.Count;
        float fontSize = colCount >= 8 ? 6.1f : (colCount >= 7 ? 6.5f : 6.9f);
        float headerFont = colCount >= 8 ? 6.3f : 6.9f;

        container.Table(table =>
        {
            table.ColumnsDefinition(columns =>
            {
                foreach (var c in Model.Columns)
                {
                    if (c.IsConstantWidth)
                        columns.ConstantColumn(c.RelativeWidth);
                    else
                        columns.RelativeColumn(c.RelativeWidth);
                }
            });

            table.Header(header =>
            {
                foreach (var c in Model.Columns)
                {
                    var styled = header.Cell()
                        .Background(PdfDocumentStyles.PrimaryColor)
                        .PaddingVertical(4.5f).PaddingHorizontal(3.5f);
                    PdfDocumentStyles.AlignCell(styled, c.Align)
                        .Text(c.Header).FontSize(headerFont).Bold().FontColor(PdfDocumentStyles.White);
                }
            });

            for (int r = 0; r < Model.Rows.Count; r++)
            {
                var row = Model.Rows[r];
                var bg = r % 2 == 1 ? PdfDocumentStyles.ZebraBg : PdfDocumentStyles.White;

                for (int c = 0; c < colCount; c++)
                {
                    var val = c < row.Count ? row[c] : string.Empty;
                    var styled = table.Cell()
                        .ShowEntire()
                        .Background(bg)
                        .BorderBottom(0.4f).BorderColor(PdfDocumentStyles.BorderLight)
                        .PaddingVertical(3f).PaddingHorizontal(3.5f);
                    PdfDocumentStyles.AlignCell(styled, Model.Columns[c].Align)
                        .Text(val).FontSize(fontSize).FontColor(PdfDocumentStyles.TextDark);
                }
            }

            if (Model.GrandTotalRow is not null && Model.GrandTotalRow.Count == colCount)
            {
                for (int c = 0; c < colCount; c++)
                {
                    var styled = table.Cell()
                        .ShowEntire()
                        .Background(PdfDocumentStyles.TotalBg)
                        .BorderTop(1.2f).BorderColor(PdfDocumentStyles.PrimaryColor)
                        .BorderBottom(1f).BorderColor(PdfDocumentStyles.BorderColor)
                        .PaddingVertical(4.5f).PaddingHorizontal(3.5f);
                    PdfDocumentStyles.AlignCell(styled, Model.Columns[c].Align)
                        .Text(Model.GrandTotalRow[c]).FontSize(fontSize).Bold().FontColor(PdfDocumentStyles.PrimaryColor);
                }
            }
        });
    }
}

