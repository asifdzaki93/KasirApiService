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
}

