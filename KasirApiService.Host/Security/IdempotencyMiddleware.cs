using System.Collections.Concurrent;
using System.Security.Claims;

namespace KasirApiService.Host.Security;

/// <summary>
/// Middleware ringan Idempotency-Key untuk mencegah mutasi ganda (PO, GRN, penjualan, bayar cicilan)
/// saat retry di jaringan seluler / timeout. Aktif hanya bila header "Idempotency-Key" dikirim pada POST.
/// </summary>
public sealed class IdempotencyMiddleware
{
    private sealed record CachedResponse(int StatusCode, string ContentType, byte[] Body, DateTime ExpiresUtc);

    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(15);
    private static readonly ConcurrentDictionary<string, CachedResponse> Cache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.Ordinal);
    private readonly RequestDelegate _next;

    public IdempotencyMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method) ||
            !context.Request.Headers.TryGetValue("Idempotency-Key", out var rawKey))
        {
            await _next(context);
            return;
        }

        string key = rawKey.ToString().Trim();
        if (string.IsNullOrEmpty(key))
        {
            await _next(context);
            return;
        }
        if (key.Length > 128) key = key[..128];

        string userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anon";
        string compositeKey = $"{userId}|POST|{context.Request.Path.Value?.ToLowerInvariant()}|{context.Request.QueryString.Value}|{key}";

        EvictExpired();

        if (Cache.TryGetValue(compositeKey, out var hit) && hit.ExpiresUtc > DateTime.UtcNow)
        {
            await WriteReplayAsync(context, hit);
            return;
        }

        var sem = Locks.GetOrAdd(compositeKey, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(context.RequestAborted);
        try
        {
            if (Cache.TryGetValue(compositeKey, out hit) && hit.ExpiresUtc > DateTime.UtcNow)
            {
                await WriteReplayAsync(context, hit);
                return;
            }

            var originalBody = context.Response.Body;
            await using var buffer = new MemoryStream();
            context.Response.Body = buffer;
            try
            {
                await _next(context);
            }
            finally
            {
                context.Response.Body = originalBody;
            }

            byte[] bytes = buffer.ToArray();
            if (context.Response.StatusCode is >= 200 and < 300)
            {
                Cache[compositeKey] = new CachedResponse(
                    context.Response.StatusCode,
                    context.Response.ContentType ?? "application/json; charset=utf-8",
                    bytes,
                    DateTime.UtcNow.Add(CacheTtl));
            }

            if (bytes.Length > 0)
                await originalBody.WriteAsync(bytes, context.RequestAborted);
        }
        finally
        {
            sem.Release();
        }
    }

    private static async Task WriteReplayAsync(HttpContext context, CachedResponse hit)
    {
        context.Response.StatusCode = hit.StatusCode;
        context.Response.ContentType = hit.ContentType;
        context.Response.Headers["X-Idempotency-Replayed"] = "true";
        if (hit.Body.Length > 0)
            await context.Response.Body.WriteAsync(hit.Body, context.RequestAborted);
    }

    private static void EvictExpired()
    {
        if (Cache.Count < 100) return;
        var now = DateTime.UtcNow;
        foreach (var kv in Cache)
        {
            if (kv.Value.ExpiresUtc <= now)
            {
                Cache.TryRemove(kv.Key, out _);
                Locks.TryRemove(kv.Key, out _);
            }
        }
    }
}

