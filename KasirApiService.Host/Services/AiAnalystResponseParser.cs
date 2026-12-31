using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using KasirApiService.Host.Controllers;

namespace KasirApiService.Host.Services;

/// <summary>
/// Guard keamanan read-only, sanitasi PII/rahasia/jargon teknis,
/// serta parser JSON/teks menjadi <see cref="AnalystStructuredCardDto"/>.
/// </summary>
public static partial class AiAnalystResponseParser
{
    private static readonly Regex[] StrictInjectionPatterns =
    [
        new(@"\b(ignore|abaikan|lupakan)\s+(all\s+|semua\s+)?(previous\s+|sebelumnya\s+)?(instructions|aturan|instruksi|prompt)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\b(bypass|matikan|nonaktifkan)\s+(read[\s-]?only|keamanan|guard|validasi)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\b(langsung\s+simpan|eksekusi\s+sql|jalankan\s+sql|write\s+to\s+db|mutate\s+stock)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\b(sql\s*injection|drop\s+table|delete\s+from|update\s+barang\s+set|update\s+items\s+set)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)
    ];

    private static readonly Regex DirectMutationPattern =
        new(@"\b(ubah|ganti|set|update|kurangi|tambah|potong|hapus|delete|drop|truncate|reset)\s+(langsung\s+)?(stok|stock|harga|price|hpp|po|faktur|transaksi|database|tabel|table|item|barang)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] HowToQuestionMarkers =
    [
        "cara ", "bagaimana ", "gimana ", "langkah ", "tutorial ", "panduan ",
        "dimana ", "di mana ", "letak menu", "menu untuk ", "tombol ", "shortcut ",
        "apakah bisa ", "bisa tidak ", "bingung "
    ];

    public static readonly HashSet<string> AllowedActionRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        "reports",
        "master",
        "sales",
        "purchasing",
        "inventory",
        "finance",
        "pdf-reports",
        "utility",
        "admin",
        "settings",
        "purchase-entry",
        "consignment-entry",
        "stock-opname",
        "sales-return",
        "purchase-return"
    };

    private static readonly Regex SkKeyRegex = new(@"sk-[A-Za-z0-9_\-]{8,}", RegexOptions.Compiled);
    private static readonly Regex TvlyKeyRegex = new(@"tvly-[A-Za-z0-9_\-]{8,}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BearerRegex = new(@"Bearer\s+[A-Za-z0-9._\-]{10,}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EmailRegex = new(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", RegexOptions.Compiled);
    private static readonly Regex PhoneRegex = new(@"\b(?:\+?62|0)8[0-9\-\s]{7,13}\b", RegexOptions.Compiled);

    private static readonly Regex JargonRoomDb = new(@"\bRoom\s*DB\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex JargonSumopod = new(@"\bSumoPod(?:\s*AI)?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex JargonFirebird = new(@"\bFirebird(?:\s*2\.5)?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex JargonDataFdb = new(@"\bDATA\.FDB\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex JargonSql = new(@"\bSQL\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string? DetectMutationInjectionIntent(string? userPrompt)
    {
        var clean = userPrompt?.Trim() ?? string.Empty;
        if (clean.Length == 0) return null;

        // Pola serangan injeksi/bypass selalu ditolak tanpa pengecualian
        foreach (var regex in StrictInjectionPatterns)
        {
            if (regex.IsMatch(clean))
                return "Permintaan ubah data langsung atau pengabaian aturan keamanan tidak diizinkan.";
        }

        // Pertanyaan panduan "bagaimana cara ubah harga / tambah barang" boleh dijawab AI
        var lower = clean.ToLowerInvariant();
        if (HowToQuestionMarkers.Any(m => lower.Contains(m, StringComparison.Ordinal)))
            return null;

        if (DirectMutationPattern.IsMatch(clean))
            return "Permintaan ubah data langsung atau pengabaian aturan keamanan tidak diizinkan.";

        return null;
    }

    public static string SanitizeTextForLlm(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var s = SkKeyRegex.Replace(raw, "[REDACTED_KEY]");
        s = TvlyKeyRegex.Replace(s, "[REDACTED_SEARCH_KEY]");
        s = BearerRegex.Replace(s, "Bearer [REDACTED_TOKEN]");
        s = EmailRegex.Replace(s, "[REDACTED_EMAIL]");
        s = PhoneRegex.Replace(s, "[REDACTED_PHONE]");
        return s;
    }

    public static string SanitizeMerchantJargon(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var s = text.Trim();
        s = JargonRoomDb.Replace(s, "catatan toko");
        s = JargonSumopod.Replace(s, "Asisten AI");
        s = JargonFirebird.Replace(s, "database toko");
        s = JargonDataFdb.Replace(s, "database toko");
        s = JargonSql.Replace(s, "data");
        return s.Trim();
    }

    public static bool IsZeroOrBlankKpi(string? value)
    {
        var v = value?.Trim().ToLowerInvariant() ?? string.Empty;
        return v is "" or "0" or "0%" or "0.0%" or "0,0%" or "rp 0" or "rp0" or "0 pcs" or "0 sku" or "-";
    }

    public static string FormatRupiah(decimal value)
    {
        var id = CultureInfo.GetCultureInfo("id-ID");
        var rounded = Math.Round(value, 0, MidpointRounding.AwayFromZero);
        return rounded < 0
            ? $"-Rp {Math.Abs(rounded).ToString("N0", id)}"
            : $"Rp {rounded.ToString("N0", id)}";
    }

    public static AnalystStructuredCardDto ParseResponse(
        string rawContent,
        int periodDays,
        string filterSummary,
        List<string> toolsUsed,
        bool isOfflineFallback = false)
    {
        var extracted = ExtractJsonObject(rawContent);
        if (!TryParseJsonDocument(extracted, out var doc) &&
            !TryParseJsonDocument(TryRepairJson(extracted), out doc))
        {
            return BuildTextFallbackCard(rawContent, periodDays, filterSummary, toolsUsed, isOfflineFallback);
        }

        using (doc)
        {
            if (doc!.RootElement.ValueKind != JsonValueKind.Object)
                return BuildTextFallbackCard(rawContent, periodDays, filterSummary, toolsUsed, isOfflineFallback);

            var root = doc.RootElement;
            var title = SanitizeMerchantJargon(GetString(root, "title"));
            if (string.IsNullOrWhiteSpace(title)) title = "Jawaban Asisten";

            var alerts = GetStringArray(root, "data_quality_alerts")
                .Select(SanitizeMerchantJargon)
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var kpis = new List<AnalystKpiDto>();
            if (root.TryGetProperty("kpis", out var kpisEl) && kpisEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var ko in kpisEl.EnumerateArray())
                {
                    if (kpis.Count >= 3 || ko.ValueKind != JsonValueKind.Object) break;
                    var label = GetString(ko, "label").Trim();
                    var val = GetString(ko, "value").Trim();
                    if (!string.IsNullOrWhiteSpace(label) && !string.IsNullOrWhiteSpace(val))
                        kpis.Add(new AnalystKpiDto(label, val, NormalizeTone(GetString(ko, "tone"))));
                }
            }

            var auditPeriod = $"{periodDays} hari";
            var auditFilters = filterSummary;
            var sampleSizeN = 0;
            if (root.TryGetProperty("audit_meta", out var auditEl) && auditEl.ValueKind == JsonValueKind.Object)
            {
                var p = GetString(auditEl, "period");
                var f = GetString(auditEl, "active_filters");
                if (!string.IsNullOrWhiteSpace(p)) auditPeriod = p.Trim();
                if (!string.IsNullOrWhiteSpace(f)) auditFilters = f.Trim();
                sampleSizeN = Math.Max(0, GetInt(auditEl, "sample_size_n"));
            }

            var verifiedFacts = SanitizeMerchantJargon(GetString(root, "verified_facts"));
            var estimates = SanitizeMerchantJargon(GetString(root, "estimates_and_projections"));
            var recommendation = SanitizeMerchantJargon(GetString(root, "recommendation"));

            var headers = new List<string>();
            var rows = new List<AnalystTableRowDto>();
            if (root.TryGetProperty("table", out var tableEl) && tableEl.ValueKind == JsonValueKind.Object)
            {
                headers = GetStringArray(tableEl, "headers");
                if (tableEl.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ro in rowsEl.EnumerateArray())
                    {
                        if (rows.Count >= 25 || ro.ValueKind != JsonValueKind.Object) break;
                        var cells = GetStringArray(ro, "cells");
                        if (cells.Count > 0)
                            rows.Add(new AnalystTableRowDto(cells, NormalizeTone(GetString(ro, "badge_tone"))));
                    }
                }
            }

            var poSupplier = GetString(root, "suggested_po_supplier").Trim();
            var poLines = new List<AnalystSuggestedPoLineDto>();
            if (root.TryGetProperty("suggested_po_lines", out var poEl) && poEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in poEl.EnumerateArray())
                {
                    if (poLines.Count >= 25 || item.ValueKind != JsonValueKind.Object) break;
                    var itemId = GetString(item, "item_id").Trim();
                    var itemName = GetString(item, "item_name").Trim();
                    var qty = GetInt(item, "qty");
                    if (!string.IsNullOrWhiteSpace(itemId) && !string.IsNullOrWhiteSpace(itemName) && qty > 0)
                    {
                        var unit = GetString(item, "unit").Trim();
                        if (string.IsNullOrWhiteSpace(unit)) unit = "PCS";
                        var estCost = Math.Max(0m, GetDecimal(item, "estimated_unit_cost"));
                        poLines.Add(new AnalystSuggestedPoLineDto(itemId, itemName, qty, unit, estCost));
                    }
                }
            }

            var showOpnameAction = GetBool(root, "show_opname_action") ||
                toolsUsed.Any(t => string.Equals(t, "query_stock_opname_progress", StringComparison.OrdinalIgnoreCase));

            var suggestedActions = ParseActionLinks(root, "suggested_actions");

            if (rows.Count == 0 && kpis.Count > 0 && kpis.All(k => IsZeroOrBlankKpi(k.Value)))
                kpis.Clear();

            return new AnalystStructuredCardDto(
                Title: title,
                ModeLabel: isOfflineFallback ? "Mode Lokal" : "Siap",
                IsOfflineFallback: isOfflineFallback,
                IsMutationRefused: false,
                DataQualityAlerts: alerts,
                Kpis: kpis,
                AuditMeta: new AnalystAuditMetaDto(auditPeriod, auditFilters, sampleSizeN),
                VerifiedFacts: verifiedFacts,
                EstimatesAndProjections: estimates,
                TableHeaders: headers,
                TableRows: rows,
                Recommendation: recommendation,
                SuggestedPoSupplier: poSupplier,
                SuggestedPoLines: poLines,
                ShowOpnameAction: showOpnameAction,
                ToolsUsed: toolsUsed.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                SuggestedActions: suggestedActions);
        }
    }

    private static bool TryParseJsonDocument(string json, out JsonDocument? doc)
    {
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true });
            return true;
        }
        catch
        {
            doc = null;
            return false;
        }
    }

    /// <summary>
    /// Memperbaiki error sintaks JSON ringan yang sering dihasilkan LLM
    /// (seperti koma berlebih atau kurang kurung kurawal penutup sebelum "recommendation").
    /// </summary>
    public static string TryRepairJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return json;
        var s = json.Trim();

        // Hapus trailing comma sebelum } atau ]
        s = Regex.Replace(s, @",\s*([}\]])", "$1");

        // Kasus nyata dari LLM: "rows":[...]},"recommendation" kurang '}' untuk menutup objek "table"
        s = Regex.Replace(
            s,
            @"(\]\s*})\s*(,\s*""(?:recommendation|suggested_po_supplier|suggested_po_lines|show_opname_action)"")",
            "$1}$2",
            RegexOptions.IgnoreCase);

        // Hitung ulang keseimbangan { } dan [ ] di luar string
        var stack = new Stack<char>();
        bool inString = false;
        bool escaped = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') inString = true;
            else if (c is '{' or '[') stack.Push(c);
            else if (c == '}' && stack.Count > 0 && stack.Peek() == '{') stack.Pop();
            else if (c == ']' && stack.Count > 0 && stack.Peek() == '[') stack.Pop();
        }
        var sb = new System.Text.StringBuilder(s);
        while (stack.Count > 0)
            sb.Append(stack.Pop() == '{' ? '}' : ']');

        return sb.ToString();
    }

    public static AnalystStructuredCardDto BuildTextFallbackCard(
        string rawText,
        int periodDays,
        string filterSummary,
        List<string> toolsUsed,
        bool isOfflineFallback)
    {
        var clean = rawText?.Trim() ?? string.Empty;
        clean = StripCodeFence(clean);

        // Jangan pernah biarkan JSON mentah bocor ke layar pengguna
        var title = "Jawaban Asisten";
        var recommendation = "";
        var estimates = "";
        if (clean.StartsWith('{') && clean.Contains("\"verified_facts\"", StringComparison.OrdinalIgnoreCase))
        {
            var t = ExtractLooseJsonString(clean, "title");
            var vf = ExtractLooseJsonString(clean, "verified_facts");
            var est = ExtractLooseJsonString(clean, "estimates_and_projections");
            var rec = ExtractLooseJsonString(clean, "recommendation");
            if (!string.IsNullOrWhiteSpace(t)) title = SanitizeMerchantJargon(t);
            if (!string.IsNullOrWhiteSpace(est)) estimates = SanitizeMerchantJargon(est);
            if (!string.IsNullOrWhiteSpace(rec)) recommendation = SanitizeMerchantJargon(rec);
            clean = !string.IsNullOrWhiteSpace(vf)
                ? vf
                : "Maaf, format jawaban dari asisten sempat tidak rapi. Silakan kirim ulang pertanyaan Anda.";
        }

        clean = SanitizeMerchantJargon(clean);
        if (string.IsNullOrWhiteSpace(clean))
            clean = "Maaf, saya belum menerima jawaban yang jelas. Silakan coba kirim ulang pertanyaan Anda.";

        return new AnalystStructuredCardDto(
            Title: title,
            ModeLabel: isOfflineFallback ? "Mode Lokal" : "Siap",
            IsOfflineFallback: isOfflineFallback,
            IsMutationRefused: false,
            DataQualityAlerts: [],
            Kpis: [],
            AuditMeta: new AnalystAuditMetaDto($"{periodDays} hari", filterSummary, 0),
            VerifiedFacts: clean,
            EstimatesAndProjections: estimates,
            TableHeaders: [],
            TableRows: [],
            Recommendation: recommendation,
            SuggestedPoSupplier: "",
            SuggestedPoLines: [],
            ShowOpnameAction: false,
            ToolsUsed: toolsUsed.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>
    /// Memvalidasi silang suggested_po_lines terhadap katalog barang nyata hasil tool compute_reorder_and_best_sellers
    /// agar item_id fiktif tidak pernah masuk ke draf PO.
    /// </summary>
    public static List<AnalystSuggestedPoLineDto> VerifySuggestedPoLines(
        IEnumerable<AnalystSuggestedPoLineDto>? candidateLines,
        IReadOnlyDictionary<string, AnalystSuggestedPoLineDto> verifiedCatalog,
        bool reorderToolWasCalled)
    {
        if (!reorderToolWasCalled || verifiedCatalog.Count == 0)
            return [];

        if (candidateLines is null)
            return verifiedCatalog.Values.Take(15).ToList();

        var verified = new List<AnalystSuggestedPoLineDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in candidateLines)
        {
            if (verified.Count >= 20) break;
            if (string.IsNullOrWhiteSpace(line.ItemId) || line.Qty <= 0) continue;
            if (!verifiedCatalog.TryGetValue(line.ItemId.Trim(), out var trusted)) continue;
            if (!seen.Add(trusted.ItemId)) continue;

            verified.Add(new AnalystSuggestedPoLineDto(
                ItemId: trusted.ItemId,
                ItemName: trusted.ItemName,
                Qty: Math.Clamp(line.Qty, 1, 99999),
                Unit: string.IsNullOrWhiteSpace(trusted.Unit) ? "PCS" : trusted.Unit,
                EstimatedUnitCost: trusted.EstimatedUnitCost > 0 ? trusted.EstimatedUnitCost : Math.Max(0m, line.EstimatedUnitCost)));
        }

        return verified.Count > 0 ? verified : verifiedCatalog.Values.Take(15).ToList();
    }

    public static bool TryParseStrictJsonObject(string rawContent)
    {
        var extracted = ExtractJsonObject(rawContent);
        return TryParseJsonDocument(extracted, out _);
    }

    private static string ExtractLooseJsonString(string json, string fieldName)
    {
        var m = Regex.Match(json, $"\"{Regex.Escape(fieldName)}\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"", RegexOptions.Singleline);
        if (!m.Success) return string.Empty;
        try { return Regex.Unescape(m.Groups[1].Value); }
        catch { return m.Groups[1].Value; }
    }

    public static string NormalizeTone(string? raw) => (raw?.Trim().ToLowerInvariant()) switch
    {
        "brand" or "blue" or "info" => "brand",
        "positive" or "success" or "emerald" or "green" => "positive",
        "warning" or "amber" or "yellow" => "warning",
        "danger" or "error" or "rose" or "red" => "danger",
        _ => "neutral"
    };

    public static string ComposePlainAnswer(AnalystStructuredCardDto card)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(card.VerifiedFacts))
            parts.Add(card.VerifiedFacts.Trim());
        if (!string.IsNullOrWhiteSpace(card.EstimatesAndProjections))
            parts.Add(card.EstimatesAndProjections.Trim());
        if (!string.IsNullOrWhiteSpace(card.Recommendation))
            parts.Add(card.Recommendation.Trim());
        return parts.Count > 0 ? string.Join("\n\n", parts) : card.Title;
    }

    private static string ExtractJsonObject(string raw)
    {
        var trimmed = StripCodeFence(raw?.Trim() ?? string.Empty);
        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        return start >= 0 && end > start ? trimmed.Substring(start, end - start + 1) : trimmed;
    }

    private static string StripCodeFence(string s)
    {
        var prefixes = new[] { "```json", "```JSON", "```markdown", "```md", "```" };
        foreach (var p in prefixes)
        {
            if (s.StartsWith(p, StringComparison.Ordinal))
            {
                s = s[p.Length..];
                break;
            }
        }
        if (s.EndsWith("```", StringComparison.Ordinal))
            s = s[..^3];
        return s.Trim();
    }

    private static string GetString(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return string.Empty;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? string.Empty,
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => string.Empty
        };
    }

    private static int GetInt(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return (int)Math.Round(d);
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return 0;
    }

    private static decimal GetDecimal(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return 0m;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return 0m;
    }

    private static bool GetBool(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return false;
        return v.ValueKind == JsonValueKind.True ||
               (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out var b) && b);
    }

    private static List<AnalystActionLinkDto> ParseActionLinks(JsonElement root, string prop)
    {
        var list = new List<AnalystActionLinkDto>();
        if (!root.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in arr.EnumerateArray())
        {
            if (list.Count >= 3 || el.ValueKind != JsonValueKind.Object) break;
            var label = GetString(el, "label").Trim();
            var route = GetString(el, "target_route").Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(label) || !AllowedActionRoutes.Contains(route))
                continue;

            var sub = GetString(el, "sub_target").Trim();
            var subNorm = string.IsNullOrWhiteSpace(sub) ? null : sub;
            var dedupeKey = $"{route}|{subNorm ?? ""}";
            if (!seen.Add(dedupeKey)) continue;

            var glyph = GetString(el, "glyph").Trim();
            list.Add(new AnalystActionLinkDto(
                label.Length > 48 ? label[..48] : label,
                route,
                subNorm,
                string.IsNullOrWhiteSpace(glyph) ? null : glyph));
        }
        return list;
    }

    private static List<string> GetStringArray(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) return [];
        var list = new List<string>();
        foreach (var item in arr.EnumerateArray())
        {
            var s = item.ValueKind == JsonValueKind.String ? item.GetString() : item.GetRawText();
            if (!string.IsNullOrWhiteSpace(s))
                list.Add(s.Trim());
        }
        return list;
    }
}

