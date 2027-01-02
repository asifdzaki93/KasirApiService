using System.Net;
using System.Text;
using KasirApiService.Core.Config;
using KasirApiService.Core.Services;
using SkiaSharp;
using Xunit;

namespace KasirApiService.Tests;

public sealed class ProductImageServiceTests
{
    private sealed class FakeExtSettings : IExtendedSettingsProvider
    {
        private readonly Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase);

        public FakeExtSettings(Dictionary<string, string>? seed = null)
        {
            if (seed is not null)
                foreach (var (k, v) in seed) _map[k] = v;
        }

        public bool GetBool(string key, bool fallback = false) =>
            _map.TryGetValue(key, out var v) ? v is "1" or "true" : fallback;
        public decimal GetDecimal(string key, decimal fallback = 0m) =>
            _map.TryGetValue(key, out var v) && decimal.TryParse(v, out var d) ? d : fallback;
        public int GetInt(string key, int fallback = 0) =>
            _map.TryGetValue(key, out var v) && int.TryParse(v, out var i) ? i : fallback;
        public string GetString(string key, string fallback = "") =>
            _map.TryGetValue(key, out var v) ? v : fallback;
        public IReadOnlyDictionary<string, string> GetAll() => _map;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class StubHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHttpHandler(handler));
    }

    private static byte[] CreateTestPng(int width, int height)
    {
        using var bmp = new SKBitmap(width, height);
        bmp.Erase(new SKColor(100, 149, 237));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Theory]
    [InlineData("1 PCS BONCABE LVL 30", "BONCABE LEVEL 30")]
    [InlineData("1 BOX BIG ROLLS", "BIG ROLLS")]
    [InlineData("3 PCS OKKY JELLY CANDY", "OKKY JELLY CANDY")]
    [InlineData("INDOMIE GORENG", "INDOMIE GORENG")]
    public void CleanProductSearchName_StripsRetailPrefixes(string input, string expected) =>
        Assert.Equal(expected, ProductImageService.CleanProductSearchName(input));

    [Theory]
    [InlineData("8991234567890", "BRG01", true)]
    [InlineData("8992775400906", "0102100020", true)]
    [InlineData("0102100020", "0102100020", false)]
    [InlineData("BRG01", "BRG01", false)]
    [InlineData("", "8991234567890", true)]
    [InlineData("", "0102100020", false)]
    [InlineData("", "BRG01", false)]
    [InlineData("12345", "BRG01", false)]
    public void IsCandidateFactoryBarcode_EvaluatesProperly(string barcode, string kode, bool expected) =>
        Assert.Equal(expected, ProductImageService.IsCandidateFactoryBarcode(barcode, kode));

    [Fact]
    public void OptimizeToJpegBytes_ResizesLargeImageToMax512()
    {
        var raw = CreateTestPng(1400, 1000);
        var optimized = ProductImageService.OptimizeToJpegBytes(raw);

        using var decoded = SKBitmap.Decode(optimized);
        Assert.NotNull(decoded);
        Assert.Equal(512, decoded.Width);
        Assert.True(decoded.Height <= 512);
        Assert.True(optimized[0] == 0xFF && optimized[1] == 0xD8); // JPEG magic
    }

    [Fact]
    public async Task GetThumbnailVariantAsync_Creates128pxThumbAndInvalidatesOnDelete()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"simpos_img_thumb_{Guid.NewGuid():N}");
        try
        {
            var svc = new ProductImageService(
                new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.NotFound)),
                new FakeExtSettings(),
                tempRoot);

            var raw = CreateTestPng(900, 900);
            var full = await svc.SaveCustomImageAsync("BRG-T1", "8991234567890", raw);
            var thumb = await svc.GetThumbnailVariantAsync(full, "BRG-T1");

            using var decodedFull = SKBitmap.Decode(full.Bytes);
            using var decodedThumb = SKBitmap.Decode(thumb.Bytes);
            Assert.Equal(512, decodedFull.Width);
            Assert.Equal(128, decodedThumb.Width);
            Assert.True(thumb.Bytes.Length <= full.Bytes.Length);
            Assert.True(File.Exists(Path.Combine(svc.ThumbsDirectory, "BRG-T1.jpg")));

            svc.DeleteCustomImage("BRG-T1", "8991234567890");
            Assert.False(File.Exists(Path.Combine(svc.ThumbsDirectory, "BRG-T1.jpg")));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void GetEffectiveConfig_RespectsPriorityAndDefaultCx()
    {
        var embedded = new ProductImageDefaultValues(
            "https://embedded.example",
            "emb-key",
            "",
            "b30d3145f8a7243a2",
            HasEmbeddedSecrets: true);
        var provider = new StaticDefaultsProvider(embedded);

        // 1. Kosong -> Default Bawaan
        var svcDefault = new ProductImageService(
            new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.NotFound)),
            new FakeExtSettings(),
            Path.GetTempPath(),
            provider);
        var cfg1 = svcDefault.GetEffectiveConfig();
        Assert.Equal("https://embedded.example", cfg1.BaseUrl);
        Assert.Equal("emb-key", cfg1.ProductApiKey);
        Assert.Equal("b30d3145f8a7243a2", cfg1.GoogleCseCx);
        Assert.Equal("Default Bawaan", cfg1.OverallSource);
        Assert.False(cfg1.HasGoogleCseApiKey);

        // 2. Override lokal mengalahkan embedded default
        var overrideExt = new FakeExtSettings(new()
        {
            ["productApiKey"] = "dpapi:mock-enc",
            ["googleCseCx"] = "custom-cx-999"
        });
        var svcOverride = new ProductImageService(
            new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.NotFound)),
            overrideExt,
            Path.GetTempPath(),
            provider,
            secretUnprotector: s => s == "dpapi:mock-enc" ? "local-key" : s);
        var cfg2 = svcOverride.GetEffectiveConfig();
        Assert.Equal("local-key", cfg2.ProductApiKey);
        Assert.Equal("custom-cx-999", cfg2.GoogleCseCx);
        Assert.Equal("Override Lokal", cfg2.OverallSource);
    }

    [Fact]
    public void ExtendedSettingsStore_DpapiRoundTripAndRemoveKeysWork()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tempJson = Path.Combine(Path.GetTempPath(), $"simpos_ext_{Guid.NewGuid():N}.json");
        try
        {
            var store = new KasirApiService.Host.Services.ExtendedSettingsStore(tempJson);
            var enc = KasirApiService.Host.Services.ExtendedSettingsStore.ProtectSecret("pos_secret_123");
            Assert.StartsWith("dpapi:", enc);
            Assert.Equal("pos_secret_123", KasirApiService.Host.Services.ExtendedSettingsStore.UnprotectSecret(enc));
            Assert.Equal("plain_legacy", KasirApiService.Host.Services.ExtendedSettingsStore.UnprotectSecret("plain_legacy"));

            store.MergeUpdate(new Dictionary<string, string?> { ["productApiKey"] = enc, ["googleCseCx"] = "override-cx" });
            Assert.Equal(enc, store.GetString("productApiKey"));

            store.RemoveKeys(["productApiKey", "googleCseCx"]);
            Assert.Equal(string.Empty, store.GetString("productApiKey"));
            Assert.Equal(string.Empty, store.GetString("googleCseCx"));
        }
        finally
        {
            if (File.Exists(tempJson)) File.Delete(tempJson);
        }
    }

    [Fact]
    public async Task SearchImagesAsync_GoogleCseWithoutKey_ReturnsUseClientEmbed()
    {
        var svc = new ProductImageService(
            new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.NotFound)),
            new FakeExtSettings(),
            Path.GetTempPath());
        var res = await svc.SearchImagesAsync("8991234567890", "KOPI", "google");
        Assert.Equal("google", res.Provider);
        Assert.True(res.UseClientEmbed);
        Assert.Empty(res.Items);
        Assert.Null(res.Warning);
    }

    private sealed class StaticDefaultsProvider(ProductImageDefaultValues values) : IProductImageDefaultsProvider
    {
        public ProductImageDefaultValues GetDefaults() => values;
    }

    [Fact]
    public async Task SaveAndDeleteCustomImage_ManagesDiskStorageAndMissCache()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"simpos_img_test_{Guid.NewGuid():N}");
        try
        {
            var svc = new ProductImageService(
                new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.NotFound)),
                new FakeExtSettings(),
                tempRoot);

            var raw = CreateTestPng(400, 400);
            var saved = await svc.SaveCustomImageAsync("BRG-001", "8990001234567", raw);
            Assert.Equal("custom", saved.Source);
            Assert.Equal("image/jpeg", saved.ContentType);
            Assert.True(svc.HasCustomImage("BRG-001"));
            Assert.NotNull(svc.TryGetCustomImage("BRG-001"));

            Assert.True(svc.DeleteCustomImage("BRG-001", "8990001234567"));
            Assert.False(svc.HasCustomImage("BRG-001"));
            Assert.Null(svc.TryGetCustomImage("BRG-001"));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task LookupProductByBarcodeAsync_PadsTo13DigitsAndUppercasesName()
    {
        var requestedUrls = new List<string>();
        var handler = new Func<HttpRequestMessage, HttpResponseMessage>(req =>
        {
            requestedUrls.Add(req.RequestUri!.AbsolutePath);
            if (req.RequestUri.AbsolutePath.EndsWith("/0089686043815", StringComparison.Ordinal))
            {
                const string json = """
                {
                  "data": {
                    "code": "0089686043815",
                    "source": "food",
                    "name": "Indomie Goreng Spesial 85 g",
                    "brands": ["indomie"],
                    "quantity": "85 g",
                    "has_image": true,
                    "images": {
                      "front": {
                        "proxy": {
                          "medium_400": "/api/v1/images/food/0089686043815/front.400.jpg"
                        }
                      }
                    }
                  }
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var ext = new FakeExtSettings(new()
        {
            ["productApiBaseUrl"] = "https://mock.workers.dev",
            ["productApiKey"] = "test-key"
        });
        var tempRoot = Path.Combine(Path.GetTempPath(), $"simpos_img_lookup_{Guid.NewGuid():N}");
        try
        {
            var svc = new ProductImageService(new StubHttpClientFactory(handler), ext, tempRoot);
            var res = await svc.LookupProductByBarcodeAsync("89686043815");

            Assert.True(res.Found);
            Assert.Equal("0089686043815", res.Barcode);
            Assert.Equal("INDOMIE GORENG SPESIAL 85 G", res.SuggestedName);
            Assert.Equal("INDOMIE", res.Brand);
            Assert.True(res.HasImage);
            Assert.Contains("/api/v1/products/89686043815", requestedUrls);
            Assert.Contains("/api/v1/products/0089686043815", requestedUrls);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task SearchImagesAsync_GoogleCse_FallsBackFromBarcodeToNameAndCapsAt3()
    {
        var ext = new FakeExtSettings(new()
        {
            ["googleCseApiKey"] = "gkey",
            ["googleCseCx"] = "gcx"
        });
        var handler = new Func<HttpRequestMessage, HttpResponseMessage>(req =>
        {
            var q = req.RequestUri!.Query;
            if (q.Contains("8991112223334"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };

            const string json = """
            {
              "items": [
                { "title": "Img 1", "link": "https://cdn.example.com/1.jpg", "image": { "thumbnailLink": "https://t.example.com/1.jpg", "width": 800, "height": 800 } },
                { "title": "Img 2", "link": "https://cdn.example.com/2.jpg", "image": { "thumbnailLink": "https://t.example.com/2.jpg", "width": 600, "height": 600 } },
                { "title": "Img 3", "link": "https://cdn.example.com/3.jpg", "image": { "thumbnailLink": "https://t.example.com/3.jpg", "width": 500, "height": 500 } },
                { "title": "Img 4", "link": "https://cdn.example.com/4.jpg", "image": { "thumbnailLink": "https://t.example.com/4.jpg", "width": 400, "height": 400 } }
              ]
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        });

        var tempRoot = Path.Combine(Path.GetTempPath(), $"simpos_img_cse_{Guid.NewGuid():N}");
        try
        {
            var svc = new ProductImageService(new StubHttpClientFactory(handler), ext, tempRoot);
            var res = await svc.SearchImagesAsync("8991112223334", "KOPI KAPAL API", "google");

            Assert.True(res.FallbackUsed);
            Assert.Equal("KOPI KAPAL API", res.UsedQuery);
            Assert.Equal(3, res.Items.Count);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("http://localhost:5050/a.jpg", true)]
    [InlineData("http://127.0.0.1/a.jpg", true)]
    [InlineData("http://192.168.1.10/a.jpg", true)]
    [InlineData("http://10.0.0.5/a.jpg", true)]
    [InlineData("http://169.254.169.254/latest/meta-data", true)]
    public async Task IsDisallowedRemoteHostAsync_BlocksSsrfTargets(string url, bool blocked)
    {
        var result = await ProductImageService.IsDisallowedRemoteHostAsync(new Uri(url));
        Assert.Equal(blocked, result);
    }

    [Fact]
    public async Task NegativeCache_PreventsRepeatedExternalCalls()
    {
        int calls = 0;
        var handler = new Func<HttpRequestMessage, HttpResponseMessage>(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var ext = new FakeExtSettings(new()
        {
            ["productApiBaseUrl"] = "https://mock.workers.dev",
            ["productApiKey"] = "test-key"
        });
        var tempRoot = Path.Combine(Path.GetTempPath(), $"simpos_img_neg_{Guid.NewGuid():N}");
        try
        {
            var svc = new ProductImageService(new StubHttpClientFactory(handler), ext, tempRoot);
            Assert.Null(await svc.GetOrFetchCachedBarcodeImageAsync("8999999999999"));
            int afterFirst = calls;
            Assert.Null(await svc.GetOrFetchCachedBarcodeImageAsync("8999999999999"));
            Assert.Equal(afterFirst, calls);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
