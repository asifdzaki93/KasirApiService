using System.Text;
using System.Text.Json;

namespace KasirApiService.Host.Services;

public sealed record AiSkillSnapshot(
    string SkillId,
    string DisplayName,
    string Version,
    string PersonaRole,
    string PersonaTone,
    IReadOnlyDictionary<string, string> ToolBoundaries,
    IReadOnlyList<string> StrategicPrinciples,
    IReadOnlyList<string> AntiHallucinationRules,
    IReadOnlyList<string> DirectWithoutTools,
    IReadOnlyList<string> MandatoryGrounding);

/// <summary>
/// Memuat dan memvalidasi skill JSON Asisten Toko BackOffice sebagai sumber kebenaran aturan persona,
/// batas pemakaian tool, dan mode teman diskusi strategis owner.
/// </summary>
public sealed class AiSkillService
{
    private readonly ILogger<AiSkillService>? _logger;
    private readonly string _skillPath;
    private AiSkillSnapshot? _cached;

    public AiSkillService(ILogger<AiSkillService>? logger = null, string? customSkillPath = null)
    {
        _logger = logger;
        _skillPath = customSkillPath ?? Path.Combine(AppContext.BaseDirectory, "Skills", "backoffice_analyst_skill.json");
    }

    public AiSkillSnapshot GetSkill()
    {
        if (_cached is not null)
            return _cached;

        _cached = LoadFromDiskOrFallback();
        return _cached;
    }

    public string BuildSkillGuidanceBlock(IReadOnlyList<string> activeToolNames, bool isStrategicMode)
    {
        var skill = GetSkill();
        var sb = new StringBuilder();

        sb.AppendLine($"PERAN ({skill.DisplayName} v{skill.Version}): {skill.PersonaRole}");
        sb.AppendLine($"GAYA KOMUNIKASI: {skill.PersonaTone}");
        sb.AppendLine("MODE READ-ONLY: Anda hanya bisa membaca data. Tolak perubahan data langsung (arahkan ke Stok Opname / Draf PO / menu terkait).");
        sb.AppendLine();
        sb.AppendLine("ATURAN ANTI-HALUSINASI:");
        foreach (var rule in skill.AntiHallucinationRules)
            sb.AppendLine($"- {rule}");

        if (activeToolNames.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("BATAS PEMAKAIAN ALAT AKTIF (PILIH TEPAT SESUAI TUJUAN):");
            foreach (var name in activeToolNames)
            {
                if (skill.ToolBoundaries.TryGetValue(name, out var boundary))
                    sb.AppendLine($"- {name}: {boundary}");
            }
        }

        if (isStrategicMode && skill.StrategicPrinciples.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("MODE TEMAN DISKUSI STRATEGIS OWNER (AKTIF):");
            foreach (var p in skill.StrategicPrinciples)
                sb.AppendLine($"- {p}");
        }

        return sb.ToString();
    }

    private AiSkillSnapshot LoadFromDiskOrFallback()
    {
        try
        {
            if (File.Exists(_skillPath))
            {
                var raw = File.ReadAllText(_skillPath, Encoding.UTF8);
                return ParseFromJson(raw);
            }

            var asm = typeof(AiSkillService).Assembly;
            var resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("backoffice_analyst_skill.json", StringComparison.OrdinalIgnoreCase));
            if (resName is not null)
            {
                using var stream = asm.GetManifestResourceStream(resName);
                if (stream is not null)
                {
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    return ParseFromJson(reader.ReadToEnd());
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Gagal membaca file skill AI di {Path}; memakai definisi bawaan.", _skillPath);
        }

        return BuildDefaultFallback();
    }

    public static AiSkillSnapshot ParseFromJson(string rawJson)
    {
        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        var skillId = GetStr(root, "skill_id", "backoffice_analyst_v2");
        var displayName = GetStr(root, "display_name", "Analis & Partner Strategis Toko");
        var version = GetStr(root, "version", "2.0.0");

        string role = "Asisten Data & Teman Diskusi Strategis Pemilik Toko BackOffice";
        string tone = "Hangat, tajam secara bisnis, praktis, ramah pedagang Indonesia.";
        if (root.TryGetProperty("persona", out var pEl) && pEl.ValueKind == JsonValueKind.Object)
        {
            role = GetStr(pEl, "role", role);
            tone = GetStr(pEl, "tone", tone);
        }

        var boundaries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var direct = new List<string>();
        var mandatory = new List<string>();
        if (root.TryGetProperty("tool_calling_policy", out var polEl) && polEl.ValueKind == JsonValueKind.Object)
        {
            direct.AddRange(GetStrArray(polEl, "direct_response_without_tools"));
            mandatory.AddRange(GetStrArray(polEl, "mandatory_tool_grounding"));
            if (polEl.TryGetProperty("tool_boundaries", out var tbEl) && tbEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in tbEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                        boundaries[prop.Name] = prop.Value.GetString()!;
                }
            }
        }

        var strategic = new List<string>();
        if (root.TryGetProperty("strategic_partner_mode", out var stEl) && stEl.ValueKind == JsonValueKind.Object)
            strategic.AddRange(GetStrArray(stEl, "principles"));

        var antiHal = GetStrArray(root, "anti_hallucination_rules");

        return new AiSkillSnapshot(
            SkillId: skillId,
            DisplayName: displayName,
            Version: version,
            PersonaRole: role,
            PersonaTone: tone,
            ToolBoundaries: boundaries,
            StrategicPrinciples: strategic,
            AntiHallucinationRules: antiHal,
            DirectWithoutTools: direct,
            MandatoryGrounding: mandatory);
    }

    private static AiSkillSnapshot BuildDefaultFallback() => new(
        SkillId: "backoffice_analyst_v2",
        DisplayName: "Analis & Partner Strategis Toko",
        Version: "2.0.0",
        PersonaRole: "Asisten Data & Teman Diskusi Strategis Pemilik Toko BackOffice",
        PersonaTone: "Hangat, tajam secara bisnis, praktis untuk pedagang Indonesia.",
        ToolBoundaries: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        StrategicPrinciples:
        [
            "Tafsirkan arti angka bagi arus kas, perputaran modal, dan laba bersih owner; jangan hanya membacakan tabel.",
            "Berikan diagnosa akar masalah, 2-3 opsi langkah strategis beserta trade-off, dan tutup dengan pertanyaan diskusi lanjutan bila relevan."
        ],
        AntiHallucinationRules:
        [
            "Panggil alat baca sebelum menyebut angka toko nyata; dilarang mengarang angka atau kode barang."
        ],
        DirectWithoutTools: ["Sapaan, tanggal/jam, hitung dagang murni, dan diskusi konsep strategi umum."],
        MandatoryGrounding: ["Semua data toko, isi PDF/transaksi, dan panduan aplikasi wajib memakai tool."]);

    private static string GetStr(JsonElement el, string prop, string fallback) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()!
            : fallback;

    private static List<string> GetStrArray(JsonElement el, string prop)
    {
        var list = new List<string>();
        if (!el.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                list.Add(item.GetString()!.Trim());
        }
        return list;
    }
}

