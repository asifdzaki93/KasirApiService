using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Host.Security;
using Microsoft.Win32;

namespace KasirApiService.Host.Services;

public sealed class CloudflareTunnelState
{
    public const string DefaultProvisionUrl = "https://simpos-tunnel-provisioner.kasirvipofficial.workers.dev/register";
    public const string DefaultProvisionKey = "1Cs5Di7jYhHx5PUBi48J7oXbTBm6CUym";

    public bool Enabled { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string ProvisionUrl { get; set; } = DefaultProvisionUrl;
    [System.Text.Json.Serialization.JsonIgnore]
    public string ProvisionKey { get; set; } = DefaultProvisionKey;
    public string StoreName { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string PublicUrl { get; set; } = string.Empty;
    public string EncryptedTunnelToken { get; set; } = string.Empty;
}

public sealed class CloudflareTunnelService : BackgroundService
{
    private const string CloudflaredDownloadUrl = "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe";
    private readonly string _dataDir;
    private readonly string _statePath;
    private readonly IFirebirdDbFactory _db;
    private readonly ApiSettings _apiSettings;
    private readonly IConfiguration _config;
    private readonly ILogger<CloudflareTunnelService> _log;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private Process? _process;
    private CancellationTokenSource? _runnerCts;
    private bool _runnerActive;
    private CloudflareTunnelState _state = new();

    public bool IsEnabled => _state.Enabled;
    public string ProvisionUrl => _state.ProvisionUrl;
    public string ProvisionKey => _state.ProvisionKey;
    public string Hostname => _state.Hostname;
    public string PublicUrl => _state.PublicUrl;
    public string StoreName => _state.StoreName;
    public bool IsConnected { get; private set; }
    public string StatusText { get; private set; } = "Nonaktif";

    public event Action? StateChanged;

    public CloudflareTunnelService(
        IFirebirdDbFactory db,
        ApiSettings apiSettings,
        IConfiguration config,
        ILogger<CloudflareTunnelService> log)
    {
        _db = db;
        _apiSettings = apiSettings;
        _config = config;
        _log = log;
        _dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "KasirApiService");
        _statePath = Path.Combine(_dataDir, "tunnel-state.json");
        LoadState();
    }

    private void LoadState()
    {
        try
        {
            if (File.Exists(_statePath))
            {
                var json = File.ReadAllText(_statePath);
                var loaded = JsonSerializer.Deserialize<CloudflareTunnelState>(json);
                if (loaded is not null) _state = loaded;
            }
            else
            {
                _state.Enabled = _config.GetValue("CloudflareTunnel:Enabled", false);
            }

            // Kunci ProvisionUrl & ProvisionKey ke konstanta kode agar tidak bisa diubah dari luar
            _state.ProvisionUrl = CloudflareTunnelState.DefaultProvisionUrl;
            _state.ProvisionKey = CloudflareTunnelState.DefaultProvisionKey;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Gagal membaca tunnel-state.json");
        }
        StatusText = _state.Enabled ? "Menunggu koneksi..." : "Nonaktif";
    }

    private void SaveState()
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            var json = JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_statePath, json);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Gagal menyimpan tunnel-state.json");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                if (_state.Enabled && !_runnerActive)
                    await EnsureTunnelStartedAsync();

                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
        finally { StopProcess(); }
    }

    public async Task SetEnabledAsync(bool enabled)
    {
        _state.Enabled = enabled;
        SaveState();
        if (enabled)
            await RestartTunnelAsync();
        else
        {
            StopProcess();
            SetStatus(false, "Nonaktif");
        }
    }

    public Task SaveSettingsAsync(bool enabled) => SetEnabledAsync(enabled);

    public async Task ResetRegistrationAsync()
    {
        StopProcess();
        var machineId = GetStableMachineId();
        var unregisterUrl = _state.ProvisionUrl.EndsWith("/register", StringComparison.OrdinalIgnoreCase)
            ? _state.ProvisionUrl[..^"/register".Length] + "/unregister"
            : _state.ProvisionUrl.TrimEnd('/') + "/unregister";

        try
        {
            SetStatus(false, "Melepas URL dari server...");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.Add("X-Provision-Key", _state.ProvisionKey);
            var resp = await http.PostAsJsonAsync(unregisterUrl, new { machineId });
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync();
                SetStatus(false, $"Gagal lepas URL ({(int)resp.StatusCode})");
                _log.LogWarning("Unregister failed: {Body}", body);
                return;
            }
        }
        catch (Exception ex)
        {
            SetStatus(false, $"Error lepas URL: {ex.Message}");
            _log.LogWarning(ex, "Unregister error");
            return;
        }

        _state.Enabled = false;
        _state.EncryptedTunnelToken = string.Empty;
        _state.PublicUrl = string.Empty;
        _state.Hostname = string.Empty;
        SaveState();
        SetStatus(false, "URL dilepas & dihapus (Nonaktif)");
    }

    public async Task RestartTunnelAsync()
    {
        StopProcess();
        if (_state.Enabled)
            await EnsureTunnelStartedAsync();
        else
            SetStatus(false, "Nonaktif");
    }

    private async Task EnsureTunnelStartedAsync()
    {
        if (!await _syncLock.WaitAsync(0)) return;
        try
        {
            if (!_state.Enabled)
            {
                SetStatus(false, "Nonaktif");
                return;
            }

            if (string.IsNullOrWhiteSpace(_state.EncryptedTunnelToken))
            {
                SetStatus(false, "Mendaftarkan subdomain toko...");
                var ok = await ProvisionAsync();
                if (!ok) return;
            }

            var token = DecryptToken(_state.EncryptedTunnelToken);
            if (string.IsNullOrWhiteSpace(token))
            {
                SetStatus(false, "Token tunnel tidak valid — klik Reset Subdomain");
                return;
            }

            SetStatus(false, "Menyiapkan cloudflared...");
            var cfdPath = await EnsureCloudflaredBinaryAsync();
            if (string.IsNullOrWhiteSpace(cfdPath))
            {
                SetStatus(false, "cloudflared.exe gagal ditemukan / diunduh");
                return;
            }

            _runnerCts?.Cancel();
            _runnerCts = new CancellationTokenSource();
            _runnerActive = true;
            var ct = _runnerCts.Token;

            _ = Task.Run(async () =>
            {
                try { await RunCloudflaredLoopAsync(cfdPath, token, ct); }
                finally { _runnerActive = false; }
            }, ct);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task<bool> ProvisionAsync()
    {
        if (string.IsNullOrWhiteSpace(_state.ProvisionUrl) || string.IsNullOrWhiteSpace(_state.ProvisionKey))
        {
            SetStatus(false, "Isi Provision URL & Key di Pengaturan Tunnel");
            return false;
        }

        string storeName = "toko";
        try
        {
            await using var conn = _db.CreateConnection();
            await conn.OpenAsync();
            var dbName = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(NAMA_PERUSAHAAN) FROM SETING");
            if (!string.IsNullOrWhiteSpace(dbName)) storeName = dbName.Trim();
        }
        catch { /* fallback to default */ }

        var machineId = GetStableMachineId();
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            http.DefaultRequestHeaders.Add("X-Provision-Key", _state.ProvisionKey);
            var resp = await http.PostAsJsonAsync(_state.ProvisionUrl, new
            {
                storeName,
                machineName = Environment.MachineName,
                machineId,
                port = _apiSettings.Port
            });
            var text = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                string detail = string.Empty;
                try
                {
                    using var errDoc = JsonDocument.Parse(text);
                    if (errDoc.RootElement.TryGetProperty("error", out var errProp))
                        detail = errProp.GetString() ?? string.Empty;
                }
                catch { }
                SetStatus(false, string.IsNullOrWhiteSpace(detail)
                    ? $"Gagal daftar tunnel (HTTP {(int)resp.StatusCode})"
                    : $"Gagal daftar tunnel ({(int)resp.StatusCode}): {detail}");
                _log.LogWarning("Provision failed: {Body}", text);
                return false;
            }

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var host = root.TryGetProperty("hostname", out var h) ? h.GetString() ?? "" : "";
            var pub = root.TryGetProperty("publicUrl", out var p) ? p.GetString() ?? "" : "";
            var tok = root.TryGetProperty("tunnelToken", out var t) ? t.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(tok) || string.IsNullOrWhiteSpace(pub))
            {
                SetStatus(false, "Respons provision tidak lengkap");
                return false;
            }

            _state.StoreName = storeName;
            _state.Hostname = host;
            _state.PublicUrl = pub;
            _state.EncryptedTunnelToken = EncryptToken(tok);
            SaveState();
            return true;
        }
        catch (Exception ex)
        {
            SetStatus(false, $"Error provision: {ex.Message}");
            _log.LogWarning(ex, "ProvisionAsync error");
            return false;
        }
    }

    private async Task<string?> EnsureCloudflaredBinaryAsync()
    {
        string[] candidates =
        [
            Path.Combine(KasirApiService.Core.Config.SettingIniReader.GetExecutableDirectory(), "cloudflared.exe"),
            Path.Combine(AppContext.BaseDirectory, "cloudflared.exe"),
            Path.Combine(_dataDir, "cloudflared.exe"),
            @"C:\Program Files (x86)\cloudflared\cloudflared.exe",
            @"C:\Program Files\cloudflared\cloudflared.exe"
        ];
        foreach (var c in candidates)
            if (File.Exists(c)) return c;

        // Cek PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.Combine(dir.Trim(), "cloudflared.exe");
            if (File.Exists(full)) return full;
        }

        // Auto-download ke %ProgramData%\KasirApiService\cloudflared.exe
        try
        {
            Directory.CreateDirectory(_dataDir);
            var dest = Path.Combine(_dataDir, "cloudflared.exe");
            SetStatus(false, "Mengunduh cloudflared.exe...");
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            await using var s = await http.GetStreamAsync(CloudflaredDownloadUrl);
            await using var fs = File.Create(dest);
            await s.CopyToAsync(fs);
            return File.Exists(dest) ? dest : null;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Gagal mengunduh cloudflared.exe");
            return null;
        }
    }

    private async Task RunCloudflaredLoopAsync(string cfdPath, string token, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _state.Enabled)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = cfdPath,
                    Arguments = $"tunnel --no-autoupdate run --token {token}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = false,
                    RedirectStandardOutput = false
                };
                _process = Process.Start(psi);
                if (_process is null)
                {
                    SetStatus(false, "Gagal menjalankan cloudflared");
                    await Task.Delay(5000, ct);
                    continue;
                }

                SetStatus(true, $"Aktif · {_state.PublicUrl}");
                await _process.WaitForExitAsync(ct);
                if (ct.IsCancellationRequested || !_state.Enabled) break;
                SetStatus(false, "Terputus, menyambung ulang...");
                await Task.Delay(5000, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                SetStatus(false, $"Error tunnel: {ex.Message}");
                try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private void StopProcess()
    {
        try { _runnerCts?.Cancel(); } catch { }
        try
        {
            if (_process is not null && !_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch { }
        _process = null;
        _runnerActive = false;
    }

    private void SetStatus(bool connected, string status)
    {
        IsConnected = connected;
        StatusText = status;
        StateChanged?.Invoke();
    }

    private static string GetStableMachineId()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            var guid = key?.GetValue("MachineGuid")?.ToString();
            if (!string.IsNullOrWhiteSpace(guid))
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(guid))).ToLowerInvariant();
        }
        catch { }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.MachineName))).ToLowerInvariant();
    }

    private static string EncryptToken(string plain)
    {
        var bytes = Encoding.UTF8.GetBytes(plain);
        try
        {
            return Convert.ToBase64String(ProtectedData.Protect(bytes, null, DataProtectionScope.LocalMachine));
        }
        catch
        {
            return Convert.ToBase64String(ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
        }
    }

    private static string DecryptToken(string cipher)
    {
        try
        {
            var bytes = Convert.FromBase64String(cipher);
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(bytes, null, DataProtectionScope.LocalMachine)); }
            catch { return Encoding.UTF8.GetString(ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser)); }
        }
        catch { return string.Empty; }
    }

    public override void Dispose()
    {
        StopProcess();
        base.Dispose();
    }
}

