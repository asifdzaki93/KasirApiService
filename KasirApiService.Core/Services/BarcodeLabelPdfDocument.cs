using System.Globalization;
using KasirApiService.Core.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace KasirApiService.Core.Services;

/// <summary>
/// Dokumen PDF siap cetak retail modern dengan paritas data KASIR.exe:
/// 1) pricetag_normal — Desain modern supermarket (Header Navy, Pill Rak/Tgl, Nama Tebal, Chip Kategori/Kemasan, Harga HERO Rp, Barcode + Box Info PLU/Lokasi/Tgl).
/// 2) pricetag_compact — Versi ringkas untuk bibir rak kecil / thermal.
/// 3) pricetag_promo — Edisi Promosi (Header Merah #B91C1C, Harga Normal dicoret, HARGA PROMO HERO, Min./Max. pembelian).
/// 4) barcode_label — Stiker barcode tempel barang (Info atas Brcd_Info, Code128 SVG centered, Rp. + harga centered).
/// </summary>
public sealed class BarcodeLabelPdfDocument : IDocument
{
    private static readonly CultureInfo IdCulture = CultureInfo.GetCultureInfo("id-ID");

    // Palet cetak retail profesional (high-contrast di kertas putih & printer warna/laser)
    private const string NavyHex = "#0F2942";
    private const string PromoRedHex = "#B91C1C";
    private const string PillBgHex = "#E2E8F0";
    private const string SoftBgHex = "#F1F5F9";
    private const string BorderHex = "#CBD5E1";
    private const string MutedHex = "#475569";

    private const string CartIconSvg =
        "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"#FFFFFF\" stroke-width=\"2.2\" stroke-linecap=\"round\" stroke-linejoin=\"round\">" +
        "<circle cx=\"9\" cy=\"21\" r=\"1.2\" fill=\"#FFFFFF\"/><circle cx=\"19\" cy=\"21\" r=\"1.2\" fill=\"#FFFFFF\"/>" +
        "<path d=\"M2 3h3l2.4 11.4a2 2 0 0 0 2 1.6h8.8a2 2 0 0 0 2-1.5L22 7H6\"/></svg>";

    private readonly BarcodePdfRequest _req;
    private readonly List<LabelRenderItem> _expanded;
    private readonly LabelLayoutSpec _spec;

    public sealed record LabelLayoutSpec(
        string PaperMode,
        float LabelWidthMm,
        float LabelHeightMm,
        int Columns,
        int RowsPerPage,
        float HorizontalGapMm,
        float VerticalGapMm,
        float PageMarginLeftMm,
        float PageMarginTopMm);

    public BarcodeLabelPdfDocument(BarcodePdfRequest request, List<LabelRenderItem> expandedItems)
    {
        _req = request;
        _expanded = expandedItems;
        _spec = ResolveLayout(request);
    }

    public static LabelLayoutSpec ResolveLayout(BarcodePdfRequest req)
    {
        return req.Preset?.ToLowerInvariant() switch
        {
            "a4_3x8" => new("a4", 70f, 37f, 3, 8, 0f, 0f, 0f, 0.5f),
            "a4_3x7" => new("a4", 70f, 42.4f, 3, 7, 0f, 0f, 0f, 0f),
            "a4_4x10" => new("a4", 52.5f, 29.7f, 4, 10, 0f, 0f, 0f, 0f),
            "roll_1c_50x30" => new("roll", 50f, 30f, 1, 1, 0f, 0f, 1.5f, 0f),
            "roll_1c_58x40" => new("roll", 58f, 40f, 1, 1, 0f, 0f, 1.5f, 0f),
            "roll_1c_40x30" => new("roll", 40f, 30f, 1, 1, 0f, 0f, 1.5f, 0f),
            "roll_2c_40x30" => new("roll", 40f, 30f, 2, 1, 2f, 0f, 1.5f, 0f),
            "roll_2c_35x22" => new("roll", 35f, 22f, 2, 1, 2f, 0f, 1.5f, 0f),
            "roll_3c_33x15" => new("roll", 33f, 15f, 3, 1, 2f, 0f, 1.5f, 0f),
            _ => BuildCustomLayout(req)
        };
    }

    private static LabelLayoutSpec BuildCustomLayout(BarcodePdfRequest req)
    {
        var mode = string.Equals(req.PaperMode, "a4", StringComparison.OrdinalIgnoreCase) ? "a4" : "roll";
        float w = Math.Clamp(req.LabelWidthMm, 15f, 210f);
        float h = Math.Clamp(req.LabelHeightMm, 10f, 297f);
        int cols = Math.Clamp(req.Columns, 1, 6);
        float gapH = Math.Clamp(req.HorizontalGapMm, 0f, 20f);
        float gapV = Math.Clamp(req.VerticalGapMm, 0f, 20f);
        float mL = Math.Clamp(req.PageMarginLeftMm, 0f, 30f);
        float mT = Math.Clamp(req.PageMarginTopMm, 0f, 30f);
        int rowsPerPage = mode == "a4"
            ? Math.Max(1, (int)Math.Floor((297f - mT * 2f + gapV) / (h + gapV)))
            : 1;
        return new(mode, w, h, cols, rowsPerPage, gapH, gapV, mL, mT);
    }

    public DocumentMetadata GetMetadata() => new()
    {
        Title = _req.Template?.ToLowerInvariant() switch
        {
            "barcode_label" => "Label Tempel Barcode",
            "pricetag_promo" => "Price Tag Promosi",
            "pricetag_compact" => "Price Tag Rak Ringkas",
            _ => "Price Tag Rak"
        },
        Author = "SIMPOS BackOffice"
    };

    public void Compose(IDocumentContainer container)
    {
        if (_expanded.Count == 0)
        {
            container.Page(p =>
            {
                p.Size(PageSizes.A4);
                p.Margin(10, Unit.Millimetre);
                p.Content().Text("Tidak ada data barang untuk dicetak.").FontSize(12);
            });
            return;
        }

        if (_spec.PaperMode == "roll")
            ComposeRollPages(container);
        else
            ComposeA4Pages(container);
    }

    private void ComposeRollPages(IDocumentContainer container)
    {
        float pageW = (_spec.PageMarginLeftMm * 2f)
            + (_spec.LabelWidthMm * _spec.Columns)
            + (_spec.HorizontalGapMm * Math.Max(0, _spec.Columns - 1));
        float pageH = (_spec.PageMarginTopMm * 2f) + _spec.LabelHeightMm;

        for (int i = 0; i < _expanded.Count; i += _spec.Columns)
        {
            var rowSlice = _expanded.Skip(i).Take(_spec.Columns).ToList();
            container.Page(page =>
            {
                page.Size(pageW, pageH, Unit.Millimetre);
                page.MarginLeft(_spec.PageMarginLeftMm, Unit.Millimetre);
                page.MarginRight(_spec.PageMarginLeftMm, Unit.Millimetre);
                page.MarginTop(_spec.PageMarginTopMm, Unit.Millimetre);
                page.MarginBottom(_spec.PageMarginTopMm, Unit.Millimetre);
                page.PageColor(Colors.White);

                page.Content().Row(row =>
                {
                    for (int c = 0; c < _spec.Columns; c++)
                    {
                        if (c > 0 && _spec.HorizontalGapMm > 0f)
                            row.ConstantItem(_spec.HorizontalGapMm, Unit.Millimetre);

                        var item = c < rowSlice.Count ? rowSlice[c] : null;
                        row.ConstantItem(_spec.LabelWidthMm, Unit.Millimetre)
                           .Height(_spec.LabelHeightMm, Unit.Millimetre)
                           .Element(el =>
                           {
                               if (item is not null)
                                   ComposeSingleLabel(el, item, _spec.LabelWidthMm, _spec.LabelHeightMm, showCutBorder: false);
                           });
                    }
                });
            });
        }
    }

    private void ComposeA4Pages(IDocumentContainer container)
    {
        // Epsilon 0.5mm mencegah floating-point overflow QuestPDF pada grid A4 rapat (mis. 70mm x 3 = 210mm)
        float availableW = 210f - (_spec.PageMarginLeftMm * 2f) - (_spec.HorizontalGapMm * Math.Max(0, _spec.Columns - 1));
        float cellW = Math.Min(_spec.LabelWidthMm, (availableW - 0.5f) / _spec.Columns);
        float availableH = 297f - (_spec.PageMarginTopMm * 2f) - (_spec.VerticalGapMm * Math.Max(0, _spec.RowsPerPage - 1));
        float cellH = Math.Min(_spec.LabelHeightMm, (availableH - 0.5f) / _spec.RowsPerPage);

        int perPage = Math.Max(1, _spec.Columns * _spec.RowsPerPage);
        for (int pageStart = 0; pageStart < _expanded.Count; pageStart += perPage)
        {
            var pageSlice = _expanded.Skip(pageStart).Take(perPage).ToList();
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.MarginLeft(_spec.PageMarginLeftMm, Unit.Millimetre);
                page.MarginRight(_spec.PageMarginLeftMm, Unit.Millimetre);
                page.MarginTop(_spec.PageMarginTopMm, Unit.Millimetre);
                page.MarginBottom(_spec.PageMarginTopMm, Unit.Millimetre);
                page.PageColor(Colors.White);

                page.Content().Column(col =>
                {
                    for (int r = 0; r < _spec.RowsPerPage; r++)
                    {
                        if (r > 0 && _spec.VerticalGapMm > 0f)
                            col.Item().Height(_spec.VerticalGapMm, Unit.Millimetre);

                        int rowOffset = r * _spec.Columns;
                        if (rowOffset >= pageSlice.Count) break;

                        col.Item().Row(row =>
                        {
                            for (int c = 0; c < _spec.Columns; c++)
                            {
                                if (c > 0 && _spec.HorizontalGapMm > 0f)
                                    row.ConstantItem(_spec.HorizontalGapMm, Unit.Millimetre);

                                int idx = rowOffset + c;
                                var item = idx < pageSlice.Count ? pageSlice[idx] : null;
                                row.ConstantItem(cellW, Unit.Millimetre)
                                   .Height(cellH, Unit.Millimetre)
                                   .Element(el =>
                                   {
                                       if (item is not null)
                                           ComposeSingleLabel(el, item, cellW, cellH, showCutBorder: true);
                                   });
                            }
                        });
                    }
                });
            });
        }
    }

    private void ComposeSingleLabel(IContainer container, LabelRenderItem item, float boxW, float boxH, bool showCutBorder)
    {
        var bordered = showCutBorder
            ? container.Border(0.45f).BorderColor(BorderHex)
            : container;

        // Untuk A4/Roll yang rasio lebar:tinggi berbeda, gunakan tinggi proporsional agar header navy
        // membentang 100% penuh kiri-ke-kanan tanpa menyisakan celah putih di sisi kanan!
        bordered.AlignCenter().AlignMiddle().ScaleToFit().Element(el =>
        {
            switch (_req.Template?.ToLowerInvariant())
            {
                case "barcode_label":
                    ComposeBarcodeSticker(el, item, boxW, boxH);
                    break;
                case "pricetag_compact":
                    ComposePriceTagCompact(el, item, boxW, boxH);
                    break;
                case "pricetag_promo":
                    ComposePriceTagPromo(el, item, boxW, boxH);
                    break;
                default:
                    ComposePriceTagNormal(el, item, boxW, boxH);
                    break;
            }
        });
    }

    // 1. Price Tag Rak Modern (Navy Header penuh edge-to-edge + Pill Rak/Tgl + Nama + Chip + Harga HERO + Barcode + Info Box)
    private void ComposePriceTagNormal(IContainer container, LabelRenderItem item, float boxW, float boxH)
    {
        var codeValue = ResolveCode(item);
        var svg = Code128SvgGenerator.GenerateSvg(codeValue, item.KodeBarang, height: 34);
        var storeText = string.IsNullOrWhiteSpace(_req.StoreName) ? "TOKO" : _req.StoreName.Trim().ToUpperInvariant();
        var today = DateTime.Now.ToString("dd/MM/yy");

        // JANGAN kunci .Height(designH) agar isi tidak pernah overflow/500 — cukup .Width(designW) + padding rapat
        // sehingga tinggi alami <= 36.5mm dan .ScaleToFit() selalu mengisi penuh lebar sel edge-to-edge!
        float designW = 70f;
        bool tight = boxW > 0 && (boxH / boxW) <= 0.56f;

        container.Width(designW, Unit.Millimetre).Background(Colors.White).Column(col =>
        {
            // Header Navy (#0F2942)
            col.Item().Background(NavyHex).PaddingHorizontal(2.8f, Unit.Millimetre).PaddingVertical(tight ? 1.4f : 1.8f, Unit.Millimetre).Row(r =>
            {
                if (_req.ShowStoreName)
                {
                    r.AutoItem().PaddingRight(1.2f, Unit.Millimetre).AlignMiddle().Width(3.4f, Unit.Millimetre).Height(3.4f, Unit.Millimetre).Svg(CartIconSvg).FitArea();
                    r.RelativeItem().AlignMiddle().Text(storeText).FontSize(tight ? 7.6f : 8.2f).ExtraBold().FontColor(Colors.White).ClampLines(1);
                }
                else
                {
                    r.RelativeItem();
                }

                if (_req.ShowRackCode && !string.IsNullOrWhiteSpace(item.KodeRak))
                {
                    r.AutoItem().PaddingRight(1.2f, Unit.Millimetre).AlignMiddle()
                     .Background(Colors.White).PaddingHorizontal(1.6f, Unit.Millimetre).PaddingVertical(0.45f, Unit.Millimetre)
                     .Text($"RAK {item.KodeRak}").FontSize(4.6f).Bold().FontColor(NavyHex);
                }

                r.AutoItem().AlignMiddle()
                 .Background(PillBgHex).PaddingHorizontal(1.6f, Unit.Millimetre).PaddingVertical(0.45f, Unit.Millimetre)
                 .Text($"TGL: {today}").FontSize(4.6f).Bold().FontColor(NavyHex);
            });

            // Body
            col.Item().PaddingHorizontal(2.8f, Unit.Millimetre).PaddingVertical(tight ? 1.1f : 1.6f, Unit.Millimetre).Column(body =>
            {
                if (_req.ShowName)
                {
                    body.Item().Text(item.NamaBarang.ToUpperInvariant())
                        .FontSize(tight ? 8.0f : 8.8f).ExtraBold().FontColor(Colors.Black).LineHeight(1.02f).ClampLines(1);
                }

                body.Item().PaddingTop(tight ? 0.5f : 0.8f, Unit.Millimetre).Row(chips =>
                {
                    if (!string.IsNullOrWhiteSpace(item.NamaKelompok))
                    {
                        chips.AutoItem().PaddingRight(1.2f, Unit.Millimetre)
                             .Background(PillBgHex).PaddingHorizontal(1.5f, Unit.Millimetre).PaddingVertical(0.35f, Unit.Millimetre)
                             .Text(item.NamaKelompok.ToUpperInvariant()).FontSize(4.5f).Bold().FontColor(NavyHex).ClampLines(1);
                    }

                    var packLabel = !string.IsNullOrWhiteSpace(item.SatuanKonversi)
                        ? $"KEMASAN {item.SatuanKonversi.ToUpperInvariant()}"
                        : !string.IsNullOrWhiteSpace(item.Satuan) ? $"KEMASAN {item.Satuan.ToUpperInvariant()}" : string.Empty;
                    if (!string.IsNullOrEmpty(packLabel))
                    {
                        chips.AutoItem()
                             .Background(SoftBgHex).Border(0.35f).BorderColor(BorderHex)
                             .PaddingHorizontal(1.5f, Unit.Millimetre).PaddingVertical(0.3f, Unit.Millimetre)
                             .Text(packLabel).FontSize(4.4f).SemiBold().FontColor(MutedHex).ClampLines(1);
                    }
                });

                body.Item().PaddingVertical(tight ? 0.7f : 1.0f, Unit.Millimetre).LineHorizontal(0.45f).LineColor(BorderHex);

                if (_req.ShowPrice)
                {
                    body.Item().Row(pr =>
                    {
                        pr.AutoItem().AlignTop().PaddingTop(tight ? 0.7f : 1.0f, Unit.Millimetre).PaddingRight(0.7f, Unit.Millimetre)
                          .Text("Rp").FontSize(tight ? 8.8f : 10.0f).Bold().FontColor(NavyHex);
                        pr.AutoItem().AlignMiddle()
                          .Text(item.HrgJual.ToString("N0", IdCulture)).FontSize(tight ? 19.5f : 22.5f).ExtraBold().FontColor(NavyHex).LineHeight(0.95f);
                        if (_req.ShowUnit && !string.IsNullOrWhiteSpace(item.Satuan))
                        {
                            pr.AutoItem().AlignBottom().PaddingBottom(tight ? 0.9f : 1.2f, Unit.Millimetre).PaddingLeft(0.7f, Unit.Millimetre)
                              .Text($"/{item.Satuan.ToUpperInvariant()}").FontSize(tight ? 7.2f : 8.2f).ExtraBold().FontColor(NavyHex);
                        }
                    });
                }

                bool hasKonversi = item.HrgKonversi > 0m && !string.IsNullOrWhiteSpace(item.SatuanKonversi);
                bool hasTier = item.HrgTingkat1 > 0m && (_req.ShowWholesalePrice || item.Htingkat1Min > 0);
                var noteParts = new List<string>();
                if (hasKonversi) noteParts.Add($"{item.SatuanKonversi}: Rp {item.HrgKonversi.ToString("N0", IdCulture)}");
                if (hasTier) noteParts.Add($"{(item.Htingkat1Min > 0 ? $"Min. {item.Htingkat1Min}" : "Grosir")}: Rp {item.HrgTingkat1.ToString("N0", IdCulture)}");
                var subNote = noteParts.Count > 0 ? string.Join("  ·  ", noteParts) : "Harga Nett Retail";
                body.Item().PaddingTop(tight ? 0.3f : 0.5f, Unit.Millimetre)
                    .Text(subNote).FontSize(4.7f).SemiBold().FontColor(MutedHex).ClampLines(1);

                body.Item().PaddingVertical(tight ? 0.6f : 0.9f, Unit.Millimetre).LineHorizontal(0.45f).LineColor(BorderHex);

                body.Item().Row(ft =>
                {
                    ft.RelativeItem(1.45f).Column(bcCol =>
                    {
                        bcCol.Item().Height(tight ? 5.8f : 7.0f, Unit.Millimetre).AlignCenter().Svg(svg).FitArea();
                        bcCol.Item().PaddingTop(0.25f, Unit.Millimetre).AlignCenter()
                             .Text(codeValue).FontSize(4.8f).SemiBold().FontColor(Colors.Black);
                    });

                    ft.ConstantItem(2.5f, Unit.Millimetre);

                    ft.RelativeItem(1.05f).AlignMiddle()
                      .Border(0.4f).BorderColor(BorderHex).Background(SoftBgHex)
                      .PaddingHorizontal(1.5f, Unit.Millimetre).PaddingVertical(tight ? 0.65f : 0.85f, Unit.Millimetre)
                      .Column(info =>
                      {
                          InfoRow(info, "PLU / KODE:", item.KodeBarang);
                          InfoRow(info, "LOKASI:", !string.IsNullOrWhiteSpace(item.KodeRak) ? $"RAK {item.KodeRak}" : "-");
                          InfoRow(info, "TGL:", today);
                      });
                });
            });
        });
    }

    // 2. Price Tag Rak Ringkas (versi compact dari desain modern Navy, penuh edge-to-edge)
    private void ComposePriceTagCompact(IContainer container, LabelRenderItem item, float boxW, float boxH)
    {
        var codeValue = ResolveCode(item);
        var svg = Code128SvgGenerator.GenerateSvg(codeValue, item.KodeBarang, height: 30);
        var storeText = string.IsNullOrWhiteSpace(_req.StoreName) ? "TOKO" : _req.StoreName.Trim().ToUpperInvariant();
        var today = DateTime.Now.ToString("dd/MM/yy");

        float designW = 52.5f;

        container.Width(designW, Unit.Millimetre).Background(Colors.White).Column(col =>
        {
            col.Item().Background(NavyHex).PaddingHorizontal(2.2f, Unit.Millimetre).PaddingVertical(1.1f, Unit.Millimetre).Row(r =>
            {
                if (_req.ShowStoreName)
                    r.RelativeItem().Text(storeText).FontSize(6.0f).ExtraBold().FontColor(Colors.White).ClampLines(1);
                else
                    r.RelativeItem();
                if (_req.ShowRackCode && !string.IsNullOrWhiteSpace(item.KodeRak))
                    r.AutoItem().Text($"RAK {item.KodeRak}").FontSize(4.6f).Bold().FontColor(PillBgHex);
                else
                    r.AutoItem().Text(today).FontSize(4.4f).FontColor(PillBgHex);
            });

            col.Item().PaddingHorizontal(2.2f, Unit.Millimetre).PaddingVertical(1.0f, Unit.Millimetre).Column(body =>
            {
                if (_req.ShowName)
                    body.Item().Text(item.NamaBarang.ToUpperInvariant()).FontSize(6.8f).ExtraBold().FontColor(Colors.Black).LineHeight(1.02f).ClampLines(1);

                body.Item().PaddingVertical(0.5f, Unit.Millimetre).LineHorizontal(0.35f).LineColor(BorderHex);

                if (_req.ShowPrice)
                {
                    body.Item().Row(pr =>
                    {
                        pr.AutoItem().AlignTop().PaddingTop(0.6f, Unit.Millimetre).PaddingRight(0.5f, Unit.Millimetre)
                          .Text("Rp").FontSize(7.5f).Bold().FontColor(NavyHex);
                        pr.AutoItem().AlignMiddle()
                          .Text(item.HrgJual.ToString("N0", IdCulture)).FontSize(15.5f).ExtraBold().FontColor(NavyHex).LineHeight(0.95f);
                        if (_req.ShowUnit && !string.IsNullOrWhiteSpace(item.Satuan))
                            pr.AutoItem().AlignBottom().PaddingBottom(0.8f, Unit.Millimetre).PaddingLeft(0.6f, Unit.Millimetre)
                              .Text($"/{item.Satuan.ToUpperInvariant()}").FontSize(6.0f).Bold().FontColor(NavyHex);
                    });
                }

                if (item.HrgTingkat1 > 0m)
                {
                    body.Item().Text($"{(item.Htingkat1Min > 0 ? $"Min. {item.Htingkat1Min}" : "Grosir")}: Rp {item.HrgTingkat1.ToString("N0", IdCulture)}")
                        .FontSize(4.6f).SemiBold().FontColor(MutedHex).ClampLines(1);
                }

                body.Item().PaddingTop(0.4f, Unit.Millimetre).Row(ft =>
                {
                    ft.RelativeItem(1.6f).Height(5.6f, Unit.Millimetre).AlignCenter().Svg(svg).FitArea();
                    if (_req.ShowPlu)
                        ft.RelativeItem(1.0f).AlignRight().AlignBottom().Text(item.KodeBarang).FontSize(4.6f).SemiBold().FontColor(NavyHex);
                });
            });
        });
    }

    // 3. Price Tag Promo Modern (Header Merah #DC2626 + Aksen Kuning #FACC15 + Badge HARGA PROMO + HEMAT Rp + Strip Kuning Harga HERO + Footer Info Box)
    private void ComposePriceTagPromo(IContainer container, LabelRenderItem item, float boxW, float boxH)
    {
        const string redHex = "#D62828";
        const string yellowHex = "#FBC02D";
        const string yellowLightHex = "#FDE047";
        const string redDarkHex = "#B91C1C";

        var codeValue = ResolveCode(item);
        var svg = Code128SvgGenerator.GenerateSvg(codeValue, item.KodeBarang, height: 32);
        var storeText = string.IsNullOrWhiteSpace(_req.StoreName) ? "TOKO" : _req.StoreName.Trim().ToUpperInvariant();
        var today = DateTime.Now.ToString("dd/MM/yy");

        decimal promoPrice = item.HrgTingkat1 > 0m ? item.HrgTingkat1 : item.HrgJual;
        decimal savings = item.HrgJual > promoPrice ? item.HrgJual - promoPrice : 0m;
        bool hasSavings = savings > 0m;

        float designW = 70f;
        bool tight = boxW > 0 && (boxH / boxW) <= 0.56f;

        container.Width(designW, Unit.Millimetre).Background(Colors.White).Column(col =>
        {
            // Header Merah (#D62828)
            col.Item().Background(redHex).PaddingHorizontal(2.2f, Unit.Millimetre).PaddingVertical(tight ? 1.1f : 1.4f, Unit.Millimetre).Row(r =>
            {
                // Kiri: Cart Icon + Store Name
                if (_req.ShowStoreName)
                {
                    r.AutoItem().PaddingRight(0.8f, Unit.Millimetre).AlignMiddle().Width(3.2f, Unit.Millimetre).Height(3.2f, Unit.Millimetre).Svg(CartIconSvg).FitArea();
                    r.AutoItem().AlignMiddle().Text(storeText).FontSize(tight ? 6.8f : 7.4f).ExtraBold().FontColor(Colors.White);
                }

                // Tengah: Badge Kuning HARGA PROMO + sub-label PROMO SPESIAL
                r.RelativeItem().AlignMiddle().AlignCenter().PaddingHorizontal(1.0f, Unit.Millimetre).Column(badge =>
                {
                    badge.Item().AlignCenter().Background(yellowHex).Border(0.5f).BorderColor(yellowLightHex)
                         .PaddingHorizontal(1.8f, Unit.Millimetre).PaddingVertical(0.35f, Unit.Millimetre)
                         .Text("HARGA PROMO").FontSize(tight ? 5.6f : 6.2f).ExtraBold().FontColor(Colors.Black);
                    badge.Item().AlignCenter().Background(redDarkHex)
                         .PaddingHorizontal(1.4f, Unit.Millimetre).PaddingVertical(0.2f, Unit.Millimetre)
                         .Text("PROMO SPESIAL").FontSize(3.4f).Bold().FontColor(Colors.White);
                });

                // Kanan: Pill RAK & TGL
                r.AutoItem().AlignMiddle().Row(pills =>
                {
                    if (_req.ShowRackCode && !string.IsNullOrWhiteSpace(item.KodeRak))
                    {
                        pills.AutoItem().PaddingRight(0.7f, Unit.Millimetre)
                             .Background(Colors.White).PaddingHorizontal(1.2f, Unit.Millimetre).PaddingVertical(0.3f, Unit.Millimetre)
                             .Text($"RAK {item.KodeRak}").FontSize(4.0f).Bold().FontColor(Colors.Black);
                    }
                    pills.AutoItem()
                         .Background(Colors.White).PaddingHorizontal(1.2f, Unit.Millimetre).PaddingVertical(0.3f, Unit.Millimetre)
                         .Text($"TGL: {today}").FontSize(4.0f).Bold().FontColor(Colors.Black);
                });
            });

            // Pita Kuning Emas di bawah header merah
            col.Item().Height(tight ? 0.9f : 1.2f, Unit.Millimetre).Background(yellowHex);

            // Body
            col.Item().PaddingHorizontal(2.8f, Unit.Millimetre).PaddingTop(tight ? 1.0f : 1.4f, Unit.Millimetre).PaddingBottom(tight ? 0.9f : 1.2f, Unit.Millimetre).Column(body =>
            {
                // Nama Produk
                if (_req.ShowName)
                {
                    body.Item().Text(item.NamaBarang.ToUpperInvariant())
                        .FontSize(tight ? 7.8f : 8.6f).ExtraBold().FontColor(Colors.Black).LineHeight(1.02f).ClampLines(1);
                }

                // Chips Kategori & Kemasan
                body.Item().PaddingTop(0.45f, Unit.Millimetre).Row(chips =>
                {
                    if (!string.IsNullOrWhiteSpace(item.NamaKelompok))
                    {
                        chips.AutoItem().PaddingRight(1.0f, Unit.Millimetre)
                             .Background(SoftBgHex).Border(0.35f).BorderColor(BorderHex)
                             .PaddingHorizontal(1.5f, Unit.Millimetre).PaddingVertical(0.25f, Unit.Millimetre)
                             .Text(item.NamaKelompok.ToUpperInvariant()).FontSize(4.2f).Bold().FontColor(NavyHex).ClampLines(1);
                    }
                    var packLabel = !string.IsNullOrWhiteSpace(item.SatuanKonversi)
                        ? $"KEMASAN {item.SatuanKonversi.ToUpperInvariant()}"
                        : !string.IsNullOrWhiteSpace(item.Satuan) ? $"KEMASAN {item.Satuan.ToUpperInvariant()}" : string.Empty;
                    if (!string.IsNullOrEmpty(packLabel))
                    {
                        chips.AutoItem()
                             .Background(SoftBgHex).Border(0.35f).BorderColor(BorderHex)
                             .PaddingHorizontal(1.5f, Unit.Millimetre).PaddingVertical(0.25f, Unit.Millimetre)
                             .Text(packLabel).FontSize(4.2f).SemiBold().FontColor(MutedHex).ClampLines(1);
                    }
                });

                // Baris Harga Normal dicoret + Badge HEMAT Rp
                body.Item().PaddingTop(tight ? 0.6f : 0.9f, Unit.Millimetre).Row(mid =>
                {
                    mid.RelativeItem().AlignMiddle().Text(txt =>
                    {
                        if (hasSavings)
                        {
                            txt.Span("Harga Normal: Rp ").FontSize(5.0f).FontColor(MutedHex);
                            txt.Span(item.HrgJual.ToString("N0", IdCulture)).FontSize(6.4f).ExtraBold().FontColor(redHex).Strikethrough();
                            if (_req.ShowUnit && !string.IsNullOrWhiteSpace(item.Satuan))
                                txt.Span($" /{item.Satuan.ToUpperInvariant()}").FontSize(4.8f).FontColor(MutedHex);
                        }
                        else
                        {
                            txt.Span("PENAWARAN SPESIAL HARI INI").FontSize(4.8f).Bold().FontColor(redHex);
                        }
                    });

                    mid.AutoItem().AlignRight().Column(hemat =>
                    {
                        hemat.Item().Background(yellowHex).PaddingHorizontal(1.8f, Unit.Millimetre).PaddingVertical(0.35f, Unit.Millimetre)
                             .Text(hasSavings ? $"HEMAT Rp {savings.ToString("N0", IdCulture)}" : "PROMO SPESIAL")
                             .FontSize(tight ? 5.0f : 5.6f).ExtraBold().FontColor(Colors.Black);
                        hemat.Item().AlignRight().Background(redHex).PaddingHorizontal(1.4f, Unit.Millimetre).PaddingVertical(0.2f, Unit.Millimetre)
                             .Text("DISKON SPESIAL").FontSize(3.5f).Bold().FontColor(Colors.White);
                    });
                });

                // Strip Kuning + HERO Harga Promo Merah Besar
                body.Item().PaddingTop(tight ? 0.4f : 0.6f, Unit.Millimetre)
                    .Background(yellowLightHex).PaddingHorizontal(1.6f, Unit.Millimetre).PaddingVertical(tight ? 0.45f : 0.7f, Unit.Millimetre)
                    .Row(pr =>
                    {
                        pr.AutoItem().AlignBottom().PaddingBottom(tight ? 0.8f : 1.1f, Unit.Millimetre).PaddingRight(0.8f, Unit.Millimetre)
                          .Text("Rp").FontSize(tight ? 9.0f : 10.5f).ExtraBold().FontColor(redHex);
                        pr.AutoItem().AlignMiddle()
                          .Text(promoPrice.ToString("N0", IdCulture)).FontSize(tight ? 18.5f : 21.5f).ExtraBold().FontColor(redHex).LineHeight(0.92f);
                        if (_req.ShowUnit && !string.IsNullOrWhiteSpace(item.Satuan))
                            pr.AutoItem().AlignBottom().PaddingBottom(tight ? 0.9f : 1.2f, Unit.Millimetre).PaddingLeft(0.8f, Unit.Millimetre)
                              .Text($"/{item.Satuan.ToUpperInvariant()}").FontSize(tight ? 7.0f : 8.0f).ExtraBold().FontColor(Colors.Black);
                    });

                // Catatan Promo / Min & Max Pembelian
                var rules = new List<string>();
                if (item.Htingkat1Min > 0) rules.Add($"Min. {item.Htingkat1Min}");
                if (item.Htingkat1Max > 0) rules.Add($"Max. {item.Htingkat1Max}");
                var subRule = rules.Count > 0
                    ? $"HARGA PROMO  |  {string.Join(" · ", rules)}  ·  Selama persediaan masih ada"
                    : "HARGA PROMO  |  Selama persediaan masih ada";
                body.Item().PaddingTop(0.35f, Unit.Millimetre)
                    .Text(subRule).FontSize(4.4f).Bold().FontColor(Colors.Black).ClampLines(1);

                // Garis pemisah tipis
                body.Item().PaddingVertical(tight ? 0.5f : 0.75f, Unit.Millimetre).LineHorizontal(0.45f).LineColor(BorderHex);

                // Footer: Barcode Kiri + Box Info Kanan
                body.Item().Row(ft =>
                {
                    ft.RelativeItem(1.42f).Column(bcCol =>
                    {
                        bcCol.Item().Height(tight ? 5.2f : 6.4f, Unit.Millimetre).AlignCenter().Svg(svg).FitArea();
                        bcCol.Item().PaddingTop(0.2f, Unit.Millimetre).AlignCenter().Text(codeValue).FontSize(4.6f).SemiBold().FontColor(Colors.Black);
                    });

                    ft.ConstantItem(2.2f, Unit.Millimetre);

                    ft.RelativeItem(1.08f).AlignMiddle()
                      .Border(0.4f).BorderColor(BorderHex).Background(SoftBgHex)
                      .PaddingHorizontal(1.4f, Unit.Millimetre).PaddingVertical(tight ? 0.55f : 0.75f, Unit.Millimetre)
                      .Column(info =>
                      {
                          InfoRow(info, "PLU / KODE:", item.KodeBarang);
                          InfoRow(info, "LOKASI:", !string.IsNullOrWhiteSpace(item.KodeRak) ? $"RAK {item.KodeRak}" : "-");
                          InfoRow(info, "TGL:", today);
                      });
                });
            });

            // Strip Merah tipis di paling bawah kartu promo
            col.Item().Height(tight ? 0.8f : 1.0f, Unit.Millimetre).Background(redHex);
        });
    }

    // 4. Stiker Barcode Tempel Barang (CetakBarcode.rpx) — Centered di 1/2/3 kolom & anti page-split
    private void ComposeBarcodeSticker(IContainer container, LabelRenderItem item, float boxW, float boxH)
    {
        bool tiny = boxH <= 18f;
        float padX = tiny ? 1.2f : 1.6f;
        float padY = tiny ? 0.6f : 1.2f;
        float topFs = tiny ? 4.4f : (boxH >= 35f ? 7.0f : 5.8f);
        float codeFs = tiny ? 3.8f : 5.2f;
        float priceFs = tiny ? 5.6f : (boxH >= 35f ? 9.5f : 7.8f);
        float bcH = tiny ? 6.0f : Math.Clamp(boxH * 0.44f, 8.5f, 16f);

        var codeValue = ResolveCode(item);
        var svg = Code128SvgGenerator.GenerateSvg(codeValue, item.KodeBarang, height: 42);
        var topText = ResolveTopInfo(item);

        container.Width(boxW, Unit.Millimetre)
                 .PaddingHorizontal(padX, Unit.Millimetre)
                 .PaddingVertical(padY, Unit.Millimetre)
                 .AlignMiddle()
                 .AlignCenter()
                 .Column(col =>
        {
            col.Spacing(tiny ? 0.3f : 0.6f, Unit.Millimetre);

            if (_req.ShowName && !string.IsNullOrEmpty(topText))
            {
                col.Item().AlignCenter()
                   .Text(topText)
                   .FontSize(topFs).Bold().FontColor(Colors.Black).LineHeight(1.0f).ClampLines(tiny ? 1 : 2);
            }

            // AlignCenter() memastikan SVG barcode benar-benar berada di tengah sel 3-col / 2-col / 1-col
            col.Item()
               .AlignCenter()
               .Width(Math.Max(10f, boxW - (padX * 2f) - 1f), Unit.Millimetre)
               .Height(bcH, Unit.Millimetre)
               .AlignCenter()
               .Svg(svg).FitArea();

            if (_req.ShowPlu && !tiny)
            {
                col.Item().AlignCenter()
                   .Text(codeValue)
                   .FontSize(codeFs).SemiBold().FontColor(Colors.Black);
            }

            if (_req.ShowPrice)
            {
                col.Item().AlignCenter().Text(txt =>
                {
                    txt.AlignCenter();
                    txt.Span($"Rp. {item.HrgJual.ToString("N0", IdCulture)}")
                       .FontSize(priceFs).ExtraBold().FontColor(Colors.Black);
                    if (_req.ShowUnit && !string.IsNullOrWhiteSpace(item.Satuan) && !tiny)
                        txt.Span($" /{item.Satuan}").FontSize(codeFs - 0.4f).FontColor(MutedHex);
                });
            }
        });
    }

    private static void InfoRow(ColumnDescriptor info, string label, string value)
    {
        info.Item().Row(r =>
        {
            r.AutoItem().Text(label).FontSize(4.4f).FontColor(MutedHex);
            r.RelativeItem().AlignRight().Text(value).FontSize(4.6f).Bold().FontColor(NavyHex).ClampLines(1);
        });
    }

    private string ResolveTopInfo(LabelRenderItem item) => (_req.LabelTopInfo?.Trim().ToLowerInvariant()) switch
    {
        "none" => string.Empty,
        "alias" => !string.IsNullOrWhiteSpace(item.Alias) ? item.Alias : item.NamaBarang,
        "barcode2" => !string.IsNullOrWhiteSpace(item.Barcode2) ? item.Barcode2 : ResolveCode(item),
        _ => item.NamaBarang
    };

    private string ResolveCode(LabelRenderItem item)
    {
        if (string.Equals(_req.CodeSource, "plu", StringComparison.OrdinalIgnoreCase))
            return item.KodeBarang;
        return !string.IsNullOrWhiteSpace(item.Barcode) ? item.Barcode : item.KodeBarang;
    }
}
