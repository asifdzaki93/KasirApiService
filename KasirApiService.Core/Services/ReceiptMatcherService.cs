using System.Text.RegularExpressions;

namespace KasirApiService.Core.Services;

public sealed record MatcherItemEntry(
    string KodeBarang,
    string Barcode1,
    string Barcode2,
    string NamaBarang,
    string Satuan,
    decimal HrgBeli,
    decimal HrgJual);

public sealed record MatcherSupplierEntry(
    string KodePemasok,
    string NamaPemasok);

public sealed record MatcherCandidateResult<T>(
    T Entry,
    int Score,
    string Reason);

public static class ReceiptMatcherService
{
    private static readonly Regex NonAlnumRegex = new(@"[^a-z0-9\s]+", RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex SizeTokenRegex = new(@"\b(\d+(?:\.\d+)?)\s*(kg|g|gr|grm|mg|l|lt|ltr|ml|pcs|pc|bh|box|dus|rcg|pack|pak|btl|sch|sachet|slop|lusin|lsn)\b", RegexOptions.Compiled);

    private static readonly Dictionary<string, string> AbbrevMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["grd"] = "garuda",
        ["bks"] = "bakso",
        ["indm"] = "indomie",
        ["myk"] = "minyak",
        ["krpk"] = "kerupuk",
        ["btl"] = "botol",
        ["sch"] = "sachet",
        ["rcg"] = "renceng",
        ["pak"] = "pack",
        ["gr"] = "g",
        ["grm"] = "g",
        ["ltr"] = "l",
        ["lt"] = "l",
        ["pc"] = "pcs",
        ["lsn"] = "lusin",
        ["pt"] = "",
        ["cv"] = "",
        ["ud"] = "",
        ["tbk"] = "",
        ["toko"] = ""
    };

    public static string Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var s = input.Trim().ToLowerInvariant();
        // Join spaced size tokens e.g. "500 gr" -> "500g", "1 kg" -> "1kg"
        s = SizeTokenRegex.Replace(s, m =>
        {
            var num = m.Groups[1].Value;
            var unit = m.Groups[2].Value switch
            {
                "gr" or "grm" => "g",
                "lt" or "ltr" => "l",
                "pc" => "pcs",
                "pak" => "pack",
                "lsn" => "lusin",
                "sch" => "sachet",
                "btl" => "botol",
                "rcg" => "renceng",
                var u => u
            };
            return $"{num}{unit}";
        });
        s = NonAlnumRegex.Replace(s, " ");
        var tokens = MultiSpaceRegex.Split(s.Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => AbbrevMap.TryGetValue(t, out var rep) ? rep : t)
            .Where(t => !string.IsNullOrWhiteSpace(t));
        return string.Join(' ', tokens);
    }

    public static HashSet<string> ExtractSizeTokens(string normalized)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tok in normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (tok.Length >= 2 && char.IsDigit(tok[0]) && tok.Any(char.IsLetter))
                set.Add(tok);
        }
        return set;
    }

    public static int ScoreName(string rawName, string candidateName)
    {
        var a = Normalize(rawName);
        var b = Normalize(candidateName);
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return 98;

        var toksA = a.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var toksB = b.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);

        int inter = toksA.Intersect(toksB, StringComparer.OrdinalIgnoreCase).Count();
        int union = toksA.Union(toksB, StringComparer.OrdinalIgnoreCase).Count();
        double jaccard = union > 0 ? (double)inter / union : 0.0;

        // Also credit partial prefix match inside tokens (e.g. "crunch" vs "crunchy")
        double softHit = 0.0;
        foreach (var ta in toksA)
        {
            if (toksB.Contains(ta)) { softHit += 1.0; continue; }
            if (ta.Length >= 3 && toksB.Any(tb => tb.StartsWith(ta, StringComparison.OrdinalIgnoreCase) || ta.StartsWith(tb, StringComparison.OrdinalIgnoreCase)))
                softHit += 0.7;
        }
        double coverageA = toksA.Count > 0 ? softHit / toksA.Count : 0.0;
        double tokenScore = (jaccard * 0.55) + (coverageA * 0.45);

        int dist = LevenshteinDistance(a, b);
        int maxLen = Math.Max(a.Length, b.Length);
        double charSim = maxLen > 0 ? 1.0 - ((double)dist / maxLen) : 0.0;

        double combined = ((tokenScore * 0.65) + (charSim * 0.35)) * 100.0;

        // Substring bonus when one normalized name contains the other
        if (b.Contains(a, StringComparison.OrdinalIgnoreCase) || a.Contains(b, StringComparison.OrdinalIgnoreCase))
            combined = Math.Max(combined, 78.0);

        // Size mismatch penalty (e.g. "500g" vs "1kg")
        var sizesA = ExtractSizeTokens(a);
        var sizesB = ExtractSizeTokens(b);
        if (sizesA.Count > 0 && sizesB.Count > 0 && !sizesA.Overlaps(sizesB))
            combined -= 22.0;
        else if (sizesA.Count > 0 && sizesB.Count > 0 && sizesA.Overlaps(sizesB))
            combined += 6.0;

        return Math.Clamp((int)Math.Round(combined), 0, 97);
    }

    public static List<MatcherCandidateResult<MatcherItemEntry>> FindTopItemCandidates(
        string? rawName,
        string? barcode,
        IReadOnlyList<MatcherItemEntry> catalog,
        int topN = 5)
    {
        var bc = (barcode ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(bc))
        {
            var exact = catalog.FirstOrDefault(c =>
                string.Equals(c.Barcode1, bc, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.Barcode2, bc, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.KodeBarang, bc, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return [new MatcherCandidateResult<MatcherItemEntry>(exact, 100, "barcode")];
        }

        if (string.IsNullOrWhiteSpace(rawName)) return [];

        return catalog
            .Select(c => new MatcherCandidateResult<MatcherItemEntry>(c, ScoreName(rawName, c.NamaBarang), "fuzzy"))
            .Where(x => x.Score >= 25)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Entry.NamaBarang, StringComparer.OrdinalIgnoreCase)
            .Take(topN)
            .ToList();
    }

    public static List<MatcherCandidateResult<MatcherSupplierEntry>> FindTopSupplierCandidates(
        string? rawSupplier,
        IReadOnlyList<MatcherSupplierEntry> suppliers,
        int topN = 5)
    {
        if (string.IsNullOrWhiteSpace(rawSupplier)) return [];
        return suppliers
            .Select(s => new MatcherCandidateResult<MatcherSupplierEntry>(s, ScoreName(rawSupplier, s.NamaPemasok), "fuzzy"))
            .Where(x => x.Score >= 30)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Entry.NamaPemasok, StringComparer.OrdinalIgnoreCase)
            .Take(topN)
            .ToList();
    }

    public static string ClassifyMatch(int score, bool isBarcodeExact = false)
    {
        if (isBarcodeExact || score >= 88) return "auto";
        if (score >= 35) return "review";
        return "new";
    }

    private static int LevenshteinDistance(string s, string t)
    {
        if (s.Length == 0) return t.Length;
        if (t.Length == 0) return s.Length;
        var prev = new int[t.Length + 1];
        var curr = new int[t.Length + 1];
        for (int j = 0; j <= t.Length; j++) prev[j] = j;
        for (int i = 1; i <= s.Length; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= t.Length; j++)
            {
                int cost = s[i - 1] == t[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[t.Length];
    }
}

