using Dapper;
using FirebirdSql.Data.FirebirdClient;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using System.Text.Json;

namespace KasirApiService.Core.Services;

/// <summary>
/// Memuat profil perusahaan (SETING) serta mengelola file logo perusahaan di folder _image
/// tanpa mengubah struktur database DATA.FDB.
/// </summary>
public sealed class CompanyProfileService
{
    private const int MaxLogoBytes = 2 * 1024 * 1024; // 2 MB
    private static readonly string[] AllowedExts = [".png", ".jpg", ".jpeg", ".webp"];
    private static readonly string[] FallbackNames = ["company_logo.png", "company_logo.jpg", "company_logo.jpeg", "logo.png", "logo.jpg", "logo.jpeg", "logomariz.jpg", "logomariz.png"];

    private readonly IFirebirdDbFactory _db;
    private readonly string _extSettingsPath;

    public CompanyProfileService(IFirebirdDbFactory db)
    {
        _db = db;
        _extSettingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "KasirApiService",
            "store_ext_settings.json");
    }

    public string ResolveImageDirectory()
    {
        var configured = _db.Settings.LokasiGbrProduk;
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
            return configured;

        var exeDir = KasirApiService.Core.Config.SettingIniReader.GetExecutableDirectory();
        var installRoot = !string.IsNullOrWhiteSpace(_db.Settings.ResolvedInstallRoot)
            ? _db.Settings.ResolvedInstallRoot
            : exeDir;

        string[] candidates =
        [
            Path.Combine(installRoot, "_image"),
            Path.Combine(exeDir, "_image"),
            Path.Combine(AppContext.BaseDirectory, "_image"),
            Path.GetFullPath(Path.Combine(exeDir, "..", "_image"))
        ];
        foreach (var c in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            if (Directory.Exists(c)) return c;

        return KasirApiService.Core.Config.SettingIniReader.ResolveWritableDirectory(configured, installRoot, "_image");
    }

    public async Task<CompanyProfileDto> LoadCompanyProfileAsync(FbConnection? existingConn = null)
    {
        FbConnection conn = existingConn ?? _db.CreateConnection();
        bool ownsConn = existingConn is null;
        try
        {
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync();

            var row = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 TRIM(NAMA_PERUSAHAAN) AS NAMA, TRIM(ALAMAT) AS ALAMAT, TRIM(KOTA) AS KOTA, TRIM(TELP) AS TELP FROM SETING");

            string nama = Convert.ToString(row?.NAMA)?.Trim() ?? string.Empty;
            string alamat = Convert.ToString(row?.ALAMAT)?.Trim() ?? string.Empty;
            string kota = Convert.ToString(row?.KOTA)?.Trim() ?? string.Empty;
            string telp = Convert.ToString(row?.TELP)?.Trim() ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(kota))
                alamat = string.IsNullOrWhiteSpace(alamat) ? kota : $"{alamat}, {kota}";
            if (string.IsNullOrWhiteSpace(nama))
                nama = "SIMPOS BackOffice";

            return new CompanyProfileDto(nama, alamat, telp, LoadLogoBytes().Bytes);
        }
        finally
        {
            if (ownsConn) await conn.DisposeAsync();
        }
    }

    public (byte[]? Bytes, string ContentType, string? FileName) LoadLogoBytes()
    {
        var dir = ResolveImageDirectory();
        var configured = ReadConfiguredLogoFile();
        if (string.Equals(configured, "__NONE__", StringComparison.OrdinalIgnoreCase))
            return (null, "image/png", null);

        if (!string.IsNullOrWhiteSpace(configured))
        {
            var customPath = Path.Combine(dir, Path.GetFileName(configured));
            if (File.Exists(customPath))
            {
                try { return (File.ReadAllBytes(customPath), GetContentType(customPath), Path.GetFileName(customPath)); }
                catch { /* fallback */ }
            }
        }

        foreach (var name in FallbackNames)
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path))
            {
                try { return (File.ReadAllBytes(path), GetContentType(path), name); }
                catch { /* fallback */ }
            }
        }

        return (null, "image/png", null);
    }

    public (bool Ok, string? FileName, string? Error) SaveLogo(byte[] bytes, string? originalFileName)
    {
        if (bytes is null || bytes.Length == 0)
            return (false, null, "File logo kosong.");
        if (bytes.Length > MaxLogoBytes)
            return (false, null, "Ukuran file logo maksimal 2 MB.");

        var ext = Path.GetExtension(originalFileName ?? ".png").ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(ext) || !AllowedExts.Contains(ext))
            ext = DetectExtension(bytes) ?? ".png";
        if (!AllowedExts.Contains(ext))
            return (false, null, "Format logo harus PNG, JPG, JPEG, atau WEBP.");

        var dir = ResolveImageDirectory();
        Directory.CreateDirectory(dir);

        // Hapus file company_logo.* lama agar tidak menumpuk
        foreach (var oldExt in AllowedExts)
        {
            var oldPath = Path.Combine(dir, $"company_logo{oldExt}");
            if (File.Exists(oldPath))
            {
                try { File.Delete(oldPath); } catch { }
            }
        }

        var fileName = $"company_logo{ext}";
        File.WriteAllBytes(Path.Combine(dir, fileName), bytes);
        return (true, fileName, null);
    }

    public void DeleteLogoFiles()
    {
        var dir = ResolveImageDirectory();
        foreach (var ext in AllowedExts)
        {
            var p = Path.Combine(dir, $"company_logo{ext}");
            if (File.Exists(p))
            {
                try { File.Delete(p); } catch { }
            }
        }
    }

    private string? ReadConfiguredLogoFile()
    {
        try
        {
            if (!File.Exists(_extSettingsPath)) return null;
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_extSettingsPath));
            if (map is not null && map.TryGetValue("companyLogoFile", out var val))
                return val;
        }
        catch { }
        return null;
    }

    private static string GetContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        _ => "image/png"
    };

    private static string? DetectExtension(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return ".png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return ".jpg";
        if (bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46) return ".webp";
        return null;
    }
}

