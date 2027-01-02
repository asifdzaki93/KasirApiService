using System.Reflection;
using System.Text.Json;
using KasirApiService.Core.Config;

namespace KasirApiService.Host.Services;

/// <summary>
/// Membaca default kredensial Katalog Produk Global &amp; Google CSE dari resource tersemat
/// <c>KasirApiService.Host.secrets.defaults.json</c> (gitignored, dibundel saat build/publish)
/// lalu jatuh balik ke konstanta non-rahasia bawaan kode.
/// </summary>
public sealed class EmbeddedProductImageDefaultsProvider : IProductImageDefaultsProvider
{
    public const string ResourceName = "KasirApiService.Host.secrets.defaults.json";
    private readonly Lazy<ProductImageDefaultValues> _values;

    public EmbeddedProductImageDefaultsProvider()
    {
        _values = new Lazy<ProductImageDefaultValues>(Load, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public ProductImageDefaultValues GetDefaults() => _values.Value;

    private static ProductImageDefaultValues Load()
    {
        string baseUrl = ProductImageDefaultConstants.DefaultProductApiBaseUrl;
        string apiKey = string.Empty;
        string cseKey = string.Empty;
        string cseCx = ProductImageDefaultConstants.DefaultGoogleCseCx;
        bool hasEmbedded = false;

        try
        {
            var asm = typeof(EmbeddedProductImageDefaultsProvider).Assembly;
            using var stream = asm.GetManifestResourceStream(ResourceName);
            if (stream is not null)
            {
                using var doc = JsonDocument.Parse(stream);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    var u = TryGetString(root, "productApiBaseUrl");
                    if (!string.IsNullOrWhiteSpace(u)) baseUrl = u.Trim().TrimEnd('/');

                    var k = TryGetString(root, "productApiKey");
                    if (!string.IsNullOrWhiteSpace(k)) apiKey = k.Trim();

                    var ck = TryGetString(root, "googleCseApiKey");
                    if (!string.IsNullOrWhiteSpace(ck)) cseKey = ck.Trim();

                    var cx = TryGetString(root, "googleCseCx");
                    if (!string.IsNullOrWhiteSpace(cx)) cseCx = cx.Trim();

                    hasEmbedded = !string.IsNullOrEmpty(apiKey) || !string.IsNullOrEmpty(cseKey);
                }
            }
        }
        catch
        {
            // Tetap aman memakai konstanta non-rahasia bila resource tidak terbaca
        }

        return new ProductImageDefaultValues(baseUrl, apiKey, cseKey, cseCx, hasEmbedded);
    }

    private static string? TryGetString(JsonElement obj, string name)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.String)
                return prop.Value.GetString();
        }
        return null;
    }
}

