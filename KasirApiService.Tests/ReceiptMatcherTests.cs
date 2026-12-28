using KasirApiService.Core.Services;
using Xunit;

namespace KasirApiService.Tests;

public class ReceiptMatcherTests
{
    private static readonly List<MatcherItemEntry> Catalog =
    [
        new("0100102400", "8992775001001", "", "GARUDA CRUNCHY CORN TORNADO 50GR", "PCS", 1800, 2000),
        new("0100101289", "8993001001289", "", "FROZEN HEMATO NUGGET 1 KG", "PCS", 32500, 34500),
        new("0100100677", "8993001000677", "", "FROZEN HEMATO SOSIS AYAM 500GR", "PCS", 16200, 18500),
        new("0100100653", "", "", "MINYAK WIJEN CAP ROSELLA 150ML", "PCS", 7000, 10000)
    ];

    [Fact]
    public void ExactBarcode_ReturnsScore100AndAuto()
    {
        var cands = ReceiptMatcherService.FindTopItemCandidates("ANY NAME", "8992775001001", Catalog);
        Assert.Single(cands);
        Assert.Equal("0100102400", cands[0].Entry.KodeBarang);
        Assert.Equal(100, cands[0].Score);
        Assert.Equal("auto", ReceiptMatcherService.ClassifyMatch(cands[0].Score, cands[0].Reason == "barcode"));
    }

    [Fact]
    public void AbbreviatedName_FindsCorrectItem()
    {
        var cands = ReceiptMatcherService.FindTopItemCandidates("GRD CRUNCHY CORN TORNADO 50G", null, Catalog);
        Assert.NotEmpty(cands);
        Assert.Equal("0100102400", cands[0].Entry.KodeBarang);
        Assert.True(cands[0].Score >= 70, $"Expected score >= 70, got {cands[0].Score}");
    }

    [Fact]
    public void DifferentSize_GetsPenalized()
    {
        var sameSize = ReceiptMatcherService.ScoreName("HEMATO NUGGET 1KG", "FROZEN HEMATO NUGGET 1 KG");
        var diffSize = ReceiptMatcherService.ScoreName("HEMATO NUGGET 500GR", "FROZEN HEMATO NUGGET 1 KG");
        Assert.True(sameSize > diffSize, $"Expected sameSize ({sameSize}) > diffSize ({diffSize})");
    }

    [Fact]
    public void UnrelatedProduct_ClassifiesAsNew()
    {
        var cands = ReceiptMatcherService.FindTopItemCandidates("SABUN MANDI LIFEBUOY 85GR", null, Catalog);
        int topScore = cands.Count == 0 ? 0 : cands[0].Score;
        Assert.Equal("new", ReceiptMatcherService.ClassifyMatch(topScore));
    }

    [Fact]
    public void SupplierMatcher_IgnoresCompanyPrefix()
    {
        var suppliers = new List<MatcherSupplierEntry>
        {
            new("P001", "HARVEST FROZEN FOOD"),
            new("P002", "SUMBER REJEKI MAKMUR")
        };
        var cands = ReceiptMatcherService.FindTopSupplierCandidates("CV. Harvest Frozen Food", suppliers);
        Assert.NotEmpty(cands);
        Assert.Equal("P001", cands[0].Entry.KodePemasok);
        Assert.Equal("auto", ReceiptMatcherService.ClassifyMatch(cands[0].Score));
    }
}

