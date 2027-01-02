using System.Globalization;

namespace KasirApiService.Core.Helpers;

/// <summary>
/// Kalkulator periode keuangan toko berdasarkan tanggal cutoff bulanan (1..31, default 1)
/// dan bulan awal tahun buku (1..12, default 1 = Januari) dengan konvensi penamaan Bulan Tutup Buku.
/// Contoh: Cutoff tgl 25 -> periode 25 Des 2026 s/d 24 Jan 2027 dinamai "Jan 2027" (2027-01).
/// </summary>
public static class FinancialPeriodHelper
{
    private static readonly CultureInfo IdCulture = CultureInfo.GetCultureInfo("id-ID");

    public static int NormalizeCutoffDay(int cutoffDay) => Math.Clamp(cutoffDay, 1, 31);

    public static int NormalizeFiscalStartMonth(int fiscalYearStartMonth) => Math.Clamp(fiscalYearStartMonth, 1, 12);

    private static DateTime SafeDate(int year, int month, int day)
    {
        int clampedDay = Math.Clamp(day, 1, DateTime.DaysInMonth(year, month));
        return new DateTime(year, month, clampedDay);
    }

    public static (int Year, int Month) ResolveClosingMonth(DateTime date, int cutoffDay)
    {
        int c = NormalizeCutoffDay(cutoffDay);
        var d = date.Date;
        if (c <= 1)
            return (d.Year, d.Month);

        int effectiveCutoff = Math.Min(c, DateTime.DaysInMonth(d.Year, d.Month));
        if (d.Day >= effectiveCutoff)
        {
            var next = new DateTime(d.Year, d.Month, 1).AddMonths(1);
            return (next.Year, next.Month);
        }

        return (d.Year, d.Month);
    }

    public static string ResolveClosingMonthKey(DateTime date, int cutoffDay)
    {
        var (y, m) = ResolveClosingMonth(date, cutoffDay);
        return $"{y:D4}-{m:D2}";
    }

    public static int ResolveFiscalYear(DateTime date, int cutoffDay, int fiscalYearStartMonth)
    {
        int startMonth = NormalizeFiscalStartMonth(fiscalYearStartMonth);
        var (mYear, mMonth) = ResolveClosingMonth(date, cutoffDay);
        return mMonth < startMonth ? mYear - 1 : mYear;
    }

    public static (DateTime Start, DateTime End) GetMonthRange(int year, int month, int cutoffDay)
    {
        int c = NormalizeCutoffDay(cutoffDay);
        if (c <= 1)
        {
            var start = new DateTime(year, month, 1);
            var end = new DateTime(year, month, DateTime.DaysInMonth(year, month));
            return (start, end);
        }

        var prevMonth = new DateTime(year, month, 1).AddMonths(-1);
        var pStart = SafeDate(prevMonth.Year, prevMonth.Month, c);
        var nextBoundary = SafeDate(year, month, c);
        return (pStart, nextBoundary.AddDays(-1));
    }

    public static (DateTime Start, DateTime End) GetYearRange(int fiscalYear, int cutoffDay, int fiscalYearStartMonth)
    {
        int startMonth = NormalizeFiscalStartMonth(fiscalYearStartMonth);
        var (start, _) = GetMonthRange(fiscalYear, startMonth, cutoffDay);
        var (nextStart, _) = GetMonthRange(fiscalYear + 1, startMonth, cutoffDay);
        return (start, nextStart.AddDays(-1));
    }

    public static string FormatClosingMonthLabel(int year, int month, int cutoffDay)
    {
        int c = NormalizeCutoffDay(cutoffDay);
        var monthTitle = new DateTime(year, month, 1).ToString("MMM yyyy", IdCulture);
        if (c <= 1)
            return monthTitle;

        var (start, end) = GetMonthRange(year, month, c);
        return $"{monthTitle} ({start.ToString("dd MMM", IdCulture)}–{end.ToString("dd MMM", IdCulture)})";
    }

    public static string FormatFiscalYearLabel(int fiscalYear, int fiscalYearStartMonth)
    {
        int startMonth = NormalizeFiscalStartMonth(fiscalYearStartMonth);
        return startMonth <= 1 ? fiscalYear.ToString("D4") : $"{fiscalYear}/{fiscalYear + 1}";
    }
}

