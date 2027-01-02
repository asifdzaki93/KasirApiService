using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KasirApiService.Core.Config;

namespace KasirApiService.Host.Services;

/// <summary>
/// Menyimpan pengaturan toko tambahan yang tidak memiliki kolom native di tabel SETING Firebird 2.5
/// agar skema DATA.FDB tetap 100% kompatibel dengan KASIR.exe sambil menyinkronkan Desktop, Android, &amp; Setting.ini.
/// </summary>
public sealed class ExtendedSettingsStore : IExtendedSettingsProvider
{
    private static readonly HashSet<string> ExtendedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "npwp",
        "pemilik",
        "headerStruk3",
        "ukuranKertasStruk",
        "cetakLogoStruk",
        "autoCetakStruk",
        "pelangganDefault",
        "pemasokDefault",
        "cabangDefault",
        "printerDefault",
        "satuanDefault",
        "blockBelowCost",
        "aktifMultiSatuan",
        "tampilHrgGrosir",
        "ppnPersen",
        "modePembulatan",
        "bulatkanAdminBank",
        "pembulatanAdminBank",
        "modePembulatanAdminBank",
        "masaAktifMemberBulan",
        "posisiCabang",
        "proteksiDeleteKasir",
        "simpanHrgJualBarang",
        "updateJmlBarangSama",
        "tampilBhpTransaksi",
        "aktifHargaBertingkat",
        "aktifDualDisplay",
        "aktifAndroidOnline",
        "maxCari",
        "companyLogoFile",
        "financialCutoffDay",
        "fiscalYearStartMonth",
        "productApiBaseUrl",
        "productApiKey",
        "googleCseApiKey",
        "googleCseCx"
    };

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly byte[] SecretEntropy = Encoding.UTF8.GetBytes("SIMPOS-KasirApiService-Ext-v1");
    public const string DpapiPrefix = "dpapi:";
    private readonly string _filePath;
    private readonly string? _settingIniPath;
    private readonly bool _syncWithSettingIni;
    private readonly object _lock = new();
    private Dictionary<string, string>? _cache;
    private DateTime _lastLoadedWriteUtc = DateTime.MinValue;

    public static string ProtectSecret(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return string.Empty;
        if (plain.StartsWith(DpapiPrefix, StringComparison.Ordinal)) return plain;
        var bytes = Encoding.UTF8.GetBytes(plain);
        var enc = ProtectedData.Protect(bytes, SecretEntropy, DataProtectionScope.LocalMachine);
        return DpapiPrefix + Convert.ToBase64String(enc);
    }

    public static string UnprotectSecret(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return string.Empty;
        if (!stored.StartsWith(DpapiPrefix, StringComparison.Ordinal)) return stored;
        try
        {
            var enc = Convert.FromBase64String(stored[DpapiPrefix.Length..]);
            var plain = ProtectedData.Unprotect(enc, SecretEntropy, DataProtectionScope.LocalMachine);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return string.Empty;
        }
    }

    public bool SettingIniSynced => _syncWithSettingIni && SettingIniSyncHelper.FindSettingIniPath(_settingIniPath) is not null;
    public string? SettingIniPath => _syncWithSettingIni ? SettingIniSyncHelper.FindSettingIniPath(_settingIniPath) : null;

    public ExtendedSettingsStore(string? customPath = null)
        : this(customPath, settingIniPath: null, syncWithSettingIni: false)
    {
    }

    public ExtendedSettingsStore(string? customPath, string? settingIniPath, bool syncWithSettingIni)
    {
        _filePath = customPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "KasirApiService",
            "store_ext_settings.json");
        _settingIniPath = settingIniPath;
        _syncWithSettingIni = syncWithSettingIni;
    }

    public static bool IsExtendedKey(string key) => ExtendedKeys.Contains(key);

    public IReadOnlyDictionary<string, string> GetAll()
    {
        lock (_lock)
        {
            EnsureLoaded();
            return new Dictionary<string, string>(_cache!, StringComparer.OrdinalIgnoreCase);
        }
    }

    public bool GetBool(string key, bool fallback = false)
    {
        var raw = GetString(key, string.Empty);
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        if (int.TryParse(raw.Trim(), out var iv)) return iv != 0;
        return bool.TryParse(raw.Trim(), out var bv) ? bv : fallback;
    }

    public decimal GetDecimal(string key, decimal fallback = 0m)
    {
        var raw = GetString(key, string.Empty);
        return decimal.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : fallback;
    }

    public int GetInt(string key, int fallback = 0)
    {
        var raw = GetString(key, string.Empty);
        return int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }

    public string GetString(string key, string fallback = "")
    {
        lock (_lock)
        {
            EnsureLoaded();
            return _cache!.TryGetValue(key, out var v) ? v : fallback;
        }
    }

    public void MergeUpdate(IReadOnlyDictionary<string, string?> updates)
    {
        lock (_lock)
        {
            EnsureLoaded();
            bool changed = false;
            foreach (var (key, value) in updates)
            {
                if (!ExtendedKeys.Contains(key)) continue;
                var canonical = ExtendedKeys.First(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
                _cache![canonical] = value ?? string.Empty;
                changed = true;
            }
            if (changed) SaveLocked();
            if (_syncWithSettingIni)
                SettingIniSyncHelper.WriteApplicationFlags(updates, _settingIniPath);
        }
    }

    public void RemoveKeys(IEnumerable<string> keys)
    {
        lock (_lock)
        {
            EnsureLoaded();
            bool changed = false;
            foreach (var key in keys)
            {
                if (_cache!.Remove(key))
                    changed = true;
            }
            if (changed) SaveLocked();
        }
    }

    private void EnsureLoaded()
    {
        bool fileExists = File.Exists(_filePath);
        var currentWriteUtc = fileExists ? File.GetLastWriteTimeUtc(_filePath) : DateTime.MinValue;
        if (_cache is not null && currentWriteUtc == _lastLoadedWriteUtc)
            return;

        _cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ukuranKertasStruk"] = "58",
            ["pelangganDefault"] = "Tunai",
            ["satuanDefault"] = "PCS",
            ["ppnPersen"] = "0",
            ["modePembulatan"] = "KEATAS",
            ["masaAktifMemberBulan"] = "12",
            ["aktifMultiSatuan"] = "1",
            ["cetakLogoStruk"] = "0",
            ["autoCetakStruk"] = "0",
            ["blockBelowCost"] = "0",
            ["tampilHrgGrosir"] = "0",
            ["posisiCabang"] = "001-Pusat",
            ["proteksiDeleteKasir"] = "0",
            ["simpanHrgJualBarang"] = "0",
            ["updateJmlBarangSama"] = "1",
            ["tampilBhpTransaksi"] = "0",
            ["aktifHargaBertingkat"] = "0",
            ["aktifDualDisplay"] = "0",
            ["aktifAndroidOnline"] = "0",
            ["maxCari"] = "100",
            ["financialCutoffDay"] = "1",
            ["fiscalYearStartMonth"] = "1"
        };

        // 1. Seed 7 flag [Application] langsung dari Setting.ini milik KASIR.exe jika tersedia
        if (_syncWithSettingIni)
        {
            var iniFlags = SettingIniSyncHelper.ReadApplicationFlags(_settingIniPath);
            foreach (var (k, v) in iniFlags)
            {
                _cache[k] = v;
            }
        }

        // 2. Overlay nilai tersimpan di store_ext_settings.json (non-INI & override yang sudah disimpan)
        try
        {
            if (fileExists)
            {
                var raw = File.ReadAllText(_filePath);
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(raw);
                if (parsed is not null)
                {
                    foreach (var (k, v) in parsed)
                    {
                        if (ExtendedKeys.Contains(k))
                            _cache[k] = v ?? string.Empty;
                    }
                }
            }
        }
        catch
        {
            // Pertahankan default aman jika file korup / belum siap.
        }
        _lastLoadedWriteUtc = currentWriteUtc;
    }

    private void SaveLocked()
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var tmp = _filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_cache, JsonOpts));
        File.Move(tmp, _filePath, overwrite: true);
        _lastLoadedWriteUtc = File.Exists(_filePath) ? File.GetLastWriteTimeUtc(_filePath) : DateTime.MinValue;
    }
}
