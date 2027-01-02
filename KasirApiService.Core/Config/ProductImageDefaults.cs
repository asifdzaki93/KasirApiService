namespace KasirApiService.Core.Config;

public static class ProductImageDefaultConstants
{
    public const string DefaultProductApiBaseUrl = "https://pos-product-api.kasirvipofficial.workers.dev";
    public const string DefaultGoogleCseCx = "b30d3145f8a7243a2";
}

public sealed record ProductImageDefaultValues(
    string ProductApiBaseUrl,
    string ProductApiKey,
    string GoogleCseApiKey,
    string GoogleCseCx,
    bool HasEmbeddedSecrets);

public interface IProductImageDefaultsProvider
{
    ProductImageDefaultValues GetDefaults();
}

public sealed class BuiltInProductImageDefaultsProvider : IProductImageDefaultsProvider
{
    public static readonly BuiltInProductImageDefaultsProvider Instance = new();

    public ProductImageDefaultValues GetDefaults() => new(
        ProductImageDefaultConstants.DefaultProductApiBaseUrl,
        string.Empty,
        string.Empty,
        ProductImageDefaultConstants.DefaultGoogleCseCx,
        HasEmbeddedSecrets: false);
}

public sealed record EffectiveProductImageConfig(
    string BaseUrl,
    string BaseUrlSource,
    string ProductApiKey,
    string ProductApiKeySource,
    string GoogleCseApiKey,
    string GoogleCseApiKeySource,
    string GoogleCseCx,
    string GoogleCseCxSource,
    string OverallSource)
{
    public bool HasProductApiKey => !string.IsNullOrWhiteSpace(ProductApiKey);
    public bool HasGoogleCseApiKey => !string.IsNullOrWhiteSpace(GoogleCseApiKey);
    public bool HasGoogleCseCx => !string.IsNullOrWhiteSpace(GoogleCseCx);
}

