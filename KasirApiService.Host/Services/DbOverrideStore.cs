using System.Text.Json;
using KasirApiService.Core.Config;

namespace KasirApiService.Host.Services;

public sealed record DbPathOverride(
    string? SettingIniPath = null,
    string? DatabaseLoc = null,
    string? ComputerName = null,
    int? Port = null);

/// <summary>
/// Menyimpan override path Setting.ini / Database Firebird opsional dari teknisi
/// ke %ProgramData%\KasirApiService\db_override.json agar aman saat install di drive non-C:.
/// Prioritas resolusi: appsettings.json/env var &gt; db_override.json &gt; Setting.ini (auto-detect).
/// </summary>
public sealed class DbOverrideStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _filePath;
    private readonly object _lock = new();

    public string FilePath => _filePath;

    public DbOverrideStore(string? customPath = null)
    {
        _filePath = customPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "KasirApiService",
            "db_override.json");
    }

    public DbPathOverride? Load()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_filePath)) return null;
                var raw = File.ReadAllText(_filePath);
                return JsonSerializer.Deserialize<DbPathOverride>(raw);
            }
            catch
            {
                return null;
            }
        }
    }

    public void Save(DbPathOverride data)
    {
        lock (_lock)
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data, JsonOpts));
            File.Move(tmp, _filePath, overwrite: true);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_filePath))
                    File.Delete(_filePath);
            }
            catch { }
        }
    }

    public FirebirdSettings ResolveEffectiveSettings(
        IConfiguration cfg,
        string? searchBaseDir = null,
        bool allowGlobalFallback = true)
    {
        var ov = Load();
        var cfgIni = cfg["Firebird:SettingIniPath"];
        var iniToUse = !string.IsNullOrWhiteSpace(cfgIni) ? cfgIni : ov?.SettingIniPath;

        var fb = SettingIniReader.Load(iniToUse, searchBaseDir, allowGlobalFallback);

        // 2. Override teknisi (db_override.json)
        if (ov is not null)
        {
            if (!string.IsNullOrWhiteSpace(ov.DatabaseLoc))
            {
                fb.DatabaseLoc = ov.DatabaseLoc.Trim();
                fb.DatabaseResolutionSource = "db_override.json";
            }
            if (!string.IsNullOrWhiteSpace(ov.ComputerName))
                fb.ComputerName = ov.ComputerName.Trim();
            if (ov.Port is > 0)
                fb.Port = ov.Port.Value;
        }

        // 3. Explicit appsettings.json / environment variables (prioritas tertinggi — termasuk IntegrationTests)
        if (!string.IsNullOrWhiteSpace(cfg["Firebird:DatabaseLoc"]))
        {
            fb.DatabaseLoc = cfg["Firebird:DatabaseLoc"]!;
            fb.DatabaseResolutionSource = "appsettings/env";
        }
        if (!string.IsNullOrWhiteSpace(cfg["Firebird:ComputerName"]))
            fb.ComputerName = cfg["Firebird:ComputerName"]!;
        if (int.TryParse(cfg["Firebird:Port"], out var cfgPort) && cfgPort > 0)
            fb.Port = cfgPort;

        return fb;
    }
}

