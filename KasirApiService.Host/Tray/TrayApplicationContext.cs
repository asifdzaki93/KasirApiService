using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using KasirApiService.Core.Data;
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

    public TrayApplicationContext(int port)
        : this(port, null, null, null, null, isServiceMonitor: true)
    {
    }

    public TrayApplicationContext(
        int port,
        IFirebirdDbFactory? db,
        Func<Task>? shutdownAction,
        Func<Task<string>>? checkUpdateAction = null,
        CloudflareTunnelService? tunnel = null,
        bool isServiceMonitor = false)
    {
        _port = port;
        _db = db;
        _shutdownAction = shutdownAction;
        _checkUpdateAction = checkUpdateAction;
        _tunnel = tunnel;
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
            _statusForm = new StatusQrForm(_port, _db, _tunnel, _isServiceMonitor ? () => (_remotePublicUrl, _remoteTunnelConnected, _remoteTunnelStatus) : null);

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
    public StatusQrForm(int port, IFirebirdDbFactory? db, CloudflareTunnelService? tunnel, Func<(string publicUrl, bool connected, string status)>? remoteStatusProvider = null)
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
            Height = 32,
            TextAlign = ContentAlignment.MiddleCenter
        };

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
        var btnCfg = new Button { Text = "Atur Tunnel", Width = 100, Enabled = tunnel is not null };
        btnCfg.Click += (_, _) =>
        {
            if (tunnel is not null) new TunnelSettingsForm(tunnel).ShowDialog(this);
        };
        btnPanel.Controls.Add(btnCopy);
        btnPanel.Controls.Add(btnCfg);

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
