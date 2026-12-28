using System.Text.Json;

namespace KasirApiService.Host.Services;

/// <summary>
/// Menyimpan pengaturan toko tambahan yang tidak memiliki kolom native di tabel SETING Firebird 2.5
/// agar skema DATA.FDB tetap 100% kompatibel dengan KASIR.exe sambil menyinkronkan Desktop & Android.
/// </summary>
public sealed class ExtendedSettingsStore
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
    private readonly object _lock = new();
    private Dictionary<string, string>? _cache;

    public ExtendedSettingsStore(string? customPath = null)
    {
        _filePath = customPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "KasirApiService",
            "store_ext_settings.json");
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

