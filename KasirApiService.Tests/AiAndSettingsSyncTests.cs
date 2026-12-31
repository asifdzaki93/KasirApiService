using KasirApiService.Core.Config;
using KasirApiService.Host.Services;

namespace KasirApiService.Tests;

public sealed class AiAndSettingsSyncTests : IDisposable
{
    private readonly string _tempDir;

    public AiAndSettingsSyncTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "KasirApiAiTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void AiConfigService_EncryptsPersistsAndMasksKeys()
    {
        var path = Path.Combine(_tempDir, "ai_config.json");
        var svc = new AiConfigService(path);

        var updated = svc.Update(new UpdateAiConfigRequest(
            Enabled: true,
            SumopodBaseUrl: "https://ai.sumopod.com/",
            SumopodModel: "gpt-4o-mini",
            SumopodVisionModel: "gpt-4o-mini",
            SumopodApiKey: "sk-1234567890abcdef",
            TavilyApiKey: "tvly-secretkey9988"));

        Assert.True(updated.Enabled);
        Assert.True(updated.HasSumopodKey);
        Assert.True(updated.HasTavilyKey);
        Assert.Equal("https://ai.sumopod.com", updated.SumopodBaseUrl);
        Assert.Contains("••••", updated.SumopodKeyMasked);
        Assert.DoesNotContain("1234567890abcdef", updated.SumopodKeyMasked);

        // File on disk must NOT contain plaintext API keys
        var rawFile = File.ReadAllText(path);
        Assert.DoesNotContain("1234567890abcdef", rawFile);
        Assert.DoesNotContain("secretkey9988", rawFile);

        // Updating with masked string preserves existing encrypted key
        var updated2 = svc.Update(new UpdateAiConfigRequest(
            Enabled: true,
            SumopodBaseUrl: "https://ai.sumopod.com",
            SumopodModel: "gpt-4o",
            SumopodVisionModel: "gpt-4o-mini",
            SumopodApiKey: updated.SumopodKeyMasked,
            TavilyApiKey: ""));
        Assert.Equal("gpt-4o", updated2.SumopodModel);
        Assert.True(updated2.HasSumopodKey);
        Assert.True(updated2.HasTavilyKey);

        // Fresh instance decrypts properly
        var svc2 = new AiConfigService(path);
        var (_, spKey, tvKey) = svc2.GetDecryptedForServer();
        Assert.Equal("sk-1234567890abcdef", spKey);
        Assert.Equal("tvly-secretkey9988", tvKey);
    }

    [Fact]
    public void ExtendedSettingsStore_PersistsExtendedKeysOnly()
    {
        var path = Path.Combine(_tempDir, "ext.json");
        var store = new ExtendedSettingsStore(path);
        store.MergeUpdate(new Dictionary<string, string?>
        {
            ["npwp"] = "01.234.567.8-999.000",
            ["ppnPersen"] = "11",
            ["masaAktifMemberBulan"] = "24",
            ["unknownIgnoredKey"] = "should_not_persist"
        });

        var store2 = new ExtendedSettingsStore(path);
        var all = store2.GetAll();
        Assert.Equal("01.234.567.8-999.000", all["npwp"]);
        Assert.Equal("11", all["ppnPersen"]);
        Assert.Equal("24", all["masaAktifMemberBulan"]);
        Assert.False(all.ContainsKey("unknownIgnoredKey"));
    }

    [Fact]
    public void SettingIniSyncHelper_ReadsAndWritesOnlySyncedApplicationFlags()
    {
        var iniPath = Path.Combine(_tempDir, "Setting.ini");
        File.WriteAllText(iniPath, """
            [PathLoc]
            ComputerName=localhost
            Port=3050
            DatabaseLoc=D:\Data\DATA.FDB

            [Application]
            FirstInstall=0
            TambahJmlBrgSama=1
            HargaLbhRendah=1
            Protek=0
            KonfirmasiBHP=0
            ONLINE=0
            LAYAR=0
            TINGKAT=0
            FontSize=7.2
            """);

        var initial = SettingIniSyncHelper.ReadApplicationFlags(iniPath);
        Assert.Equal("1", initial["updateJmlBarangSama"]);
        Assert.Equal("1", initial["blockBelowCost"]);
        Assert.Equal("0", initial["proteksiDeleteKasir"]);
        Assert.Equal("0", initial["aktifHargaBertingkat"]);

        var updated = SettingIniSyncHelper.WriteApplicationFlags(new Dictionary<string, string?>
        {
            ["blockBelowCost"] = "0",
            ["proteksiDeleteKasir"] = "1",
            ["aktifHargaBertingkat"] = "1",
            ["aktifDualDisplay"] = "1",
            ["aktifAndroidOnline"] = "1",
            ["tampilBhpTransaksi"] = "1",
            ["updateJmlBarangSama"] = "0"
        }, iniPath);

        Assert.True(updated);
        var text = File.ReadAllText(iniPath);
        Assert.Contains("DatabaseLoc=D:\\Data\\DATA.FDB", text);
        Assert.Contains("FirstInstall=0", text);
        Assert.Contains("FontSize=7.2", text);
        Assert.Contains("HargaLbhRendah=0", text);
        Assert.Contains("Protek=1", text);
        Assert.Contains("TINGKAT=1", text);
        Assert.Contains("LAYAR=1", text);
        Assert.Contains("ONLINE=1", text);
        Assert.Contains("KonfirmasiBHP=1", text);
        Assert.Contains("TambahJmlBrgSama=0", text);
    }

    [Fact]
    public void ExtendedSettingsStore_SyncsWithSettingIniWhenEnabled()
    {
        var iniPath = Path.Combine(_tempDir, "SettingSync.ini");
        File.WriteAllText(iniPath, """
            [Application]
            HargaLbhRendah=1
            TambahJmlBrgSama=0
            Protek=1
            KonfirmasiBHP=0
            ONLINE=0
            LAYAR=0
            TINGKAT=0
            """);
        var jsonPath = Path.Combine(_tempDir, "ext_sync.json");
        var store = new ExtendedSettingsStore(jsonPath, iniPath, syncWithSettingIni: true);

        Assert.True(store.SettingIniSynced);
        Assert.True(store.GetBool("blockBelowCost"));
        Assert.False(store.GetBool("updateJmlBarangSama"));
        Assert.True(store.GetBool("proteksiDeleteKasir"));

        store.MergeUpdate(new Dictionary<string, string?>
        {
            ["blockBelowCost"] = "0",
            ["aktifDualDisplay"] = "1"
        });

        var iniAfter = SettingIniSyncHelper.ReadApplicationFlags(iniPath);
        Assert.Equal("0", iniAfter["blockBelowCost"]);
        Assert.Equal("1", iniAfter["aktifDualDisplay"]);
    }

    [Fact]
    public void JwtAuthService_GeneratesAndValidatesSupervisorOverrideToken()
    {
        var jwt = new KasirApiService.Host.Security.JwtAuthService(new KasirApiService.Host.Security.ApiSettings());
        var sup = new KasirApiService.Core.Services.AuthUserDto
        {
            UsrId = "sup01",
            KodeKaryawan = "K01",
            NamaKaryawan = "Budi Supervisor",
            UsrLevel = "Supervisor",
            Aktif = 1
        };

        var token = jwt.GenerateSupervisorOverrideToken(sup);
        Assert.True(jwt.TryValidateSupervisorOverrideToken(token, out var supId, out var supName));
        Assert.Equal("sup01", supId);
        Assert.Equal("Budi Supervisor", supName);

        // Regular cashier login token must NOT validate as supervisor override token
        var cashierToken = jwt.GenerateToken(new KasirApiService.Core.Services.AuthUserDto
        {
            UsrId = "kasir1",
            KodeKaryawan = "K02",
            NamaKaryawan = "Kasir Biasa",
            UsrLevel = "Kasir",
            Aktif = 1
        });
        Assert.False(jwt.TryValidateSupervisorOverrideToken(cashierToken, out _, out _));
        Assert.False(jwt.TryValidateSupervisorOverrideToken("invalid.token", out _, out _));
    }

    [Fact]
    public async Task AndroidAccessMiddleware_GatesAndroidClientsBasedOnAktifAndroidOnline()
    {
        var extPath = Path.Combine(_tempDir, "ext_android.json");
        var store = new ExtendedSettingsStore(extPath);
        store.MergeUpdate(new Dictionary<string, string?> { ["aktifAndroidOnline"] = "0" });

        bool nextCalled = false;
        var mw = new KasirApiService.Host.Security.AndroidAccessMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        // 1. Android blocked on /api/pos/sales when aktifAndroidOnline=0
        var ctx1 = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctx1.Request.Method = "POST";
        ctx1.Request.Path = "/api/pos/sales";
        ctx1.Request.Headers["X-Client-Platform"] = "Android";
        ctx1.Response.Body = new MemoryStream();
        await mw.InvokeAsync(ctx1, store);
        Assert.False(nextCalled);
        Assert.Equal(403, ctx1.Response.StatusCode);
        ctx1.Response.Body.Seek(0, SeekOrigin.Begin);
        var body1 = await new StreamReader(ctx1.Response.Body).ReadToEndAsync();
        Assert.Contains("ANDROID_DISABLED", body1);

        // 2. Android allowed on /api/app/health even when disabled
        nextCalled = false;
        var ctxHealth = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctxHealth.Request.Method = "GET";
        ctxHealth.Request.Path = "/api/app/health";
        ctxHealth.Request.Headers["X-Client-Platform"] = "Android";
        await mw.InvokeAsync(ctxHealth, store);
        Assert.True(nextCalled);

        // 3. Desktop allowed when aktifAndroidOnline=0
        nextCalled = false;
        var ctxDesktop = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctxDesktop.Request.Method = "POST";
        ctxDesktop.Request.Path = "/api/pos/sales";
        await mw.InvokeAsync(ctxDesktop, store);
        Assert.True(nextCalled);

        // 4. Android allowed once aktifAndroidOnline=1
        store.MergeUpdate(new Dictionary<string, string?> { ["aktifAndroidOnline"] = "1" });
        nextCalled = false;
        var ctxEnabled = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctxEnabled.Request.Method = "POST";
        ctxEnabled.Request.Path = "/api/pos/sales";
        ctxEnabled.Request.Headers["X-Client-Platform"] = "Android";
        await mw.InvokeAsync(ctxEnabled, store);
        Assert.True(nextCalled);
    }
}

