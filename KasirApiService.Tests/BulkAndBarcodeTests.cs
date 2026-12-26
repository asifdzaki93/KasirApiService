using KasirApiService.Core.Models;
using KasirApiService.Core.Services;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;

namespace KasirApiService.Tests;

public class BulkAndBarcodeTests
{
    public BulkAndBarcodeTests()
    {
        QuestPDF.Settings.License = LicenseType.Community;
    }

    [Fact]
    public void Code128SvgGenerator_GeneratesValidSvg_AndFallsBackForEmpty()
    {
        var svg = Code128SvgGenerator.GenerateSvg("8991102380805", "0100300134", 40);
        Assert.StartsWith("<svg ", svg);
        Assert.EndsWith("</svg>", svg);
        Assert.Contains("fill=\"#000000\"", svg);

        var fb = Code128SvgGenerator.SanitizeForCode128B("   ", "0100300134");
        Assert.Equal("0100300134", fb);
    }

    [Fact]
    public void BulkPricingCalculator_HandlesAllModes_Rounding_AndBelowCost()
    {
        var pctUp = BulkPricingCalculator.Calculate("A", "Item A", 8000, 10000, "pct_jual", 10, 0);
        Assert.Equal(11000m, pctUp.NewHrgJual);
        Assert.Equal(1000m, pctUp.DeltaRp);
        Assert.False(pctUp.IsBelowCost);

        var rpRound = BulkPricingCalculator.Calculate("B", "Item B", 8000, 10000, "rp_jual", 350, 500);
        Assert.Equal(10500m, rpRound.NewHrgJual);

        var belowCost = BulkPricingCalculator.Calculate("C", "Item C", 10000, 12000, "pct_jual", -30, 0);
        Assert.Equal(8400m, belowCost.NewHrgJual);
        Assert.True(belowCost.IsBelowCost);

        var margin = BulkPricingCalculator.Calculate("D", "Item D", 10000, 12000, "set_margin", 25, 0);
        Assert.Equal(12500m, margin.NewHrgJual);
        Assert.Equal(25m, margin.NewMargin);
    }

    [Fact]
    public void BarcodeLabelPdfDocument_GeneratesPdf_ForAll4KasirParityModes()
    {
        var items = new List<LabelRenderItem>
        {
            new("0100300134", "8991102380805", "8991102380999", "1 BOX FULLO COKLAT", "FULLO COKLAT", "PCS", "001", 12000m, 11000m, 6, 24, 132000m, "BOX (isi 12)", "COKLAT / SNACK"),
            new("0100300133", "8991102380806", "", "1 BOX FULLO VANILLA", "FULLO VANILLA", "PCS", "001", 12500m, 0m, 0, 0, 0m, "", "COKLAT / SNACK"),
            new("0100103518", "8991102380807", "", "1 BOX ASTOR", "ASTOR BOX", "PCS", "002", 20000m, 18500m, 3, 12, 0m, "", "SNACK")
        };

        var templates = new[] { "pricetag_normal", "pricetag_compact", "pricetag_promo", "barcode_label" };
        var presets = new[]
        {
            ("a4", "a4_3x8", 1),
            ("a4", "a4_3x7", 1),
            ("a4", "a4_4x10", 1),
            ("roll", "roll_1c_58x40", 3),
            ("roll", "roll_1c_50x30", 3),
            ("roll", "roll_1c_40x30", 3),
            ("roll", "roll_2c_40x30", 2),
            ("roll", "roll_2c_35x22", 2),
            ("roll", "roll_3c_33x15", 1)
        };

        var failures = new List<string>();
        foreach (var tpl in templates)
        {
            foreach (var (mode, preset, expectedPages) in presets)
            {
                try
                {
                    var req = new BarcodePdfRequest([], mode, preset, tpl, StoreName: "MARIZ", ShowStoreName: true, ShowRackCode: true, ShowWholesalePrice: true, LabelTopInfo: "alias");
                    var pdf = new BarcodeLabelPdfDocument(req, items).GeneratePdf();
                    var text = System.Text.Encoding.Latin1.GetString(pdf);
                    int actualPages = System.Text.RegularExpressions.Regex.Matches(text, @"/Type\s*/Page[^s]").Count;
                    if (actualPages != expectedPages)
                        failures.Add($"{tpl}/{preset}: expected {expectedPages} pages, got {actualPages}");
                }
                catch (Exception ex)
                {
                    failures.Add($"{tpl}/{preset}: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
                }
            }
        }
        Assert.Empty(failures);
    }

    [Fact]
    public void TryParseScaleBarcode_ExtractsPluAndWeight()
    {
        Assert.True(KasirApiService.Core.Services.PricingPromoService.TryParseScaleBarcode("2000123015009", out var p5, out var pTrim, out var kg));
        Assert.Equal("00123", p5);
        Assert.Equal("123", pTrim);
        Assert.Equal(1.500m, kg);

        Assert.False(KasirApiService.Core.Services.PricingPromoService.TryParseScaleBarcode("8991234567890", out _, out _, out _));
        Assert.False(KasirApiService.Core.Services.PricingPromoService.TryParseScaleBarcode("2000123", out _, out _, out _));
    }
}

