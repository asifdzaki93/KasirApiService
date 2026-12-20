using KasirApiService.Core.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace KasirApiService.Core.Services;

/// <summary>
/// Kartu Member Barcode siap cetak ukuran standar CR80 (85.6 × 54 mm),
/// disusun rapi 2×4 pada lembar A4 untuk mudah dipotong / dilaminasi.
/// </summary>
public sealed class MemberCardPdfDocument : IDocument
{
    private const string NavyHex = "#0F2942";
    private const string GoldHex = "#FBC02D";
    private const string BorderHex = "#CBD5E1";
    private const string SoftBgHex = "#F1F5F9";
    private const string MutedHex = "#475569";

    private readonly string _storeName;
    private readonly List<CustomerListItemDto> _customers;

    public MemberCardPdfDocument(string storeName, List<CustomerListItemDto> customers)
    {
        _storeName = string.IsNullOrWhiteSpace(storeName) ? "MARIZ" : storeName.Trim().ToUpperInvariant();
        _customers = customers;
    }

    public DocumentMetadata GetMetadata() => new()
    {
        Title = "Kartu Member Pelanggan",
        Author = "SIMPOS BackOffice"
    };

    public void Compose(IDocumentContainer container)
    {
        if (_customers.Count == 0)
        {
            container.Page(p =>
            {
                p.Size(PageSizes.A4);
                p.Margin(12, Unit.Millimetre);
                p.Content().Text("Tidak ada pelanggan terpilih untuk dicetak kartu member.").FontSize(11);
            });
            return;
        }

        const int cols = 2;
        const int rows = 4;
        const int perPage = cols * rows;

        for (int start = 0; start < _customers.Count; start += perPage)
        {
            var slice = _customers.Skip(start).Take(perPage).ToList();
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.MarginHorizontal(15, Unit.Millimetre);
                page.MarginVertical(18, Unit.Millimetre);
                page.PageColor(Colors.White);

                page.Content().Column(col =>
                {
                    for (int r = 0; r < rows; r++)
                    {
                        if (r > 0) col.Item().Height(10, Unit.Millimetre);
                        int off = r * cols;
                        if (off >= slice.Count) break;

                        col.Item().Row(row =>
                        {
                            for (int c = 0; c < cols; c++)
                            {
                                if (c > 0) row.ConstantItem(8, Unit.Millimetre);
                                int idx = off + c;
                                var cust = idx < slice.Count ? slice[idx] : null;
                                row.ConstantItem(85.6f, Unit.Millimetre)
                                   .Height(54f, Unit.Millimetre)
                                   .Element(el =>
                                   {
                                       if (cust is not null)
                                           ComposeCard(el, cust);
                                   });
                            }
                        });
                    }
                });
            });
        }
    }

    private void ComposeCard(IContainer container, CustomerListItemDto cust)
    {
        var barcodeVal = !string.IsNullOrWhiteSpace(cust.KodePelanggan2) ? cust.KodePelanggan2 : cust.KodePelanggan;
        var svg = Code128SvgGenerator.GenerateSvg(barcodeVal, cust.KodePelanggan, height: 42);
        var expText = cust.Expired.HasValue ? cust.Expired.Value.ToString("dd/MM/yyyy") : "-";

        container.Border(0.6f).BorderColor(BorderHex).Background(Colors.White).Column(col =>
        {
            col.Item().Background(NavyHex).PaddingHorizontal(4, Unit.Millimetre).PaddingVertical(2.6f, Unit.Millimetre).Row(r =>
            {
                r.RelativeItem().Column(tc =>
                {
                    tc.Item().Text(_storeName).FontSize(11).ExtraBold().FontColor(Colors.White);
                    tc.Item().Text("KARTU MEMBER PELANGGAN").FontSize(5.5f).SemiBold().FontColor(GoldHex);
                });
                r.AutoItem().AlignMiddle().Background(GoldHex)
                 .PaddingHorizontal(2.5f, Unit.Millimetre).PaddingVertical(0.9f, Unit.Millimetre)
                 .Text(string.IsNullOrWhiteSpace(cust.Plevel) ? "LEVEL 1" : cust.Plevel.ToUpperInvariant())
                 .FontSize(6.5f).ExtraBold().FontColor(Colors.Black);
            });

            col.Item().Height(1.0f, Unit.Millimetre).Background(GoldHex);

            col.Item().ExtendVertical().PaddingHorizontal(4, Unit.Millimetre).PaddingVertical(2.5f, Unit.Millimetre).Column(body =>
            {
                body.Item().Text(cust.NamaPelanggan.ToUpperInvariant())
                    .FontSize(10.5f).ExtraBold().FontColor(NavyHex).ClampLines(1);

                body.Item().PaddingTop(0.6f, Unit.Millimetre).Row(info =>
                {
                    info.RelativeItem().Text($"Kode: {cust.KodePelanggan}").FontSize(6.5f).SemiBold().FontColor(MutedHex);
                    info.AutoItem().Text($"Berlaku s/d: {expText}").FontSize(6.0f).FontColor(MutedHex);
                });

                body.Item().PaddingTop(1.0f, Unit.Millimetre).Background(SoftBgHex).PaddingVertical(1.5f, Unit.Millimetre).PaddingHorizontal(2, Unit.Millimetre)
                    .Column(bc =>
                    {
                        bc.Item().Height(13, Unit.Millimetre).AlignCenter().Svg(svg).FitArea();
                        bc.Item().PaddingTop(0.5f, Unit.Millimetre).AlignCenter()
                          .Text(barcodeVal).FontSize(7.2f).Bold().FontColor(Colors.Black);
                    });

                body.Item().PaddingTop(1.2f, Unit.Millimetre).Row(ft =>
                {
                    ft.RelativeItem().Text(cust.StPoin == 1 ? "✓ Aktif Poin Member" : "Poin Nonaktif").FontSize(5.4f).FontColor(MutedHex);
                    ft.AutoItem().Text(cust.StDiskon == 1 ? "✓ Aktif Diskon" : "").FontSize(5.4f).SemiBold().FontColor(NavyHex);
                });
            });

            col.Item().Height(1.2f, Unit.Millimetre).Background(NavyHex);
        });
    }
}

