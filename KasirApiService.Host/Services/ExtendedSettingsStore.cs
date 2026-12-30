using System.Globalization;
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
        "companyLogoFile"
    };

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _filePath;
    private readonly string? _settingIniPath;
    private readonly bool _syncWithSettingIni;
    private readonly object _lock = new();
    private Dictionary<string, string>? _cache;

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

    private void EnsureLoaded()
    {
        if (_cache is not null) return;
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
            ["maxCari"] = "100"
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
            if (!File.Exists(_filePath)) return;
            var raw = File.ReadAllText(_filePath);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(raw);
            if (parsed is null) return;
            foreach (var (k, v) in parsed)
            {
                if (ExtendedKeys.Contains(k))
                    _cache[k] = v ?? string.Empty;
            }
        }
        catch
        {
            // Pertahankan default aman jika file korup / belum siap.
        }
    }

    private void SaveLocked()
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var tmp = _filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_cache, JsonOpts));
        File.Move(tmp, _filePath, overwrite: true);
    }
}
