using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using KasirApiService.Core.Config;
using KasirApiService.Host.Security;

namespace KasirApiService.Host.Services;

public sealed class ApiSelfUpdaterService : BackgroundService
{
    private const string DefaultReleaseApiUrl = "https://api.github.com/repos/gentongduit96-ops/KasirApiService/releases/latest";
    private readonly IConfiguration _config;
    private readonly ApiSettings _apiSettings;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<ApiSelfUpdaterService> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public string CurrentVersion => typeof(ApiSelfUpdaterService).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    public string LastStatus { get; private set; } = "Siap memeriksa pembaruan";

    public ApiSelfUpdaterService(
        IConfiguration config,
        ApiSettings apiSettings,
        IHostApplicationLifetime lifetime,
        ILogger<ApiSelfUpdaterService> log)
    {
        _config = config;
        _apiSettings = apiSettings;
        _lifetime = lifetime;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            await CheckAndApplyIfAvailableAsync(stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await CheckAndApplyIfAvailableAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) { _log.LogWarning(ex, "API self-update loop error"); }
    }

    public async Task<string> CheckAndApplyIfAvailableAsync(CancellationToken ct = default)
    {
        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !Path.GetFileName(currentExe).Equals("KasirApiService.exe", StringComparison.OrdinalIgnoreCase))
        {
            LastStatus = $"v{CurrentVersion} (Mode dev/dotnet — auto-update hanya aktif pada exe terpublikasi)";
            return LastStatus;
        }

        if (!await _gate.WaitAsync(0, ct))
            return "Pemeriksaan pembaruan sedang berjalan...";

        try
        {
            var apiUrl = _config["Update:ApiReleaseUrl"];
            if (string.IsNullOrWhiteSpace(apiUrl)) apiUrl = DefaultReleaseApiUrl;
            var token = _config["Update:Token"];

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("KasirApiService", CurrentVersion));
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            if (!string.IsNullOrWhiteSpace(token))
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());

            using var resp = await http.GetAsync(apiUrl, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                LastStatus = $"v{CurrentVersion} (Belum ada release GitHub)";
                return LastStatus;
            }
            if (!resp.IsSuccessStatusCode)
            {
                LastStatus = $"Gagal memeriksa update (HTTP {(int)resp.StatusCode})";
                return LastStatus;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
            var cleaned = tag.TrimStart('a', 'p', 'i', '-', 'v', 'V');
            if (!Version.TryParse(cleaned, out var remoteVer))
            {
                LastStatus = $"Tag rilis tidak valid: {tag}";
                return LastStatus;
            }
            var localVer = Version.TryParse(CurrentVersion, out var lv) ? lv : new Version(1, 0, 0);
            if (remoteVer <= localVer)
            {
                LastStatus = $"Versi terbaru (v{CurrentVersion})";
                return LastStatus;
            }

            string? exeUrl = null;
            string? shaUrl = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    var dl = a.TryGetProperty("browser_download_url", out var dEl) ? dEl.GetString() : null;
                    if (name.Equals("KasirApiService.exe", StringComparison.OrdinalIgnoreCase)) exeUrl = dl;
                    else if (name.Equals("KasirApiService.sha256", StringComparison.OrdinalIgnoreCase)) shaUrl = dl;
                }
            }

            if (string.IsNullOrWhiteSpace(exeUrl))
            {
                LastStatus = $"Rilis v{remoteVer} tidak memiliki asset KasirApiService.exe";
                return LastStatus;
            }

            var stageDir = Path.Combine(Path.GetTempPath(), "SIMPOSApiUpdate");
            Directory.CreateDirectory(stageDir);
            var newExePath = Path.Combine(stageDir, "KasirApiService.new.exe");

            _log.LogInformation("Downloading KasirApiService v{Version}...", remoteVer);
            await using (var dlStream = await http.GetStreamAsync(exeUrl, ct))
            await using (var fs = File.Create(newExePath))
                await dlStream.CopyToAsync(fs, ct);

            if (!string.IsNullOrWhiteSpace(shaUrl))
            {
                var expectedRaw = (await http.GetStringAsync(shaUrl, ct)).Trim().Split(' ', '\t')[0].Trim();
                await using var checkStream = File.OpenRead(newExePath);
                var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(checkStream, ct));
                if (!string.Equals(expectedRaw, actualHash, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(newExePath);
                    LastStatus = "Verifikasi SHA-256 gagal — update dibatalkan demi keamanan.";
                    return LastStatus;
                }
            }

            var bakPath = currentExe + ".bak";
            var workDir = Path.GetDirectoryName(currentExe) ?? AppContext.BaseDirectory;
            var scriptPath = Path.Combine(stageDir, "apply-update.ps1");
            var pid = Environment.ProcessId;
            var port = _apiSettings.Port;

            var script = $$"""
$pidToWait = {{pid}}
$targetExe = '{{currentExe.Replace("'", "''")}}'
$newExe = '{{newExePath.Replace("'", "''")}}'
$bakExe = '{{bakPath.Replace("'", "''")}}'
$workDir = '{{workDir.Replace("'", "''")}}'
$healthUrl = 'http://127.0.0.1:{{port}}/api/app/health'

for ($i = 0; $i -lt 15; $i++) {
    if (-not (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Milliseconds 500
}
Get-Process -Name 'KasirApiService' -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 800
Remove-Item "$env:TEMP\.net\KasirApiService\*" -Recurse -Force -ErrorAction SilentlyContinue

if (Test-Path $targetExe) { Copy-Item $targetExe $bakExe -Force }
Copy-Item $newExe $targetExe -Force
Start-Process -FilePath $targetExe -WorkingDirectory $workDir -WindowStyle Hidden

$healthy = $false
for ($j = 0; $j -lt 15; $j++) {
    Start-Sleep -Seconds 1
    try {
        $resp = Invoke-WebRequest -Uri $healthUrl -UseBasicParsing -TimeoutSec 2
        if ($resp.StatusCode -eq 200) { $healthy = $true; break }
    } catch { }
}

if (-not $healthy -and (Test-Path $bakExe)) {
    Get-Process -Name 'KasirApiService' -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 500
    Remove-Item "$env:TEMP\.net\KasirApiService\*" -Recurse -Force -ErrorAction SilentlyContinue
    Copy-Item $bakExe $targetExe -Force
    Start-Process -FilePath $targetExe -WorkingDirectory $workDir -WindowStyle Hidden
}
Remove-Item $newExe -Force -ErrorAction SilentlyContinue
""";
            await File.WriteAllTextAsync(scriptPath, script, ct);

            LastStatus = $"Memasang v{remoteVer} (auto-rollback aktif)...";
            Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            _lifetime.StopApplication();
            return LastStatus;
        }
        catch (Exception ex)
        {
            LastStatus = $"Gagal memeriksa update: {ex.Message}";
            _log.LogWarning(ex, "CheckAndApplyIfAvailableAsync failed");
            return LastStatus;
        }
        finally
        {
            _gate.Release();
        }
    }
}
