using KasirApiService.Core.Config;
using KasirApiService.Core.Data;
using KasirApiService.Host.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace KasirApiService.Tests;

public sealed class PathResolutionTests : IDisposable
{
    private readonly string _tempRoot;

    public PathResolutionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"simpos_path_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); }
        catch { }
    }

    [Fact]
    public void Load_CustomInstallRoot_WithSpacesInDbSubfolder_ResolvesCorrectly()
    {
        var dbDir = Path.Combine(_tempRoot, "_data", "DATA KASIR MARIS");
        Directory.CreateDirectory(dbDir);
        var dbPath = Path.Combine(dbDir, "DATA.FDB");
        File.WriteAllText(dbPath, "dummy");

        var iniPath = Path.Combine(_tempRoot, "Setting.ini");
        File.WriteAllText(iniPath, $"""
            [PathLoc]
            ComputerType=Jaringan
            Port=3051
            ComputerName=localhost
            DatabaseLoc={dbPath}
            BackUpDataLoc={Path.Combine(_tempRoot, "_backup")}
            LokasiGbrProduk={Path.Combine(_tempRoot, "_image")}
            """);

        var cfg = SettingIniReader.Load(iniPath, allowGlobalFallback: false);

        Assert.Equal(Path.GetFullPath(iniPath), cfg.ResolvedSettingIniPath);
        Assert.Equal(Path.GetFullPath(_tempRoot), cfg.ResolvedInstallRoot);
        Assert.Equal(Path.GetFullPath(dbPath), cfg.DatabaseLoc);
        Assert.Equal(3051, cfg.Port);
        Assert.Equal("Setting.ini [PathLoc].DatabaseLoc", cfg.DatabaseResolutionSource);
    }

    [Fact]
    public void Load_ComputerTypeLokal_PrefersLocalDatabaseLocAndForcesLocalhost()
    {
        var dataDir = Path.Combine(_tempRoot, "_data");
        Directory.CreateDirectory(dataDir);
        var localDb = Path.Combine(dataDir, "LOCAL.FDB");
        var netDb = Path.Combine(dataDir, "NETWORK.FDB");
        File.WriteAllText(localDb, "local");
        File.WriteAllText(netDb, "net");

        var iniPath = Path.Combine(_tempRoot, "Setting.ini");
        File.WriteAllText(iniPath, $"""
            [PathLoc]
            ComputerType=Lokal
            ComputerName=SERVER-PUSAT
            Port=3050
            DatabaseLoc={netDb}
            LocalDatabaseLoc={localDb}
            """);

        var cfg = SettingIniReader.Load(iniPath, allowGlobalFallback: false);

        Assert.Equal("localhost", cfg.ComputerName);
        Assert.Equal(Path.GetFullPath(localDb), cfg.DatabaseLoc);
        Assert.Equal("Setting.ini [PathLoc].LocalDatabaseLoc", cfg.DatabaseResolutionSource);
    }

    [Fact]
    public void Load_RemoteFirebirdHost_PreservesRemoteDatabasePathWithoutLocalFileExistsCheck()
    {
        var iniPath = Path.Combine(_tempRoot, "Setting.ini");
        File.WriteAllText(iniPath, """
            [PathLoc]
            ComputerType=Jaringan
            ComputerName=192.168.1.50
            Port=3055
            DatabaseLoc=E:\RemoteServerDB\DATA.FDB
            """);

        var cfg = SettingIniReader.Load(iniPath, allowGlobalFallback: false);

        Assert.Equal("192.168.1.50", cfg.ComputerName);
        Assert.Equal(3055, cfg.Port);
        Assert.Equal(@"E:\RemoteServerDB\DATA.FDB", cfg.DatabaseLoc);
        Assert.Equal("Setting.ini [PathLoc].DatabaseLoc (remote)", cfg.DatabaseResolutionSource);
    }

    [Fact]
    public void Load_StaleMovedPathFromCDrive_RemapsToInstallRootDataFolder()
    {
        var dataDir = Path.Combine(_tempRoot, "_data", "TOKO_BARU");
        Directory.CreateDirectory(dataDir);
        var realDb = Path.Combine(dataDir, "DATA.FDB");
        File.WriteAllText(realDb, "real");

        var iniPath = Path.Combine(_tempRoot, "Setting.ini");
        File.WriteAllText(iniPath, """
            [PathLoc]
            ComputerType=Jaringan
            ComputerName=localhost
            Port=3050
            DatabaseLoc=Z:\NonExistentOldDrive\Software Kasir\_data\TOKO_BARU\DATA.FDB
            BackUpDataLoc=Z:\NonExistentOldDrive\Software Kasir\_backup
            LokasiGbrProduk=Z:\NonExistentOldDrive\Software Kasir\_image
            """);

        var cfg = SettingIniReader.Load(iniPath, allowGlobalFallback: false);

        Assert.Equal(Path.GetFullPath(realDb), cfg.DatabaseLoc);
        Assert.Equal("remapped-to-install-root", cfg.DatabaseResolutionSource);
        Assert.Equal(Path.Combine(_tempRoot, "_backup"), cfg.BackUpDataLoc);
        Assert.Equal(Path.Combine(_tempRoot, "_image"), cfg.LokasiGbrProduk);
    }

    [Fact]
    public void Load_AutoDiscoversSubfolderFdb_IgnoringBackupAndTmpFiles()
    {
        var dataDir = Path.Combine(_tempRoot, "_data");
        var subDir = Path.Combine(dataDir, "CABANG_UTAMA");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "backup_old.fdb"), new string('x', 500));
        File.WriteAllText(Path.Combine(subDir, "tmp_test.fdb"), new string('x', 500));
        var validDb = Path.Combine(subDir, "KASIR_LIVE.FDB");
        File.WriteAllText(validDb, "live");

        var iniPath = Path.Combine(_tempRoot, "Setting.ini");
        File.WriteAllText(iniPath, """
            [PathLoc]
            ComputerType=Jaringan
            ComputerName=localhost
            DatabaseLoc=Z:\Missing\OLD.FDB
            """);

        var cfg = SettingIniReader.Load(iniPath, allowGlobalFallback: false);

        Assert.Equal(Path.GetFullPath(validDb), cfg.DatabaseLoc);
        Assert.Equal("auto-discovered", cfg.DatabaseResolutionSource);
    }

    [Fact]
    public void FindSettingIniPath_FromSubfolder_WalksUpToParentInstallRoot()
    {
        var iniPath = Path.Combine(_tempRoot, "Setting.ini");
        File.WriteAllText(iniPath, "[PathLoc]\r\nPort=3050\r\n");

        var apiSubDir = Path.Combine(_tempRoot, "Api");
        Directory.CreateDirectory(apiSubDir);

        var found = SettingIniReader.FindSettingIniPath(configuredPath: null, searchBaseDir: apiSubDir, allowGlobalFallback: false);

        Assert.Equal(Path.GetFullPath(iniPath), found);
    }

    [Fact]
    public void SettingIniSyncHelper_WritePathLoc_PreservesApplicationFlags()
    {
        var iniPath = Path.Combine(_tempRoot, "Setting.ini");
        File.WriteAllText(iniPath, """
            [PathLoc]
            ComputerName=localhost
            Port=3050
            DatabaseLoc=D:\Old\DATA.FDB

            [Application]
            HargaLbhRendah=1
            TINGKAT=1
            """);

        Assert.True(SettingIniSyncHelper.WritePathLoc("192.168.1.9", 3052, @"E:\New\DATA.FDB", iniPath));
        var text = File.ReadAllText(iniPath);
        Assert.Contains("ComputerName=192.168.1.9", text);
        Assert.Contains("Port=3052", text);
        Assert.Contains(@"DatabaseLoc=E:\New\DATA.FDB", text);
        Assert.Contains("HargaLbhRendah=1", text);
        Assert.Contains("TINGKAT=1", text);
        Assert.Equal(SettingIniReader.FindSettingIniPath(iniPath), SettingIniSyncHelper.FindSettingIniPath(iniPath));
    }

    [Fact]
    public void DbOverrideStore_EnforcesPriority_AppSettingsOverOverrideOverSettingIni()
    {
        var dbIni = Path.Combine(_tempRoot, "ini.fdb");
        var dbOverride = Path.Combine(_tempRoot, "override.fdb");
        var dbCfg = Path.Combine(_tempRoot, "cfg.fdb");
        File.WriteAllText(dbIni, "1");
        File.WriteAllText(dbOverride, "2");
        File.WriteAllText(dbCfg, "3");

        var iniPath = Path.Combine(_tempRoot, "Setting.ini");
        File.WriteAllText(iniPath, $"""
            [PathLoc]
            ComputerName=localhost
            Port=3050
            DatabaseLoc={dbIni}
            """);

        var ovPath = Path.Combine(_tempRoot, "db_override.json");
        var store = new DbOverrideStore(ovPath);

        // 1. Only Setting.ini
        var emptyCfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Firebird:SettingIniPath"] = iniPath
        }).Build();
        var s1 = store.ResolveEffectiveSettings(emptyCfg, allowGlobalFallback: false);
        Assert.Equal(Path.GetFullPath(dbIni), s1.DatabaseLoc);

        // 2. db_override.json overrides Setting.ini
        store.Save(new DbPathOverride(iniPath, dbOverride, "127.0.0.1", 3059));
        var s2 = store.ResolveEffectiveSettings(emptyCfg, allowGlobalFallback: false);
        Assert.Equal(dbOverride, s2.DatabaseLoc);
        Assert.Equal("127.0.0.1", s2.ComputerName);
        Assert.Equal(3059, s2.Port);
        Assert.Equal("db_override.json", s2.DatabaseResolutionSource);

        // 3. appsettings/env overrides db_override.json
        var appCfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Firebird:SettingIniPath"] = iniPath,
            ["Firebird:DatabaseLoc"] = dbCfg,
            ["Firebird:Port"] = "3060"
        }).Build();
        var s3 = store.ResolveEffectiveSettings(appCfg, allowGlobalFallback: false);
        Assert.Equal(dbCfg, s3.DatabaseLoc);
        Assert.Equal(3060, s3.Port);
        Assert.Equal("appsettings/env", s3.DatabaseResolutionSource);

        // 4. FirebirdDbFactory.UpdateSettings hot-swap
        var factory = new FirebirdDbFactory(s1);
        Assert.Contains("ini.fdb", factory.CreateConnection().ConnectionString, StringComparison.OrdinalIgnoreCase);
        factory.UpdateSettings(s3);
        Assert.Contains("cfg.fdb", factory.CreateConnection().ConnectionString, StringComparison.OrdinalIgnoreCase);

        // 5. Clear removes override file
        store.Clear();
        Assert.Null(store.Load());
    }

    [Fact]
    public void ResolveWritableDirectory_InvalidDrive_FallsBackToValidInstallRootOrProgramData()
    {
        var resolved = SettingIniReader.ResolveWritableDirectory(@"Z:\MissingDrive_SIMPOS\_backup", _tempRoot, "_backup");
        Assert.True(Directory.Exists(resolved));
        Assert.Equal(Path.Combine(_tempRoot, "_backup"), resolved);
    }

    [Fact]
    public void IsSystemDirectory_DetectsWindowsAndSystem32()
    {
        Assert.True(SettingIniReader.IsSystemDirectory(Environment.SystemDirectory));
        Assert.True(SettingIniReader.IsSystemDirectory(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
        Assert.False(SettingIniReader.IsSystemDirectory(_tempRoot));
    }

    [Theory]
    [InlineData("127.0.0.1", null, null, true)]
    [InlineData("::1", null, null, true)]
    [InlineData("192.168.1.50", null, null, false)]
    [InlineData("127.0.0.1", "203.0.113.10", null, false)]
    [InlineData("127.0.0.1", null, "203.0.113.10", false)]
    public void DbConfigController_IsLocalLoopbackRequest_BlocksRemoteAndProxiedRequests(
        string remoteIp, string? cfHeader, string? xffHeader, bool expected)
    {
        var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(remoteIp);
        if (cfHeader is not null) ctx.Request.Headers["CF-Connecting-IP"] = cfHeader;
        if (xffHeader is not null) ctx.Request.Headers["X-Forwarded-For"] = xffHeader;

        Assert.Equal(expected, KasirApiService.Host.Controllers.DbConfigController.IsLocalLoopbackRequest(ctx));
    }
}

