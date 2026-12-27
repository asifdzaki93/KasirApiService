using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KasirApiService.Host.Services;

public sealed class AiConfigData
{
    public bool Enabled { get; set; }
    public string SumopodBaseUrl { get; set; } = "https://ai.sumopod.com";
    public string SumopodModel { get; set; } = "gpt-4o-mini";
    public string SumopodVisionModel { get; set; } = "gpt-4o-mini";
    public string SumopodApiKeyEncrypted { get; set; } = string.Empty;
    public string TavilyApiKeyEncrypted { get; set; } = string.Empty;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed record AiConfigMaskedResponse(
    bool Enabled,
    string SumopodBaseUrl,
    string SumopodModel,
    string SumopodVisionModel,
    bool HasSumopodKey,
    string SumopodKeyMasked,
    bool HasTavilyKey,
    string TavilyKeyMasked,
    DateTime UpdatedAt);

public sealed record UpdateAiConfigRequest(
    bool Enabled,
    string? SumopodBaseUrl,
    string? SumopodModel,
    string? SumopodVisionModel,
    string? SumopodApiKey,
    string? TavilyApiKey,
    bool ClearSumopodKey = false,
    bool ClearTavilyKey = false);

public sealed record AiStatusResponse(
    bool Enabled,
    bool HasSumopodKey,
    bool HasTavilyKey,
    string SumopodModel,
    string SumopodVisionModel);

/// <summary>
/// Penyimpanan terpusat konfigurasi & API Key AI (Sumopod & Tavily) terenkripsi DPAPI di server.
/// Tidak pernah mengembalikan API key plaintext ke klien.
/// </summary>
public sealed class AiConfigService
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SIMPOS-KasirApiService-AI-v1");
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _filePath;
    private readonly object _lock = new();
    private AiConfigData? _cache;

    public AiConfigService(string? customPath = null)
    {
        _filePath = customPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "KasirApiService",
            "ai_config.json");
    }

    public AiConfigMaskedResponse GetMasked()
    {
        lock (_lock)
        {
            var cfg = LoadLocked();
            var spKey = Decrypt(cfg.SumopodApiKeyEncrypted);
            var tvKey = Decrypt(cfg.TavilyApiKeyEncrypted);
            return new AiConfigMaskedResponse(
                cfg.Enabled,
                cfg.SumopodBaseUrl,
                cfg.SumopodModel,
                cfg.SumopodVisionModel,
                !string.IsNullOrWhiteSpace(spKey),
                MaskKey(spKey),
                !string.IsNullOrWhiteSpace(tvKey),
                MaskKey(tvKey),
                cfg.UpdatedAt);
        }
    }

    public AiStatusResponse GetStatus()
    {
        lock (_lock)
        {
            var cfg = LoadLocked();
            return new AiStatusResponse(
                cfg.Enabled,
                !string.IsNullOrWhiteSpace(Decrypt(cfg.SumopodApiKeyEncrypted)),
                !string.IsNullOrWhiteSpace(Decrypt(cfg.TavilyApiKeyEncrypted)),
                cfg.SumopodModel,
                cfg.SumopodVisionModel);
        }
    }

    public (AiConfigData Config, string SumopodKey, string TavilyKey) GetDecryptedForServer()
    {
        lock (_lock)
        {
            var cfg = LoadLocked();
            return (cfg, Decrypt(cfg.SumopodApiKeyEncrypted), Decrypt(cfg.TavilyApiKeyEncrypted));
        }
    }

    public AiConfigMaskedResponse Update(UpdateAiConfigRequest req)
    {
        lock (_lock)
        {
            var cfg = LoadLocked();
            cfg.Enabled = req.Enabled;
            if (!string.IsNullOrWhiteSpace(req.SumopodBaseUrl))
                cfg.SumopodBaseUrl = req.SumopodBaseUrl.Trim().TrimEnd('/');
            if (!string.IsNullOrWhiteSpace(req.SumopodModel))
                cfg.SumopodModel = req.SumopodModel.Trim();
            if (!string.IsNullOrWhiteSpace(req.SumopodVisionModel))
                cfg.SumopodVisionModel = req.SumopodVisionModel.Trim();

            if (req.ClearSumopodKey)
                cfg.SumopodApiKeyEncrypted = string.Empty;
            else if (!string.IsNullOrWhiteSpace(req.SumopodApiKey) && !req.SumopodApiKey.Contains('•'))
                cfg.SumopodApiKeyEncrypted = Encrypt(req.SumopodApiKey.Trim());

            if (req.ClearTavilyKey)
                cfg.TavilyApiKeyEncrypted = string.Empty;
            else if (!string.IsNullOrWhiteSpace(req.TavilyApiKey) && !req.TavilyApiKey.Contains('•'))
                cfg.TavilyApiKeyEncrypted = Encrypt(req.TavilyApiKey.Trim());

            cfg.UpdatedAt = DateTime.UtcNow;
            SaveLocked(cfg);
            _cache = cfg;
        }
        return GetMasked();
    }

    public static string MaskKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return string.Empty;
        var t = key.Trim();
        if (t.Length <= 8) return "••••••••";
        return $"{t[..3]}••••{t[^4..]}";
    }

    private AiConfigData LoadLocked()
    {
        if (_cache is not null) return _cache;
        try
        {
            if (File.Exists(_filePath))
            {
                var parsed = JsonSerializer.Deserialize<AiConfigData>(File.ReadAllText(_filePath));
                if (parsed is not null)
                {
                    _cache = parsed;
                    return _cache;
                }
            }
        }
        catch
        {
            // Fallback default jika file gagal dibaca.
        }
        _cache = new AiConfigData();
        return _cache;
    }

    private void SaveLocked(AiConfigData cfg)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var tmp = _filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, JsonOpts));
        File.Move(tmp, _filePath, overwrite: true);
    }

    private static string Encrypt(string plain)
    {
        var bytes = Encoding.UTF8.GetBytes(plain);
        try
        {
            var enc = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.LocalMachine);
            return "dpapi:" + Convert.ToBase64String(enc);
        }
        catch
        {
            var enc = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
            return "dpapiu:" + Convert.ToBase64String(enc);
        }
    }

    private static string Decrypt(string stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return string.Empty;
        try
        {
            if (stored.StartsWith("dpapi:", StringComparison.Ordinal))
            {
                var raw = Convert.FromBase64String(stored[6..]);
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(raw, Entropy, DataProtectionScope.LocalMachine));
            }
            if (stored.StartsWith("dpapiu:", StringComparison.Ordinal))
            {
                var raw = Convert.FromBase64String(stored[7..]);
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(raw, Entropy, DataProtectionScope.CurrentUser));
            }
        }
        catch
        {
            return string.Empty;
        }
        return string.Empty;
    }
}

