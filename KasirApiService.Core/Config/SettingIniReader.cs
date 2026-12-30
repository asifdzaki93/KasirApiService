using Microsoft.Win32;

namespace KasirApiService.Core.Config;

public sealed class FirebirdSettings
{
    public string ComputerType { get; set; } = "Jaringan";
    public string ComputerName { get; set; } = "localhost";
    public int Port { get; set; } = 3050;
    public string DatabaseLoc { get; set; } = Path.Combine(SettingIniReader.GetExecutableDirectory(), "_data", "DATA.FDB");
    public string LocalDatabaseLoc { get; set; } = string.Empty;
    public string UserId { get; set; } = "SYSDBA";
    public string Password { get; set; } = "masterkey";
    public string ServerFirebird { get; set; } = @"C:\Program Files (x86)\Firebird\Firebird_2_5\";
    public string BackUpDataLoc { get; set; } = Path.Combine(SettingIniReader.GetExecutableDirectory(), "_backup");
    public string LokasiGbrProduk { get; set; } = Path.Combine(SettingIniReader.GetExecutableDirectory(), "_image");
    public string? ResolvedSettingIniPath { get; set; }
    public string ResolvedInstallRoot { get; set; } = SettingIniReader.GetExecutableDirectory();
    public string DatabaseResolutionSource { get; set; } = "default";

    public string BuildConnectionString()
    {
        // Hindari timeout TCP SYN 2 detik IPv6 [::1]:3050 pada Windows saat Firebird hanya listen IPv4
        var host = string.Equals(ComputerName?.Trim(), "localhost", StringComparison.OrdinalIgnoreCase)
            ? "127.0.0.1"
            : ComputerName?.Trim();
        return $"User={UserId};Password={Password};Database={DatabaseLoc};DataSource={host};Port={Port};Dialect=3;Charset=NONE;Role=;Connection lifetime=300;Pooling=true;MinPoolSize=4;MaxPoolSize=32;Packet Size=8192;ServerType=0;";
    }

    public FirebirdSettings Clone() => new()
    {
        ComputerType = ComputerType,
        ComputerName = ComputerName,
        Port = Port,
        DatabaseLoc = DatabaseLoc,
        LocalDatabaseLoc = LocalDatabaseLoc,
        UserId = UserId,
        Password = Password,
        ServerFirebird = ServerFirebird,
        BackUpDataLoc = BackUpDataLoc,
        LokasiGbrProduk = LokasiGbrProduk,
        ResolvedSettingIniPath = ResolvedSettingIniPath,
        ResolvedInstallRoot = ResolvedInstallRoot,
        DatabaseResolutionSource = DatabaseResolutionSource
    };
}

public static class SettingIniReader
{
    public static bool IsHostRunnerProcess()
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath)) return false;
        var fileName = Path.GetFileNameWithoutExtension(processPath);
        return string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "testhost", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("testhost.", StringComparison.OrdinalIgnoreCase);
    }

    public static string GetExecutableDirectory()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) && !IsHostRunnerProcess())
        {
            var dir = Path.GetDirectoryName(processPath);
            if (!string.IsNullOrWhiteSpace(dir) && !IsInsideTempExtraction(dir))
                return dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        return AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool IsInsideTempExtraction(string dir)
    {
        var temp = Path.GetTempPath();
        var dotNetBundle = Path.Combine(temp, ".net");
        return dir.StartsWith(dotNetBundle, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSystemDirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return true;
        try
        {
            var full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(win))
            {
                var winFull = Path.GetFullPath(win).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (full.Equals(winFull, StringComparison.OrdinalIgnoreCase)
                    || full.StartsWith(winFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { return true; }
        return false;
    }

    public static bool IsLocalHost(string? computerName)
    {
        if (string.IsNullOrWhiteSpace(computerName)) return true;
        var host = computerName.Trim();
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || host.Equals("::1", StringComparison.OrdinalIgnoreCase)
            || host.Equals(".", StringComparison.OrdinalIgnoreCase)
            || host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    }

    public static string? FindSettingIniPath(string? configuredPath = null, string? searchBaseDir = null, bool allowGlobalFallback = true)
    {
        var exeDir = GetExecutableDirectory();

        // 1. Explicit configured path (absolute or relative to exeDir)
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var trimmed = configuredPath.Trim().Trim('"');
            if (File.Exists(trimmed)) return Path.GetFullPath(trimmed);
            if (!Path.IsPathRooted(trimmed))
            {
                var rel = Path.Combine(exeDir, trimmed);
                if (File.Exists(rel)) return Path.GetFullPath(rel);
            }
        }

        // 2. Environment variable KASIR_SETTING_INI
        var envIni = Environment.GetEnvironmentVariable("KASIR_SETTING_INI");
        if (!string.IsNullOrWhiteSpace(envIni) && File.Exists(envIni.Trim()))
            return Path.GetFullPath(envIni.Trim());

        // 3. Walk up up to 3 parent directories from searchBaseDir or executable dir
        var baseDir = !string.IsNullOrWhiteSpace(searchBaseDir) ? searchBaseDir : exeDir;
        var fromBase = SearchUpForFile(baseDir, "Setting.ini", maxLevels: 3);
        if (fromBase is not null) return fromBase;

        if (!allowGlobalFallback)
            return null;

        // 4. AppContext.BaseDirectory (if different from exeDir, e.g. single-file/dev layout)
        var appBase = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!appBase.Equals(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            var fromAppBase = SearchUpForFile(appBase, "Setting.ini", maxLevels: 2);
            if (fromAppBase is not null) return fromAppBase;
        }

        // 5. Current working directory (NEVER treat C:\Windows\System32 as install dir!)
        var cwd = Directory.GetCurrentDirectory();
        if (!IsSystemDirectory(cwd))
        {
            var fromCwd = Path.Combine(cwd, "Setting.ini");
            if (File.Exists(fromCwd)) return Path.GetFullPath(fromCwd);
        }

        // 6. Windows Registry Uninstall entries for Software Kasir / SIMPOS
        if (OperatingSystem.IsWindows())
        {
            var fromReg = FindSettingIniFromRegistry();
            if (fromReg is not null) return fromReg;
        }

        // 7. Dynamic scan of all fixed ready drives (exe drive first, system drive second)
        string[] subPaths =
        [
            @"Program Files (x86)\Software Kasir\Setting.ini",
            @"Program Files\Software Kasir\Setting.ini",
            @"Software Kasir\Setting.ini",
            @"SIMPOS\Setting.ini",
            @"Kasir\Setting.ini"
        ];
        foreach (var root in GetOrderedFixedDriveRoots(exeDir))
        {
            foreach (var sub in subPaths)
            {
                var candidate = Path.Combine(root, sub);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    public static FirebirdSettings Load(string? iniPath = null, string? searchBaseDir = null, bool allowGlobalFallback = true)
    {
        var found = FindSettingIniPath(iniPath, searchBaseDir, allowGlobalFallback);
        var fallbackRoot = !string.IsNullOrWhiteSpace(searchBaseDir) ? searchBaseDir : GetExecutableDirectory();
        var installRoot = found is not null
            ? (Path.GetDirectoryName(found) ?? fallbackRoot)
            : fallbackRoot;

        var settings = new FirebirdSettings
        {
            ResolvedSettingIniPath = found,
            ResolvedInstallRoot = installRoot,
            DatabaseLoc = Path.Combine(installRoot, "_data", "DATA.FDB"),
            BackUpDataLoc = Path.Combine(installRoot, "_backup"),
            LokasiGbrProduk = Path.Combine(installRoot, "_image"),
            DatabaseResolutionSource = found is null ? "default-no-ini" : "default-in-install-root"
        };

        string rawComputerType = string.Empty;
        string rawDatabaseLoc = string.Empty;
        string rawLocalDatabaseLoc = string.Empty;
        string rawBackupLoc = string.Empty;
        string rawImageLoc = string.Empty;

        if (found is not null)
        {
            string? section = null;
            foreach (var rawLine in File.ReadAllLines(found))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith(';') || line.StartsWith('#'))
                    continue;
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    section = line[1..^1].Trim();
                    continue;
                }
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;

                var key = line[..eq].Trim();
                var val = line[(eq + 1)..].Trim().Trim('"');

                if (string.Equals(section, "PathLoc", StringComparison.OrdinalIgnoreCase))
                {
                    switch (key.ToUpperInvariant())
                    {
                        case "COMPUTERTYPE":
                            if (!string.IsNullOrEmpty(val)) rawComputerType = val;
                            break;
                        case "COMPUTERNAME":
                            if (!string.IsNullOrEmpty(val)) settings.ComputerName = val;
                            break;
                        case "PORT":
                            if (int.TryParse(val, out var p) && p > 0) settings.Port = p;
                            break;
                        case "DATABASELOC":
                            rawDatabaseLoc = val;
                            break;
                        case "LOCALDATABASELOC":
                            rawLocalDatabaseLoc = val;
                            break;
                        case "BACKUPDATALOC":
                            rawBackupLoc = val;
                            break;
                        case "LOKASIGBRPRODUK":
                            rawImageLoc = val;
                            break;
                    }
                }
                else if (string.Equals(section, "Application", StringComparison.OrdinalIgnoreCase))
                {
                    if (key.Equals("ServerFirebird", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(val))
                        settings.ServerFirebird = val;
                }
            }
        }

        if (!string.IsNullOrEmpty(rawComputerType))
            settings.ComputerType = rawComputerType;
        settings.LocalDatabaseLoc = rawLocalDatabaseLoc;

        bool forceLocal = string.Equals(rawComputerType, "Lokal", StringComparison.OrdinalIgnoreCase);
        if (forceLocal)
            settings.ComputerName = "localhost";

        bool isLocal = forceLocal || IsLocalHost(settings.ComputerName);

        if (!isLocal)
        {
            // Remote Firebird host: JANGAN validasi File.Exists secara lokal!
            if (!string.IsNullOrWhiteSpace(rawDatabaseLoc))
            {
                settings.DatabaseLoc = rawDatabaseLoc;
                settings.DatabaseResolutionSource = "Setting.ini [PathLoc].DatabaseLoc (remote)";
            }
        }
        else
        {
            var orderedCandidates = forceLocal
                ? new[] { (rawLocalDatabaseLoc, "Setting.ini [PathLoc].LocalDatabaseLoc"), (rawDatabaseLoc, "Setting.ini [PathLoc].DatabaseLoc") }
                : new[] { (rawDatabaseLoc, "Setting.ini [PathLoc].DatabaseLoc"), (rawLocalDatabaseLoc, "Setting.ini [PathLoc].LocalDatabaseLoc") };

            string? resolvedDb = null;
            string? resolvedSource = null;

            foreach (var (candidate, sourceName) in orderedCandidates)
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;

                if (Path.IsPathRooted(candidate))
                {
                    if (File.Exists(candidate))
                    {
                        resolvedDb = Path.GetFullPath(candidate);
                        resolvedSource = sourceName;
                        break;
                    }

                    // Jika folder instalasi dipindah (mis. dari C: ke D:/E:), coba remap ke <installRoot>\_data\...
                    var remapped = TryRemapIntoInstallData(candidate, installRoot);
                    if (remapped is not null)
                    {
                        resolvedDb = remapped;
                        resolvedSource = "remapped-to-install-root";
                        break;
                    }
                }
                else
                {
                    var rel = Path.GetFullPath(Path.Combine(installRoot, candidate));
                    if (File.Exists(rel))
                    {
                        resolvedDb = rel;
                        resolvedSource = $"{sourceName} (relative)";
                        break;
                    }
                }
            }

            if (resolvedDb is null)
            {
                var preferredName = Path.GetFileName(!string.IsNullOrWhiteSpace(rawDatabaseLoc) ? rawDatabaseLoc : rawLocalDatabaseLoc);
                var discovered = DiscoverLocalDatabase(installRoot, preferredName);
                if (discovered is not null)
                {
                    resolvedDb = discovered;
                    resolvedSource = "auto-discovered";
                }
            }

            if (resolvedDb is not null)
            {
                settings.DatabaseLoc = resolvedDb;
                settings.DatabaseResolutionSource = resolvedSource!;
            }
            else if (!string.IsNullOrWhiteSpace(orderedCandidates[0].Item1))
            {
                var first = orderedCandidates[0].Item1;
                settings.DatabaseLoc = Path.IsPathRooted(first) ? first : Path.GetFullPath(Path.Combine(installRoot, first));
                settings.DatabaseResolutionSource = "configured-not-found";
            }
        }

        settings.BackUpDataLoc = NormalizeInstallFolder(rawBackupLoc, installRoot, "_backup");
        settings.LokasiGbrProduk = NormalizeInstallFolder(rawImageLoc, installRoot, "_image");
        return settings;
    }

    public static string? ResolveGbakPath(FirebirdSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.ServerFirebird))
        {
            var c1 = Path.Combine(settings.ServerFirebird, "bin", "gbak.exe");
            if (File.Exists(c1)) return c1;
            var c2 = Path.Combine(settings.ServerFirebird, "gbak.exe");
            if (File.Exists(c2)) return c2;
        }

        if (OperatingSystem.IsWindows())
        {
            var regRoots = new[]
            {
                @"SOFTWARE\Firebird Project\Firebird Server\Instances",
                @"SOFTWARE\WOW6432Node\Firebird Project\Firebird Server\Instances"
            };
            foreach (var regPath in regRoots)
            {
                try
                {
                    using var key = Registry.LocalMachine.OpenSubKey(regPath);
                    var def = key?.GetValue("DefaultInstance")?.ToString();
                    if (!string.IsNullOrWhiteSpace(def))
                    {
                        var c1 = Path.Combine(def, "bin", "gbak.exe");
                        if (File.Exists(c1)) return c1;
                        var c2 = Path.Combine(def, "gbak.exe");
                        if (File.Exists(c2)) return c2;
                    }
                }
                catch { }
            }
        }

        string[] versions = ["Firebird_2_5", "Firebird_3_0", "Firebird_4_0", "Firebird_5_0"];
        string[] subRoots = [@"Program Files\Firebird", @"Program Files (x86)\Firebird", "Firebird"];
        foreach (var root in GetOrderedFixedDriveRoots(settings.ResolvedInstallRoot))
        {
            foreach (var sr in subRoots)
            {
                foreach (var ver in versions)
                {
                    var p = Path.Combine(root, sr, ver, "bin", "gbak.exe");
                    if (File.Exists(p)) return p;
                    var p2 = Path.Combine(root, sr, ver, "gbak.exe");
                    if (File.Exists(p2)) return p2;
                }
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var entry in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(entry.Trim(), "gbak.exe");
                if (File.Exists(p)) return p;
            }
            catch { }
        }

        return null;
    }

    public static string ResolveWritableDirectory(string? preferredPath, string installRoot, string folderName)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(preferredPath))
            candidates.Add(preferredPath);

        if (!string.IsNullOrWhiteSpace(installRoot))
            candidates.Add(Path.Combine(installRoot, folderName));

        candidates.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "KasirApiService",
            folderName));

        foreach (var dir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (TryEnsureDirectoryWritable(dir))
                return dir;
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "KasirApiService",
            folderName);
    }

    private static bool TryEnsureDirectoryWritable(string dir)
    {
        try
        {
            if (Path.IsPathRooted(dir))
            {
                var root = Path.GetPathRoot(dir);
                if (!string.IsNullOrEmpty(root) && !Directory.Exists(root))
                    return false;
            }

            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, $".write_probe_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeInstallFolder(string? configured, string installRoot, string defaultSubfolder)
    {
        var fallback = Path.Combine(installRoot, defaultSubfolder);
        if (string.IsNullOrWhiteSpace(configured))
            return fallback;

        if (!Path.IsPathRooted(configured))
            return Path.GetFullPath(Path.Combine(installRoot, configured));

        if (Directory.Exists(configured))
            return configured;

        var driveRoot = Path.GetPathRoot(configured);
        bool driveMissing = string.IsNullOrEmpty(driveRoot) || !Directory.Exists(driveRoot);
        if (driveMissing || Directory.Exists(fallback))
            return fallback;

        return configured;
    }

    private static string? TryRemapIntoInstallData(string originalPath, string installRoot)
    {
        var dataRoot = Path.Combine(installRoot, "_data");
        if (!Directory.Exists(dataRoot)) return null;

        // Coba ambil subpath setelah "\_data\"
        const string marker = "_data" + "\\";
        var idx = originalPath.Replace('/', '\\').IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var suffix = originalPath.Replace('/', '\\')[(idx + marker.Length)..].TrimStart('\\');
            if (!string.IsNullOrWhiteSpace(suffix))
            {
                var candidate = Path.Combine(dataRoot, suffix);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
        }

        var fileName = Path.GetFileName(originalPath);
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            var direct = Path.Combine(dataRoot, fileName);
            if (File.Exists(direct)) return Path.GetFullPath(direct);
        }

        return null;
    }

    public static string? DiscoverLocalDatabase(string installRoot, string? preferredFileName = null)
    {
        var dataRoot = Path.Combine(installRoot, "_data");
        if (!Directory.Exists(dataRoot)) return null;

        var defaultDb = Path.Combine(dataRoot, "DATA.FDB");
        if (File.Exists(defaultDb)) return Path.GetFullPath(defaultDb);

        var candidates = new List<FileInfo>();
        try
        {
            foreach (var f in Directory.GetFiles(dataRoot, "*.fdb", SearchOption.TopDirectoryOnly))
                candidates.Add(new FileInfo(f));

            foreach (var sub in Directory.GetDirectories(dataRoot))
            {
                try
                {
                    foreach (var f in Directory.GetFiles(sub, "*.fdb", SearchOption.TopDirectoryOnly))
                        candidates.Add(new FileInfo(f));
                }
                catch { }
            }
        }
        catch { return null; }

        var valid = candidates
            .Where(fi =>
                !fi.Name.Contains("backup", StringComparison.OrdinalIgnoreCase) &&
                !fi.Name.StartsWith("tmp", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (valid.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(preferredFileName))
        {
            var exactPreferred = valid
                .Where(fi => fi.Name.Equals(preferredFileName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(fi => fi.Length)
                .ThenByDescending(fi => fi.LastWriteTimeUtc)
                .FirstOrDefault();
            if (exactPreferred is not null) return exactPreferred.FullName;
        }

        var dataMatch = valid
            .Where(fi => fi.Name.Equals("DATA.FDB", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(fi => fi.Length)
            .ThenByDescending(fi => fi.LastWriteTimeUtc)
            .FirstOrDefault();
        if (dataMatch is not null) return dataMatch.FullName;

        return valid
            .OrderByDescending(fi => fi.Length)
            .ThenByDescending(fi => fi.LastWriteTimeUtc)
            .First()
            .FullName;
    }

    private static string? SearchUpForFile(string startDir, string fileName, int maxLevels)
    {
        try
        {
            var dir = new DirectoryInfo(Path.GetFullPath(startDir));
            for (int i = 0; i <= maxLevels && dir is not null; i++)
            {
                if (!IsSystemDirectory(dir.FullName))
                {
                    var candidate = Path.Combine(dir.FullName, fileName);
                    if (File.Exists(candidate))
                        return candidate;
                }
                dir = dir.Parent;
            }
        }
        catch { }
        return null;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? FindSettingIniFromRegistry()
    {
        var hives = new (RegistryKey Hive, string SubKey)[]
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")
        };

        foreach (var (hive, subKey) in hives)
        {
            try
            {
                using var root = hive.OpenSubKey(subKey);
                if (root is null) continue;
                foreach (var name in root.GetSubKeyNames())
                {
                    try
                    {
                        using var app = root.OpenSubKey(name);
                        var displayName = app?.GetValue("DisplayName")?.ToString() ?? string.Empty;
                        if (!displayName.Contains("Software Kasir", StringComparison.OrdinalIgnoreCase)
                            && !displayName.Contains("SIMPOS", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var installLoc = app?.GetValue("InstallLocation")?.ToString()?.Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(installLoc))
                        {
                            var ini = Path.Combine(installLoc, "Setting.ini");
                            if (File.Exists(ini)) return ini;
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
        return null;
    }

    private static IEnumerable<string> GetOrderedFixedDriveRoots(string? preferredPath)
    {
        var preferredRoot = string.Empty;
        try { if (!string.IsNullOrWhiteSpace(preferredPath)) preferredRoot = Path.GetPathRoot(preferredPath) ?? string.Empty; } catch { }
        var sysRoot = string.Empty;
        try { sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? string.Empty; } catch { }

        List<string> drives;
        try
        {
            drives = DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .Select(d => d.RootDirectory.FullName)
                .ToList();
        }
        catch
        {
            drives = [];
            if (!string.IsNullOrEmpty(preferredRoot)) drives.Add(preferredRoot);
            if (!string.IsNullOrEmpty(sysRoot)) drives.Add(sysRoot);
        }

        return drives
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(d =>
                d.Equals(preferredRoot, StringComparison.OrdinalIgnoreCase) ? 0
                : d.Equals(sysRoot, StringComparison.OrdinalIgnoreCase) ? 1
                : 2)
            .ThenBy(d => d, StringComparer.OrdinalIgnoreCase);
    }
}
