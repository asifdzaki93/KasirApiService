using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace KasirApiService.Core.Reports;

public static class DocumentPaperHelper
{
    public static (PageSize Size, bool Compact, string Label) Resolve(string? paper) =>
        (paper ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "a5" => (PageSizes.A5, true, "A5"),
            "half-letter" or "halfletter" or "1/2 letter" => (new PageSize(215.9f, 139.7f, Unit.Millimetre), true, "1/2 Letter"),
            "quarter-letter" or "quarterletter" or "1/4 letter" => (new PageSize(107.9f, 139.7f, Unit.Millimetre), true, "1/4 Letter"),
            _ => (PageSizes.A4, false, "A4")
        };

    public static string ToTerbilang(decimal value)
    {
        long n = (long)Math.Round(Math.Abs(value));
        if (n == 0) return "Nol Rupiah";
        string text = TerbilangCore(n).Trim();
        return $"{char.ToUpperInvariant(text[0])}{text[1..]} Rupiah";
    }

    private static string TerbilangCore(long n)
    {
        string[] satuan = ["", "satu", "dua", "tiga", "empat", "lima", "enam", "tujuh", "delapan", "sembilan", "sepuluh", "sebelas"];
        return n switch
        {
            < 12 => satuan[n],
            < 20 => $"{TerbilangCore(n - 10)} belas",
            < 100 => $"{TerbilangCore(n / 10)} puluh {TerbilangCore(n % 10)}".Trim(),
            < 200 => $"seratus {TerbilangCore(n - 100)}".Trim(),
            < 1000 => $"{TerbilangCore(n / 100)} ratus {TerbilangCore(n % 100)}".Trim(),
            < 2000 => $"seribu {TerbilangCore(n - 1000)}".Trim(),
            < 1_000_000 => $"{TerbilangCore(n / 1000)} ribu {TerbilangCore(n % 1000)}".Trim(),
            < 1_000_000_000 => $"{TerbilangCore(n / 1_000_000)} juta {TerbilangCore(n % 1_000_000)}".Trim(),
            < 1_000_000_000_000 => $"{TerbilangCore(n / 1_000_000_000)} milyar {TerbilangCore(n % 1_000_000_000)}".Trim(),
            _ => $"{TerbilangCore(n / 1_000_000_000_000)} triliun {TerbilangCore(n % 1_000_000_000_000)}".Trim()
        };
    }
}

