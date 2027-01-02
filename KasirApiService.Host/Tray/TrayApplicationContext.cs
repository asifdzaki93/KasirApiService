using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using KasirApiService.Core.Config;
using KasirApiService.Core.Data;
using KasirApiService.Core.Services;
using KasirApiService.Host.Services;
using QRCoder;

namespace KasirApiService.Host.Tray;

public sealed class TrayApplicationContext : ApplicationContext
{
    private readonly NotifyIcon _trayIcon;
    private readonly int _port;
    private readonly IFirebirdDbFactory? _db;
    private readonly Func<Task>? _shutdownAction;
    private readonly Func<Task<string>>? _checkUpdateAction;
    private readonly CloudflareTunnelService? _tunnel;
    private readonly DbOverrideStore? _dbOverrideStore;
    private readonly IConfiguration? _config;
    private readonly ExtendedSettingsStore? _extStore;
    private readonly ProductImageService? _productImages;
    private readonly bool _isServiceMonitor;
    private readonly System.Windows.Forms.Timer? _monitorTimer;
    private readonly HttpClient? _monitorHttp;
    private string _remotePublicUrl = string.Empty;
    private bool _remoteTunnelConnected;
    private string _remoteTunnelStatus = "Memeriksa layanan...";
    private readonly ToolStripMenuItem _urlMenuItem;
    private readonly ToolStripMenuItem _swaggerPublicItem;
    private readonly ToolStripMenuItem? _toggleTunnelItem;
    private readonly SynchronizationContext? _uiCtx;
    private StatusQrForm? _statusForm;
    private TunnelSettingsForm? _tunnelForm;
    private DatabaseConfigForm? _dbConfigForm;
    private ProductImageConfigForm? _productImageForm;

    public TrayApplicationContext(int port, ExtendedSettingsStore? extStore = null, ProductImageService? productImages = null)
        : this(port, null, null, null, null, isServiceMonitor: true, extStore: extStore, productImages: productImages)
    {
    }

    public TrayApplicationContext(
        int port,
        IFirebirdDbFactory? db,
        Func<Task>? shutdownAction,
        Func<Task<string>>? checkUpdateAction = null,
        CloudflareTunnelService? tunnel = null,
        bool isServiceMonitor = false,
        DbOverrideStore? dbOverrideStore = null,
        IConfiguration? config = null,
        ExtendedSettingsStore? extStore = null,
        ProductImageService? productImages = null)
    {
        _port = port;
        _db = db;
        _shutdownAction = shutdownAction;
        _checkUpdateAction = checkUpdateAction;
        _tunnel = tunnel;
        _dbOverrideStore = dbOverrideStore;
        _config = config;
        _extStore = extStore;
        _productImages = productImages;
        _isServiceMonitor = isServiceMonitor;
        _uiCtx = SynchronizationContext.Current;

        var menu = new ContextMenuStrip();
        if (_isServiceMonitor)
        {
            var modeItem = new ToolStripMenuItem("Mode: Windows Service (Auto-Start)") { Enabled = false };
            menu.Items.Add(modeItem);
        }
        _urlMenuItem = new ToolStripMenuItem("URL Publik: Belum aktif", null, (_, _) => CopyPublicUrl());
        _urlMenuItem.Font = new Font(_urlMenuItem.Font, FontStyle.Bold);
        menu.Items.Add(_urlMenuItem);
        menu.Items.Add("Status & QR Pairing", null, (_, _) => ShowStatusWindow());
        _swaggerPublicItem = new ToolStripMenuItem("Buka Swagger Publik", null, (_, _) =>
        {
            var pub = _isServiceMonitor ? _remotePublicUrl : _tunnel?.PublicUrl;
            if (!string.IsNullOrWhiteSpace(pub))
                OpenUrl($"{pub.TrimEnd('/')}/swagger");
        });
        menu.Items.Add(_swaggerPublicItem);
        menu.Items.Add("Buka Swagger Lokal", null, (_, _) => OpenUrl($"http://localhost:{_port}/swagger"));
        menu.Items.Add(new ToolStripSeparator());

        if (!_isServiceMonitor)
        {
            _toggleTunnelItem = new ToolStripMenuItem("Aktifkan Tunnel Cloudflare", null, async (_, _) => await ToggleTunnelAsync())
            {
                CheckOnClick = false
            };
            menu.Items.Add(_toggleTunnelItem);
            menu.Items.Add("Pengaturan Tunnel Cloudflare...", null, (_, _) => ShowTunnelSettings());
            menu.Items.Add("Pengaturan Database & Setting.ini...", null, (_, _) => ShowDatabaseConfig());
            menu.Items.Add("Pengaturan Katalog Produk & Gambar...", null, (_, _) => ShowProductImageConfig());
            menu.Items.Add("Restart Tunnel", null, async (_, _) =>
            {
                if (_tunnel is null) return;
                _trayIcon.ShowBalloonTip(2000, "Cloudflare Tunnel", "Menyambungkan ulang tunnel...", ToolTipIcon.Info);
                await _tunnel.RestartTunnelAsync();
            });
            menu.Items.Add("Cek Update API", null, async (_, _) => await CheckUpdateAsync());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Install Windows Service (Auto-Start)", null, async (_, _) => await InstallWindowsServiceAsync());
            menu.Items.Add("Uninstall Windows Service", null, (_, _) => UninstallWindowsService());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Keluar (Stop API)", null, async (_, _) => await ExitAsync());
        }
        else
        {
            menu.Items.Add("Pengaturan Database & Setting.ini...", null, (_, _) => ShowDatabaseConfig());
            menu.Items.Add("Pengaturan Katalog Produk & Gambar...", null, (_, _) => ShowProductImageConfig());
            menu.Items.Add("Restart Windows Service", null, (_, _) => RunElevatedCmd("sc.exe stop KasirApiService & timeout /t 2 /nobreak >nul & sc.exe start KasirApiService"));
            menu.Items.Add("Uninstall Windows Service", null, (_, _) =>
            {
                UninstallWindowsService();
                _trayIcon.Visible = false;
                Application.Exit();
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Tutup Tray Monitor", null, (_, _) =>
            {
                _trayIcon.Visible = false;
                Application.Exit();
            });
        }

        _trayIcon = new NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = $"Kasir API Service (Port {_port})",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => ShowStatusWindow();

        if (_isServiceMonitor)
        {
            _monitorHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            _monitorTimer = new System.Windows.Forms.Timer { Interval = 5000 };
            _monitorTimer.Tick += async (_, _) => await PollServiceHealthAsync();
            _monitorTimer.Start();
            _ = PollServiceHealthAsync();
            _trayIcon.ShowBalloonTip(3000, "Kasir API Service (Auto-Start)", "Service berjalan di latar belakang. Klik 2x ikon untuk QR Pairing.", ToolTipIcon.Info);
        }
        else
        {
            if (_tunnel is not null)
            {
                _tunnel.StateChanged += OnTunnelStateChanged;
                RefreshTunnelUi();
            }
            _trayIcon.ShowBalloonTip(3000, "Kasir API Service Aktif", $"API berjalan di port {_port}. Klik 2x ikon untuk QR Pairing.", ToolTipIcon.Info);

            // Auto-popup form pengaturan DB & Setting.ini bila koneksi Firebird gagal saat startup
            if (_db is not null && _dbOverrideStore is not null)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1200);
                    var (ok, _, err) = await _db.PingAsync();
                    if (!ok)
                    {
                        var warn = $"Koneksi database gagal saat startup:\n{err}\nSilakan pilih lokasi Setting.ini / DATA.FDB yang benar.";
                        if (_uiCtx is not null)
                            _uiCtx.Post(_ => ShowDatabaseConfig(warn), null);
                        else
                            ShowDatabaseConfig(warn);
                    }
                });
            }
        }
    }

    private void OnTunnelStateChanged()
    {
        if (_uiCtx is not null)
            _uiCtx.Post(_ => RefreshTunnelUi(), null);
        else
            RefreshTunnelUi();
    }

    private void RefreshTunnelUi()
    {
        var pub = _isServiceMonitor ? _remotePublicUrl : (_tunnel?.PublicUrl ?? "");
        var connected = _isServiceMonitor ? _remoteTunnelConnected : (_tunnel?.IsConnected == true);
        var status = _isServiceMonitor ? _remoteTunnelStatus : (_tunnel?.StatusText ?? "Nonaktif");
        bool hasPub = !string.IsNullOrWhiteSpace(pub);

        _urlMenuItem.Text = hasPub ? $"Salin URL: {pub}" : $"Tunnel: {status}";
        _urlMenuItem.Enabled = hasPub;
        _swaggerPublicItem.Enabled = hasPub;
        if (_toggleTunnelItem is not null && _tunnel is not null)
            _toggleTunnelItem.Checked = _tunnel.IsEnabled;

        var tip = hasPub && connected
            ? $"Kasir API — {pub}"
            : $"Kasir API (Port {_port}) — {status}";
        // Windows NotifyIcon tooltip max length is 63 chars
        _trayIcon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    private async Task PollServiceHealthAsync()
    {
        if (_monitorHttp is null) return;
        try
        {
            var json = await _monitorHttp.GetStringAsync($"http://127.0.0.1:{_port}/api/app/health");
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data))
            {
                _remotePublicUrl = data.TryGetProperty("publicUrl", out var p) ? p.GetString() ?? "" : "";
                _remoteTunnelConnected = data.TryGetProperty("tunnelConnected", out var c) && c.GetBoolean();
                _remoteTunnelStatus = data.TryGetProperty("tunnelStatus", out var s) ? s.GetString() ?? "" : "";
            }
        }
        catch
        {
            _remoteTunnelConnected = false;
            _remoteTunnelStatus = "Service belum merespons";
        }
        RefreshTunnelUi();
    }

    private async Task ToggleTunnelAsync()
    {
        if (_tunnel is null) return;
        bool next = !_tunnel.IsEnabled;
        await _tunnel.SetEnabledAsync(next);
        _trayIcon.ShowBalloonTip(2500, "Cloudflare Tunnel", next ? "Tunnel diaktifkan." : "Tunnel dinonaktifkan.", ToolTipIcon.Info);
    }

    private void CopyPublicUrl()
    {
        var pub = _isServiceMonitor ? _remotePublicUrl : _tunnel?.PublicUrl;
        if (string.IsNullOrWhiteSpace(pub)) return;
        try
        {
            Clipboard.SetText(pub);
            _trayIcon.ShowBalloonTip(2000, "URL Disalin", pub, ToolTipIcon.Info);
        }
        catch { }
    }

    private void ShowStatusWindow()
    {
        if (_statusForm is null || _statusForm.IsDisposed)
            _statusForm = new StatusQrForm(
                _port,
                _db,
                _tunnel,
                _isServiceMonitor ? () => (_remotePublicUrl, _remoteTunnelConnected, _remoteTunnelStatus) : null,
                () => ShowDatabaseConfig());

        _statusForm.Show();
        _statusForm.BringToFront();
    }

    private void ShowTunnelSettings()
    {
        if (_tunnel is null) return;
        if (_tunnelForm is null || _tunnelForm.IsDisposed)
            _tunnelForm = new TunnelSettingsForm(_tunnel);

        _tunnelForm.Show();
        _tunnelForm.BringToFront();
    }

    private void ShowDatabaseConfig(string? initialWarning = null)
    {
        if (_dbConfigForm is null || _dbConfigForm.IsDisposed)
        {
            _dbConfigForm = (!_isServiceMonitor && _db is not null && _dbOverrideStore is not null)
                ? new DatabaseConfigForm(_db, _dbOverrideStore, _config, initialWarning)
                : new DatabaseConfigForm(_port, initialWarning);
        }
        else if (!string.IsNullOrWhiteSpace(initialWarning))
        {
            _dbConfigForm.SetWarning(initialWarning);
        }

        _dbConfigForm.Show();
        _dbConfigForm.BringToFront();
    }

    private void ShowProductImageConfig()
    {
        if (_extStore is null || _productImages is null) return;
        if (_productImageForm is null || _productImageForm.IsDisposed)
            _productImageForm = new ProductImageConfigForm(_extStore, _productImages);

        _productImageForm.Show();
        _productImageForm.BringToFront();
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { /* ignore */ }
    }

    private async Task InstallWindowsServiceAsync()
    {
        var confirm = MessageBox.Show(
            "API dan Auto-Tunnel akan didaftarkan sebagai Windows Service (otomatis aktif saat Windows menyala, bahkan sebelum login) dan langsung dijalankan di latar belakang.\n\nLanjutkan?",
            "Install Windows Service",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes) return;

        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return;

        _trayIcon.Visible = false;
        if (_shutdownAction is not null) await _shutdownAction();

        var safeExe = exe.Replace("'", "''");
        var ps = $"$bin = '\"{safeExe}\" --service'; " +
                 $"if (Get-Service -Name 'KasirApiService' -ErrorAction SilentlyContinue) {{ Stop-Service -Name 'KasirApiService' -Force -ErrorAction SilentlyContinue; Set-ItemProperty -Path 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\KasirApiService' -Name ImagePath -Value $bin; Set-Service -Name 'KasirApiService' -StartupType Automatic }} " +
                 $"else {{ New-Service -Name 'KasirApiService' -BinaryPathName $bin -DisplayName 'Kasir API Service (SIMPOS)' -StartupType Automatic | Out-Null }}; " +
                 $"sc.exe failure KasirApiService reset= 86400 actions= restart/5000/restart/5000/restart/5000 | Out-Null; " +
                 $"Start-Service -Name 'KasirApiService'";
        var proc = RunElevatedPowerShell(ps);
        if (proc is not null)
        {
            await proc.WaitForExitAsync();
            try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true }); } catch { }
        }
        Application.Exit();
    }

    private static void UninstallWindowsService()
    {
        var proc = RunElevatedCmd("sc.exe stop KasirApiService & sc.exe delete KasirApiService");
        proc?.WaitForExit();
    }

    private static Process? RunElevatedPowerShell(string script)
    {
        try
        {
            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
            return Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Gagal menjalankan perintah admin: {ex.Message}", "Kasir API Service", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return null;
        }
    }

    private static Process? RunElevatedCmd(string cmd)
    {
        try
        {
            return Process.Start(new ProcessStartInfo("cmd.exe", $"/c {cmd}")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Gagal menjalankan perintah admin: {ex.Message}", "Kasir API Service", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return null;
        }
    }

    private async Task CheckUpdateAsync()
    {
        if (_checkUpdateAction is null) return;
        _trayIcon.ShowBalloonTip(2000, "Kasir API Service", "Memeriksa pembaruan...", ToolTipIcon.Info);
        var msg = await _checkUpdateAction();
        _trayIcon.ShowBalloonTip(4000, "Status Update API", msg, ToolTipIcon.Info);
    }

    private async Task ExitAsync()
    {
        _trayIcon.Visible = false;
        if (_shutdownAction is not null) await _shutdownAction();
        Application.Exit();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_tunnel is not null) _tunnel.StateChanged -= OnTunnelStateChanged;
            _monitorTimer?.Stop();
            _monitorTimer?.Dispose();
            _monitorHttp?.Dispose();
            _trayIcon.Dispose();
            _statusForm?.Dispose();
            _tunnelForm?.Dispose();
            _dbConfigForm?.Dispose();
        }
        base.Dispose(disposing);
    }

    public static Icon LoadAppIcon()
    {
        try
        {
            var asm = typeof(TrayApplicationContext).Assembly;
            var resName = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("Icon.ico", StringComparison.OrdinalIgnoreCase));
            if (resName is not null)
            {
                using var stream = asm.GetManifestResourceStream(resName);
                if (stream is not null) return new Icon(stream);
            }
            if (!string.IsNullOrEmpty(Environment.ProcessPath))
            {
                var assoc = Icon.ExtractAssociatedIcon(Environment.ProcessPath);
                if (assoc is not null) return assoc;
            }
        }
        catch { }
        return SystemIcons.Application;
    }

    public static string GetLanIpAddress()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            socket.Connect("8.8.8.8", 65530);
            if (socket.LocalEndPoint is IPEndPoint endPoint)
                return endPoint.Address.ToString();
        }
        catch { /* fallback */ }
        return "127.0.0.1";
    }
}

public sealed class StatusQrForm : Form
{
    public StatusQrForm(int port, IFirebirdDbFactory? db, CloudflareTunnelService? tunnel, Func<(string publicUrl, bool connected, string status)>? remoteStatusProvider = null, Action? openDbConfig = null)
    {
        Text = "Kasir API Service — Status & QR Pairing";
        Icon = TrayApplicationContext.LoadAppIcon();
        Size = new Size(440, 520);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        var lanIp = TrayApplicationContext.GetLanIpAddress();
        var lanUrl = $"http://{lanIp}:{port}";
        var remote = remoteStatusProvider?.Invoke();
        var pubUrl = remote?.publicUrl ?? tunnel?.PublicUrl ?? "";
        var isConnected = remote?.connected ?? (tunnel?.IsConnected == true);
        var tunnelStatus = remote?.status ?? tunnel?.StatusText ?? "-";
        var qrUrl = !string.IsNullOrWhiteSpace(pubUrl) && isConnected ? pubUrl : lanUrl;

        var lblUrl = new Label
        {
            Text = string.IsNullOrWhiteSpace(pubUrl)
                ? $"URL LAN: {lanUrl}\nSwagger: {lanUrl}/swagger"
                : $"URL Publik: {pubUrl}\nURL LAN: {lanUrl}",
            Dock = DockStyle.Top,
            Height = 48,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold)
        };

        var lblTunnel = new Label
        {
            Text = $"Tunnel: {tunnelStatus}",
            Dock = DockStyle.Top,
            Height = 24,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = isConnected ? Color.DarkGreen : Color.DimGray
        };

        var lblDb = new Label
        {
            Text = "Memeriksa koneksi Firebird...",
            Dock = DockStyle.Top,
            Height = 28,
            TextAlign = ContentAlignment.MiddleCenter
        };

        var lblPaths = new Label
        {
            Text = db is null
                ? ""
                : $"DB: {db.Settings.DatabaseLoc}\nINI: {db.Settings.ResolvedSettingIniPath ?? "(tidak ditemukan)"} [{db.Settings.DatabaseResolutionSource}]",
            Dock = DockStyle.Top,
            Height = db is null ? 0 : 38,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.DimGray,
            Font = new Font("Segoe UI", 7.5f),
            AutoEllipsis = true
        };
        if (db is not null)
        {
            var tip = new ToolTip();
            tip.SetToolTip(lblPaths, $"Database: {db.Settings.DatabaseLoc}\nSetting.ini: {db.Settings.ResolvedSettingIniPath ?? "(tidak ditemukan)"}\nHost: {db.Settings.ComputerName}:{db.Settings.Port}\nSource: {db.Settings.DatabaseResolutionSource}");
        }

        var btnPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 44,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(8)
        };
        var btnCopy = new Button { Text = "Salin URL", Width = 100 };
        btnCopy.Click += (_, _) =>
        {
            try { Clipboard.SetText(qrUrl); MessageBox.Show($"URL disalin:\n{qrUrl}", "Kasir API Service"); }
            catch { }
        };
        var btnCfg = new Button { Text = "Atur Tunnel", Width = 96, Enabled = tunnel is not null };
        btnCfg.Click += (_, _) =>
        {
            if (tunnel is not null) new TunnelSettingsForm(tunnel).ShowDialog(this);
        };
        var btnDbCfg = new Button { Text = "Atur DB & INI", Width = 104, Enabled = openDbConfig is not null };
        btnDbCfg.Click += (_, _) => openDbConfig?.Invoke();
        btnPanel.Controls.Add(btnCopy);
        btnPanel.Controls.Add(btnCfg);
        btnPanel.Controls.Add(btnDbCfg);

        var picQr = new PictureBox
        {
            Dock = DockStyle.Fill,
            SizeMode = PictureBoxSizeMode.Zoom,
            Padding = new Padding(16)
        };

        using (var qrGen = new QRCodeGenerator())
        using (var data = qrGen.CreateQrCode(qrUrl, QRCodeGenerator.ECCLevel.Q))
        using (var qr = new PngByteQRCode(data))
        {
            var bytes = qr.GetGraphic(8);
            using var ms = new MemoryStream(bytes);
            picQr.Image = Image.FromStream(ms);
        }

        Controls.Add(picQr);
        Controls.Add(lblPaths);
        Controls.Add(lblDb);
        Controls.Add(lblTunnel);
        Controls.Add(lblUrl);
        Controls.Add(btnPanel);

        Shown += async (_, _) =>
        {
            if (db is not null)
            {
                var (ok, ver, err) = await db.PingAsync();
                lblDb.Text = ok
                    ? $"Firebird OK ({ver})"
                    : $"Firebird Error: {err}";
                lblDb.ForeColor = ok ? Color.DarkGreen : Color.DarkRed;
                return;
            }

            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
                var json = await http.GetStringAsync($"http://127.0.0.1:{port}/api/app/health");
                using var doc = JsonDocument.Parse(json);
                var fb = doc.RootElement.TryGetProperty("data", out var data) && data.TryGetProperty("firebirdVersion", out var v)
                    ? v.GetString()
                    : "Terhubung";
                lblDb.Text = $"Firebird OK ({fb})";
                lblDb.ForeColor = Color.DarkGreen;
            }
            catch (Exception ex)
            {
                lblDb.Text = $"Service belum merespons ({ex.Message})";
                lblDb.ForeColor = Color.DarkRed;
            }
        };
    }
}

public sealed class TunnelSettingsForm : Form
{
    public TunnelSettingsForm(CloudflareTunnelService tunnel)
    {
        Text = "Pengaturan Cloudflare Auto-Tunnel";
        Icon = TrayApplicationContext.LoadAppIcon();
        Size = new Size(460, 228);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        var chkEnabled = new CheckBox
        {
            Text = "Aktifkan Akses Jarak Jauh (Auto-Tunnel)",
            Checked = tunnel.IsEnabled,
            Location = new Point(16, 16),
            AutoSize = true,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold)
        };

        var lblDevice = new Label
        {
            Text = $"Perangkat: {Environment.MachineName} · Aktifkan hanya di 1 PC utama per database.",
            Location = new Point(16, 42),
            Width = 412,
            Height = 18,
            ForeColor = Color.DimGray,
            Font = new Font("Segoe UI", 8.25f)
        };

        var lblStatus = new Label { Text = $"Status: {tunnel.StatusText}", Location = new Point(16, 66), Width = 412, Height = 20 };
        var txtUrl = new TextBox { Text = tunnel.PublicUrl, Location = new Point(16, 90), Width = 326, ReadOnly = true };
        var btnCopy = new Button { Text = "Salin", Location = new Point(348, 88), Width = 80 };
        btnCopy.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(tunnel.PublicUrl))
            {
                try { Clipboard.SetText(tunnel.PublicUrl); MessageBox.Show("URL publik disalin!"); }
                catch { }
            }
        };

        void RefreshView()
        {
            chkEnabled.Checked = tunnel.IsEnabled;
            lblStatus.Text = $"Status: {tunnel.StatusText}";
            txtUrl.Text = tunnel.PublicUrl;
        }

        void OnStateChanged()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(RefreshView); }
            catch { }
        }

        tunnel.StateChanged += OnStateChanged;
        FormClosed += (_, _) => tunnel.StateChanged -= OnStateChanged;

        var btnSave = new Button { Text = "Simpan & Terapkan", Location = new Point(16, 136), Width = 130 };
        btnSave.Click += async (_, _) =>
        {
            btnSave.Enabled = false;
            await tunnel.SaveSettingsAsync(chkEnabled.Checked);
            RefreshView();
            btnSave.Enabled = true;
        };

        var btnRestart = new Button { Text = "Restart", Location = new Point(152, 136), Width = 72 };
        btnRestart.Click += async (_, _) =>
        {
            await tunnel.RestartTunnelAsync();
            RefreshView();
        };

        var btnReset = new Button { Text = "Lepas & Hapus URL", Location = new Point(230, 136), Width = 126 };
        btnReset.Click += async (_, _) =>
        {
            if (MessageBox.Show("Hapus URL publik ini dari server Cloudflare agar bisa dipakai oleh komputer lain?\nAuto-Tunnel di komputer ini akan dinonaktifkan.", "Konfirmasi", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            btnReset.Enabled = false;
            await tunnel.ResetRegistrationAsync();
            RefreshView();
            btnReset.Enabled = true;
        };

        var btnClose = new Button { Text = "Tutup", Location = new Point(362, 136), Width = 66 };
        btnClose.Click += (_, _) => Close();

        Controls.AddRange([chkEnabled, lblDevice, lblStatus, txtUrl, btnCopy, btnSave, btnRestart, btnReset, btnClose]);
    }
}

public sealed class DatabaseConfigForm : Form
{
    private readonly Label _lblStatus;

    public void SetWarning(string message)
    {
        _lblStatus.ForeColor = Color.DarkRed;
        _lblStatus.Text = message;
    }

    public DatabaseConfigForm(IFirebirdDbFactory db, DbOverrideStore overrideStore, IConfiguration? config, string? initialWarning = null)
        : this(db, overrideStore, config, servicePort: null, initialWarning)
    {
    }

    public DatabaseConfigForm(int servicePort, string? initialWarning = null)
        : this(null, null, null, servicePort: servicePort, initialWarning)
    {
    }

    private DatabaseConfigForm(IFirebirdDbFactory? db, DbOverrideStore? overrideStore, IConfiguration? config, int? servicePort, string? initialWarning)
    {
        bool isRemoteLoopback = db is null || overrideStore is null;
        string baseUrl = $"http://127.0.0.1:{servicePort ?? 5050}/api/admin/db-config";

        Text = isRemoteLoopback
            ? "Pengaturan Database & Setting.ini (Windows Service)"
            : "Pengaturan Database & Setting.ini";
        Icon = TrayApplicationContext.LoadAppIcon();
        Size = new Size(564, 336);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        var ov = overrideStore?.Load();
        var lblIni = new Label { Text = "Setting.ini:", Location = new Point(16, 18), Width = 100 };
        var txtIni = new TextBox { Text = ov?.SettingIniPath ?? db?.Settings.ResolvedSettingIniPath ?? "", Location = new Point(120, 15), Width = 334 };
        var btnBrowseIni = new Button { Text = "Pilih...", Location = new Point(462, 14), Width = 74 };

        var lblDb = new Label { Text = "File Database:", Location = new Point(16, 54), Width = 100 };
        var txtDb = new TextBox { Text = ov?.DatabaseLoc ?? db?.Settings.DatabaseLoc ?? "", Location = new Point(120, 51), Width = 334 };
        var btnBrowseDb = new Button { Text = "Pilih...", Location = new Point(462, 50), Width = 74 };

        var lblHost = new Label { Text = "Host / IP:", Location = new Point(16, 90), Width = 100 };
        var txtHost = new TextBox { Text = ov?.ComputerName ?? db?.Settings.ComputerName ?? "localhost", Location = new Point(120, 87), Width = 224 };
        var lblPort = new Label { Text = "Port:", Location = new Point(362, 90), Width = 38 };
        var initialPort = ov?.Port is > 0 ? ov.Port.Value : (db?.Settings.Port > 0 ? db.Settings.Port : 3050);
        var numPort = new NumericUpDown { Minimum = 1, Maximum = 65535, Value = Math.Clamp(initialPort, 1, 65535), Location = new Point(404, 87), Width = 80 };

        var chkSyncIni = new CheckBox
        {
            Text = "Simpan juga path ini ke [PathLoc] di Setting.ini (sinkron dengan KASIR.exe)",
            Checked = false,
            Location = new Point(16, 122),
            Width = 520,
            AutoSize = true
        };

        var lblInfo = new Label
        {
            Text = isRemoteLoopback
                ? "Mode Windows Service — memuat konfigurasi lokal via localhost..."
                : $"Sumber aktif: {db!.Settings.DatabaseResolutionSource}\nOverride disimpan di: {overrideStore!.FilePath}",
            Location = new Point(16, 152),
            Width = 520,
            Height = 36,
            ForeColor = Color.DimGray,
            Font = new Font("Segoe UI", 8f)
        };

        _lblStatus = new Label
        {
            Text = initialWarning ?? "",
            Location = new Point(16, 194),
            Width = 520,
            Height = 46,
            ForeColor = string.IsNullOrWhiteSpace(initialWarning) ? Color.DimGray : Color.DarkRed
        };

        btnBrowseIni.Click += (_, _) =>
        {
            using var dlg = new OpenFileDialog { Filter = "Setting.ini|Setting.ini|INI files (*.ini)|*.ini|All files|*.*" };
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                txtIni.Text = dlg.FileName;
                var loaded = SettingIniReader.Load(dlg.FileName, allowGlobalFallback: false);
                txtDb.Text = loaded.DatabaseLoc;
                txtHost.Text = loaded.ComputerName;
                if (loaded.Port is > 0 and <= 65535) numPort.Value = loaded.Port;
                _lblStatus.ForeColor = Color.DarkBlue;
                _lblStatus.Text = $"Dimuat dari Setting.ini [{loaded.DatabaseResolutionSource}]";
            }
        };

        btnBrowseDb.Click += (_, _) =>
        {
            using var dlg = new OpenFileDialog { Filter = "Firebird Database (*.fdb)|*.fdb|All files|*.*" };
            if (dlg.ShowDialog(this) == DialogResult.OK)
                txtDb.Text = dlg.FileName;
        };

        FirebirdSettings BuildCandidate()
        {
            var s = SettingIniReader.Load(string.IsNullOrWhiteSpace(txtIni.Text) ? null : txtIni.Text.Trim());
            if (!string.IsNullOrWhiteSpace(txtDb.Text)) s.DatabaseLoc = txtDb.Text.Trim();
            if (!string.IsNullOrWhiteSpace(txtHost.Text)) s.ComputerName = txtHost.Text.Trim();
            s.Port = (int)numPort.Value;
            s.DatabaseResolutionSource = "db_override.json";
            return s;
        }

        object BuildPayload() => new
        {
            settingIniPath = string.IsNullOrWhiteSpace(txtIni.Text) ? null : txtIni.Text.Trim(),
            databaseLoc = string.IsNullOrWhiteSpace(txtDb.Text) ? null : txtDb.Text.Trim(),
            computerName = string.IsNullOrWhiteSpace(txtHost.Text) ? null : txtHost.Text.Trim(),
            port = (int)numPort.Value,
            syncToSettingIni = chkSyncIni.Checked
        };

        static string GetStr(JsonElement el, string prop) =>
            el.TryGetProperty(prop, out var v) ? v.GetString() ?? "" : "";
        static bool GetBool(JsonElement el, string prop) =>
            el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.True;

        if (isRemoteLoopback)
        {
            Shown += async (_, _) =>
            {
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                    var json = await http.GetStringAsync(baseUrl);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("data", out var data))
                    {
                        txtIni.Text = GetStr(data, "settingIniPath");
                        txtDb.Text = GetStr(data, "databaseLoc");
                        var host = GetStr(data, "computerName");
                        if (!string.IsNullOrWhiteSpace(host)) txtHost.Text = host;
                        if (data.TryGetProperty("port", out var p) && p.TryGetInt32(out var pv) && pv is >= 1 and <= 65535)
                            numPort.Value = pv;
                        lblInfo.Text = $"Sumber aktif: {GetStr(data, "databaseSource")}\nOverride disimpan di: {GetStr(data, "overrideFilePath")}";
                        if (string.IsNullOrWhiteSpace(initialWarning))
                        {
                            bool ok = GetBool(data, "connected");
                            _lblStatus.ForeColor = ok ? Color.DarkGreen : Color.DarkRed;
                            _lblStatus.Text = ok
                                ? $"Terhubung ({GetStr(data, "firebirdVersion")})"
                                : $"Belum terhubung: {GetStr(data, "error")}";
                        }
                    }
                }
                catch (Exception ex)
                {
                    _lblStatus.ForeColor = Color.DarkRed;
                    _lblStatus.Text = $"Gagal memuat konfigurasi dari Windows Service: {ex.Message}";
                }
            };
        }

        var btnAuto = new Button { Text = "Deteksi Otomatis", Location = new Point(16, 250), Width = 118 };
        btnAuto.Click += async (_, _) =>
        {
            btnAuto.Enabled = false;
            if (!isRemoteLoopback)
            {
                overrideStore!.Clear();
                var detected = config is not null
                    ? overrideStore.ResolveEffectiveSettings(config)
                    : SettingIniReader.Load();
                txtIni.Text = detected.ResolvedSettingIniPath ?? "";
                txtDb.Text = detected.DatabaseLoc;
                txtHost.Text = detected.ComputerName;
                if (detected.Port is > 0 and <= 65535) numPort.Value = detected.Port;
                db!.UpdateSettings(detected);
                lblInfo.Text = $"Sumber aktif: {detected.DatabaseResolutionSource}\nOverride dibersihkan.";
                _lblStatus.ForeColor = Color.DarkGreen;
                _lblStatus.Text = "Deteksi otomatis selesai & langsung diterapkan.";
            }
            else
            {
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                    var resp = await http.PostAsync($"{baseUrl}/auto-detect", null);
                    var body = await resp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(body);
                    if (resp.IsSuccessStatusCode && doc.RootElement.TryGetProperty("data", out var data))
                    {
                        txtIni.Text = GetStr(data, "settingIniPath");
                        txtDb.Text = GetStr(data, "databaseLoc");
                        var host = GetStr(data, "computerName");
                        if (!string.IsNullOrWhiteSpace(host)) txtHost.Text = host;
                        if (data.TryGetProperty("port", out var p) && p.TryGetInt32(out var pv) && pv is >= 1 and <= 65535)
                            numPort.Value = pv;
                        lblInfo.Text = $"Sumber aktif: {GetStr(data, "databaseSource")}\nOverride dibersihkan.";
                        bool ok = GetBool(data, "connected");
                        _lblStatus.ForeColor = ok ? Color.DarkGreen : Color.DarkOrange;
                        _lblStatus.Text = ok
                            ? $"Deteksi otomatis OK ({GetStr(data, "firebirdVersion")})"
                            : $"Deteksi selesai, namun gagal konek: {GetStr(data, "error")}";
                    }
                    else
                    {
                        _lblStatus.ForeColor = Color.DarkRed;
                        _lblStatus.Text = $"Gagal deteksi otomatis (HTTP {(int)resp.StatusCode}).";
                    }
                }
                catch (Exception ex)
                {
                    _lblStatus.ForeColor = Color.DarkRed;
                    _lblStatus.Text = $"Error deteksi otomatis: {ex.Message}";
                }
            }
            btnAuto.Enabled = true;
        };

        var btnTest = new Button { Text = "Uji Koneksi", Location = new Point(142, 250), Width = 96 };
        btnTest.Click += async (_, _) =>
        {
            btnTest.Enabled = false;
            _lblStatus.ForeColor = Color.DimGray;
            _lblStatus.Text = "Menguji koneksi Firebird...";
            if (!isRemoteLoopback)
            {
                var candidate = BuildCandidate();
                var factory = new FirebirdDbFactory(candidate);
                var (ok, ver, err) = await factory.PingAsync();
                _lblStatus.ForeColor = ok ? Color.DarkGreen : Color.DarkRed;
                _lblStatus.Text = ok ? $"Berhasil terhubung ({ver})" : $"Gagal: {err}";
            }
            else
            {
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                    var content = new StringContent(JsonSerializer.Serialize(BuildPayload()), System.Text.Encoding.UTF8, "application/json");
                    var resp = await http.PostAsync($"{baseUrl}/test", content);
                    var body = await resp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(body);
                    if (resp.IsSuccessStatusCode && doc.RootElement.TryGetProperty("data", out var data))
                    {
                        bool ok = GetBool(data, "connected");
                        _lblStatus.ForeColor = ok ? Color.DarkGreen : Color.DarkRed;
                        _lblStatus.Text = ok ? $"Berhasil terhubung ({GetStr(data, "firebirdVersion")})" : $"Gagal: {GetStr(data, "error")}";
                    }
                    else
                    {
                        _lblStatus.ForeColor = Color.DarkRed;
                        _lblStatus.Text = $"Gagal uji koneksi (HTTP {(int)resp.StatusCode}).";
                    }
                }
                catch (Exception ex)
                {
                    _lblStatus.ForeColor = Color.DarkRed;
                    _lblStatus.Text = $"Error uji koneksi: {ex.Message}";
                }
            }
            btnTest.Enabled = true;
        };

        var btnSave = new Button { Text = "Simpan & Terapkan", Location = new Point(246, 250), Width = 136 };
        btnSave.Click += async (_, _) =>
        {
            btnSave.Enabled = false;
            if (!isRemoteLoopback)
            {
                var candidate = BuildCandidate();
                var testFactory = new FirebirdDbFactory(candidate);
                var (ok, ver, err) = await testFactory.PingAsync();
                if (!ok)
                {
                    var cont = MessageBox.Show($"Koneksi gagal:\n{err}\n\nTetap simpan konfigurasi ini?", "Peringatan", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (cont != DialogResult.Yes) { btnSave.Enabled = true; return; }
                }
                overrideStore!.Save(new DbPathOverride(
                    string.IsNullOrWhiteSpace(txtIni.Text) ? null : txtIni.Text.Trim(),
                    string.IsNullOrWhiteSpace(txtDb.Text) ? null : txtDb.Text.Trim(),
                    string.IsNullOrWhiteSpace(txtHost.Text) ? null : txtHost.Text.Trim(),
                    (int)numPort.Value));
                bool iniSynced = false;
                if (chkSyncIni.Checked)
                {
                    iniSynced = SettingIniSyncHelper.WritePathLoc(
                        candidate.ComputerName,
                        candidate.Port,
                        candidate.DatabaseLoc,
                        string.IsNullOrWhiteSpace(txtIni.Text) ? null : txtIni.Text.Trim());
                }
                db!.UpdateSettings(candidate);
                lblInfo.Text = $"Sumber aktif: {candidate.DatabaseResolutionSource}\nOverride disimpan di: {overrideStore.FilePath}";
                var syncNote = chkSyncIni.Checked ? (iniSynced ? " · Setting.ini disinkronkan" : " · Gagal tulis Setting.ini") : "";
                _lblStatus.ForeColor = ok ? Color.DarkGreen : Color.DarkOrange;
                _lblStatus.Text = ok ? $"Tersimpan & aktif ({ver}){syncNote}" : $"Tersimpan (belum terhubung){syncNote}";
            }
            else
            {
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                    var content = new StringContent(JsonSerializer.Serialize(BuildPayload()), System.Text.Encoding.UTF8, "application/json");
                    var resp = await http.PutAsync(baseUrl, content);
                    var body = await resp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(body);
                    if (resp.IsSuccessStatusCode && doc.RootElement.TryGetProperty("data", out var data))
                    {
                        bool ok = GetBool(data, "connected");
                        bool iniSynced = GetBool(data, "settingIniSynced");
                        var syncNote = chkSyncIni.Checked ? (iniSynced ? " · Setting.ini disinkronkan" : " · Gagal tulis Setting.ini") : "";
                        lblInfo.Text = $"Sumber aktif: {GetStr(data, "databaseSource")}\nDiterapkan ke Windows Service.";
                        _lblStatus.ForeColor = ok ? Color.DarkGreen : Color.DarkOrange;
                        _lblStatus.Text = ok
                            ? $"Tersimpan & aktif ({GetStr(data, "firebirdVersion")}){syncNote}"
                            : $"Tersimpan (belum terhubung: {GetStr(data, "error")}){syncNote}";
                    }
                    else
                    {
                        _lblStatus.ForeColor = Color.DarkRed;
                        _lblStatus.Text = $"Gagal menyimpan (HTTP {(int)resp.StatusCode}).";
                    }
                }
                catch (Exception ex)
                {
                    _lblStatus.ForeColor = Color.DarkRed;
                    _lblStatus.Text = $"Error menyimpan ke service: {ex.Message}";
                }
            }
            btnSave.Enabled = true;
        };

        var btnClose = new Button { Text = "Tutup", Location = new Point(462, 250), Width = 74 };
        btnClose.Click += (_, _) => Close();

        Controls.AddRange([lblIni, txtIni, btnBrowseIni, lblDb, txtDb, btnBrowseDb, lblHost, txtHost, lblPort, numPort, chkSyncIni, lblInfo, _lblStatus, btnAuto, btnTest, btnSave, btnClose]);
    }
}

internal sealed class ProductImageConfigForm : Form
{
    private readonly ExtendedSettingsStore _extStore;
    private readonly ProductImageService _productImages;

    public ProductImageConfigForm(ExtendedSettingsStore extStore, ProductImageService productImages)
    {
        _extStore = extStore;
        _productImages = productImages;

        Text = "Pengaturan Katalog Produk & Gambar (Terpusat)";
        Size = new Size(560, 390);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        var lblHeader = new Label
        {
            Location = new Point(16, 12),
            Size = new Size(512, 38),
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = Color.FromArgb(15, 108, 189)
        };

        var lblNote = new Label
        {
            Location = new Point(16, 52),
            Size = new Size(512, 28),
            ForeColor = Color.DimGray,
            Text = "Kosongkan kolom untuk otomatis memakai default bawaan (tersemat di KasirApiService.exe). Override API Key disimpan terenkripsi DPAPI LocalMachine."
        };

        var lblUrl = new Label { Text = "Product API Base URL:", Location = new Point(16, 92), AutoSize = true };
        var txtUrl = new TextBox { Location = new Point(176, 89), Width = 352, PlaceholderText = ProductImageDefaultConstants.DefaultProductApiBaseUrl };

        var lblKey = new Label { Text = "Product API Key:", Location = new Point(16, 128), AutoSize = true };
        var txtKey = new TextBox { Location = new Point(176, 125), Width = 280, UseSystemPasswordChar = true, PlaceholderText = "(Kosong = pakai default bawaan)" };
        var chkShowKey = new CheckBox { Text = "Lihat", Location = new Point(464, 127), AutoSize = true };
        chkShowKey.CheckedChanged += (_, _) => txtKey.UseSystemPasswordChar = !chkShowKey.Checked;

        var lblCseKey = new Label { Text = "Google CSE API Key:", Location = new Point(16, 164), AutoSize = true };
        var txtCseKey = new TextBox { Location = new Point(176, 161), Width = 280, UseSystemPasswordChar = true, PlaceholderText = "(Opsional — AIza...)" };
        var chkShowCse = new CheckBox { Text = "Lihat", Location = new Point(464, 163), AutoSize = true };
        chkShowCse.CheckedChanged += (_, _) => txtCseKey.UseSystemPasswordChar = !chkShowCse.Checked;

        var lblCx = new Label { Text = "Google CSE ID (CX):", Location = new Point(16, 200), AutoSize = true };
        var txtCx = new TextBox { Location = new Point(176, 197), Width = 352, PlaceholderText = ProductImageDefaultConstants.DefaultGoogleCseCx };

        var lblInfo = new Label
        {
            Location = new Point(16, 232),
            Size = new Size(512, 34),
            ForeColor = Color.DimGray
        };

        var lblStatus = new Label
        {
            Location = new Point(16, 268),
            Size = new Size(512, 32),
            ForeColor = Color.DimGray,
            Text = "Siap."
        };

        void RefreshUi()
        {
            var eff = _productImages.GetEffectiveConfig();
            lblHeader.Text = $"Sumber Aktif: {eff.OverallSource}  |  Katalog Global: {(eff.HasProductApiKey ? "Aktif" : "Belum Ada Key")}  |  Google CSE: {(!eff.HasGoogleCseApiKey ? (eff.HasGoogleCseCx ? "Aktif (Widget CX)" : "Nonaktif") : "Aktif (API Key)")}";
            lblInfo.Text = $"URL Efektif: {eff.BaseUrl}\nCX Efektif: {eff.GoogleCseCx} ({eff.GoogleCseCxSource})  ·  Ukuran Cache: Full 512px Q78 / Thumb 128px Q72";

            txtUrl.Text = _extStore.GetString("productApiBaseUrl", string.Empty);
            txtCx.Text = _extStore.GetString("googleCseCx", string.Empty);
            txtKey.Text = ExtendedSettingsStore.UnprotectSecret(_extStore.GetString("productApiKey", string.Empty));
            txtCseKey.Text = ExtendedSettingsStore.UnprotectSecret(_extStore.GetString("googleCseApiKey", string.Empty));
        }

        RefreshUi();

        var btnReset = new Button { Text = "Reset ke Default", Location = new Point(16, 308), Width = 128 };
        var btnTest = new Button { Text = "Tes Koneksi", Location = new Point(152, 308), Width = 110 };
        var btnSave = new Button { Text = "Simpan", Location = new Point(352, 308), Width = 96 };
        var btnClose = new Button { Text = "Tutup", Location = new Point(456, 308), Width = 72 };

        btnReset.Click += (_, _) =>
        {
            _extStore.RemoveKeys(["productApiBaseUrl", "productApiKey", "googleCseApiKey", "googleCseCx"]);
            RefreshUi();
            lblStatus.ForeColor = Color.DarkGreen;
            lblStatus.Text = "Override lokal dihapus — kembali memakai default bawaan.";
        };

        btnTest.Click += async (_, _) =>
        {
            btnTest.Enabled = false;
            lblStatus.ForeColor = Color.DimGray;
            lblStatus.Text = "Menguji koneksi ke pos-product-api...";
            var res = await _productImages.TestProductApiAsync();
            lblStatus.ForeColor = res.AuthOk ? Color.DarkGreen : Color.DarkRed;
            lblStatus.Text = res.Message;
            btnTest.Enabled = true;
        };

        btnSave.Click += (_, _) =>
        {
            var updates = new Dictionary<string, string?>();
            var removals = new List<string>();

            void ApplyField(string key, string value, bool isSecret)
            {
                var trimmed = value.Trim();
                if (string.IsNullOrEmpty(trimmed))
                    removals.Add(key);
                else
                    updates[key] = isSecret ? ExtendedSettingsStore.ProtectSecret(trimmed) : trimmed;
            }

            ApplyField("productApiBaseUrl", txtUrl.Text, false);
            ApplyField("productApiKey", txtKey.Text, true);
            ApplyField("googleCseApiKey", txtCseKey.Text, true);
            ApplyField("googleCseCx", txtCx.Text, false);

            if (removals.Count > 0) _extStore.RemoveKeys(removals);
            if (updates.Count > 0) _extStore.MergeUpdate(updates);

            RefreshUi();
            lblStatus.ForeColor = Color.DarkGreen;
            lblStatus.Text = "Pengaturan disimpan & langsung aktif (termasuk pada Windows Service).";
        };

        btnClose.Click += (_, _) => Close();

        Controls.AddRange([
            lblHeader, lblNote,
            lblUrl, txtUrl,
            lblKey, txtKey, chkShowKey,
            lblCseKey, txtCseKey, chkShowCse,
            lblCx, txtCx,
            lblInfo, lblStatus,
            btnReset, btnTest, btnSave, btnClose
        ]);
    }
}
