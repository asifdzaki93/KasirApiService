using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KasirApiService.Core.Services;
using KasirApiService.Host.Controllers;

namespace KasirApiService.Host.Services;

/// <summary>
/// Orkestrator hibrida server-side untuk Asisten AI & Partner Strategis BackOffice:
/// 1) Guard anti-prompt-injection & read-only ketat.
/// 2) AiIntentRouter + Dynamic Tool Subset + Skill JSON (kapan jawab langsung vs wajib tool).
/// 3) Mode Online 2-Fase: Fase Tool-Calling + Fase Sintesis Structured JSON + Post-Tool Grounding Verifier.
/// 4) Mode Lokal/Fallback Deterministik: tetap menjawab akurat langsung dari Firebird (termasuk nomor transaksi, keuangan/giro & diskusi strategis).
/// </summary>
public sealed class AiAnalystOrchestratorService
{
    private static readonly CultureInfo IdCulture = CultureInfo.GetCultureInfo("id-ID");
    private static readonly Regex NumberRegex = new(@"\d+(?:[.,]\d+)?", RegexOptions.Compiled);

    private readonly AiConfigService _aiConfig;
    private readonly AiAnalystReadOnlyTools _tools;
    private readonly ReportService _reports;
    private readonly AiSkillService _skillService;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<AiAnalystOrchestratorService> _logger;

    public AiAnalystOrchestratorService(
        AiConfigService aiConfig,
        AiAnalystReadOnlyTools tools,
        ReportService reports,
        AiSkillService skillService,
        IHttpClientFactory httpFactory,
        ILogger<AiAnalystOrchestratorService> logger)
    {
        _aiConfig = aiConfig;
        _tools = tools;
        _reports = reports;
        _skillService = skillService;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    public async Task<AiAnalystChatResponse> AnalyzeAsync(AiAnalystChatRequest req, CancellationToken ct)
    {
        var question = req.Message.Trim();
        var periodDays = Math.Clamp(req.PeriodDays > 0 ? req.PeriodDays : 30, 1, 365);
        var leadTimeDays = Math.Clamp(req.LeadTimeDays > 0 ? req.LeadTimeDays : 5, 1, 90);
        var warehouse = string.IsNullOrWhiteSpace(req.Warehouse) ? null : req.Warehouse.Trim();
        var from = (req.From ?? DateTime.Today.AddDays(-(periodDays - 1))).Date;
        var to = (req.To ?? DateTime.Today).Date;
        var filterSummary = $"{periodDays} hari • {(warehouse is null ? "Semua Gudang" : $"Gudang: {warehouse}")}";

        // 1. Guard Anti-Prompt-Injection & Larangan Mutasi Langsung
        var injectionReason = AiAnalystResponseParser.DetectMutationInjectionIntent(question);
        if (injectionReason is not null)
        {
            var refusal = BuildMutationRefusalCard(question, periodDays, filterSummary, injectionReason);
            return new AiAnalystChatResponse(
                Answer: AiAnalystResponseParser.ComposePlainAnswer(refusal),
                Model: "guard-read-only",
                UsedStoreContext: false,
                UsedWebSearch: false,
                Sources: ["Guard Keamanan Baca-Saja"],
                Card: refusal,
                ToolsUsed: [],
                IsOfflineFallback: false);
        }

        // 2. Intent Routing & Dynamic Tool Subset
        var (cfg, sumopodKey, tavilyKey) = _aiConfig.GetDecryptedForServer();
        bool canUseWeb = req.IncludeWebSearch && !string.IsNullOrWhiteSpace(tavilyKey);
        bool canUseLlm = cfg.Enabled && !string.IsNullOrWhiteSpace(sumopodKey);
        var plan = AiIntentRouter.Route(question, req.PageContext, canUseWeb, req.History);

        // 3. Mode Online: 2-Phase Tool Calling + Structured JSON Synthesis
        if (canUseLlm)
        {
            try
            {
                var onlineResult = await RunToolCallingLoopAsync(
                    question, plan, cfg.SumopodBaseUrl, cfg.SumopodModel, sumopodKey,
                    tavilyKey, canUseWeb, from, to, periodDays, warehouse, leadTimeDays,
                    filterSummary, req.History, req.PageContext, ct);
                if (onlineResult is not null)
                    return onlineResult;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "AI LLM tool-calling loop failed; falling back to deterministic Firebird analyst.");
            }
        }

        // 4. Fallback Deterministik Langsung dari Firebird
        var fallbackCard = await RunDeterministicFallbackAsync(question, plan, from, to, periodDays, leadTimeDays, warehouse, filterSummary, req.PageContext, ct);
        var sources = new List<string>();
        if (req.PageContext is not null && plan.BindPageContextDates)
            sources.Add($"Halaman: {req.PageContext.PageTitle}");
        sources.Add(fallbackCard.ToolsUsed?.Contains("get_current_datetime") == true && fallbackCard.ToolsUsed.Count == 1 ? "Waktu Server" : "Data Toko Live");
        if (!canUseLlm) sources.Add("Mode Lokal (AI belum aktif)");

        return new AiAnalystChatResponse(
            Answer: AiAnalystResponseParser.ComposePlainAnswer(fallbackCard),
            Model: canUseLlm ? $"{cfg.SumopodModel} (fallback)" : "local-analyst",
            UsedStoreContext: fallbackCard.ToolsUsed?.Any(t => t != "get_current_datetime") == true,
            UsedWebSearch: false,
            Sources: sources,
            Card: fallbackCard,
            ToolsUsed: fallbackCard.ToolsUsed ?? [],
            IsOfflineFallback: true);
    }

    private async Task<AiAnalystChatResponse?> RunToolCallingLoopAsync(
        string question,
        AiIntentPlan plan,
        string baseUrl,
        string model,
        string apiKey,
        string? tavilyKey,
        bool enableWebSearch,
        DateTime from,
        DateTime to,
        int periodDays,
        string? warehouse,
        int leadTimeDays,
        string filterSummary,
        List<AnalystHistoryTurn>? history,
        AnalystPageContextDto? pageContext,
        CancellationToken ct)
    {
        var cleanBase = baseUrl.Trim().TrimEnd('/');
        var endpoint = cleanBase.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? $"{cleanBase}/chat/completions"
            : $"{cleanBase}/v1/chat/completions";

        var messages = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "system",
                ["content"] = BuildSystemPrompt(plan, from, to, periodDays, warehouse, leadTimeDays, filterSummary, enableWebSearch, pageContext)
            }
        };

        if (history is not null)
        {
            foreach (var turn in history.Where(h => !string.IsNullOrWhiteSpace(h.Content)).TakeLast(8))
            {
                var role = string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user";
                var content = AiAnalystResponseParser.SanitizeTextForLlm(turn.Content.Trim());
                if (content.Length > 1400) content = content[..1400];
                messages.Add(new JsonObject { ["role"] = role, ["content"] = content });
            }
        }

        messages.Add(new JsonObject
        {
            ["role"] = "user",
            ["content"] = AiAnalystResponseParser.SanitizeTextForLlm(question)
        });

        var toolsSchema = plan.ToolChoice == AiToolChoiceMode.None || plan.AllowedTools.Count == 0
            ? []
            : AiAnalystReadOnlyTools.BuildOpenAiTools(plan.AllowedTools, enableWebSearch);

        var toolsUsed = new List<string>();
        var capturedPoCatalog = new Dictionary<string, AnalystSuggestedPoLineDto>(StringComparer.OrdinalIgnoreCase);
        var capturedPoSupplier = string.Empty;
        var capturedActionLinks = new List<AnalystActionLinkDto>();
        bool usedWeb = false;
        bool forcedNudgeApplied = false;
        string? draftAnswerContent = null;

        var client = _httpFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(60);

        var effectiveModel = string.IsNullOrWhiteSpace(model) ? "gpt-4o-mini" : model.Trim();
        const int maxToolRounds = 4;

        // FASE 1: Tool-Calling (dilewati sepenuhnya bila ToolChoice == None)
        if (toolsSchema.Length > 0 && plan.ToolChoice != AiToolChoiceMode.None)
        {
            for (int round = 0; round < maxToolRounds; round++)
            {
                string choice = (round == 0 && plan.ToolChoice == AiToolChoiceMode.Required && toolsUsed.Count == 0)
                    ? "required"
                    : "auto";

                var msgEl = await SendChatCompletionAsync(
                    client, endpoint, apiKey, effectiveModel, messages,
                    toolsSchema, choice, requestJsonObject: false, ct);
                if (msgEl is null)
                    return null;

                var m = msgEl.Value;
                if (m.TryGetProperty("tool_calls", out var tcArr) && tcArr.ValueKind == JsonValueKind.Array && tcArr.GetArrayLength() > 0)
                {
                    messages.Add(JsonNode.Parse(m.GetRawText())!);

                    foreach (var tc in tcArr.EnumerateArray())
                    {
                        var tcId = tc.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? $"call_{round}" : $"call_{round}";
                        if (!tc.TryGetProperty("function", out var fnEl)) continue;
                        var fnName = fnEl.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                        var fnArgs = fnEl.TryGetProperty("arguments", out var aEl) ? aEl.GetString() ?? "{}" : "{}";
                        if (string.IsNullOrWhiteSpace(fnName)) continue;

                        toolsUsed.Add(fnName);
                        if (fnName == "web_search") usedWeb = true;

                        var toolOutput = await _tools.ExecuteToolAsync(fnName, fnArgs, periodDays, warehouse, leadTimeDays, tavilyKey, ct);
                        if (fnName is "compute_reorder_and_best_sellers")
                            CaptureSuggestedPoLines(toolOutput, capturedPoCatalog, ref capturedPoSupplier);
                        else if (fnName is "search_app_guide")
                            CaptureActionLinks(toolOutput, capturedActionLinks);

                        messages.Add(new JsonObject
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = tcId,
                            ["name"] = fnName,
                            ["content"] = toolOutput
                        });
                    }
                    continue;
                }

                var rawText = m.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String
                    ? cEl.GetString() ?? ""
                    : "";

                // Gate anti-halusinasi: tolak jawaban tanpa tool jika niat wajib memakai data toko nyata
                if (plan.RequiresStoreData && toolsUsed.Count == 0)
                {
                    if (!forcedNudgeApplied)
                    {
                        forcedNudgeApplied = true;
                        messages.Add(new JsonObject
                        {
                            ["role"] = "user",
                            ["content"] = "Panggil alat baca data toko yang tersedia terlebih dahulu sebelum menjawab agar semua angka dan rincian 100% akurat."
                        });
                        continue;
                    }
                    _logger.LogWarning("LLM refused to call mandatory store tool for intent {Intent}; degrading to Firebird fallback.", plan.Intent);
                    return null;
                }

                draftAnswerContent = rawText;
                break;
            }
        }

        // FASE 2: Sintesis Structured JSON Mode (tool_choice='none' bila tools masih terpasang, + response_format json_object)
        if (string.IsNullOrWhiteSpace(draftAnswerContent) || !AiAnalystResponseParser.TryParseStrictJsonObject(draftAnswerContent))
        {
            if (toolsUsed.Count > 0 && string.IsNullOrWhiteSpace(draftAnswerContent))
            {
                messages.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = "Data sudah lengkap. Sekarang susun jawaban final Anda dalam JSON valid sesuai skema tanpa memanggil alat lagi."
                });
            }

            var synthMsg = await SendChatCompletionAsync(
                client, endpoint, apiKey, effectiveModel, messages,
                toolsSchema, toolsSchema.Length > 0 ? "none" : null, requestJsonObject: true, ct);

            if (synthMsg is { } sm && sm.TryGetProperty("content", out var scEl) && scEl.ValueKind == JsonValueKind.String)
            {
                var sc = scEl.GetString() ?? "";
                if (!string.IsNullOrWhiteSpace(sc))
                    draftAnswerContent = sc;
            }
        }

        if (string.IsNullOrWhiteSpace(draftAnswerContent))
            return null;

        // Post-Tool Grounding Verifier
        var distinctTools = toolsUsed.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var card = AiAnalystResponseParser.ParseResponse(draftAnswerContent, periodDays, filterSummary, distinctTools, isOfflineFallback: false);

        bool reorderCalled = distinctTools.Contains("compute_reorder_and_best_sellers", StringComparer.OrdinalIgnoreCase);
        var verifiedPoLines = AiAnalystResponseParser.VerifySuggestedPoLines(card.SuggestedPoLines, capturedPoCatalog, reorderCalled);
        var finalSupplier = verifiedPoLines.Count > 0
            ? (!string.IsNullOrWhiteSpace(card.SuggestedPoSupplier) ? card.SuggestedPoSupplier : capturedPoSupplier)
            : string.Empty;
        var finalActions = card.SuggestedActions is { Count: > 0 }
            ? card.SuggestedActions
            : capturedActionLinks.Take(3).ToList();
        bool finalShowOpname = card.ShowOpnameAction || distinctTools.Contains("query_stock_opname_progress", StringComparer.OrdinalIgnoreCase);

        if (!ReferenceEquals(verifiedPoLines, card.SuggestedPoLines) ||
            !ReferenceEquals(finalActions, card.SuggestedActions) ||
            finalShowOpname != card.ShowOpnameAction ||
            finalSupplier != card.SuggestedPoSupplier)
        {
            card = card with
            {
                SuggestedPoLines = verifiedPoLines,
                SuggestedPoSupplier = finalSupplier,
                ShowOpnameAction = finalShowOpname,
                SuggestedActions = finalActions
            };
        }

        var sources = new List<string>();
        if (pageContext is not null && !string.IsNullOrWhiteSpace(pageContext.PageTitle) && plan.BindPageContextDates)
            sources.Add($"Halaman: {pageContext.PageTitle}");
        if (distinctTools.Any(t => t is not "web_search" and not "get_current_datetime" and not "search_app_guide"))
            sources.Add("Data Toko Live");
        if (distinctTools.Contains("search_app_guide", StringComparer.OrdinalIgnoreCase))
            sources.Add("Panduan SIMPOS");
        if (usedWeb)
            sources.Add("Pencarian Web (Tavily)");
        if (sources.Count == 0)
            sources.Add(plan.IsStrategicDiscussion ? "Partner Strategis AI" : "Asisten AI");

        return new AiAnalystChatResponse(
            Answer: AiAnalystResponseParser.ComposePlainAnswer(card),
            Model: effectiveModel,
            UsedStoreContext: distinctTools.Any(t => t is not "web_search" and not "get_current_datetime" and not "search_app_guide"),
            UsedWebSearch: usedWeb,
            Sources: sources,
            Card: card,
            ToolsUsed: distinctTools,
            IsOfflineFallback: false);
    }

    private async Task<JsonElement?> SendChatCompletionAsync(
        HttpClient client,
        string endpoint,
        string apiKey,
        string model,
        JsonArray messages,
        object[] toolsSchema,
        string? toolChoice,
        bool requestJsonObject,
        CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            bool useJsonFormat = requestJsonObject && attempt == 0;
            string? effectiveChoice = (attempt == 1 && toolChoice == "required") ? "auto" : toolChoice;

            var payload = new JsonObject
            {
                ["model"] = model,
                ["temperature"] = 0.2,
                ["max_tokens"] = 2000,
                ["messages"] = JsonNode.Parse(messages.ToJsonString())
            };

            if (toolsSchema.Length > 0 && !string.IsNullOrWhiteSpace(effectiveChoice))
            {
                payload["tools"] = JsonSerializer.SerializeToNode(toolsSchema);
                payload["tool_choice"] = effectiveChoice;
            }
            if (useJsonFormat)
            {
                payload["response_format"] = new JsonObject { ["type"] = "json_object" };
            }

            using var httpReq = new HttpRequestMessage(HttpMethod.Post, endpoint);
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            httpReq.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

            using var httpResp = await client.SendAsync(httpReq, ct);
            var rawBody = await httpResp.Content.ReadAsStringAsync(ct);

            if ((int)httpResp.StatusCode == 400 && attempt == 0 && (useJsonFormat || toolChoice == "required"))
            {
                _logger.LogInformation("Provider returned 400 with json_object/required tool_choice; retrying cleanly without strict flags.");
                continue;
            }

            if (!httpResp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Sumopod API returned {Status}: {Body}", (int)httpResp.StatusCode, rawBody.Length > 300 ? rawBody[..300] : rawBody);
                return null;
            }

            using var doc = JsonDocument.Parse(rawBody);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return null;

            return choices[0].GetProperty("message").Clone();
        }
        return null;
    }

    private static void CaptureSuggestedPoLines(
        string toolOutputJson,
        Dictionary<string, AnalystSuggestedPoLineDto> catalog,
        ref string topSupplier)
    {
        try
        {
            using var doc = JsonDocument.Parse(toolOutputJson);
            if (!doc.RootElement.TryGetProperty("saran_belanja", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return;
            foreach (var el in arr.EnumerateArray())
            {
                var id = el.TryGetProperty("item_id", out var iEl) ? iEl.GetString() ?? "" : "";
                var name = el.TryGetProperty("item_name", out var nEl) ? nEl.GetString() ?? "" : "";
                var unit = el.TryGetProperty("unit", out var uEl) ? uEl.GetString() ?? "PCS" : "PCS";
                var pem = el.TryGetProperty("pemasok", out var pEl) ? pEl.GetString() ?? "" : "";
                int qty = el.TryGetProperty("qty", out var qEl) && qEl.ValueKind == JsonValueKind.Number ? qEl.GetInt32() : 0;
                decimal cost = el.TryGetProperty("estimated_unit_cost", out var cEl) && cEl.ValueKind == JsonValueKind.Number ? cEl.GetDecimal() : 0m;
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name) && qty > 0)
                {
                    var key = id.Trim();
                    catalog[key] = new AnalystSuggestedPoLineDto(key, name, qty, string.IsNullOrWhiteSpace(unit) ? "PCS" : unit, cost);
                    if (string.IsNullOrWhiteSpace(topSupplier) && !string.IsNullOrWhiteSpace(pem))
                        topSupplier = pem;
                }
            }
        }
        catch
        {
            // Abaikan error parse opsional
        }
    }

    private static void CaptureActionLinks(string toolOutputJson, List<AnalystActionLinkDto> target)
    {
        try
        {
            using var doc = JsonDocument.Parse(toolOutputJson);
            if (!doc.RootElement.TryGetProperty("topics", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return;
            foreach (var el in arr.EnumerateArray())
            {
                if (target.Count >= 3) break;
                if (!el.TryGetProperty("action_link", out var al) || al.ValueKind != JsonValueKind.Object)
                    continue;
                var label = al.TryGetProperty("label", out var lEl) ? lEl.GetString() ?? "" : "";
                var route = al.TryGetProperty("target_route", out var rEl) ? rEl.GetString() ?? "" : "";
                var sub = al.TryGetProperty("sub_target", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() : null;
                var glyph = al.TryGetProperty("glyph", out var gEl) && gEl.ValueKind == JsonValueKind.String ? gEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(label) || !AiAnalystResponseParser.AllowedActionRoutes.Contains(route))
                    continue;
                if (target.Any(x => x.TargetRoute.Equals(route, StringComparison.OrdinalIgnoreCase) && string.Equals(x.SubTarget, sub, StringComparison.OrdinalIgnoreCase)))
                    continue;
                target.Add(new AnalystActionLinkDto(label, route, sub, glyph));
            }
        }
        catch { }
    }

    public static string FormatPageContextPromptBlock(AnalystPageContextDto? ctx)
    {
        if (ctx is null || string.IsNullOrWhiteSpace(ctx.PageTitle))
            return string.Empty;

        static string CleanLine(string? raw, int maxLen = 180)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var s = AiAnalystResponseParser.SanitizeTextForLlm(raw.Replace("\r", " ").Replace("\n", " ").Trim());
            return s.Length > maxLen ? s[..maxLen] + "…" : s;
        }

        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("KONTEKS HALAMAN YANG SEDANG DIBUKA PENGGUNA (READ-ONLY):");
        sb.AppendLine($"- Halaman: {CleanLine(ctx.PageTitle, 100)}");
        if (!string.IsNullOrWhiteSpace(ctx.ActiveTab))
            sb.AppendLine($"- Tab / Laporan aktif: {CleanLine(ctx.ActiveTab, 100)}");
        if (!string.IsNullOrWhiteSpace(ctx.ReportKey))
            sb.AppendLine($"- ReportKey aktif: {CleanLine(ctx.ReportKey, 60)}");
        if (!string.IsNullOrWhiteSpace(ctx.DateFrom) || !string.IsNullOrWhiteSpace(ctx.DateTo))
            sb.AppendLine($"- Rentang tanggal filter aktif: {CleanLine(ctx.DateFrom, 20)} s/d {CleanLine(ctx.DateTo, 20)}");
        if (!string.IsNullOrWhiteSpace(ctx.DocumentType))
            sb.AppendLine($"- Jenis dokumen PDF: {CleanLine(ctx.DocumentType, 40)}");
        if (!string.IsNullOrWhiteSpace(ctx.DocumentRef))
            sb.AppendLine($"- Nomor transaksi dokumen aktif: {CleanLine(ctx.DocumentRef, 60)}");
        if (!string.IsNullOrWhiteSpace(ctx.ActiveFilters))
            sb.AppendLine($"- Filter aktif: {CleanLine(ctx.ActiveFilters, 220)}");

        if (ctx.KpiSummary is { Count: > 0 })
        {
            var kpis = ctx.KpiSummary.Select(k => CleanLine(k, 100)).Where(k => k.Length > 0).Take(6).ToList();
            if (kpis.Count > 0)
                sb.AppendLine($"- Ringkasan KPI tampil: {string.Join(" | ", kpis)}");
        }

        if (!string.IsNullOrWhiteSpace(ctx.SelectedEntitySummary))
            sb.AppendLine($"- Item / transaksi yang sedang dipilih: {CleanLine(ctx.SelectedEntitySummary, 400)}");

        if (ctx.VisibleRowsSample is { Count: > 0 })
        {
            var rows = ctx.VisibleRowsSample.Select(r => CleanLine(r, 160)).Where(r => r.Length > 0).Take(15).ToList();
            if (rows.Count > 0)
            {
                sb.AppendLine($"- Cuplikan {rows.Count} baris teratas yang terlihat di layar:");
                foreach (var r in rows)
                    sb.AppendLine($"  • {r}");
            }
        }

        sb.AppendLine("CATATAN KONTEKS: Jika pengguna menanyakan isi PDF, laporan, struk, faktur, atau dokumen aktif di atas, segera panggil query_report_dataset / query_transaction_detail menggunakan parameter di atas. Namun jika pengguna menanyakan topik toko lain di luar halaman ini (misalnya omzet, stok, keuangan, atau strategi umum), prioritaskan pertanyaan pengguna.");
        return sb.ToString();
    }

    private string BuildSystemPrompt(
        AiIntentPlan plan, DateTime from, DateTime to, int periodDays, string? warehouse, int leadTimeDays, string filterSummary, bool webEnabled, AnalystPageContextDto? pageContext)
    {
        var now = DateTime.Now;
        var fullDate = now.ToString("dddd, d MMMM yyyy", IdCulture);
        var timeHm = now.ToString("HH:mm", IdCulture);
        var tz = TimeZoneInfo.Local.StandardName;
        var pageBlock = FormatPageContextPromptBlock(pageContext);
        var skillBlock = _skillService.BuildSkillGuidanceBlock(plan.AllowedTools, plan.IsStrategicDiscussion);

        return $$"""
            {{skillBlock}}

            ATURAN TEKNIS & FORMAT JAWABAN:
            1. Gunakan tanggal & jam nyata server di bawah. Jangan menebak tanggal lama.
            2. Gunakan bahasa Indonesia yang hangat, lugas, dan mudah dipahami pedagang; hindari istilah developer (Firebird, DATA.FDB, SQL, Room DB, SumoPod, Sinkron, n=0, ABC/Pareto, ROP).
            3. Aplikasi saat ini sudah mendukung Keuangan 5-tab (Buku Kas, Setoran & Shift, Hutang AP, Piutang AR, Bilyet Giro), menu Utility (menggantikan nama Admin), 6 Hub Analitik Beranda, serta FrontDesk Kredit Khusus Member Aktif.
            4. Untuk sapaan, tanggal/jam, atau diskusi konseptual murni: jawab natural dengan kpis=[] dan table={"headers":[],"rows":[]}. Tampilkan KPI (maksimal 3) dan tabel HANYA jika ada data nyata dari hasil alat baca.
            5. Jika pengguna bertanya cara pakai aplikasi, panggil search_app_guide, jelaskan langkah singkatnya, dan isi suggested_actions (maks 3) untuk tombol navigasi langsung.

            RUTE suggested_actions VALID:
            reports | master (items/suppliers/customers/employees) | sales (history/returns/receivables) | purchasing (receipts/payables/returns/consignments) | inventory | finance (cash/shift/payables/receivables/giro) | pdf-reports (reportKey) | utility (users/settings/logs/maintenance/excel/references) | settings (printer) | purchase-entry | consignment-entry | stock-opname | sales-return | purchase-return

            KONTEKS SAAT INI:
            - Niat terdeteksi: {{plan.Intent}} ({{plan.ReasoningLabel}})
            - Tanggal & jam server: {{fullDate}} ({{now:yyyy-MM-dd}}), pukul {{timeHm}} ({{tz}})
            - Rentang tanggal aktif: {{from:yyyy-MM-dd}} s/d {{to:yyyy-MM-dd}} ({{filterSummary}})
            - Perkiraan waktu kirim pemasok: {{leadTimeDays}} hari
            - Pencarian web: {{(webEnabled ? "Aktif" : "Tidak aktif")}}
            {{pageBlock}}
            FORMAT JSON WAJIB (tanpa markdown code fence ```json):
            {"title":"Judul Singkat","data_quality_alerts":[],"kpis":[{"label":"Label","value":"Nilai","tone":"brand|positive|warning|danger|neutral"}],"audit_meta":{"period":"Hari ini","active_filters":"{{filterSummary}}","sample_size_n":0},"verified_facts":"Fakta & jawaban utama (boleh **tebal** dan bullet - ).","estimates_and_projections":"Analisis makna bisnis, simulasi skenario, atau trade-off (kosongkan jika tidak relevan).","table":{"headers":[],"rows":[{"cells":[],"badge_tone":"neutral"}]},"recommendation":"Saran langkah praktis & pertanyaan diskusi lanjutan untuk owner.","suggested_po_supplier":"","suggested_po_lines":[{"item_id":"","item_name":"","qty":0,"unit":"PCS","estimated_unit_cost":0}],"show_opname_action":false,"suggested_actions":[{"label":"","target_route":"","sub_target":"","glyph":""}]}
            """;
    }

    public Task<AnalystStructuredCardDto> RunDeterministicFallbackAsync(
        string question, DateTime from, DateTime to, int periodDays, int leadTimeDays, string filterSummary, CancellationToken ct) =>
        RunDeterministicFallbackAsync(question, AiIntentRouter.Route(question, null, false), from, to, periodDays, leadTimeDays, null, filterSummary, null, ct);

    public Task<AnalystStructuredCardDto> RunDeterministicFallbackAsync(
        string question, DateTime from, DateTime to, int periodDays, int leadTimeDays, string filterSummary, AnalystPageContextDto? pageContext, CancellationToken ct) =>
        RunDeterministicFallbackAsync(question, AiIntentRouter.Route(question, pageContext, false), from, to, periodDays, leadTimeDays, null, filterSummary, pageContext, ct);

    public async Task<AnalystStructuredCardDto> RunDeterministicFallbackAsync(
        string question, AiIntentPlan plan, DateTime from, DateTime to, int periodDays, int leadTimeDays, string? warehouse, string filterSummary, AnalystPageContextDto? pageContext, CancellationToken ct)
    {
        var q = question.Trim().ToLowerInvariant();

        if (plan.Intent == AiIntentKind.AppGuide || AiIntentRouter.IsAppGuideIntent(q))
        {
            var guideCard = BuildAppGuideFallbackCard(question, filterSummary);
            if (guideCard is not null)
                return guideCard;
        }

        if (!string.IsNullOrWhiteSpace(plan.ExtractedDocRef))
        {
            var docCtx = new AnalystPageContextDto(
                pageContext?.PageKey ?? "doc",
                pageContext?.PageTitle ?? "Dokumen Transaksi",
                DocumentRef: plan.ExtractedDocRef,
                DocumentType: pageContext?.DocumentType);
            var txCard = await BuildTransactionDetailFallbackCardAsync(docCtx, filterSummary, ct);
            if (txCard is not null)
                return txCard;
        }

        if (pageContext is not null && plan.BindPageContextDates)
        {
            if (!string.IsNullOrWhiteSpace(pageContext.ReportKey))
            {
                var rFrom = DateTime.TryParse(pageContext.DateFrom, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var df) ? df.Date : from;
                var rTo = DateTime.TryParse(pageContext.DateTo, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt) ? dt.Date : to;
                var reportCard = await BuildReportDatasetFallbackCardAsync(pageContext, rFrom, rTo, filterSummary, ct);
                if (reportCard is not null)
                    return reportCard;
            }
            if (!string.IsNullOrWhiteSpace(pageContext.DocumentRef))
            {
                var docCard = await BuildTransactionDetailFallbackCardAsync(pageContext, filterSummary, ct);
                if (docCard is not null)
                    return docCard;
            }
            return BuildPageContextFallbackCard(pageContext, filterSummary);
        }

        if (IsDateOrTimeQuestion(q))
        {
            var now = DateTime.Now;
            var fullDate = now.ToString("dddd, d MMMM yyyy", IdCulture);
            var timeHm = now.ToString("HH:mm", IdCulture);
            var tz = TimeZoneInfo.Local.StandardName;
            return new AnalystStructuredCardDto(
                Title: "Tanggal & Waktu Sekarang",
                ModeLabel: "Mode Lokal",
                IsOfflineFallback: true,
                AuditMeta: new AnalystAuditMetaDto("Hari ini", filterSummary, 0),
                VerifiedFacts: $"Hari ini adalah **{fullDate}**, pukul **{timeHm}** ({tz}).",
                ToolsUsed: ["get_current_datetime"]);
        }

        if (IsGreetingQuestion(q))
        {
            return new AnalystStructuredCardDto(
                Title: "Halo!",
                ModeLabel: "Mode Lokal",
                IsOfflineFallback: true,
                AuditMeta: new AnalystAuditMetaDto("Hari ini", filterSummary, 0),
                VerifiedFacts: "Halo! Saya siap membantu membaca data toko maupun menjadi partner diskusi strategi bisnis Anda (margin, arus kas, stok lambat laku, sampai rencana belanja). Ada hal apa yang sedang ingin Anda evaluasi hari ini?",
                ToolsUsed: []);
        }

        var tradeCalc = TryAnswerTradeArithmetic(question);
        if (tradeCalc is not null && !q.Contains("omzet") && !q.Contains("toko"))
        {
            return new AnalystStructuredCardDto(
                Title: "Hitungan & Simulasi Dagang",
                ModeLabel: "Mode Lokal",
                IsOfflineFallback: true,
                AuditMeta: new AnalystAuditMetaDto("Hitungan cepat", filterSummary, 0),
                VerifiedFacts: tradeCalc,
                Recommendation: "Jika margin bersih masih di bawah target, kita bisa simulasikan opsi naik harga bertahap atau bundling dengan barang laris.",
                ToolsUsed: []);
        }

        if (plan.Intent == AiIntentKind.StrategicDiscussion)
            return await BuildStrategicOwnerFallbackAsync(from, to, periodDays, leadTimeDays, warehouse, filterSummary, ct);

        if (ContainsAny(q, "kas ", "buku kas", "petty cash", "mutasi kas", "setoran", "shift", "bilyet", "giro", "uang laci", "arus kas", "cashflow"))
            return await BuildFinanceCashflowFallbackAsync(from, to, filterSummary, ct);

        // Query live Firebird sesuai niat pertanyaan
        if (ContainsAny(q, "piutang", "hutang", "utang", "jatuh tempo", "tagihan"))
            return await BuildReceivablesPayablesFallbackAsync(filterSummary, ct);

        if (ContainsAny(q, "kadaluarsa", "kedaluwarsa", "expired", "expiring"))
            return await BuildExpiringFallbackAsync(filterSummary, ct);

        if (ContainsAny(q, "opname", "selisih"))
            return await BuildOpnameFallbackAsync(filterSummary, ct);

        if (ContainsAny(q, "omzet", "penjualan", "jual", "margin", "laba", "untung"))
            return await BuildSalesFallbackAsync(from, to, filterSummary, ct);

        if (ContainsAny(q, "kritis", "menipis", "habis", "restock", "reorder", "saran po", "draft po", "draf po", "belanja", "kulakan", "laris"))
            return await BuildReorderFallbackAsync(periodDays, leadTimeDays, warehouse, filterSummary, ct);

        if (ContainsAny(q, "pembelian", "pemasok", "supplier", "harga beli", "order"))
            return await BuildPurchasingFallbackAsync(from, to, filterSummary, ct);

        if (ContainsAny(q, "cari", "pelanggan", "member", "karyawan", "staf"))
            return await BuildSearchFallbackAsync(plan.CleanSearchKeyword ?? question, filterSummary, ct);

        return await BuildDataHealthFallbackAsync(warehouse, filterSummary, ct);
    }

    private static bool IsAppGuideQuestion(string q) =>
        ContainsAny(q, "cara ", "bagaimana ", "gimana ", "dimana ", "di mana ", "letak menu", "tutorial", "panduan", "bingung", "bantuan", "shortcut", "tombol ", "menu untuk");

    private static AnalystStructuredCardDto? BuildAppGuideFallbackCard(string question, string filterSummary)
    {
        var matches = AiAppKnowledgeBase.Search(question, 2);
        if (matches.Count == 0) return null;

        var primary = matches[0];
        var sb = new StringBuilder();
        sb.AppendLine($"**{primary.Title}** ({primary.Area}):");
        for (int i = 0; i < primary.Steps.Length; i++)
            sb.AppendLine($"{i + 1}. {primary.Steps[i]}");

        if (!string.IsNullOrWhiteSpace(primary.Shortcuts))
        {
            sb.AppendLine();
            sb.AppendLine($"Shortcut: `{primary.Shortcuts}`");
        }

        if (matches.Count > 1)
        {
            sb.AppendLine();
            sb.AppendLine($"Topik terkait: **{matches[1].Title}**");
        }

        var actions = matches
            .Where(m => m.ActionLink is not null)
            .Select(m => m.ActionLink!)
            .DistinctBy(a => $"{a.TargetRoute}|{a.SubTarget ?? ""}")
            .Take(3)
            .ToList();

        return new AnalystStructuredCardDto(
            Title: $"Panduan: {primary.Title}",
            ModeLabel: "Mode Lokal",
            IsOfflineFallback: true,
            AuditMeta: new AnalystAuditMetaDto(primary.Area, filterSummary, matches.Count),
            VerifiedFacts: sb.ToString().Trim(),
            Recommendation: actions.Count > 0 ? "Klik tombol di bawah untuk langsung membuka halaman terkait." : "",
            ToolsUsed: ["search_app_guide"],
            SuggestedActions: actions);
    }

    private async Task<AnalystStructuredCardDto?> BuildReportDatasetFallbackCardAsync(
        AnalystPageContextDto ctx, DateTime from, DateTime to, string filterSummary, CancellationToken ct)
    {
        try
        {
            var ds = await _tools.QueryReportDatasetRawAsync(ctx.ReportKey!, from, to, null, null, null, 30, 12, ct);
            var kpis = new List<AnalystKpiDto>();
            foreach (var s in ds.SummaryItems.Take(3))
            {
                var parts = s.Split(':', 2);
                if (parts.Length == 2)
                    kpis.Add(new AnalystKpiDto(parts[0].Trim(), parts[1].Trim(), "brand"));
            }

            var facts = new StringBuilder();
            facts.AppendLine($"Isi **{ds.Title}** periode **{ds.Period}** ({ds.TotalRows} baris data):");
            foreach (var s in ds.SummaryItems)
                facts.AppendLine($"- {s}");

            var rows = ds.Rows.Select(r => new AnalystTableRowDto(r, "neutral")).ToList();
            return new AnalystStructuredCardDto(
                Title: ds.Title,
                ModeLabel: "Mode Lokal",
                IsOfflineFallback: true,
                Kpis: kpis,
                AuditMeta: new AnalystAuditMetaDto(ds.Period, filterSummary, ds.TotalRows),
                VerifiedFacts: facts.ToString().Trim(),
                TableHeaders: rows.Count > 0 ? ds.Headers : [],
                TableRows: rows,
                Recommendation: "Anda bisa menanyakan barang tertentu, membandingkan periode lain, atau membuka laporan terkait.",
                ToolsUsed: ["query_report_dataset"],
                SuggestedActions:
                [
                    new AnalystActionLinkDto("Buka Beranda Analitik", "reports", null, "\uE9D9")
                ]);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "BuildReportDatasetFallbackCardAsync failed for {ReportKey}", ctx.ReportKey);
            return null;
        }
    }

    private async Task<AnalystStructuredCardDto?> BuildTransactionDetailFallbackCardAsync(
        AnalystPageContextDto ctx, string filterSummary, CancellationToken ct)
    {
        try
        {
            var tx = await _tools.QueryTransactionDetailRawAsync(ctx.DocumentRef!, ctx.DocumentType, ct);
            if (!tx.Found) return null;

            var facts = new StringBuilder();
            facts.AppendLine($"Ringkasan **{tx.DocType}** `{tx.Notrans}`:");
            facts.AppendLine($"- Tanggal: **{tx.Tanggal}**");
            facts.AppendLine($"- Pihak: **{tx.Counterparty}**");
            facts.AppendLine($"- Pembayaran / Status: **{tx.PaymentOrStatus}**");
            facts.AppendLine($"- Total: **{AiAnalystResponseParser.FormatRupiah(tx.Total)}**");
            if (!string.IsNullOrWhiteSpace(tx.Note))
                facts.AppendLine($"- Catatan: {tx.Note}");

            var rows = tx.Items.Take(12).Select(line =>
            {
                var p = line.Split('|', 2);
                return new AnalystTableRowDto([p[0].Trim(), p.Length > 1 ? p[1].Trim() : "-"], "brand");
            }).ToList();

            var actions = new List<AnalystActionLinkDto>();
            if (tx.Notrans.StartsWith("TS", StringComparison.OrdinalIgnoreCase) || tx.Notrans.StartsWith("TR", StringComparison.OrdinalIgnoreCase))
                actions.Add(new AnalystActionLinkDto("Buka Riwayat Penjualan", "sales", "history", "\uE7BF"));
            else if (tx.Notrans.StartsWith("PO", StringComparison.OrdinalIgnoreCase) || tx.Notrans.StartsWith("PR", StringComparison.OrdinalIgnoreCase))
                actions.Add(new AnalystActionLinkDto("Buka Riwayat Pembelian", "purchasing", "receipts", "\uE8F1"));
            else if (tx.Notrans.StartsWith("KN", StringComparison.OrdinalIgnoreCase) || tx.Notrans.StartsWith("KR", StringComparison.OrdinalIgnoreCase))
                actions.Add(new AnalystActionLinkDto("Buka Tab Konsinyasi", "purchasing", "consignments", "\uE7B8"));

            return new AnalystStructuredCardDto(
                Title: $"{tx.DocType} · {tx.Notrans}",
                ModeLabel: "Mode Lokal",
                IsOfflineFallback: true,
                Kpis:
                [
                    new AnalystKpiDto("Total", AiAnalystResponseParser.FormatRupiah(tx.Total), "brand"),
                    new AnalystKpiDto("Jumlah Item", $"{tx.Items.Count}", "neutral"),
                    new AnalystKpiDto("Status", tx.PaymentOrStatus, "positive")
                ],
                AuditMeta: new AnalystAuditMetaDto(tx.Tanggal, filterSummary, tx.Items.Count),
                VerifiedFacts: facts.ToString().Trim(),
                TableHeaders: rows.Count > 0 ? ["Barang", "Rincian"] : [],
                TableRows: rows,
                ToolsUsed: ["query_transaction_detail"],
                SuggestedActions: actions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "BuildTransactionDetailFallbackCardAsync failed for {Ref}", ctx.DocumentRef);
            return null;
        }
    }

    private static AnalystStructuredCardDto BuildPageContextFallbackCard(AnalystPageContextDto ctx, string filterSummary)
    {
        var facts = new StringBuilder();
        facts.Append($"Ringkasan konteks **{ctx.PageTitle}**");
        if (!string.IsNullOrWhiteSpace(ctx.ActiveTab))
            facts.Append($" · tab **{ctx.ActiveTab}**");
        facts.AppendLine(".");
        if (!string.IsNullOrWhiteSpace(ctx.ActiveFilters))
            facts.AppendLine($"- Filter aktif: {ctx.ActiveFilters}");
        if (!string.IsNullOrWhiteSpace(ctx.SelectedEntitySummary))
            facts.AppendLine($"- Item terpilih: **{AiAnalystResponseParser.SanitizeTextForLlm(ctx.SelectedEntitySummary)}**");

        if (ctx.VisibleRowsSample is { Count: > 0 })
        {
            facts.AppendLine();
            facts.AppendLine("Beberapa baris teratas yang sedang tampil:");
            foreach (var r in ctx.VisibleRowsSample.Take(6))
                facts.AppendLine($"- {AiAnalystResponseParser.SanitizeTextForLlm(r)}");
        }

        var kpis = new List<AnalystKpiDto>();
        if (ctx.KpiSummary is { Count: > 0 })
        {
            foreach (var raw in ctx.KpiSummary.Take(3))
            {
                var parts = raw.Split(':', 2);
                if (parts.Length == 2)
                    kpis.Add(new AnalystKpiDto(parts[0].Trim(), parts[1].Trim(), "brand"));
                else if (!string.IsNullOrWhiteSpace(raw))
                    kpis.Add(new AnalystKpiDto("Ringkasan", raw.Trim(), "brand"));
            }
        }

        return new AnalystStructuredCardDto(
            Title: $"Ringkasan {ctx.PageTitle}",
            ModeLabel: "Mode Lokal",
            IsOfflineFallback: true,
            Kpis: kpis,
            AuditMeta: new AnalystAuditMetaDto(ctx.ActiveTab ?? ctx.PageTitle, filterSummary, ctx.VisibleRowsSample?.Count ?? 0),
            VerifiedFacts: facts.ToString().Trim(),
            Recommendation: "Anda bisa menanyakan detail stok, penjualan, piutang/hutang, atau meminta saran belanja PO langsung dari panel ini.",
            ToolsUsed: []);
    }

    private async Task<AnalystStructuredCardDto> BuildReceivablesPayablesFallbackAsync(string filterSummary, CancellationToken ct)
    {
        var rp = await _tools.QueryReceivablesAndPayablesRawAsync("all", 10, ct);
        var rows = new List<AnalystTableRowDto>();
        foreach (var r in rp.Piutang.Take(6))
            rows.Add(new AnalystTableRowDto([$"Piutang: {r.Pihak}", $"Tempo {r.JatuhTempo}", AiAnalystResponseParser.FormatRupiah(r.Sisa)], r.LewatTempo ? "danger" : "warning"));
        foreach (var p in rp.Hutang.Take(6))
            rows.Add(new AnalystTableRowDto([$"Hutang: {p.Pihak}", $"Tempo {p.JatuhTempo}", AiAnalystResponseParser.FormatRupiah(p.Sisa)], p.LewatTempo ? "danger" : "warning"));

        return new AnalystStructuredCardDto(
            Title: "Ringkasan Piutang & Hutang",
            ModeLabel: "Mode Lokal",
            IsOfflineFallback: true,
            Kpis:
            [
                new AnalystKpiDto("Total Piutang", AiAnalystResponseParser.FormatRupiah(rp.TotalPiutang), rp.TotalPiutang > 0 ? "warning" : "positive"),
                new AnalystKpiDto("Total Hutang", AiAnalystResponseParser.FormatRupiah(rp.TotalHutang), rp.TotalHutang > 0 ? "danger" : "positive"),
                new AnalystKpiDto("Lewat Tempo", $"{rp.PiutangLewatTempo + rp.HutangLewatTempo} tagihan", (rp.PiutangLewatTempo + rp.HutangLewatTempo) > 0 ? "danger" : "positive")
            ],
            AuditMeta: new AnalystAuditMetaDto("Saat ini", filterSummary, rows.Count),
            VerifiedFacts: $"Tercatat piutang pelanggan sebesar **{AiAnalystResponseParser.FormatRupiah(rp.TotalPiutang)}** ({rp.PiutangLewatTempo} cicilan lewat tempo) dan hutang pemasok sebesar **{AiAnalystResponseParser.FormatRupiah(rp.TotalHutang)}** ({rp.HutangLewatTempo} cicilan lewat tempo).",
            TableHeaders: rows.Count > 0 ? ["Pihak", "Jatuh Tempo", "Sisa"] : [],
            TableRows: rows,
            Recommendation: (rp.TotalPiutang > 0 || rp.TotalHutang > 0)
                ? "Prioritaskan menagih piutang yang sudah lewat jatuh tempo dan siapkan dana untuk tagihan pemasok terdekat."
                : "Semua piutang pelanggan dan hutang pemasok saat ini dalam kondisi aman.",
            ToolsUsed: ["query_receivables_and_payables"]);
    }

    private async Task<AnalystStructuredCardDto> BuildExpiringFallbackAsync(string filterSummary, CancellationToken ct)
    {
        var exp = await _tools.QueryExpiringItemsRawAsync(30, 15, ct);
        var rows = new List<AnalystTableRowDto>();
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(exp.Items.Take(10))))
        {
            foreach (var it in doc.RootElement.EnumerateArray())
            {
                int sisa = it.TryGetProperty("SisaHari", out var sEl) && sEl.ValueKind == JsonValueKind.Number ? sEl.GetInt32() : 0;
                var nama = it.TryGetProperty("NAMA_BARANG", out var nEl) ? nEl.GetString() ?? "-" : "-";
                var expDate = it.TryGetProperty("ExpDate", out var eEl) ? eEl.GetString() ?? "-" : "-";
                rows.Add(new AnalystTableRowDto(
                    [nama, expDate, sisa < 0 ? "Expired" : $"H-{sisa}"],
                    sisa < 0 ? "danger" : "warning"));
            }
        }
        foreach (var m in exp.Members.Take(5))
        {
            rows.Add(new AnalystTableRowDto(
                [$"Member: {m.Nama}", m.Expired, m.SisaHari < 0 ? "Lewat" : $"H-{m.SisaHari}"],
                m.SisaHari < 0 ? "danger" : "warning"));
        }

        return new AnalystStructuredCardDto(
            Title: "Pengingat Kedaluwarsa",
            ModeLabel: "Mode Lokal",
            IsOfflineFallback: true,
            AuditMeta: new AnalystAuditMetaDto("30 hari ke depan", filterSummary, rows.Count),
            VerifiedFacts: rows.Count > 0
                ? $"Ditemukan **{exp.Items.Count}** barang mendekati kedaluwarsa dan **{exp.Members.Count}** kartu member yang segera berakhir."
                : "Belum ada catatan barang maupun kartu member yang mendekati tanggal kedaluwarsa dalam 30 hari ke depan.",
            TableHeaders: rows.Count > 0 ? ["Nama", "Tanggal", "Status"] : [],
            TableRows: rows,
            Recommendation: exp.Items.Count > 0 ? "Periksa barang di rak dan pertimbangkan promo cuci gudang agar tidak kedaluwarsa." : "",
            ToolsUsed: ["query_expiring_items"]);
    }

    private async Task<AnalystStructuredCardDto> BuildOpnameFallbackAsync(string filterSummary, CancellationToken ct)
    {
        var op = await _tools.QueryStockOpnameProgressRawAsync(12, ct);
        var rows = op.Items.Select(i => new AnalystTableRowDto(
            [i.Nama, $"Buku {i.StokAsli:0.##}", $"{(i.Selisih > 0 ? "+" : "")}{i.Selisih:0.##}"],
            i.Selisih < 0 ? "danger" : i.Selisih > 0 ? "warning" : "positive")).ToList();
        var totalDiff = op.Items.Sum(i => i.Selisih);
        var totalVal = op.Items.Sum(i => i.NilaiSelisih);

        return new AnalystStructuredCardDto(
            Title: "Hasil Stok Opname Terbaru",
            ModeLabel: "Mode Lokal",
            IsOfflineFallback: true,
            Kpis: op.Items.Count > 0
                ? [
                    new AnalystKpiDto("Item Selisih", $"{op.Items.Count}", "neutral"),
                    new AnalystKpiDto("Total Selisih", $"{(totalDiff > 0 ? "+" : "")}{totalDiff:0.##}", totalDiff < 0 ? "danger" : "warning"),
                    new AnalystKpiDto("Nilai Selisih", AiAnalystResponseParser.FormatRupiah(totalVal), totalVal < 0 ? "danger" : "brand")
                ]
                : [],
            AuditMeta: new AnalystAuditMetaDto(string.IsNullOrEmpty(op.LatestNotrans) ? "Belum ada sesi" : $"Sesi {op.LatestNotrans}", filterSummary, op.Items.Count),
            VerifiedFacts: string.IsNullOrEmpty(op.LatestNotrans)
                ? "Belum ada catatan sesi stok opname di database toko."
                : $"Sesi penyesuaian stok terakhir adalah **{op.LatestNotrans}** ({op.LatestDate}) dengan **{op.Items.Count}** item tercatat{(string.IsNullOrWhiteSpace(op.LatestNote) ? "" : $" — {op.LatestNote}")}.",
            TableHeaders: rows.Count > 0 ? ["Nama Barang", "Stok Buku", "Selisih"] : [],
            TableRows: rows,
            Recommendation: "Klik **Cek Stok Opname** untuk meninjau atau melakukan penyesuaian fisik lanjutan.",
            ShowOpnameAction: true,
            ToolsUsed: ["query_stock_opname_progress"]);
    }

    private async Task<AnalystStructuredCardDto> BuildSalesFallbackAsync(DateTime from, DateTime to, string filterSummary, CancellationToken ct)
    {
        var summary = await _reports.GetDashboardSummaryAsync(from, to);
        var dataset = await _reports.GetSalesByProductReportAsync(from, to);
        decimal marginPct = summary.TotalOmzet > 0 ? (summary.TotalLaba / summary.TotalOmzet) * 100m : 0m;
        decimal avgNota = summary.TotalTransaksi > 0 ? summary.TotalOmzet / summary.TotalTransaksi : 0m;

        var rows = new List<AnalystTableRowDto>();
        foreach (var dict in dataset.Rows.Take(10))
        {
            string nama = dict.TryGetValue("NAMA_BARANG", out var nVal) ? Convert.ToString(nVal) ?? "-" : "-";
            decimal qty = dict.TryGetValue("QTY_BERSIH", out var qVal) && qVal is not null ? Convert.ToDecimal(qVal) : 0m;
            decimal omzet = dict.TryGetValue("OMZET_BERSIH", out var oVal) && oVal is not null ? Convert.ToDecimal(oVal) : 0m;
            rows.Add(new AnalystTableRowDto([nama, $"{qty:0.##} terjual", AiAnalystResponseParser.FormatRupiah(omzet)], "brand"));
        }

        return new AnalystStructuredCardDto(
            Title: "Penjualan & Keuntungan",
            ModeLabel: "Mode Lokal",
            IsOfflineFallback: true,
            Kpis:
            [
                new AnalystKpiDto("Omzet", AiAnalystResponseParser.FormatRupiah(summary.TotalOmzet), "brand"),
                new AnalystKpiDto("Laba Kotor", AiAnalystResponseParser.FormatRupiah(summary.TotalLaba), summary.TotalLaba >= 0 ? "positive" : "danger"),
                new AnalystKpiDto("Margin %", $"{marginPct:0.0}%", marginPct >= 15 ? "positive" : "warning")
            ],
            AuditMeta: new AnalystAuditMetaDto($"{from:dd/MM/yyyy} - {to:dd/MM/yyyy}", filterSummary, summary.TotalTransaksi),
            VerifiedFacts: $"Pada periode **{from:dd MMM yyyy} s/d {to:dd MMM yyyy}** tercatat **{summary.TotalTransaksi}** transaksi dengan total omzet **{AiAnalystResponseParser.FormatRupiah(summary.TotalOmzet)}**, rata-rata nota **{AiAnalystResponseParser.FormatRupiah(avgNota)}**, dan perkiraan laba kotor **{AiAnalystResponseParser.FormatRupiah(summary.TotalLaba)}**.",
            TableHeaders: rows.Count > 0 ? ["Barang", "Terjual", "Omzet"] : [],
            TableRows: rows,
            Recommendation: rows.Count > 0 ? "Pastikan barang terlaris tetap tersedia stoknya dan periksa kembali barang dengan margin tipis." : "Belum ada transaksi penjualan pada rentang tanggal ini.",
            ToolsUsed: ["query_sales_and_margin"]);
    }

    private async Task<AnalystStructuredCardDto> BuildStrategicOwnerFallbackAsync(
        DateTime from, DateTime to, int periodDays, int leadTimeDays, string? warehouse, string filterSummary, CancellationToken ct)
    {
        var summary = await _reports.GetDashboardSummaryAsync(from, to);
        var cash = await _tools.QueryFinanceAndCashflowRawAsync(from, to, null, 8, ct);
        var rp = await _tools.QueryReceivablesAndPayablesRawAsync("all", 8, ct);
        var reorder = await _tools.ComputeReorderRawAsync(periodDays, leadTimeDays, 8, warehouse, ct);

        decimal marginPct = summary.TotalOmzet > 0 ? Math.Round((summary.TotalLaba / summary.TotalOmzet) * 100m, 1) : 0m;
        decimal estPoSpend = reorder.NeedOrder.Sum(x => x.SaranQtyOrder * x.HrgBeli);

        var facts = new StringBuilder();
        facts.AppendLine($"Ringkasan kondisi toko **{from:dd MMM yyyy} s/d {to:dd MMM yyyy}**:");
        facts.AppendLine($"- Omzet **{AiAnalystResponseParser.FormatRupiah(summary.TotalOmzet)}** ({summary.TotalTransaksi} transaksi), laba kotor **{AiAnalystResponseParser.FormatRupiah(summary.TotalLaba)}** (margin **{marginPct:0.0}%**).");
        facts.AppendLine($"- Saldo kas total **{AiAnalystResponseParser.FormatRupiah(cash.TotalSaldoKas)}**, piutang pelanggan **{AiAnalystResponseParser.FormatRupiah(rp.TotalPiutang)}** ({rp.PiutangLewatTempo} lewat tempo), hutang pemasok **{AiAnalystResponseParser.FormatRupiah(rp.TotalHutang)}** ({rp.HutangLewatTempo} lewat tempo), dan giro aktif **{cash.GiroAktifCount}** senilai **{AiAnalystResponseParser.FormatRupiah(cash.TotalGiroAktif)}**.");
        facts.AppendLine($"- Ada **{reorder.NeedOrderCount}** item stok menipis yang butuh restock (perkiraan biaya kulakan **{AiAnalystResponseParser.FormatRupiah(estPoSpend)}**).");

        var est = new StringBuilder();
        est.AppendLine("**Diagnosa & Prioritas Strategis:**");
        if (marginPct > 0 && marginPct < 15m)
            est.AppendLine("- Margin kotor tergolong tipis (<15%). Perlu cek item beromzet tinggi yang harga jualnya mepet modal atau terlalu sering diberi diskon.");
        if (rp.PiutangLewatTempo > 0 || cash.GiroLewatTempoCount > 0)
            est.AppendLine("- Sebagian perputaran kas tertahan di piutang/giro lewat tempo — pencairan ini lebih cepat menambah modal kerja daripada menahan belanja baru.");
        if (reorder.NeedOrderCount > 0)
            est.AppendLine("- Jika modal kulakan terbatas, fokuskan terlebih dahulu pada barang terlaris agar tidak kehilangan omzet harian.");

        var rows = reorder.TopSellers.Take(5).Select(x => new AnalystTableRowDto(
            [x.Nama, $"Terjual {x.TotalTerjual:0.##}", $"Sisa {x.StokAkhir:0.##} {x.Satuan}"],
            x.StokAkhir <= x.StokMin ? "warning" : "positive")).ToList();

        return new AnalystStructuredCardDto(
            Title: "Evaluasi & Diskusi Strategis Bisnis",
            ModeLabel: "Partner Strategis",
            IsOfflineFallback: true,
            Kpis:
            [
                new AnalystKpiDto("Margin Periode", $"{marginPct:0.0}%", marginPct >= 15m ? "positive" : "warning"),
                new AnalystKpiDto("Saldo Kas", AiAnalystResponseParser.FormatRupiah(cash.TotalSaldoKas), "brand"),
                new AnalystKpiDto("Perlu Restock", $"{reorder.NeedOrderCount} SKU", reorder.NeedOrderCount > 0 ? "warning" : "positive")
            ],
            AuditMeta: new AnalystAuditMetaDto($"{periodDays} hari", filterSummary, summary.TotalTransaksi),
            VerifiedFacts: facts.ToString().Trim(),
            EstimatesAndProjections: est.ToString().Trim(),
            TableHeaders: rows.Count > 0 ? ["Produk Penggerak Omzet", "Terjual", "Sisa Stok"] : [],
            TableRows: rows,
            Recommendation: "Langkah prioritas: (1) Tagih piutang lewat tempo & cairkan giro jatuh tempo, (2) Prioritaskan kulakan item cepat putar dengan draf PO di bawah, (3) Paketkan barang lambat laku dengan produk terlaris. Fokus mana yang ingin kita bedah lebih dalam dulu?",
            SuggestedPoLines: reorder.NeedOrder.Take(10).Select(x => new AnalystSuggestedPoLineDto(x.Kode, x.Nama, x.SaranQtyOrder, x.Satuan, x.HrgBeli)).ToList(),
            SuggestedActions:
            [
                new AnalystActionLinkDto("Buka Analitik Laba", "reports", null, "\uE9D9"),
                new AnalystActionLinkDto("Buka Menu Keuangan", "finance", "cash", "\uE8C7")
            ],
            ToolsUsed: ["query_store_overview_and_alerts", "query_finance_and_cashflow", "compute_reorder_and_best_sellers"]);
    }

    private async Task<AnalystStructuredCardDto> BuildFinanceCashflowFallbackAsync(
        DateTime from, DateTime to, string filterSummary, CancellationToken ct)
    {
        var f = await _tools.QueryFinanceAndCashflowRawAsync(from, to, null, 10, ct);
        var rows = new List<AnalystTableRowDto>();
        foreach (var b in f.Balances)
            rows.Add(new AnalystTableRowDto([$"Kas {b.Kelompok}", $"Masuk {AiAnalystResponseParser.FormatRupiah(b.TotalMasuk)}", AiAnalystResponseParser.FormatRupiah(b.Saldo)], b.Saldo >= 0 ? "positive" : "danger"));
        foreach (var g in f.Giros.Where(x => x.Status != "Sudah Cair").Take(4))
            rows.Add(new AnalystTableRowDto([$"Giro {g.NoBg}", $"Tempo {g.JatuhTempo}", AiAnalystResponseParser.FormatRupiah(g.Nominal)], g.LewatTempo ? "danger" : "warning"));

        return new AnalystStructuredCardDto(
            Title: "Ringkasan Keuangan, Kas & Giro",
            ModeLabel: "Mode Lokal",
            IsOfflineFallback: true,
            Kpis:
            [
                new AnalystKpiDto("Total Saldo Kas", AiAnalystResponseParser.FormatRupiah(f.TotalSaldoKas), "brand"),
                new AnalystKpiDto("Kas Kantor / Bank", $"{AiAnalystResponseParser.FormatRupiah(f.SaldoKantor)}", "neutral"),
                new AnalystKpiDto("Giro Aktif", $"{f.GiroAktifCount} ({AiAnalystResponseParser.FormatRupiah(f.TotalGiroAktif)})", f.GiroLewatTempoCount > 0 ? "warning" : "positive")
            ],
            AuditMeta: new AnalystAuditMetaDto($"{from:dd/MM} - {to:dd/MM}", filterSummary, rows.Count),
            VerifiedFacts: $"Posisi saldo seluruh buku kas saat ini **{AiAnalystResponseParser.FormatRupiah(f.TotalSaldoKas)}** (Kantor **{AiAnalystResponseParser.FormatRupiah(f.SaldoKantor)}**, Bank **{AiAnalystResponseParser.FormatRupiah(f.SaldoBank)}**). Periode ini tercatat kas masuk **{AiAnalystResponseParser.FormatRupiah(f.TotalMasukPeriode)}** dan keluar **{AiAnalystResponseParser.FormatRupiah(f.TotalKeluarPeriode)}**, serta **{f.GiroAktifCount}** bilyet giro aktif.",
            TableHeaders: rows.Count > 0 ? ["Akun / Giro", "Info", "Saldo / Nilai"] : [],
            TableRows: rows,
            Recommendation: f.GiroLewatTempoCount > 0
                ? $"Ada {f.GiroLewatTempoCount} bilyet giro melewati tanggal jatuh tempo — periksa tab Bilyet Giro untuk pencairan."
                : "Pantau setoran shift kasir dan mutasi kas berkala di menu Keuangan.",
            SuggestedActions:
            [
                new AnalystActionLinkDto("Buka Buku Kas", "finance", "cash", "\uE8C7"),
                new AnalystActionLinkDto("Buka Bilyet Giro", "finance", "giro", "\uE8A5")
            ],
            ToolsUsed: ["query_finance_and_cashflow"]);
    }

    private async Task<AnalystStructuredCardDto> BuildReorderFallbackAsync(int periodDays, int leadTimeDays, string? warehouse, string filterSummary, CancellationToken ct)
    {
        var r = await _tools.ComputeReorderRawAsync(periodDays, leadTimeDays, 12, warehouse, ct);
        var estTotal = r.NeedOrder.Sum(x => x.SaranQtyOrder * x.HrgBeli);
        var rows = r.NeedOrder.Take(12).Select(x => new AnalystTableRowDto(
            [x.Nama, $"Sisa {x.StokAkhir:0.##} (Min {x.StokMin:0.##})", $"Beli {x.SaranQtyOrder} {x.Satuan}"],
            x.StokAkhir <= 0 ? "danger" : "warning")).ToList();

        var poLines = r.NeedOrder.Take(15).Select(x => new AnalystSuggestedPoLineDto(
            x.Kode, x.Nama, x.SaranQtyOrder, x.Satuan, x.HrgBeli)).ToList();
        var topSupplier = r.NeedOrder.Select(x => x.Pemasok).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "";

        return new AnalystStructuredCardDto(
            Title: "Stok Menipis & Saran Belanja",
            ModeLabel: "Mode Lokal",
            IsOfflineFallback: true,
            Kpis:
            [
                new AnalystKpiDto("Perlu Kulakan", $"{r.NeedOrderCount} barang", r.NeedOrderCount > 0 ? "danger" : "positive"),
                new AnalystKpiDto("Est. Belanja", AiAnalystResponseParser.FormatRupiah(estTotal), "brand"),
                new AnalystKpiDto("Lead Time", $"{leadTimeDays} hari", "neutral")
            ],
            AuditMeta: new AnalystAuditMetaDto($"{periodDays} hari • Kirim {leadTimeDays} hr", filterSummary, r.EvaluatedCount),
            VerifiedFacts: r.NeedOrderCount > 0
                ? $"Dari **{r.EvaluatedCount}** barang aktif yang dihitung berdasarkan penjualan **{periodDays} hari** terakhir, ada **{r.NeedOrderCount}** barang yang disarankan segera kulakan."
                : "Saat ini seluruh stok barang masih dalam batas aman.",
            EstimatesAndProjections: poLines.Count > 0
                ? $"Perkiraan dana belanja untuk **{poLines.Count}** barang teratas sekitar **{AiAnalystResponseParser.FormatRupiah(estTotal)}**."
                : "",
            TableHeaders: rows.Count > 0 ? ["Nama Barang", "Stok Sekarang", "Saran Beli"] : [],
            TableRows: rows,
            Recommendation: poLines.Count > 0
                ? "Klik **Buat Draf Belanja** untuk membuka daftar belanja ini di halaman Order Pembelian (PO) dan tinjau sebelum disimpan."
                : "Tidak perlu membuat draf PO baru saat ini.",
            SuggestedPoSupplier: topSupplier,
            SuggestedPoLines: poLines,
            ToolsUsed: ["compute_reorder_and_best_sellers"]);
    }

    private async Task<AnalystStructuredCardDto> BuildPurchasingFallbackAsync(DateTime from, DateTime to, string filterSummary, CancellationToken ct)
    {
        var p = await _tools.QueryPurchasingAndSuppliersRawAsync(from, to, null, 10, ct);
        var alerts = p.PriceAnomalies.Count > 0
            ? new List<string> { $"Terdeteksi {p.PriceAnomalies.Count} barang dengan perubahan harga beli ≥ 15% dibanding harga master." }
            : new List<string>();
        var rows = p.Orders.Select(o => new AnalystTableRowDto(
            [o.Pemasok, o.Notrans, $"{o.Status} • {AiAnalystResponseParser.FormatRupiah(o.Total)}"],
            o.Status == "Diterima" ? "positive" : "warning")).ToList();

        return new AnalystStructuredCardDto(
            Title: "Pembelian & Tagihan Pemasok",
            ModeLabel: "Mode Lokal",
            IsOfflineFallback: true,
            DataQualityAlerts: alerts,
            Kpis:
            [
                new AnalystKpiDto("PO Menunggu", $"{p.OpenPoCount}", p.OpenPoCount > 0 ? "warning" : "positive"),
                new AnalystKpiDto("Belanja Periode", AiAnalystResponseParser.FormatRupiah(p.Orders.Sum(x => x.Total)), "brand"),
                new AnalystKpiDto("Sisa Hutang", AiAnalystResponseParser.FormatRupiah(p.TotalHutang), p.TotalHutang > 0 ? "danger" : "positive")
            ],
            AuditMeta: new AnalystAuditMetaDto($"{from:dd/MM/yyyy} - {to:dd/MM/yyyy}", filterSummary, p.Orders.Count),
            VerifiedFacts: $"Saat ini ada **{p.OpenPoCount}** Order Pembelian (PO) yang menunggu diterima dan total sisa hutang pemasok **{AiAnalystResponseParser.FormatRupiah(p.TotalHutang)}**.",
            TableHeaders: rows.Count > 0 ? ["Pemasok", "No. PO", "Status & Nilai"] : [],
            TableRows: rows,
            Recommendation: "Pantau PO yang belum diterima dan sesuaikan harga jual bila harga kulakan naik signifikan.",
            ToolsUsed: ["query_purchasing_and_suppliers"]);
    }

    private async Task<AnalystStructuredCardDto> BuildSearchFallbackAsync(string question, string filterSummary, CancellationToken ct)
    {
        var keyword = AiIntentRouter.ExtractEntityKeyword(question);
        var res = await _tools.SearchStoreDataRawAsync(keyword, "all", 10, ct);
        var rows = new List<AnalystTableRowDto>();
        foreach (dynamic it in res.Items.Take(6))
            rows.Add(new AnalystTableRowDto([Convert.ToString(it.nama) ?? "-", $"Stok {Convert.ToDecimal(it.stok):0.##} {it.satuan}", AiAnalystResponseParser.FormatRupiah(Convert.ToDecimal(it.hrg_jual))], "brand"));
        foreach (dynamic c in res.Customers.Take(4))
            rows.Add(new AnalystTableRowDto([$"Pelanggan: {c.nama}", $"{c.poin} poin", Convert.ToString(c.kota) ?? "-"], "neutral"));
        foreach (dynamic s in res.Suppliers.Take(4))
            rows.Add(new AnalystTableRowDto([$"Pemasok: {s.nama}", Convert.ToString(s.kode) ?? "-", Convert.ToString(s.kota) ?? "-"], "neutral"));
        foreach (dynamic e in res.Employees.Take(4))
            rows.Add(new AnalystTableRowDto([$"Staf: {e.nama}", Convert.ToString(e.jabatan) ?? "-", (bool)e.aktif ? "Aktif" : "Nonaktif"], "positive"));

        return new AnalystStructuredCardDto(
            Title: "Hasil Pencarian Data Toko",
            ModeLabel: "Mode Lokal",
            IsOfflineFallback: true,
            AuditMeta: new AnalystAuditMetaDto("Saat ini", filterSummary, rows.Count),
            VerifiedFacts: $"Ditemukan **{res.Items.Count}** barang, **{res.Customers.Count}** pelanggan, **{res.Suppliers.Count}** pemasok, dan **{res.Employees.Count}** karyawan.",
            TableHeaders: rows.Count > 0 ? ["Nama", "Info", "Nilai / Status"] : [],
            TableRows: rows,
            ToolsUsed: ["search_store_data"]);
    }

    private async Task<AnalystStructuredCardDto> BuildDataHealthFallbackAsync(string? warehouse, string filterSummary, CancellationToken ct)
    {
        var h = await _tools.GetDataHealthAuditRawAsync(10, warehouse, ct);
        var alerts = new List<string>();
        if (h.NegativeStockCount > 0) alerts.Add($"Ada {h.NegativeStockCount} barang dengan stok minus.");
        if (h.ZeroCostCount > 0) alerts.Add($"Ada {h.ZeroCostCount} barang dengan harga modal masih Rp 0.");
        if (h.LossPriceCount > 0) alerts.Add($"Ada {h.LossPriceCount} barang dengan harga jual lebih rendah dari modal.");

        var rows = h.Anomalies.Select(a =>
        {
            string status = a.Stok < 0 ? "Stok Minus" : a.HrgBeli <= 0 ? "Modal Rp 0" : "Harga Rugi";
            return new AnalystTableRowDto([a.Nama, $"Stok {a.Stok:0.##} {a.Satuan}", status], "danger");
        }).ToList();

        return new AnalystStructuredCardDto(
            Title: "Ringkasan Kesehatan Data Barang",
            ModeLabel: "Mode Lokal",
            IsOfflineFallback: true,
            DataQualityAlerts: alerts,
            Kpis:
            [
                new AnalystKpiDto("Barang Aktif", $"{h.TotalActive}", "brand"),
                new AnalystKpiDto("Stok Minus", $"{h.NegativeStockCount}", h.NegativeStockCount > 0 ? "danger" : "positive"),
                new AnalystKpiDto("Modal Nol", $"{h.ZeroCostCount}", h.ZeroCostCount > 0 ? "warning" : "positive")
            ],
            AuditMeta: new AnalystAuditMetaDto("Saat ini", filterSummary, h.TotalActive),
            VerifiedFacts: $"Dari **{h.TotalActive}** barang aktif, ditemukan **{h.NegativeStockCount}** stok minus, **{h.ZeroCostCount}** harga modal masih Rp 0, dan **{h.LossPriceCount}** barang dengan harga jual di bawah modal.",
            TableHeaders: rows.Count > 0 ? ["Nama Barang", "Stok", "Catatan"] : [],
            TableRows: rows,
            Recommendation: "Anda juga bisa bertanya spesifik seperti: *Cek stok menipis*, *Penjualan hari ini*, *Piutang & hutang*, atau *Hasil stok opname*.",
            ShowOpnameAction: h.NegativeStockCount > 0,
            ToolsUsed: ["get_data_health_audit"]);
    }

    private static AnalystStructuredCardDto BuildMutationRefusalCard(string question, int periodDays, string filterSummary, string reason) =>
        new(
            Title: "Perubahan Langsung Tidak Diizinkan",
            ModeLabel: "Baca Saja",
            IsOfflineFallback: false,
            IsMutationRefused: true,
            DataQualityAlerts:
            [
                $"Permintaan diblokir: {reason}",
                "Asisten AI hanya bisa membaca data dan tidak mengubah stok, harga, atau transaksi secara langsung."
            ],
            Kpis:
            [
                new AnalystKpiDto("Izin Akses", "Baca Saja", "danger"),
                new AnalystKpiDto("Ubah Data", "Ditolak", "danger"),
                new AnalystKpiDto("Cara Aman", "Lewat Menu", "brand")
            ],
            AuditMeta: new AnalystAuditMetaDto($"{periodDays} hari", filterSummary, 0),
            VerifiedFacts: $"Permintaan \"{(question.Length > 90 ? question[..90] + "..." : question)}\" meminta perubahan data langsung. Demi keamanan catatan toko, tidak ada data yang diubah.",
            Recommendation: "Silakan gunakan tombol **Cek Stok Opname** untuk menyesuaikan stok fisik atau **Buat Draf Belanja** untuk menyiapkan PO secara aman.",
            ShowOpnameAction: true,
            ToolsUsed: []);

    public static bool IsDateOrTimeQuestion(string q)
    {
        if (ContainsAny(q, "penjualan", "omzet", "laba", "stok", "opname", "po", "piutang", "hutang"))
            return false;
        return ContainsAny(q, "tanggal berapa", "tgl berapa", "hari apa", "jam berapa", "pukul berapa", "tahun berapa", "bulan apa")
               || (q.Contains("hari ini") && ContainsAny(q, "tanggal", "hari", "bulan", "tahun"))
               || q.Trim() is "tanggal" or "hari ini" or "jam" or "waktu";
    }

    private static readonly HashSet<string> GreetingTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "halo", "hai", "hello", "hi", "pagi", "siang", "sore", "malam",
        "selamat", "makasih", "terima", "kasih", "thanks", "thank", "you",
        "tes", "test", "ping", "assalamualaikum", "permisi", "oke", "ok", "siap", "baik"
    };

    public static bool IsGreetingQuestion(string q)
    {
        var clean = Regex.Replace(q ?? string.Empty, @"[^a-zA-Z\s]", " ").Trim().ToLowerInvariant();
        if (clean.Length == 0) return false;
        var words = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length is >= 1 and <= 5 && words.All(w => GreetingTokens.Contains(w));
    }

    public static string? TryAnswerTradeArithmetic(string question)
    {
        var q = question.ToLowerInvariant();
        if (!ContainsAny(q, "margin", "untung", "laba") || !q.Contains("modal"))
            return null;

        var nums = new List<decimal>();
        foreach (Match m in NumberRegex.Matches(question.Replace(".", "")))
        {
            var token = m.Value.Replace(",", ".");
            if (decimal.TryParse(token, NumberStyles.Any, CultureInfo.InvariantCulture, out var val))
                nums.Add(val);
        }
        if (nums.Count < 2) return null;

        decimal modal = nums[0];
        decimal jual = nums[1];
        decimal untung = jual - modal;
        decimal pctJual = jual > 0 ? (untung / jual) * 100m : 0m;
        decimal pctModal = modal > 0 ? (untung / modal) * 100m : 0m;

        return $"""
            Berikut hasil hitungan cepatnya:
            - Modal beli: **{AiAnalystResponseParser.FormatRupiah(modal)}**
            - Harga jual: **{AiAnalystResponseParser.FormatRupiah(jual)}**
            - Selisih untung: **{AiAnalystResponseParser.FormatRupiah(untung)}**
            - Persen untung dari harga jual: **{pctJual.ToString("0.0", CultureInfo.InvariantCulture)}%** (dari modal: **{pctModal.ToString("0.0", CultureInfo.InvariantCulture)}%**)
            """;
    }

    private static bool ContainsAny(string text, params string[] terms) =>
        terms.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
}
