using KasirApiService.Core.Services;
using Xunit;

namespace KasirApiService.Tests;

public sealed class PettyCashLedgerHelperTests
{
    [Theory]
    [InlineData(null, "Tunai", "Kantor")]
    [InlineData("", "Tunai", "Kantor")]
    [InlineData(null, "Transfer", "Bank")]
    [InlineData(null, "QRIS", "Bank")]
    [InlineData(null, "Kartu Kredit", "Bank")]
    [InlineData(null, "Giro", "Bank")]
    [InlineData("Kasir", "Transfer", "Kasir")]
    [InlineData("  Operasional  ", "Tunai", "Operasional")]
    public void ResolveDefaultCashGroup_MapsPaymentMethodAndExplicitOverride(string? requested, string? caraBayar, string expected)
    {
        var actual = PettyCashLedgerHelper.ResolveDefaultCashGroup(requested, caraBayar);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ValidJenisNeraca_ContainsCoreKasirExeCategories()
    {
        Assert.Contains("BIAYA OPERASIONAL", PettyCashLedgerHelper.ValidJenisNeraca);
        Assert.Contains("BIAYA UMUM DAN ADMINISTRASI", PettyCashLedgerHelper.ValidJenisNeraca);
        Assert.Contains("PENDAPATAN NON OPERASIONAL", PettyCashLedgerHelper.ValidJenisNeraca);
    }
}

