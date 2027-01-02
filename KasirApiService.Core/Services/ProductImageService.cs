using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using KasirApiService.Core.Config;
using SkiaSharp;

namespace KasirApiService.Core.Services;

public sealed record ResolvedProductImage(byte[] Bytes, string ContentType, string Source, string ETag);

public sealed record BarcodeCatalogLookupResult(
    bool Found,
    string Barcode,
    string? SuggestedName,
    string? Brand,
    string? Quantity,
    string? Source,
    bool HasImage,
    string? ImagePreviewUrl,
    string? ExternalProxyPath,
    bool AlreadyHasCustomImage = false);

public sealed record ProductImageCandidate(
    string Title,
    string ThumbnailUrl,
    string SourceUrl,
    string Provider,
    int? Width,
    int? Height);

public sealed record ProductImageSearchResult(
    string Provider,
    string UsedQuery,
    bool FallbackUsed,
    List<ProductImageCandidate> Items,
    string? Warning = null,
    bool UseClientEmbed = false);

public sealed record ProductApiTestResult(
    bool HealthOk,
    bool AuthOk,
    bool GoogleCseConfigured,
    string BaseUrl,
    string Message,
    string ConfigSource = "Default Bawaan");

/// <summary>
/// Layanan terpusat gambar produk:
/// 1) Upload / Google CSE disimpan di disk (_image/products/{kode}.jpg) agar .FDB tidak membengkak.
/// 2) Fallback BLOB BARANG.GAMBAR lama tetap didukung (read-only).
/// 3) Fallback ke pos-product-api berbasis barcode dengan disk cache 30 hari &amp; negative cache 24 jam.
/// 4) Dual-size ringan: Full maks 512px Q78 (~12–25 KB) &amp; Thumb 128px Q72 (~2.5–5 KB) + RAM LRU 400.
/// 5) Pencarian kandidat gambar gratis (pos-product-api) maupun Google CSE (3 teratas).
/// </summary>
public sealed class ProductImageService
{
    public const string DefaultProductApiBaseUrl = ProductImageDefaultConstants.DefaultProductApiBaseUrl;
    public const string DefaultGoogleCseCx = ProductImageDefaultConstants.DefaultGoogleCseCx;
    public const int MaxOptimizedDimension = 512;
    public const int OptimizedJpegQuality = 78;
    public const int ThumbDimension = 128;
    public const int ThumbJpegQuality = 72;
    public const int MaxDownloadBytes = 10 * 1024 * 1024;
    public const long MaxDiskCacheBytes = 200L * 1024 * 1024;
    public const int MaxRamThumbEntries = 400;

    private static readonly TimeSpan CacheTtl = TimeSpan.FromDays(30);
    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan ExternalTimeout = TimeSpan.FromSeconds(5);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IExtendedSettingsProvider _extSettings;
    private readonly IProductImageDefaultsProvider _defaultsProvider;
    private readonly Func<string, string>? _secretUnprotector;
    private readonly string _productsDir;
    private readonly string _cacheDir;
    private readonly string _thumbsDir;
    private readonly string _missIndexPath;

    private readonly SemaphoreSlim _externalThrottle = new(6, 6);
    private readonly ConcurrentDictionary<string, Task<byte[]?>> _inFlightBarcodeFetch = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _missIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _missLock = new();
    private bool _missLoaded;

    private readonly object _ramThumbLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, ResolvedProductImage Img)>> _ramThumbMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, ResolvedProductImage Img)> _ramThumbLru = new();
    private int _pruneInProgress;

    public string ProductsDirectory => _productsDir;
    public string CacheDirectory => _cacheDir;
    public string ThumbsDirectory => _thumbsDir;

    public ProductImageService(
        IHttpClientFactory httpClientFactory,
        IExtendedSettingsProvider extSettings,
        string? imageRootDir = null,
        IProductImageDefaultsProvider? defaultsProvider = null,
        Func<string, string>? secretUnprotector = null)
    {
        _httpClientFactory = httpClientFactory;
        _extSettings = extSettings;
        _defaultsProvider = defaultsProvider ?? BuiltInProductImageDefaultsProvider.Instance;
        _secretUnprotector = secretUnprotector;
        var root = string.IsNullOrWhiteSpace(imageRootDir)
            ? Path.Combine(SettingIniReader.GetExecutableDirectory(), "_image")
            : imageRootDir;
        _productsDir = Path.Combine(root, "products");
        _cacheDir = Path.Combine(root, "cache");
        _thumbsDir = Path.Combine(root, "thumbs");
        _missIndexPath = Path.Combine(_cacheDir, "_miss_index.json");
    }

    public EffectiveProductImageConfig GetEffectiveConfig()
    {
        var defaults = _defaultsProvider.GetDefaults();

        var (baseUrl, baseUrlSrc) = ResolveSetting(
            "productApiBaseUrl",
            "KASIR_PRODUCT_API_BASE_URL",
            defaults.ProductApiBaseUrl,
            ProductImageDefaultConstants.DefaultProductApiBaseUrl,
            isSecret: false);
        baseUrl = baseUrl.TrimEnd('/');

        var (apiKey, apiKeySrc) = ResolveSetting(
            "productApiKey",
            "KASIR_PRODUCT_API_KEY",
            defaults.ProductApiKey,
            string.Empty,
            isSecret: true);

        var (cseKey, cseKeySrc) = ResolveSetting(
            "googleCseApiKey",
            "KASIR_GOOGLE_CSE_API_KEY",
            defaults.GoogleCseApiKey,
            string.Empty,
            isSecret: true);

        var (cseCx, cseCxSrc) = ResolveSetting(
            "googleCseCx",
            "KASIR_GOOGLE_CSE_CX",
            defaults.GoogleCseCx,
            ProductImageDefaultConstants.DefaultGoogleCseCx,
            isSecret: false);

        string overall =
            baseUrlSrc == "Override Lokal" || apiKeySrc == "Override Lokal" || cseKeySrc == "Override Lokal" || cseCxSrc == "Override Lokal"
                ? "Override Lokal"
                : baseUrlSrc == "Environment" || apiKeySrc == "Environment" || cseKeySrc == "Environment" || cseCxSrc == "Environment"
                    ? "Environment"
                    : "Default Bawaan";

        return new EffectiveProductImageConfig(
            baseUrl, baseUrlSrc,
            apiKey, apiKeySrc,
            cseKey, cseKeySrc,
            cseCx, cseCxSrc,
            overall);
    }

    private (string Value, string Source) ResolveSetting(
        string extKey,
        string envKey,
        string embeddedDefault,
        string builtInDefault,
        bool isSecret)
    {
        var localRaw = _extSettings.GetString(extKey, string.Empty).Trim();
        if (!string.IsNullOrEmpty(localRaw))
        {
            var val = isSecret && _secretUnprotector is not null ? _secretUnprotector(localRaw).Trim() : localRaw;
            if (!string.IsNullOrEmpty(val))
                return (val, "Override Lokal");
        }

        var envRaw = Environment.GetEnvironmentVariable(envKey)?.Trim();
        if (!string.IsNullOrEmpty(envRaw))
            return (envRaw, "Environment");

        if (!string.IsNullOrWhiteSpace(embeddedDefault))
            return (embeddedDefault.Trim(), "Default Bawaan");

        if (!string.IsNullOrWhiteSpace(builtInDefault))
            return (builtInDefault.Trim(), "Default Bawaan");

        return (string.Empty, "Belum Diisi");
    }

    private static readonly System.Text.RegularExpressions.Regex LeadingRetailPrefixRegex = new(
        @"^\s*\d+\s*(?:PCS|PC|BOX|PACK|PAK|BKS|BUNGKUS|SACHET|SCT|BOTOL|BTL|KALENG|KLG|LSN|LUSIN|DUS|KRT|KARTON|RENTENG|RENCENG|RTG|SLOP|STRIP|TAB)\b[\s\-./]*",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex LvlAbbrevRegex = new(
        @"\bLVL\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    public static string CleanProductSearchName(string? raw)
    {
        var original = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(original)) return string.Empty;

        var cleaned = LeadingRetailPrefixRegex.Replace(original, string.Empty);
        cleaned = LvlAbbrevRegex.Replace(cleaned, "LEVEL");
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s+", " ").Trim();
        return string.IsNullOrEmpty(cleaned) ? original : cleaned;
    }

    public static bool IsStandardRetailBarcode(string value) =>
        !string.IsNullOrEmpty(value) && IsAllAsciiDigits(value) && value.Length is 8 or 12 or 13 or 14;

    public static bool IsCandidateFactoryBarcode(string? barcode, string? kodeBarang)
    {
        var bc = (barcode ?? string.Empty).Trim();
        var kd = (kodeBarang ?? string.Empty).Trim();

        if (!string.IsNullOrEmpty(bc))
        {
            if (bc.Length >= 6 && !string.Equals(bc, kd, StringComparison.OrdinalIgnoreCase))
                return true;
            if (IsStandardRetailBarcode(bc))
                return true;
        }

        // Sebagian toko menyimpan EAN-8/UPC-A/EAN-13/GTIN-14 langsung di kolom KODE_BARANG
        // PLU internal 10 digit SIMPOS (mis. 0102100020) dikecualikan agar tidak salah dicari ke katalog global
        if (IsStandardRetailBarcode(kd))
            return true;

        return false;
    }

    public static bool IsAllAsciiDigits(string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        foreach (var ch in value)
        {
            if (ch is < '0' or > '9') return false;
        }
        return true;
    }

    public static string SanitizeFileKey(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var invalid = Path.GetInvalidFileNameChars();
        Span<char> buf = stackalloc char[Math.Min(raw.Trim().Length, 128)];
        var trimmed = raw.Trim();
        int len = Math.Min(trimmed.Length, 128);
        for (int i = 0; i < len; i++)
        {
            char c = trimmed[i];
            buf[i] = (Array.IndexOf(invalid, c) >= 0 || c is '/' or '\\' or '.' or ' ') ? '_' : c;
        }
        return new string(buf[..len]).ToUpperInvariant();
    }

    public static string ComputeETag(byte[] data)
    {
        uint hash = 2166136261u;
        for (int i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= 16777619u;
        }
        return $"\"{data.Length:X}-{hash:X8}\"";
    }

    public static byte[] OptimizeToJpegBytes(byte[] rawBytes, int maxDimension = MaxOptimizedDimension, int jpegQuality = OptimizedJpegQuality)
    {
        if (rawBytes is null || rawBytes.Length == 0)
            throw new InvalidDataException("Data gambar kosong.");

        using var ms = new MemoryStream(rawBytes, writable: false);
        using var codec = SKCodec.Create(ms)
            ?? throw new InvalidDataException("Format gambar tidak didukung atau file rusak.");

        using var original = SKBitmap.Decode(codec)
            ?? throw new InvalidDataException("Gagal mendekode gambar.");

        using var oriented = ApplyExifOrigin(original, codec.EncodedOrigin);
        var src = oriented ?? original;

        int targetW = src.Width;
        int targetH = src.Height;
        if (targetW > maxDimension || targetH > maxDimension)
        {
            double ratio = Math.Min((double)maxDimension / targetW, (double)maxDimension / targetH);
            targetW = Math.Max(1, (int)Math.Round(targetW * ratio));
            targetH = Math.Max(1, (int)Math.Round(targetH * ratio));
        }

        SKBitmap? resized = null;
        try
        {
            var finalBmp = src;
            if (targetW != src.Width || targetH != src.Height)
            {
                resized = src.Resize(new SKImageInfo(targetW, targetH), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
                    ?? throw new InvalidOperationException("Gagal mengubah ukuran gambar.");
                finalBmp = resized;
            }

            using var image = SKImage.FromBitmap(finalBmp);
            using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, jpegQuality)
                ?? throw new InvalidOperationException("Gagal mengenkode gambar ke JPEG.");
            return encoded.ToArray();
        }
        finally
        {
            resized?.Dispose();
        }
    }

    private static SKBitmap? ApplyExifOrigin(SKBitmap bitmap, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default)
            return null;

        bool swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        int w = swap ? bitmap.Height : bitmap.Width;
        int h = swap ? bitmap.Width : bitmap.Height;

        var rotated = new SKBitmap(w, h, bitmap.ColorType, bitmap.AlphaType);
        using var canvas = new SKCanvas(rotated);
        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Scale(-1, 1, w / 2f, h / 2f);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.RotateDegrees(180, w / 2f, h / 2f);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Scale(1, -1, w / 2f, h / 2f);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(w, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, h);
                canvas.RotateDegrees(270);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.Scale(-1, 1, w / 2f, h / 2f);
                canvas.Translate(w, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Scale(-1, 1, w / 2f, h / 2f);
                canvas.Translate(0, h);
                canvas.RotateDegrees(270);
                break;
        }
        using (var skImg = SKImage.FromBitmap(bitmap))
            canvas.DrawImage(skImg, 0, 0);
        return rotated;
    }

    public bool HasCustomImage(string kodeBarang)
    {
        var path = GetCustomImagePath(kodeBarang);
        return path is not null && File.Exists(path);
    }

    public long GetCustomImageVersion(string kodeBarang)
    {
        var path = GetCustomImagePath(kodeBarang);
        if (path is null || !File.Exists(path)) return 0;
        return File.GetLastWriteTimeUtc(path).Ticks;
    }

    public long GetCatalogCacheVersion(string barcode)
    {
        var path = GetCacheImagePath(barcode);
        if (path is null || !File.Exists(path)) return 0;
        return File.GetLastWriteTimeUtc(path).Ticks;
    }

    public async Task<ResolvedProductImage> GetThumbnailVariantAsync(
        ResolvedProductImage full,
        string cacheKey,
        CancellationToken ct = default)
    {
        var safeKey = SanitizeFileKey(cacheKey);
        if (string.IsNullOrEmpty(safeKey))
            return full;

        // 1. RAM LRU cache (instan untuk scrolling ribuan baris)
        if (TryGetRamThumb(safeKey, out var ramHit))
            return ramHit;

        // 2. Disk thumbnail cache (_image/thumbs/{key}.jpg)
        var thumbPath = Path.Combine(_thumbsDir, $"{safeKey}.jpg");
        if (File.Exists(thumbPath))
        {
            try
            {
                var bytes = await File.ReadAllBytesAsync(thumbPath, ct);
                if (bytes.Length > 0)
                {
                    var img = new ResolvedProductImage(bytes, "image/jpeg", full.Source, ComputeETag(bytes));
                    PutRamThumb(safeKey, img);
                    return img;
                }
            }
            catch { }
        }

        // 3. Resize dari full ke micro-thumbnail 128px Q72
        byte[] thumbBytes;
        try
        {
            thumbBytes = OptimizeToJpegBytes(full.Bytes, ThumbDimension, ThumbJpegQuality);
        }
        catch
        {
            return full;
        }

        try
        {
            Directory.CreateDirectory(_thumbsDir);
            var tmp = $"{thumbPath}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(tmp, thumbBytes, ct);
            File.Move(tmp, thumbPath, overwrite: true);
            SchedulePruneIfNeeded(_thumbsDir);
        }
        catch { }

        var result = new ResolvedProductImage(thumbBytes, "image/jpeg", full.Source, ComputeETag(thumbBytes));
        PutRamThumb(safeKey, result);
        return result;
    }

    public void InvalidateThumb(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var safeKey = SanitizeFileKey(key);
        if (string.IsNullOrEmpty(safeKey)) return;

        lock (_ramThumbLock)
        {
            if (_ramThumbMap.TryGetValue(safeKey, out var node))
            {
                _ramThumbLru.Remove(node);
                _ramThumbMap.Remove(safeKey);
            }
        }

        try
        {
            var thumbPath = Path.Combine(_thumbsDir, $"{safeKey}.jpg");
            if (File.Exists(thumbPath)) File.Delete(thumbPath);
        }
        catch { }
    }

    private bool TryGetRamThumb(string safeKey, out ResolvedProductImage img)
    {
        lock (_ramThumbLock)
        {
            if (_ramThumbMap.TryGetValue(safeKey, out var node))
            {
                _ramThumbLru.Remove(node);
                _ramThumbLru.AddFirst(node);
                img = node.Value.Img;
                return true;
            }
        }
        img = null!;
        return false;
    }

    private void PutRamThumb(string safeKey, ResolvedProductImage img)
    {
        lock (_ramThumbLock)
        {
            if (_ramThumbMap.TryGetValue(safeKey, out var existing))
            {
                _ramThumbLru.Remove(existing);
                existing.Value = (safeKey, img);
                _ramThumbLru.AddFirst(existing);
                return;
            }

            var node = _ramThumbLru.AddFirst((safeKey, img));
            _ramThumbMap[safeKey] = node;

            while (_ramThumbMap.Count > MaxRamThumbEntries && _ramThumbLru.Last is { } last)
            {
                _ramThumbLru.RemoveLast();
                _ramThumbMap.Remove(last.Value.Key);
            }
        }
    }

    private void SchedulePruneIfNeeded(string directory)
    {
        if (Interlocked.CompareExchange(ref _pruneInProgress, 1, 0) != 0)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                PruneDirectoryIfOverLimit(directory, MaxDiskCacheBytes);
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _pruneInProgress, 0);
            }
        });
    }

    public static void PruneDirectoryIfOverLimit(string directory, long maxBytes)
    {
        if (!Directory.Exists(directory) || maxBytes <= 0) return;
        var files = new DirectoryInfo(directory).EnumerateFiles("*.jpg")
            .Select(f => (File: f, f.Length, f.LastWriteTimeUtc))
            .OrderBy(x => x.LastWriteTimeUtc)
            .ToList();

        long total = files.Sum(x => x.Length);
        if (total <= maxBytes) return;

        long target = (long)(maxBytes * 0.8);
        foreach (var entry in files)
        {
            if (total <= target) break;
            try
            {
                entry.File.Delete();
                total -= entry.Length;
            }
            catch { }
        }
    }

    public ResolvedProductImage? TryGetCustomImage(string kodeBarang)
    {
        var path = GetCustomImagePath(kodeBarang);
        if (path is null || !File.Exists(path)) return null;
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0) return null;
            return new ResolvedProductImage(bytes, "image/jpeg", "custom", ComputeETag(bytes));
        }
        catch
        {
            return null;
        }
    }

    public async Task<ResolvedProductImage> SaveCustomImageAsync(
        string kodeBarang,
        string? barcode,
        byte[] rawBytes,
        CancellationToken ct = default)
    {
        var optimized = OptimizeToJpegBytes(rawBytes);
        Directory.CreateDirectory(_productsDir);
        var target = GetCustomImagePath(kodeBarang)
            ?? throw new ArgumentException("Kode barang tidak valid.", nameof(kodeBarang));

        var tmp = $"{target}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllBytesAsync(tmp, optimized, ct);
        File.Move(tmp, target, overwrite: true);

        ClearNegativeCache(barcode);
        ClearNegativeCache(kodeBarang);
        InvalidateThumb(kodeBarang);
        InvalidateThumb(barcode);

        return new ResolvedProductImage(optimized, "image/jpeg", "custom", ComputeETag(optimized));
    }

    public bool DeleteCustomImage(string kodeBarang, string? barcode = null)
    {
        var target = GetCustomImagePath(kodeBarang);
        bool deleted = false;
        if (target is not null && File.Exists(target))
        {
            File.Delete(target);
            deleted = true;
        }
        ClearNegativeCache(barcode);
        ClearNegativeCache(kodeBarang);
        InvalidateThumb(kodeBarang);
        InvalidateThumb(barcode);
        return deleted;
    }

    public async Task<ResolvedProductImage?> GetOrFetchCachedBarcodeImageAsync(string barcode, CancellationToken ct = default)
    {
        var cleanBc = (barcode ?? string.Empty).Trim();
        if (cleanBc.Length < 6) return null;

        var bytes = await _inFlightBarcodeFetch.GetOrAdd(
            cleanBc,
            bc => FetchOrLoadBarcodeImageCoreAsync(bc, ct));

        try
        {
            _inFlightBarcodeFetch.TryRemove(cleanBc, out _);
        }
        catch { }

        if (bytes is not { Length: > 0 }) return null;
        return new ResolvedProductImage(bytes, "image/jpeg", "catalog", ComputeETag(bytes));
    }

    public async Task<BarcodeCatalogLookupResult> LookupProductByBarcodeAsync(
        string barcode,
        string? kodeBarang = null,
        CancellationToken ct = default)
    {
        var cleanBc = (barcode ?? string.Empty).Trim();
        bool hasCustom = !string.IsNullOrWhiteSpace(kodeBarang) && HasCustomImage(kodeBarang);

        if (cleanBc.Length < 6)
            return new BarcodeCatalogLookupResult(false, cleanBc, null, null, null, null, false, null, null, hasCustom);

        var fetched = await FetchExternalBarcodeProductAsync(cleanBc, ct);
        if (fetched is null)
            return new BarcodeCatalogLookupResult(false, cleanBc, null, null, null, null, false, null, null, hasCustom);

        var previewUrl = fetched.HasImage
            ? $"/api/master/items/image-by-barcode/{Uri.EscapeDataString(fetched.Barcode)}"
            : null;

        return new BarcodeCatalogLookupResult(
            Found: true,
            Barcode: fetched.Barcode,
            SuggestedName: fetched.SuggestedName,
            Brand: fetched.Brand,
            Quantity: fetched.Quantity,
            Source: fetched.Source,
            HasImage: fetched.HasImage,
            ImagePreviewUrl: previewUrl,
            ExternalProxyPath: fetched.ExternalProxyPath,
            AlreadyHasCustomImage: hasCustom);
    }

    public async Task<ProductImageSearchResult> SearchImagesAsync(
        string? barcode,
        string? name,
        string? provider,
        CancellationToken ct = default)
    {
        var normProvider = string.Equals(provider?.Trim(), "google", StringComparison.OrdinalIgnoreCase)
            ? "google"
            : "catalog";

        var bc = (barcode ?? string.Empty).Trim();
        var nm = (name ?? string.Empty).Trim();
        var primaryQuery = !string.IsNullOrEmpty(bc) ? bc : nm;

        if (string.IsNullOrEmpty(primaryQuery))
            return new ProductImageSearchResult(normProvider, string.Empty, false, [], "Masukkan barcode atau nama barang terlebih dahulu.");

        if (normProvider == "google")
            return await SearchGoogleCseAsync(bc, nm, primaryQuery, ct);

        return await SearchCatalogApiAsync(bc, nm, primaryQuery, ct);
    }

    public async Task<ResolvedProductImage> DownloadAndSaveCustomImageFromUrlAsync(
        string kodeBarang,
        string? barcode,
        string imageUrl,
        CancellationToken ct = default)
    {
        var raw = (imageUrl ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
            throw new ArgumentException("URL gambar kosong.");

        byte[] downloaded;

        // Jika proxy lokal (/api/master/items/proxy-preview?path=...)
        if (raw.StartsWith("/api/master/items/proxy-preview", StringComparison.OrdinalIgnoreCase))
        {
            var qIdx = raw.IndexOf("path=", StringComparison.OrdinalIgnoreCase);
            if (qIdx < 0)
                throw new ArgumentException("Path proxy gambar tidak valid.");
            var enc = raw[(qIdx + 5)..];
            var amp = enc.IndexOf('&');
            if (amp >= 0) enc = enc[..amp];
            var proxyPath = Uri.UnescapeDataString(enc);
            var proxied = await DownloadExternalProxyImageAsync(proxyPath, ct)
                ?? throw new InvalidOperationException("Gagal mengunduh gambar dari katalog.");
            downloaded = proxied.Bytes;
        }
        // Jika path proxy pos-product-api langsung (/api/v1/images/...)
        else if (raw.StartsWith("/api/v1/images/", StringComparison.OrdinalIgnoreCase))
        {
            var proxied = await DownloadExternalProxyImageAsync(raw, ct)
                ?? throw new InvalidOperationException("Gagal mengunduh gambar dari katalog.");
            downloaded = proxied.Bytes;
        }
        else
        {
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new ArgumentException("URL gambar harus berupa http/https atau path katalog yang valid.");
            }

            // Cegah SSRF ke host lokal / jaringan privat
            if (await IsDisallowedRemoteHostAsync(uri, ct))
                throw new InvalidOperationException("Host URL gambar tidak diizinkan demi keamanan.");

            using var client = _httpClientFactory.CreateClient("ProductImageDownloader");
            client.Timeout = TimeSpan.FromSeconds(10);
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("User-Agent", "SIMPOS-BackOffice/1.4 (+https://kasirvip.local)");

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Gagal mengunduh gambar (HTTP {(int)resp.StatusCode}).");

            downloaded = await ReadBytesWithLimitAsync(resp.Content, MaxDownloadBytes, ct);
        }

        return await SaveCustomImageAsync(kodeBarang, barcode, downloaded, ct);
    }

    public async Task<(byte[] Bytes, string ContentType)?> DownloadExternalProxyImageAsync(string proxyPath, CancellationToken ct = default)
    {
        var clean = (proxyPath ?? string.Empty).Trim();
        if (!clean.StartsWith("/api/v1/images/", StringComparison.OrdinalIgnoreCase) || clean.Contains("..", StringComparison.Ordinal))
            return null;

        var cfg = GetEffectiveConfig();
        var baseUrl = cfg.BaseUrl;
        var apiKey = cfg.ProductApiKey;
        if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrEmpty(apiKey))
            return null;

        try
        {
            using var client = _httpClientFactory.CreateClient("ProductCatalogApi");
            client.Timeout = ExternalTimeout;
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{clean}");
            req.Headers.TryAddWithoutValidation("X-API-Key", apiKey);

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var bytes = await ReadBytesWithLimitAsync(resp.Content, MaxDownloadBytes, ct);
            var ctHeader = resp.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
            return (bytes, ctHeader);
        }
        catch
        {
            return null;
        }
    }

    public async Task<ProductApiTestResult> TestProductApiAsync(CancellationToken ct = default)
    {
        var cfg = GetEffectiveConfig();
        var baseUrl = cfg.BaseUrl;
        var apiKey = cfg.ProductApiKey;
        var cseKey = cfg.GoogleCseApiKey;
        var cseCx = cfg.GoogleCseCx;
        bool hasCseCx = !string.IsNullOrEmpty(cseCx);
        bool cseReady = hasCseCx;

        bool healthOk = false;
        bool authOk = false;
        string msg;

        try
        {
            using var client = _httpClientFactory.CreateClient("ProductCatalogApi");
            client.Timeout = TimeSpan.FromSeconds(6);

            using (var hResp = await client.GetAsync($"{baseUrl}/health", ct))
                healthOk = hResp.IsSuccessStatusCode;

            if (!healthOk)
            {
                return new ProductApiTestResult(false, false, cseReady, baseUrl, "Endpoint /health tidak merespons sukses.", cfg.OverallSource);
            }

            if (string.IsNullOrEmpty(apiKey))
            {
                return new ProductApiTestResult(true, false, cseReady, baseUrl, $"Server aktif, namun Product API Key belum dikonfigurasi ({cfg.OverallSource}).", cfg.OverallSource);
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/sync/status");
            req.Headers.TryAddWithoutValidation("X-API-Key", apiKey);
            using var aResp = await client.SendAsync(req, ct);
            authOk = aResp.IsSuccessStatusCode;

            string cseStatus = !string.IsNullOrEmpty(cseKey) && hasCseCx
                ? $"siap (API Key + CX: {cseCx})"
                : hasCseCx
                    ? $"aktif tanpa API Key (Widget CX: {cseCx})"
                    : "belum dikonfigurasi";

            msg = authOk
                ? $"Terhubung ke Katalog Produk Global [{cfg.OverallSource}]. Google CSE: {cseStatus}."
                : $"Server aktif, tetapi autentikasi gagal (HTTP {(int)aResp.StatusCode}). Periksa Product API Key di Tray KasirApiService.";
        }
        catch (Exception ex)
        {
            msg = $"Gagal terhubung: {ex.Message}";
        }

        return new ProductApiTestResult(healthOk, authOk, cseReady, baseUrl, msg, cfg.OverallSource);
    }

    public static async Task<bool> IsDisallowedRemoteHostAsync(Uri uri, CancellationToken ct = default)
    {
        var host = uri.Host;
        if (string.IsNullOrWhiteSpace(host)) return true;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;

        if (IPAddress.TryParse(host, out var directIp))
            return IsPrivateOrLoopbackIp(directIp);

        try
        {
            var addrs = await Dns.GetHostAddressesAsync(host, ct);
            return addrs.Length == 0 || addrs.Any(IsPrivateOrLoopbackIp);
        }
        catch
        {
            return true;
        }
    }

    public static bool IsPrivateOrLoopbackIp(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 10) return true;
            if (b[0] == 127) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 0) return true;
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.IPv6Loopback))
                return true;
            var b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true; // fc00::/7 ULA
        }

        return false;
    }

    private async Task<byte[]?> FetchOrLoadBarcodeImageCoreAsync(string barcode, CancellationToken ct)
    {
        var cachePath = GetCacheImagePath(barcode);
        if (cachePath is not null && File.Exists(cachePath))
        {
            var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(cachePath);
            if (age < CacheTtl)
            {
                try
                {
                    var cached = await File.ReadAllBytesAsync(cachePath, ct);
                    if (cached.Length > 0) return cached;
                }
                catch { }
            }
        }

        if (IsNegativeCached(barcode))
            return null;

        await _externalThrottle.WaitAsync(ct);
        try
        {
            var cfg = GetEffectiveConfig();
            if (string.IsNullOrEmpty(cfg.ProductApiKey))
                return null;

            var lookup = await FetchExternalBarcodeProductAsync(barcode, ct);
            if (lookup is null || !lookup.HasImage || string.IsNullOrWhiteSpace(lookup.ExternalProxyPath))
            {
                RecordNegativeCache(barcode);
                return null;
            }

            var downloaded = await DownloadExternalProxyImageAsync(lookup.ExternalProxyPath, ct);
            if (downloaded is null || downloaded.Value.Bytes.Length == 0)
            {
                RecordNegativeCache(barcode);
                return null;
            }

            var optimized = OptimizeToJpegBytes(downloaded.Value.Bytes);
            Directory.CreateDirectory(_cacheDir);
            if (cachePath is not null)
            {
                var tmp = $"{cachePath}.{Guid.NewGuid():N}.tmp";
                await File.WriteAllBytesAsync(tmp, optimized, ct);
                File.Move(tmp, cachePath, overwrite: true);
                SchedulePruneIfNeeded(_cacheDir);
            }
            ClearNegativeCache(barcode);
            InvalidateThumb(barcode);
            return optimized;
        }
        catch
        {
            return null;
        }
        finally
        {
            _externalThrottle.Release();
        }
    }

    private async Task<BarcodeCatalogLookupResult?> FetchExternalBarcodeProductAsync(string barcode, CancellationToken ct)
    {
        var cfg = GetEffectiveConfig();
        var baseUrl = cfg.BaseUrl;
        var apiKey = cfg.ProductApiKey;
        if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrEmpty(apiKey))
            return null;

        var candidates = new List<string> { barcode };
        if (IsAllAsciiDigits(barcode) && barcode.Length < 13)
            candidates.Add(barcode.PadLeft(13, '0'));

        using var client = _httpClientFactory.CreateClient("ProductCatalogApi");
        client.Timeout = ExternalTimeout;

        foreach (var bc in candidates)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/products/{Uri.EscapeDataString(bc)}?lang=id");
                req.Headers.TryAddWithoutValidation("X-API-Key", apiKey);

                using var resp = await client.SendAsync(req, ct);
                if (resp.StatusCode == HttpStatusCode.NotFound) continue;
                if (!resp.IsSuccessStatusCode) return null;

                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                    continue;

                string? rawName = data.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
                string? upperName = string.IsNullOrWhiteSpace(rawName) ? null : rawName.Trim().ToUpperInvariant();

                string? brand = null;
                if (data.TryGetProperty("brands", out var bEl) && bEl.ValueKind == JsonValueKind.Array && bEl.GetArrayLength() > 0)
                {
                    var b0 = bEl[0].GetString();
                    brand = string.IsNullOrWhiteSpace(b0) ? null : b0.Trim().ToUpperInvariant();
                }

                string? qty = data.TryGetProperty("quantity", out var qEl) && qEl.ValueKind == JsonValueKind.String ? qEl.GetString() : null;
                string? src = data.TryGetProperty("source", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() : null;
                bool hasImg = data.TryGetProperty("has_image", out var hiEl) && hiEl.ValueKind == JsonValueKind.True;

                string? proxyPath = null;
                if (data.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Object &&
                    imgs.TryGetProperty("front", out var front) && front.ValueKind == JsonValueKind.Object &&
                    front.TryGetProperty("proxy", out var proxy) && proxy.ValueKind == JsonValueKind.Object)
                {
                    proxyPath = TryGetString(proxy, "medium_400")
                        ?? TryGetString(proxy, "thumb_200")
                        ?? TryGetString(proxy, "full");
                }

                return new BarcodeCatalogLookupResult(
                    Found: true,
                    Barcode: bc,
                    SuggestedName: upperName,
                    Brand: brand,
                    Quantity: qty,
                    Source: src,
                    HasImage: hasImg && !string.IsNullOrWhiteSpace(proxyPath),
                    ImagePreviewUrl: null,
                    ExternalProxyPath: proxyPath);
            }
            catch
            {
                // Lanjutkan ke kandidat berikutnya bila ada
            }
        }

        return null;
    }

    private async Task<ProductImageSearchResult> SearchCatalogApiAsync(string barcode, string name, string primaryQuery, CancellationToken ct)
    {
        var cfg = GetEffectiveConfig();
        var baseUrl = cfg.BaseUrl;
        var apiKey = cfg.ProductApiKey;
        if (string.IsNullOrEmpty(apiKey))
            return new ProductImageSearchResult("catalog", primaryQuery, false, [], "Product API Key belum dikonfigurasi di Tray KasirApiService.");

        var items = new List<ProductImageCandidate>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool fallbackUsed = false;
        string usedQuery = primaryQuery;

        // 1. Jika barcode tersedia, cek langsung kecocokan barcode
        if (!string.IsNullOrEmpty(barcode))
        {
            var direct = await FetchExternalBarcodeProductAsync(barcode, ct);
            if (direct is { HasImage: true, ExternalProxyPath: not null })
            {
                var localPreview = $"/api/master/items/proxy-preview?path={Uri.EscapeDataString(direct.ExternalProxyPath)}";
                items.Add(new ProductImageCandidate(
                    direct.SuggestedName ?? barcode,
                    localPreview,
                    localPreview,
                    "catalog",
                    400,
                    400));
                seenPaths.Add(direct.ExternalProxyPath);
            }
        }

        // 2. Pencarian teks di Supabase FTS pos-product-api (bersihkan prefiks retail seperti '1 PCS'/'1 BOX' + fallback 2 kata)
        if (items.Count < 3)
        {
            var rawQText = !string.IsNullOrEmpty(name) ? name : primaryQuery;
            var cleanedQText = CleanProductSearchName(rawQText);
            if (!string.Equals(rawQText, primaryQuery, StringComparison.OrdinalIgnoreCase) && items.Count == 0)
            {
                fallbackUsed = true;
                usedQuery = cleanedQText;
            }

            var textQueries = new List<string> { cleanedQText };
            var words = cleanedQText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > 2)
                textQueries.Add(string.Join(' ', words.Take(2)));

            try
            {
                using var client = _httpClientFactory.CreateClient("ProductCatalogApi");
                client.Timeout = ExternalTimeout;

                foreach (var tq in textQueries)
                {
                    if (items.Count >= 3) break;
                    foreach (var suffix in new[] { "&country=id", string.Empty })
                    {
                        if (items.Count >= 3) break;
                        var url = $"{baseUrl}/api/v1/products?q={Uri.EscapeDataString(tq)}{suffix}&has_image=true&limit=3";
                        using var req = new HttpRequestMessage(HttpMethod.Get, url);
                        req.Headers.TryAddWithoutValidation("X-API-Key", apiKey);

                        using var resp = await client.SendAsync(req, ct);
                        if (!resp.IsSuccessStatusCode) continue;

                        var json = await resp.Content.ReadAsStringAsync(ct);
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var el in arr.EnumerateArray())
                            {
                                if (items.Count >= 3) break;
                                string? proxyPath = null;
                                if (el.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Object &&
                                    imgs.TryGetProperty("front", out var front) && front.ValueKind == JsonValueKind.Object &&
                                    front.TryGetProperty("proxy", out var proxy) && proxy.ValueKind == JsonValueKind.Object)
                                {
                                    proxyPath = TryGetString(proxy, "medium_400") ?? TryGetString(proxy, "thumb_200");
                                }
                                if (string.IsNullOrWhiteSpace(proxyPath) || !seenPaths.Add(proxyPath)) continue;

                                var title = (TryGetString(el, "name") ?? TryGetString(el, "code") ?? "Produk").Trim().ToUpperInvariant();
                                var localPreview = $"/api/master/items/proxy-preview?path={Uri.EscapeDataString(proxyPath)}";
                                items.Add(new ProductImageCandidate(title, localPreview, localPreview, "catalog", 400, 400));
                            }
                        }
                    }
                    if (items.Count > 0 && !string.Equals(tq, cleanedQText, StringComparison.OrdinalIgnoreCase))
                        usedQuery = tq;
                }
            }
            catch (Exception ex)
            {
                if (items.Count == 0)
                    return new ProductImageSearchResult("catalog", usedQuery, fallbackUsed, [], $"Gagal mencari di katalog global: {ex.Message}");
            }
        }

        return new ProductImageSearchResult("catalog", usedQuery, fallbackUsed, items.Take(3).ToList());
    }

    private async Task<ProductImageSearchResult> SearchGoogleCseAsync(string barcode, string name, string primaryQuery, CancellationToken ct)
    {
        var cfg = GetEffectiveConfig();
        var cseKey = cfg.GoogleCseApiKey;
        var cseCx = cfg.GoogleCseCx;
        if (string.IsNullOrEmpty(cseCx))
            return new ProductImageSearchResult(
                "google",
                primaryQuery,
                false,
                [],
                "Google CSE Engine ID (CX) belum dikonfigurasi di Tray KasirApiService → Pengaturan Katalog Produk & Gambar.");

        // Mode tanpa API Key: arahkan klien ke official Programmable Search Element (cse.js)
        if (string.IsNullOrEmpty(cseKey))
            return new ProductImageSearchResult(
                "google",
                primaryQuery,
                false,
                [],
                Warning: null,
                UseClientEmbed: true);

        var queries = new List<(string Query, bool IsFallback)> { (primaryQuery, false) };
        if (!string.IsNullOrEmpty(barcode) && !string.IsNullOrEmpty(name) && !string.Equals(barcode, name, StringComparison.OrdinalIgnoreCase))
            queries.Add((name, true));

        using var client = _httpClientFactory.CreateClient("GoogleCse");
        client.Timeout = TimeSpan.FromSeconds(8);

        foreach (var (q, isFallback) in queries)
        {
            var url = $"https://www.googleapis.com/customsearch/v1?key={Uri.EscapeDataString(cseKey)}&cx={Uri.EscapeDataString(cseCx)}&searchType=image&num=3&safe=active&q={Uri.EscapeDataString(q)}";
            try
            {
                using var resp = await client.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode)
                    return new ProductImageSearchResult("google", q, isFallback, [], $"Google CSE error (HTTP {(int)resp.StatusCode}). Periksa kuota atau API Key/CX.");

                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                var items = new List<ProductImageCandidate>();
                if (doc.RootElement.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        if (items.Count >= 3) break;
                        var link = TryGetString(el, "link");
                        if (string.IsNullOrWhiteSpace(link)) continue;
                        string? thumb = link;
                        int? width = null;
                        int? height = null;
                        if (el.TryGetProperty("image", out var imgEl) && imgEl.ValueKind == JsonValueKind.Object)
                        {
                            thumb = TryGetString(imgEl, "thumbnailLink") ?? link;
                            if (imgEl.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var w)) width = w;
                            if (imgEl.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var h)) height = h;
                        }
                        var title = (TryGetString(el, "title") ?? q).Trim();
                        items.Add(new ProductImageCandidate(title, thumb, link, "google", width, height));
                    }
                }

                if (items.Count > 0)
                    return new ProductImageSearchResult("google", q, isFallback, items);
            }
            catch (Exception ex)
            {
                return new ProductImageSearchResult("google", q, isFallback, [], $"Gagal menghubungi Google CSE: {ex.Message}");
            }
        }

        return new ProductImageSearchResult("google", queries[^1].Query, queries.Count > 1, [], "Tidak ditemukan gambar di Google CSE untuk kata kunci tersebut.");
    }

    private string GetProductApiBaseUrl() => GetEffectiveConfig().BaseUrl;

    private string? GetCustomImagePath(string kodeBarang)
    {
        var key = SanitizeFileKey(kodeBarang);
        return string.IsNullOrEmpty(key) ? null : Path.Combine(_productsDir, $"{key}.jpg");
    }

    private string? GetCacheImagePath(string barcode)
    {
        var key = SanitizeFileKey(barcode);
        return string.IsNullOrEmpty(key) ? null : Path.Combine(_cacheDir, $"{key}.jpg");
    }

    private void EnsureMissLoaded()
    {
        if (_missLoaded) return;
        lock (_missLock)
        {
            if (_missLoaded) return;
            _missLoaded = true;
            try
            {
                if (!File.Exists(_missIndexPath)) return;
                var json = File.ReadAllText(_missIndexPath);
                var dict = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(json);
                if (dict is null) return;
                var now = DateTimeOffset.UtcNow;
                foreach (var (k, v) in dict)
                {
                    if (now - v < NegativeCacheTtl)
                        _missIndex[k] = v;
                }
            }
            catch { }
        }
    }

    private bool IsNegativeCached(string barcode)
    {
        EnsureMissLoaded();
        var key = SanitizeFileKey(barcode);
        if (string.IsNullOrEmpty(key)) return false;
        if (_missIndex.TryGetValue(key, out var ts))
        {
            if (DateTimeOffset.UtcNow - ts < NegativeCacheTtl)
                return true;
            _missIndex.TryRemove(key, out _);
        }
        return false;
    }

    private void RecordNegativeCache(string barcode)
    {
        EnsureMissLoaded();
        var key = SanitizeFileKey(barcode);
        if (string.IsNullOrEmpty(key)) return;
        _missIndex[key] = DateTimeOffset.UtcNow;
        PersistMissIndex();
    }

    private void ClearNegativeCache(string? barcode)
    {
        if (string.IsNullOrWhiteSpace(barcode)) return;
        EnsureMissLoaded();
        var key = SanitizeFileKey(barcode);
        if (!string.IsNullOrEmpty(key) && _missIndex.TryRemove(key, out _))
            PersistMissIndex();
    }

    private void PersistMissIndex()
    {
        lock (_missLock)
        {
            try
            {
                Directory.CreateDirectory(_cacheDir);
                var tmp = _missIndexPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_missIndex));
                File.Move(tmp, _missIndexPath, overwrite: true);
            }
            catch { }
        }
    }

    private static string? TryGetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static async Task<byte[]> ReadBytesWithLimitAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } len && len > maxBytes)
            throw new InvalidOperationException("Ukuran gambar melebihi batas maksimal 10 MB.");

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidOperationException("Ukuran gambar melebihi batas maksimal 10 MB.");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }
}
