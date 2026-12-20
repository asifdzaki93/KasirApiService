using System.Text;

namespace KasirApiService.Core.Services;

/// <summary>
/// Generator barcode Code 128B vector SVG murni C# (ISO/IEC 15417) tanpa dependency NuGet tambahan.
/// Menyertakan quiet zone 10 modul di kiri dan kanan agar terbaca 1x tembak oleh scanner retail.
/// </summary>
public static class Code128SvgGenerator
{
    // Lebar bar/space per symbol Code 128 (0..106), dijumlah = 11 modul (stop = 13 modul)
    private static readonly string[] Patterns =
    [
        "212222","222122","222221","121223","121322","131222","122213","122312","132212","221213",
        "221312","231212","112232","122132","122231","113222","123122","123221","223211","221132",
        "221231","213212","223112","312131","311222","321122","321221","312212","322112","322211",
        "212123","212321","232121","111323","131123","131321","112313","132113","132311","211313",
        "231113","231311","112133","112331","132131","113123","113321","133121","313121","211331",
        "231131","213113","213311","213131","311123","311321","331121","312113","312311","332111",
        "314111","221411","431111","111224","111422","121124","121421","141122","141221","112214",
        "112412","122114","122411","142112","142211","241211","221114","413111","241112","134111",
        "111242","121142","121241","114212","124112","124211","411212","421112","421211","212141",
        "214121","412121","111143","111341","131141","114113","114311","411113","411311","113141",
        "114131","311141","411131","211412","211214","211232","2331112"
    ];

    private const int StartCodeB = 104;
    private const int StopCode = 106;
    private const int QuietZoneModules = 10;

    public static string SanitizeForCode128B(string? value, string fallback)
    {
        var candidate = CleanAscii(value);
        if (!string.IsNullOrEmpty(candidate)) return candidate;

        var fb = CleanAscii(fallback);
        return string.IsNullOrEmpty(fb) ? "0" : fb;
    }

    private static string CleanAscii(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.Trim())
        {
            if (ch >= 32 && ch <= 126) sb.Append(ch);
        }
        return sb.ToString();
    }

    public static string GenerateSvg(string? value, string fallback = "0", int height = 40)
    {
        var text = SanitizeForCode128B(value, fallback);
        var codes = new List<int>(text.Length + 3) { StartCodeB };

        int checksum = StartCodeB;
        for (int i = 0; i < text.Length; i++)
        {
            int code = text[i] - 32;
            codes.Add(code);
            checksum += code * (i + 1);
        }

        codes.Add(checksum % 103);
        codes.Add(StopCode);

        int totalModules = QuietZoneModules * 2;
        foreach (var c in codes)
        {
            var pat = Patterns[c];
            for (int i = 0; i < pat.Length; i++)
                totalModules += pat[i] - '0';
        }

        var svg = new StringBuilder(2048);
        svg.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {totalModules} {height}\" preserveAspectRatio=\"none\">");
        svg.Append($"<rect x=\"0\" y=\"0\" width=\"{totalModules}\" height=\"{height}\" fill=\"#FFFFFF\"/>");

        int x = QuietZoneModules;
        foreach (var c in codes)
        {
            var pat = Patterns[c];
            bool isBar = true;
            for (int i = 0; i < pat.Length; i++)
            {
                int w = pat[i] - '0';
                if (isBar)
                    svg.Append($"<rect x=\"{x}\" y=\"0\" width=\"{w}\" height=\"{height}\" fill=\"#000000\"/>");
                x += w;
                isBar = !isBar;
            }
        }

        svg.Append("</svg>");
        return svg.ToString();
    }
}

