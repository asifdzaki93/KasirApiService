using KasirApiService.Core.Helpers;
using Xunit;

namespace KasirApiService.Tests;

public sealed class FinancialPeriodHelperTests
{
    [Theory]
    [InlineData(2026, 12, 24, 25, 2026, 12)]
    [InlineData(2026, 12, 25, 25, 2027, 1)]
    [InlineData(2027, 1, 24, 25, 2027, 1)]
    [InlineData(2027, 1, 25, 25, 2027, 2)]
    [InlineData(2027, 3, 15, 1, 2027, 3)]
    [InlineData(2028, 2, 29, 31, 2028, 3)]
    public void ResolveClosingMonth_Works(int y, int m, int d, int cutoff, int ey, int em)
    {
        Assert.Equal((ey, em), FinancialPeriodHelper.ResolveClosingMonth(new DateTime(y, m, d), cutoff));
    }

    [Fact]
    public void ClosingMonthKey_And_Label_UseCutoff()
    {
        Assert.Equal("2027-01", FinancialPeriodHelper.ResolveClosingMonthKey(new DateTime(2026, 12, 30), 25));
        Assert.Contains("25 Des", FinancialPeriodHelper.FormatClosingMonthLabel(2027, 1, 25));
        Assert.DoesNotContain("(", FinancialPeriodHelper.FormatClosingMonthLabel(2027, 1, 1));
    }

    [Fact]
    public void FiscalYear_AndRange_WithAprilStart()
    {
        Assert.Equal(2026, FinancialPeriodHelper.ResolveFiscalYear(new DateTime(2027, 3, 31), 1, 4));
        Assert.Equal(2027, FinancialPeriodHelper.ResolveFiscalYear(new DateTime(2027, 4, 1), 1, 4));
        var (s, e) = FinancialPeriodHelper.GetYearRange(2026, 1, 4);
        Assert.Equal(new DateTime(2026, 4, 1), s);
        Assert.Equal(new DateTime(2027, 3, 31), e);
        Assert.Equal("2026/2027", FinancialPeriodHelper.FormatFiscalYearLabel(2026, 4));
        Assert.Equal("2026", FinancialPeriodHelper.FormatFiscalYearLabel(2026, 1));
    }

    [Fact]
    public void GetMonthRange_Cutoff25()
    {
        var (s, e) = FinancialPeriodHelper.GetMonthRange(2027, 1, 25);
        Assert.Equal(new DateTime(2026, 12, 25), s);
        Assert.Equal(new DateTime(2027, 1, 24), e);
    }
}

