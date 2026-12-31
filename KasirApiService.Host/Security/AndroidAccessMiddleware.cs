using System.Text.Json;
using KasirApiService.Host.Services;

namespace KasirApiService.Host.Security;

/// <summary>
/// Mengatur akses klien Android Online sesuai SETING / ExtendedSettingsStore key "aktifAndroidOnline".
/// Jika dinonaktifkan oleh Administrator, semua request Android (kecuali cek health / status settings)
/// diblokir dengan HTTP 403 errorCode = ANDROID_DISABLED.
/// </summary>
public sealed class AndroidAccessMiddleware
{
    private readonly RequestDelegate _next;

    public AndroidAccessMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, ExtendedSettingsStore extStore)
    {
        if (IsAndroidClient(context.Request) && !IsAllowedStatusPath(context.Request))
        {
            bool enabled = extStore.GetBool("aktifAndroidOnline", false);
            if (!enabled)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.ContentType = "application/json; charset=utf-8";
                var payload = JsonSerializer.Serialize(new
                {
                    success = false,
                    error = "Akses BackOffice Android Online dinonaktifkan oleh Administrator di Pengaturan Toko BackOffice.",
                    errorCode = "ANDROID_DISABLED"
                });
                await context.Response.WriteAsync(payload);
                return;
            }
        }

        await _next(context);
    }

    private static bool IsAndroidClient(HttpRequest req)
    {
        if (req.Headers.TryGetValue("X-Client-Platform", out var plat))
        {
            var val = plat.ToString().Trim();
            if (val.Equals("Android", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsAllowedStatusPath(HttpRequest req)
    {
        var path = req.Path.Value ?? string.Empty;
        if (path.Equals("/api/app/health", StringComparison.OrdinalIgnoreCase))
            return true;
        if (HttpMethods.IsGet(req.Method) && path.Equals("/api/app/settings", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }
}

