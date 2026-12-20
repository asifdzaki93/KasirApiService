using KasirApiService.Core.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace KasirApiService.Core.Reports;

public sealed class SalesReportDocument : IDocument
{
    public SalesReportDto Model { get; }

    public SalesReportDocument(SalesReportDto model)
    {
        ArgumentNullException.ThrowIfNull(model);
        PdfDocumentStyles.EnsureLicenseConfigured();
        Model = model;
    }

    public DocumentMetadata GetMetadata() => new()
    {
        Title = Model.JudulLaporan,
        Author = Model.Company.Name,
        Subject = $"Laporan Penjualan {PdfDocumentStyles.FormatDateLong(Model.StartDate)} - {PdfDocumentStyles.FormatDateLong(Model.EndDate)}",
        Creator = "SIMPOS BackOffice (QuestPDF)"
    };

    public void Compose(IDocumentContainer container)
    {
        var periode = Model.StartDate.Date == Model.EndDate.Date
            ? $"Tanggal: {PdfDocumentStyles.FormatDateLong(Model.StartDate)}"
            : $"Periode: {PdfDocumentStyles.FormatDateLong(Model.StartDate)} – {PdfDocumentStyles.FormatDateLong(Model.EndDate)}";

        container.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.MarginHorizontal(24);
            page.MarginVertical(24);
            page.PageColor(PdfDocumentStyles.White);
            page.DefaultTextStyle(x => x.FontFamily("Arial").FontSize(7.4f).FontColor(PdfDocumentStyles.TextDark));

            page.Header().Element(c =>
                PdfDocumentStyles.ComposeHeader(c, Model.Company, Model.JudulLaporan, periode, Model.ScopeLabel));

            page.Content().Column(col =>
            {
                // Ringkasan KPI hanya di halaman pertama sebelum tabel utama
                var kpis = new[]
                {
                    new ReportPdfKpiDto("Total Transaksi", $"{PdfDocumentStyles.FormatInt(Model.TotalTransaksi)} trx", $"{PdfDocumentStyles.FormatInt(Model.Items.Count)} baris item"),
                    new ReportPdfKpiDto("Total Diskon", PdfDocumentStyles.FormatRupiah(Model.TotalDiskon), "Akumulasi diskon baris"),
                    new ReportPdfKpiDto("Total Penjualan Bersih", PdfDocumentStyles.FormatRupiah(Model.TotalPenjualanBersih), "Bersih setelah retur TR"),
                    new ReportPdfKpiDto("Rata-rata Transaksi", PdfDocumentStyles.FormatRupiah(Model.RataRataTransaksi), "Nilai rata-rata per invoice")
                };
                col.Item().Element(c => PdfDocumentStyles.ComposeKpiStrip(c, kpis));

                if (Model.Items.Count == 0)
                {
                    col.Item().PaddingTop(24).AlignCenter()
                        .Border(0.75f).BorderColor(PdfDocumentStyles.BorderColor)
                        .Background(PdfDocumentStyles.ZebraBg)
                        .Padding(16)
                        .Text("Tidak ada data transaksi pada periode dan filter yang dipilih.")
                        .FontSize(8.5f).FontColor(PdfDocumentStyles.TextMuted);
                    return;
                }

                col.Item().Element(ComposeTable);

                col.Item().PaddingTop(8)
                    .Text("Catatan: Nilai subtotal bertanda minus (−) menunjukkan baris retur penjualan (TR).")
                    .FontSize(6.4f).Italic().FontColor(PdfDocumentStyles.TextMuted);
            });

            page.Footer().Element(c =>
                PdfDocumentStyles.ComposeFooter(c, Model.DicetakOleh, Model.WaktuCetak));
        });
    }

    private void ComposeTable(IContainer container)
    {
        decimal grandQty = Model.Items.Sum(i => i.Qty);
        decimal grandDiskon = Model.Items.Sum(i => i.Diskon);
        decimal grandSubtotal = Model.Items.Sum(i => i.Subtotal);

        container.Table(table =>
        {
            table.ColumnsDefinition(columns =>
            {
                columns.ConstantColumn(50);   // Tanggal
                columns.ConstantColumn(70);   // No. Invoice
                columns.RelativeColumn(1.2f); // Pelanggan
                columns.RelativeColumn(1.0f); // Kategori
                columns.ConstantColumn(34);   // Qty
                columns.ConstantColumn(60);   // Harga Satuan
                columns.ConstantColumn(54);   // Diskon
                columns.ConstantColumn(66);   // Subtotal
            });

            // Header berulang otomatis di setiap halaman
            table.Header(header =>
            {
                AddHeaderCell(header.Cell(), "Tanggal", PdfCellAlign.Center);
                AddHeaderCell(header.Cell(), "No. Invoice", PdfCellAlign.Center);
                AddHeaderCell(header.Cell(), "Nama Pelanggan", PdfCellAlign.Left);
                AddHeaderCell(header.Cell(), "Kategori", PdfCellAlign.Left);
                AddHeaderCell(header.Cell(), "Qty", PdfCellAlign.Right);
                AddHeaderCell(header.Cell(), "Harga Satuan", PdfCellAlign.Right);
                AddHeaderCell(header.Cell(), "Diskon", PdfCellAlign.Right);
                AddHeaderCell(header.Cell(), "Subtotal", PdfCellAlign.Right);
            });

            for (int i = 0; i < Model.Items.Count; i++)
            {
                var item = Model.Items[i];
                var bg = i % 2 == 1 ? PdfDocumentStyles.ZebraBg : PdfDocumentStyles.White;

                AddDataCell(table.Cell(), bg, PdfDocumentStyles.FormatDate(item.Tanggal), PdfCellAlign.Center);
                AddDataCell(table.Cell(), bg, item.NoInvoice, PdfCellAlign.Center);
                AddDataCell(table.Cell(), bg, item.NamaPelanggan, PdfCellAlign.Left);
                AddDataCell(table.Cell(), bg, item.Kategori, PdfCellAlign.Left);
                AddDataCell(table.Cell(), bg, PdfDocumentStyles.FormatQty(item.Qty), PdfCellAlign.Right);
                AddDataCell(table.Cell(), bg, PdfDocumentStyles.FormatRupiah(item.HargaSatuan), PdfCellAlign.Right);
                AddDataCell(table.Cell(), bg, item.Diskon == 0 ? "-" : PdfDocumentStyles.FormatRupiah(item.Diskon), PdfCellAlign.Right);
                AddDataCell(table.Cell(), bg, PdfDocumentStyles.FormatRupiah(item.Subtotal), PdfCellAlign.Right, bold: item.Subtotal < 0);
            }

            // Grand Total menonjol di akhir tabel
            table.Cell().ColumnSpan(4).ShowEntire()
                .Background(PdfDocumentStyles.TotalBg)
                .BorderTop(1.2f).BorderColor(PdfDocumentStyles.PrimaryColor)
                .BorderBottom(1f).BorderColor(PdfDocumentStyles.BorderColor)
                .PaddingVertical(5).PaddingHorizontal(4)
                .AlignRight()
                .Text("GRAND TOTAL").FontSize(7.4f).Bold().FontColor(PdfDocumentStyles.PrimaryColor);

            AddTotalCell(table.Cell(), PdfDocumentStyles.FormatQty(grandQty));
            AddTotalCell(table.Cell(), "-");
            AddTotalCell(table.Cell(), PdfDocumentStyles.FormatRupiah(grandDiskon));
            AddTotalCell(table.Cell(), PdfDocumentStyles.FormatRupiah(grandSubtotal));
        });
    }

    private static void AddHeaderCell(IContainer cell, string text, PdfCellAlign align)
    {
        var styled = cell
            .Background(PdfDocumentStyles.PrimaryColor)
            .PaddingVertical(5).PaddingHorizontal(4);
        PdfDocumentStyles.AlignCell(styled, align)
            .Text(text).FontSize(7f).Bold().FontColor(PdfDocumentStyles.White);
    }

    private static void AddDataCell(IContainer cell, string bg, string text, PdfCellAlign align, bool bold = false)
    {
        var styled = cell
            .ShowEntire()
            .Background(bg)
            .BorderBottom(0.4f).BorderColor(PdfDocumentStyles.BorderLight)
            .PaddingVertical(3.2f).PaddingHorizontal(4);
        var txt = PdfDocumentStyles.AlignCell(styled, align)
            .Text(text).FontSize(6.9f).FontColor(PdfDocumentStyles.TextDark);
        if (bold) txt.SemiBold();
    }

    private static void AddTotalCell(IContainer cell, string text)
    {
        cell.ShowEntire()
            .Background(PdfDocumentStyles.TotalBg)
            .BorderTop(1.2f).BorderColor(PdfDocumentStyles.PrimaryColor)
            .BorderBottom(1f).BorderColor(PdfDocumentStyles.BorderColor)
            .PaddingVertical(5).PaddingHorizontal(4)
            .AlignRight()
            .Text(text).FontSize(7.1f).Bold().FontColor(PdfDocumentStyles.PrimaryColor);
    }
}

