namespace KasirApiService.Host.Controllers;

public sealed record AnalystHistoryTurn(
    string Role,
    string Content);

public sealed record AnalystKpiDto(
    string Label,
    string Value,
    string Tone = "neutral");

public sealed record AnalystAuditMetaDto(
    string Period,
    string ActiveFilters,
    int SampleSizeN);

public sealed record AnalystTableRowDto(
    List<string> Cells,
    string BadgeTone = "neutral");

public sealed record AnalystSuggestedPoLineDto(
    string ItemId,
    string ItemName,
    int Qty,
    string Unit = "PCS",
    decimal EstimatedUnitCost = 0m);

public sealed record AnalystActionLinkDto(
    string Label,
    string TargetRoute,
    string? SubTarget = null,
    string? Glyph = null);

public sealed record AnalystStructuredCardDto(
    string Title,
    string ModeLabel = "Siap",
    bool IsOfflineFallback = false,
    bool IsMutationRefused = false,
    List<string>? DataQualityAlerts = null,
    List<AnalystKpiDto>? Kpis = null,
    AnalystAuditMetaDto? AuditMeta = null,
    string VerifiedFacts = "",
    string EstimatesAndProjections = "",
    List<string>? TableHeaders = null,
    List<AnalystTableRowDto>? TableRows = null,
    string Recommendation = "",
    string SuggestedPoSupplier = "",
    List<AnalystSuggestedPoLineDto>? SuggestedPoLines = null,
    bool ShowOpnameAction = false,
    List<string>? ToolsUsed = null,
    List<AnalystActionLinkDto>? SuggestedActions = null);

public sealed record AnalystPageContextDto(
    string PageKey,
    string PageTitle,
    string? ActiveTab = null,
    string? ActiveFilters = null,
    List<string>? KpiSummary = null,
    string? SelectedEntitySummary = null,
    List<string>? VisibleRowsSample = null,
    string? ReportKey = null,
    string? DateFrom = null,
    string? DateTo = null,
    string? DocumentType = null,
    string? DocumentRef = null);

public sealed record AiAnalystChatRequest(
    string Message,
    bool IncludeWebSearch = false,
    DateTime? From = null,
    DateTime? To = null,
    int PeriodDays = 30,
    string? Warehouse = null,
    int LeadTimeDays = 5,
    List<AnalystHistoryTurn>? History = null,
    AnalystPageContextDto? PageContext = null);

public sealed record AiAnalystChatResponse(
    string Answer,
    string Model,
    bool UsedStoreContext,
    bool UsedWebSearch,
    List<string> Sources,
    AnalystStructuredCardDto? Card = null,
    List<string>? ToolsUsed = null,
    bool IsOfflineFallback = false);
