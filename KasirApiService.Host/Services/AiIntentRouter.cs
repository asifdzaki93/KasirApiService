using System.Text.RegularExpressions;
using KasirApiService.Host.Controllers;

namespace KasirApiService.Host.Services;

public enum AiIntentKind
{
    DirectGeneral,
    StrategicDiscussion,
    AppGuide,
    ActivePageOrPdf,
    InventoryAndOpname,
    SalesAndMargin,
    PurchasingAndReorder,
    FinanceApArGiro,
    LookupOrAudit,
    WebSearch
}

public enum AiToolChoiceMode
{
    None,
    Auto,
    Required
}

public sealed record AiIntentPlan(
    AiIntentKind Intent,
    AiToolChoiceMode ToolChoice,
    IReadOnlyList<string> AllowedTools,
    bool RequiresStoreData,
    bool IsStrategicDiscussion,
    bool BindPageContextDates,
    string? ExtractedDocRef,
    string? CleanSearchKeyword,
    string ReasoningLabel);

/// <summary>
/// Intent Router deterministik sebelum memanggil LLM:
/// menentukan kapan AI jawab langsung tanpa tool (ToolChoice.None),
/// kapan wajib memanggil tool tertentu (ToolChoice.Required), dan menyaring hanya 1-5 tool relevan
/// untuk mencegah Tool Selection Hallucination.
/// </summary>
public static class AiIntentRouter
{
    public static readonly Regex DocRefRegex = new(
        @"\b(TS|TR|PO|PR|RB|KN|KR|SO|SK|ST)(?=[A-Z0-9\-]*\d)[A-Z0-9\-]{4,}\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TradeMathRegex = new(
        @"\d+(?:[.,]\d+)?",
        RegexOptions.Compiled);

    public static AiIntentPlan Route(
        string question,
        AnalystPageContextDto? pageContext,
        bool includeWebSearch,
        IReadOnlyList<AnalystHistoryTurn>? history = null)
    {
        var raw = (question ?? string.Empty).Trim();
        var q = raw.ToLowerInvariant();
        var docMatch = DocRefRegex.Match(raw);
        var extractedDocRef = docMatch.Success ? docMatch.Value.ToUpperInvariant() : null;

        // 1. Pertanyaan panduan pemakaian / letak menu / shortcut / error alur aplikasi -> wajib search_app_guide
        if (IsAppGuideIntent(q))
        {
            return new AiIntentPlan(
                Intent: AiIntentKind.AppGuide,
                ToolChoice: AiToolChoiceMode.Required,
                AllowedTools: ["search_app_guide"],
                RequiresStoreData: false,
                IsStrategicDiscussion: false,
                BindPageContextDates: false,
                ExtractedDocRef: extractedDocRef,
                CleanSearchKeyword: raw,
                ReasoningLabel: "Mencari panduan fitur aplikasi");
        }

        // 2. Rujukan eksplisit ke halaman/PDF/dokumen/transaksi aktif atau menyebut nomor transaksi TS/PO/KN...
        bool refersCurrentScreen = ContainsAny(q,
            "pdf ini", "isi pdf", "dokumen ini", "struk ini", "faktur ini", "nota ini", "surat jalan ini",
            "halaman ini", "data ini", "laporan ini", "ringkas ini", "jelaskan ini", "jelaskan isi",
            "item ini", "baris ini", "transaksi ini", "po ini", "yang saya pilih", "yang dipilih", "daftar ini",
            "tabel ini");

        if (extractedDocRef is not null)
        {
            return new AiIntentPlan(
                Intent: AiIntentKind.ActivePageOrPdf,
                ToolChoice: AiToolChoiceMode.Required,
                AllowedTools: ["query_transaction_detail", "query_sales_and_margin", "query_purchasing_and_suppliers"],
                RequiresStoreData: true,
                IsStrategicDiscussion: IsStrategicPrompt(q),
                BindPageContextDates: true,
                ExtractedDocRef: extractedDocRef,
                CleanSearchKeyword: extractedDocRef,
                ReasoningLabel: $"Membaca detail dokumen {extractedDocRef}");
        }

        if (refersCurrentScreen && pageContext is not null)
        {
            var tools = new List<string>();
            if (!string.IsNullOrWhiteSpace(pageContext.ReportKey))
                tools.Add("query_report_dataset");
            if (!string.IsNullOrWhiteSpace(pageContext.DocumentRef))
                tools.Add("query_transaction_detail");

            if (tools.Count > 0)
            {
                return new AiIntentPlan(
                    Intent: AiIntentKind.ActivePageOrPdf,
                    ToolChoice: AiToolChoiceMode.Required,
                    AllowedTools: tools,
                    RequiresStoreData: true,
                    IsStrategicDiscussion: IsStrategicPrompt(q),
                    BindPageContextDates: true,
                    ExtractedDocRef: pageContext.DocumentRef,
                    CleanSearchKeyword: null,
                    ReasoningLabel: "Membaca data laporan/dokumen aktif");
            }

            // Halaman non-PDF tanpa ReportKey/DocumentRef (mis. Master/Inventori/Keuangan):
            // kontekstual ke domain halaman itu
            var pageScopedTools = ResolveToolsForPageKey(pageContext.PageKey);
            return new AiIntentPlan(
                Intent: AiIntentKind.ActivePageOrPdf,
                ToolChoice: AiToolChoiceMode.Auto,
                AllowedTools: pageScopedTools,
                RequiresStoreData: false, // Konteks halaman bisa sudah memuat VisibleRowsSample/SelectedEntitySummary
                IsStrategicDiscussion: IsStrategicPrompt(q),
                BindPageContextDates: true,
                ExtractedDocRef: null,
                CleanSearchKeyword: null,
                ReasoningLabel: $"Menganalisis konteks {pageContext.PageTitle}");
        }

        // 3. Pertanyaan langsung tanpa tool (sapaan, tanggal/jam, hitung dagang murni)
        if (AiAnalystOrchestratorService.IsGreetingQuestion(q) || AiAnalystOrchestratorService.IsDateOrTimeQuestion(q))
        {
            return new AiIntentPlan(
                Intent: AiIntentKind.DirectGeneral,
                ToolChoice: AiToolChoiceMode.None,
                AllowedTools: [],
                RequiresStoreData: false,
                IsStrategicDiscussion: false,
                BindPageContextDates: false,
                ExtractedDocRef: null,
                CleanSearchKeyword: null,
                ReasoningLabel: "Jawaban langsung");
        }

        if (IsPureTradeArithmetic(q, raw))
        {
            return new AiIntentPlan(
                Intent: AiIntentKind.DirectGeneral,
                ToolChoice: AiToolChoiceMode.None,
                AllowedTools: [],
                RequiresStoreData: false,
                IsStrategicDiscussion: true,
                BindPageContextDates: false,
                ExtractedDocRef: null,
                CleanSearchKeyword: null,
                ReasoningLabel: "Simulasi hitungan dagang");
        }

        // 4. Pencarian Web eksplisit (bila diaktifkan dan user minta tren/referensi luar)
        if (includeWebSearch && ContainsAny(q, "internet", "web", "google", "tren pasar", "harga pasaran", "berita", "regulasi", "pajak terbaru", "aturan umkm"))
        {
            return new AiIntentPlan(
                Intent: AiIntentKind.WebSearch,
                ToolChoice: AiToolChoiceMode.Auto,
                AllowedTools: ["web_search", "get_current_datetime", "query_store_overview_and_alerts"],
                RequiresStoreData: false,
                IsStrategicDiscussion: IsStrategicPrompt(q),
                BindPageContextDates: false,
                ExtractedDocRef: null,
                CleanSearchKeyword: raw,
                ReasoningLabel: "Mencari referensi eksternal");
        }

        // 5. Diskusi Strategis Owner (strategi omzet, margin, dead stock, modal terbatas, evaluasi toko, brainstorming)
        if (IsStrategicPrompt(q))
        {
            bool pureConcept = ContainsAny(q, "secara umum", "konsep", "teori", "bedanya", "pilih mana") &&
                               !ContainsAny(q, "toko saya", "toko kita", "toko ini", "bulan ini", "minggu ini", "hari ini", "stok", "omzet", "kas", "piutang", "hutang", "margin", "barang");

            if (pureConcept)
            {
                return new AiIntentPlan(
                    Intent: AiIntentKind.StrategicDiscussion,
                    ToolChoice: AiToolChoiceMode.None,
                    AllowedTools: [],
                    RequiresStoreData: false,
                    IsStrategicDiscussion: true,
                    BindPageContextDates: false,
                    ExtractedDocRef: null,
                    CleanSearchKeyword: null,
                    ReasoningLabel: "Diskusi strategi bisnis");
            }

            // Diskusi strategi berbasis data toko nyata -> bekali 5 tool inti lintas domain
            var stratTools = new List<string>
            {
                "query_store_overview_and_alerts",
                "query_sales_and_margin",
                "query_finance_and_cashflow",
                "compute_reorder_and_best_sellers",
                "query_inventory_and_stock"
            };
            if (includeWebSearch) stratTools.Add("web_search");

            return new AiIntentPlan(
                Intent: AiIntentKind.StrategicDiscussion,
                ToolChoice: AiToolChoiceMode.Auto,
                AllowedTools: stratTools,
                RequiresStoreData: !HasNumericHistoryContext(history),
                IsStrategicDiscussion: true,
                BindPageContextDates: false,
                ExtractedDocRef: null,
                CleanSearchKeyword: null,
                ReasoningLabel: "Menganalisis data toko & menyusun strategi");
        }

        // 6. Domain Bisnis Spesifik (Subset 2-4 tool tajam per domain)
        if (ContainsAny(q, "kas ", "buku kas", "petty cash", "mutasi kas", "kasir", "setoran", "shift", "bilyet", "giro", "uang laci", "arus kas", "cashflow", "saldo kas", "saldo bank"))
        {
            return new AiIntentPlan(
                Intent: AiIntentKind.FinanceApArGiro,
                ToolChoice: AiToolChoiceMode.Required,
                AllowedTools: ["query_finance_and_cashflow", "query_receivables_and_payables", "query_store_overview_and_alerts"],
                RequiresStoreData: true,
                IsStrategicDiscussion: false,
                BindPageContextDates: false,
                ExtractedDocRef: null,
                CleanSearchKeyword: null,
                ReasoningLabel: "Mengecek arus kas, shift & giro");
        }

        if (ContainsAny(q, "piutang", "hutang", "utang", "jatuh tempo", "cicilan", "tagihan", "belum lunas", "kredit pelanggan"))
        {
            return new AiIntentPlan(
                Intent: AiIntentKind.FinanceApArGiro,
                ToolChoice: AiToolChoiceMode.Required,
                AllowedTools: ["query_receivables_and_payables", "query_finance_and_cashflow", "search_store_data"],
                RequiresStoreData: true,
                IsStrategicDiscussion: false,
                BindPageContextDates: false,
                ExtractedDocRef: null,
                CleanSearchKeyword: null,
                ReasoningLabel: "Mengecek piutang & hutang");
        }

        if (ContainsAny(q, "saran po", "draft po", "draf po", "kulakan", "restock", "reorder", "belanja barang", "perlu beli", "harus beli", "stok menipis", "stok kritis", "hampir habis"))
        {
            return new AiIntentPlan(
                Intent: AiIntentKind.PurchasingAndReorder,
                ToolChoice: AiToolChoiceMode.Required,
                AllowedTools: ["compute_reorder_and_best_sellers", "query_inventory_and_stock", "query_purchasing_and_suppliers"],
                RequiresStoreData: true,
                IsStrategicDiscussion: false,
                BindPageContextDates: false,
                ExtractedDocRef: null,
                CleanSearchKeyword: null,
                ReasoningLabel: "Menyusun analisis restock & draf PO");
        }

        if (ContainsAny(q, "pembelian", "order po", "po ", "pemasok", "supplier", "harga beli", "konsinyasi", "retur beli"))
        {
            return new AiIntentPlan(
                Intent: AiIntentKind.PurchasingAndReorder,
                ToolChoice: AiToolChoiceMode.Required,
                AllowedTools: ["query_purchasing_and_suppliers", "query_receivables_and_payables", "search_store_data"],
                RequiresStoreData: true,
                IsStrategicDiscussion: false,
                BindPageContextDates: false,
                ExtractedDocRef: null,
                CleanSearchKeyword: ExtractEntityKeyword(raw),
                ReasoningLabel: "Mengecek pembelian & pemasok");
        }

        if (ContainsAny(q, "opname", "selisih stok", "stok minus", "modal nol", "modal kosong", "harga rugi", "kesehatan data", "audit data"))
        {
            return new AiIntentPlan(
                Intent: AiIntentKind.InventoryAndOpname,
                ToolChoice: AiToolChoiceMode.Required,
                AllowedTools: ["query_stock_opname_progress", "get_data_health_audit", "query_inventory_and_stock"],
                RequiresStoreData: true,
                IsStrategicDiscussion: false,
                BindPageContextDates: false,
                ExtractedDocRef: null,
                CleanSearchKeyword: null,
                ReasoningLabel: "Mengecek opname & kesehatan stok");
        }

        if (ContainsAny(q, "gudang", "kartu stok", "kedaluwarsa", "kadaluarsa", "expired", "stok ", "persediaan", "dead stock", "barang mati", "over stok"))
        {
            return new AiIntentPlan(
                Intent: AiIntentKind.InventoryAndOpname,
                ToolChoice: AiToolChoiceMode.Required,
                AllowedTools: ["query_inventory_and_stock", "query_report_dataset", "query_store_overview_and_alerts"],
                RequiresStoreData: true,
                IsStrategicDiscussion: false,
                BindPageContextDates: false,
                ExtractedDocRef: null,
                CleanSearchKeyword: ExtractEntityKeyword(raw),
                ReasoningLabel: "Mengecek data stok & persediaan");
        }

        if (ContainsAny(q, "omzet", "penjualan", "jual", "laba", "untung", "margin", "laris", "terlaris", "komisi", "per jam", "divisi"))
        {
            return new AiIntentPlan(
                Intent: AiIntentKind.SalesAndMargin,
                ToolChoice: AiToolChoiceMode.Required,
                AllowedTools: ["query_sales_and_margin", "query_store_overview_and_alerts", "query_report_dataset"],
                RequiresStoreData: true,
                IsStrategicDiscussion: false,
                BindPageContextDates: false,
                ExtractedDocRef: null,
                CleanSearchKeyword: null,
                ReasoningLabel: "Menghitung penjualan & keuntungan");
        }

        // 7. Fallback niat umum / pencarian entitas / follow-up multi-turn
        bool isFollowUp = history is { Count: > 0 } && ContainsAny(q,
            "itu", "tadi", "nomor", "baris", "lanjut", "detailnya", "kenapa", "mengapa", "bandingkan", "selanjutnya", "opsi", "jelaskan");

        var defaultTools = new List<string>
        {
            "search_store_data",
            "query_store_overview_and_alerts",
            "query_inventory_and_stock",
            "query_sales_and_margin"
        };
        if (includeWebSearch) defaultTools.Add("web_search");

        return new AiIntentPlan(
            Intent: AiIntentKind.LookupOrAudit,
            ToolChoice: isFollowUp ? AiToolChoiceMode.Auto : AiToolChoiceMode.Auto,
            AllowedTools: defaultTools,
            RequiresStoreData: !isFollowUp && ContainsAny(q, "berapa", "daftar", "cek", "lihat", "siapa", "mana", "jumlah", "total"),
            IsStrategicDiscussion: isFollowUp || IsStrategicPrompt(q),
            BindPageContextDates: false,
            ExtractedDocRef: null,
            CleanSearchKeyword: ExtractEntityKeyword(raw),
            ReasoningLabel: isFollowUp ? "Melanjutkan analisis percakapan" : "Mencari informasi toko");
    }

    public static bool IsAppGuideIntent(string q) =>
        ContainsAny(q,
            "cara ", "bagaimana ", "gimana ", "langkah ", "tutorial", "panduan",
            "dimana", "di mana", "letak menu", "menu untuk", "bingung", "bantuan",
            "shortcut", "tombol ", "apakah bisa", "bisa tidak", "setting ", "pengaturan ")
        && !ContainsAny(q, "cara menaikkan", "cara meningkatkan", "cara mengurangi", "cara mengatasi", "strategi", "omzet naik", "untung tipis", "biar laris");

    public static bool IsStrategicPrompt(string q) =>
        ContainsAny(q,
            "strategi", "saran bisnis", "menurutmu", "menurut anda", "pendapat", "rekomendasi bisnis",
            "solusi", "atasi", "mengatasi", "naikkan", "menaikkan", "tingkatkan", "meningkatkan",
            "kenapa untung", "kenapa sepi", "kenapa omzet", "laba tipis", "margin tipis", "rugi",
            "dead stock", "stok mati", "menumpuk", "lambat laku", "slow moving",
            "modal terbatas", "alokasi modal", "prioritas", "ekspansi", "cabang baru",
            "promo apa", "bundling", "diskon atau", "tebus murah", "retensi", "pelanggan loyal",
            "sehat atau tidak", "kondisi keuangan", "evaluasi bisnis", "evaluasi toko",
            "diskusi", "brainstorm", "ide jualan", "ide promo", "rencana", "simulasi", "bagusnya gimana");

    public static string ExtractEntityKeyword(string question)
    {
        var cleaned = Regex.Replace(
            question,
            @"\b(tolong|coba|dong|ya|kah|cari|carikan|temukan|cek|cekkan|lihat|tampilkan|info|data|daftar|pelanggan|member|karyawan|staf|pemasok|supplier|barang|produk|yang|dengan|paling|terbanyak|tertinggi|aktif|masih|punya|ada|apa|siapa|mana|berapa|tolong|saya|toko|ini)\b",
            " ",
            RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"[^\w\s\-]", " ");
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
        return cleaned.Length > 40 ? cleaned[..40].Trim() : cleaned;
    }

    private static bool IsPureTradeArithmetic(string q, string raw)
    {
        if (ContainsAny(q, "omzet", "toko", "penjualan", "stok", "laporan", "hari ini", "bulan ini", "pelanggan", "pemasok"))
            return false;
        if (!ContainsAny(q, "margin", "untung", "laba", "diskon", "markup", "mark-up", "modal"))
            return false;
        return TradeMathRegex.Matches(raw.Replace(".", "")).Count >= 2;
    }

    private static bool HasNumericHistoryContext(IReadOnlyList<AnalystHistoryTurn>? history) =>
        history is { Count: > 0 } &&
        history.Any(h => string.Equals(h.Role, "assistant", StringComparison.OrdinalIgnoreCase) &&
                         (h.Content.Contains("Rp ", StringComparison.Ordinal) || h.Content.Contains('|')));

    private static List<string> ResolveToolsForPageKey(string? pageKey) => (pageKey?.Trim().ToLowerInvariant()) switch
    {
        "reports" or "pdf-reports" => ["query_report_dataset", "query_sales_and_margin"],
        "sales" or "sales-return" => ["query_sales_and_margin", "query_receivables_and_payables", "query_transaction_detail"],
        "purchasing" or "purchase-entry" or "consignment-entry" or "purchase-return" => ["query_purchasing_and_suppliers", "compute_reorder_and_best_sellers", "query_transaction_detail"],
        "inventory" or "stock-opname" => ["query_inventory_and_stock", "query_stock_opname_progress", "get_data_health_audit"],
        "finance" => ["query_finance_and_cashflow", "query_receivables_and_payables"],
        "master" => ["search_store_data", "get_data_health_audit", "query_inventory_and_stock"],
        _ => ["query_store_overview_and_alerts", "search_store_data"]
    };

    private static bool ContainsAny(string text, params string[] terms) =>
        terms.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
}

