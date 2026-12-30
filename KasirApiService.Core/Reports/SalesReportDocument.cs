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
        Subject = $"{Model.JudulLaporan} {PdfDocumentStyles.FormatDateLong(Model.StartDate)} - {PdfDocumentStyles.FormatDateLong(Model.EndDate)}",
        Creator = "SIMPOS BackOffice (QuestPDF)"
    };

    public void Compose(IDocumentContainer container)
    {
        var periode = Model.StartDate.Date == Model.EndDate.Date
            ? $"Tanggal: {PdfDocumentStyles.FormatDateLong(Model.StartDate)}"
            : $"Periode: {PdfDocumentStyles.FormatDateLong(Model.StartDate)} – {PdfDocumentStyles.FormatDateLong(Model.EndDate)}";

        bool isPurchase = Model.JudulLaporan.Contains("Pembelian", StringComparison.OrdinalIgnoreCase);

        container.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.MarginHorizontal(24);
            page.MarginVertical(24);
            page.PageColor(PdfDocumentStyles.White);
            page.DefaultTextStyle(x => x.FontFamily("Arial").FontSize(7.2f).FontColor(PdfDocumentStyles.TextDark));

            page.Header().Element(c =>
                PdfDocumentStyles.ComposeHeader(c, Model.Company, Model.JudulLaporan, periode, Model.ScopeLabel));

            page.Content().Column(col =>
            {
                var kpis = new[]
                {
                    new ReportPdfKpiDto("Total Transaksi", $"{PdfDocumentStyles.FormatInt(Model.TotalTransaksi)} trx", $"{PdfDocumentStyles.FormatInt(Model.Items.Count)} baris item"),
                    new ReportPdfKpiDto("Total Diskon", PdfDocumentStyles.FormatRupiah(Model.TotalDiskon), "Akumulasi diskon baris"),
                    new ReportPdfKpiDto(isPurchase ? "Total Belanja Bersih" : "Total Penjualan Bersih", PdfDocumentStyles.FormatRupiah(Model.TotalPenjualanBersih), isPurchase ? "Nilai pembelian periode" : "Bersih setelah retur TR"),
                    new ReportPdfKpiDto("Rata-rata Transaksi", PdfDocumentStyles.FormatRupiah(Model.RataRataTransaksi), "Nilai rata-rata per nota")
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

                col.Item().Element(ComposeMasterDetailTable);

                col.Item().PaddingTop(8)
                    .Text(isPurchase
                        ? "Catatan: Setiap blok biru menunjukkan nota induk pembelian, diikuti rincian barang di dalamnya."
                        : "Catatan: Setiap blok biru menunjukkan nota induk transaksi; nilai subtotal bertanda minus (−) menunjukkan retur penjualan (TR).")
                    .FontSize(6.4f).Italic().FontColor(PdfDocumentStyles.TextMuted);
            });

            page.Footer().Element(c =>
                PdfDocumentStyles.ComposeFooter(c, Model.DicetakOleh, Model.WaktuCetak));
        });
    }

    private void ComposeMasterDetailTable(IContainer container)
    {
        decimal grandQty = Model.Items.Sum(i => i.Qty);
        decimal grandDiskon = Model.Items.Sum(i => i.Diskon);
        decimal grandSubtotal = Model.Items.Sum(i => i.Subtotal);

        // Kelompokkan per NoInvoice sambil menjaga urutan terbaru di atas
        var groups = Model.Items
            .GroupBy(i => i.NoInvoice, StringComparer.OrdinalIgnoreCase)
            .ToList();

        container.Table(table =>
        {
            table.ColumnsDefinition(columns =>
            {
                columns.ConstantColumn(62);   // SKU / PLU
                columns.RelativeColumn(2.1f); // Nama Barang
                columns.RelativeColumn(0.95f);// Kategori
                columns.ConstantColumn(48);   // Qty + Satuan
                columns.ConstantColumn(58);   // Harga Satuan
                columns.ConstantColumn(48);   // Diskon
                columns.ConstantColumn(64);   // Subtotal
            });

            // Header kolom berulang otomatis di setiap halaman
            table.Header(header =>
            {
                AddHeaderCell(header.Cell(), "SKU", PdfCellAlign.Left);
                AddHeaderCell(header.Cell(), "Nama Barang", PdfCellAlign.Left);
                AddHeaderCell(header.Cell(), "Kategori", PdfCellAlign.Left);
                AddHeaderCell(header.Cell(), "Qty", PdfCellAlign.Right);
                AddHeaderCell(header.Cell(), "Harga Satuan", PdfCellAlign.Right);
                AddHeaderCell(header.Cell(), "Diskon", PdfCellAlign.Right);
                AddHeaderCell(header.Cell(), "Subtotal", PdfCellAlign.Right);
            });

            foreach (var grp in groups)
            {
                var first = grp.First();
                decimal txTotal = grp.Sum(x => x.Subtotal);
                int txItems = grp.Count();
                bool isReturn = txTotal < 0 ||
                    first.NoInvoice.StartsWith("TR", StringComparison.OrdinalIgnoreCase) ||
                    first.NoInvoice.StartsWith("PR", StringComparison.OrdinalIgnoreCase) ||
                    first.NoInvoice.StartsWith("RB", StringComparison.OrdinalIgnoreCase);

                string parentBg = isReturn ? "#FDF2F2" : "#EEF4FB";
                string parentBorder = isReturn ? "#E6B8B8" : "#B8CCE4";
                string parentAccent = isReturn ? "#B42318" : PdfDocumentStyles.PrimaryColor;
                string payLabel = string.IsNullOrWhiteSpace(first.CaraBayar) ? "Tunai" : first.CaraBayar;

                // Baris Induk Transaksi
                table.Cell().ColumnSpan(7).ShowEntire()
                    .Background(parentBg)
                    .BorderTop(0.9f).BorderColor(parentBorder)
                    .BorderBottom(0.5f).BorderColor(parentBorder)
                    .PaddingVertical(3.6f).PaddingHorizontal(6)
                    .Row(row =>
                    {
                        row.RelativeItem().Text(t =>
                        {
                            t.Span(first.NoInvoice).FontSize(7.1f).Bold().FontColor(parentAccent);
                            t.Span($"  ·  {PdfDocumentStyles.FormatDate(first.Tanggal)}").FontSize(6.7f).FontColor(PdfDocumentStyles.TextMuted);
                            t.Span($"  ·  {first.NamaPelanggan}").FontSize(6.9f).SemiBold().FontColor(PdfDocumentStyles.TextDark);
                            t.Span($"  [{payLabel}]").FontSize(6.3f).FontColor(PdfDocumentStyles.TextMuted);
                            if (isReturn)
                                t.Span("  RETUR").FontSize(6.0f).Bold().FontColor("#B42318");
                        });

                        row.AutoItem().AlignRight().Text(t =>
                        {
                            t.Span($"{txItems} item  ·  ").FontSize(6.5f).FontColor(PdfDocumentStyles.TextMuted);
                            t.Span(PdfDocumentStyles.FormatRupiah(txTotal)).FontSize(7.0f).Bold().FontColor(parentAccent);
                        });
                    });

                // Anak Tabel: Rincian Barang
                int idx = 0;
                foreach (var item in grp)
                {
                    var bg = idx % 2 == 1 ? "#FAFBFD" : PdfDocumentStyles.White;
                    idx++;

                    string skuText = string.IsNullOrWhiteSpace(item.KodeBarang) ? "-" : item.KodeBarang;
                    string namaText = string.IsNullOrWhiteSpace(item.NamaBarang) ? skuText : item.NamaBarang;
                    string qtyText = string.IsNullOrWhiteSpace(item.Satuan)
                        ? PdfDocumentStyles.FormatQty(item.Qty)
                        : $"{PdfDocumentStyles.FormatQty(item.Qty)} {item.Satuan}";

                    AddChildCell(table.Cell(), bg, skuText, PdfCellAlign.Left, indentLeft: 10, muted: true);
                    AddChildCell(table.Cell(), bg, namaText, PdfCellAlign.Left);
                    AddChildCell(table.Cell(), bg, item.Kategori, PdfCellAlign.Left, muted: true);
                    AddChildCell(table.Cell(), bg, qtyText, PdfCellAlign.Right);
                    AddChildCell(table.Cell(), bg, PdfDocumentStyles.FormatRupiah(item.HargaSatuan), PdfCellAlign.Right);
                    AddChildCell(table.Cell(), bg, item.Diskon == 0 ? "-" : PdfDocumentStyles.FormatRupiah(item.Diskon), PdfCellAlign.Right, muted: item.Diskon == 0);
                    AddChildCell(table.Cell(), bg, PdfDocumentStyles.FormatRupiah(item.Subtotal), PdfCellAlign.Right, bold: item.Subtotal < 0);
                }
            }

            // Grand Total di akhir tabel
            table.Cell().ColumnSpan(3).ShowEntire()
                .Background(PdfDocumentStyles.TotalBg)
                .BorderTop(1.2f).BorderColor(PdfDocumentStyles.PrimaryColor)
                .BorderBottom(1f).BorderColor(PdfDocumentStyles.BorderColor)
                .PaddingVertical(5).PaddingHorizontal(6)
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
            .Text(text).FontSize(6.9f).Bold().FontColor(PdfDocumentStyles.White);
    }

    private static void AddChildCell(
        IContainer cell,
        string bg,
        string text,
        PdfCellAlign align,
        float indentLeft = 4,
        bool bold = false,
        bool muted = false)
    {
        var styled = cell
            .ShowEntire()
            .Background(bg)
            .BorderBottom(0.35f).BorderColor(PdfDocumentStyles.BorderLight)
            .PaddingVertical(2.6f)
            .PaddingLeft(indentLeft)
            .PaddingRight(4);
        var txt = PdfDocumentStyles.AlignCell(styled, align)
            .Text(text)
            .FontSize(6.6f)
            .FontColor(muted ? PdfDocumentStyles.TextMuted : PdfDocumentStyles.TextDark);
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
            .Text(text).FontSize(7.0f).Bold().FontColor(PdfDocumentStyles.PrimaryColor);
    }
}
