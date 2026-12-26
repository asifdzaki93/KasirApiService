using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using KasirApiService.Core.Data;
using KasirApiService.Host.Services;
using QRCoder;

namespace KasirApiService.Host.Tray;

public sealed class TrayApplicationContext : ApplicationContext
{
    private readonly NotifyIcon _trayIcon;
    private readonly int _port;
    private readonly IFirebirdDbFactory _db;
    private readonly Func<Task> _shutdownAction;
    private readonly Func<Task<string>>? _checkUpdateAction;
    private readonly CloudflareTunnelService? _tunnel;
    private readonly ToolStripMenuItem _urlMenuItem;
    private readonly ToolStripMenuItem _swaggerPublicItem;
    private readonly ToolStripMenuItem _toggleTunnelItem;
    private readonly SynchronizationContext? _uiCtx;
    private StatusQrForm? _statusForm;
    private TunnelSettingsForm? _tunnelForm;

    public TrayApplicationContext(
        int port,
        IFirebirdDbFactory db,
        Func<Task> shutdownAction,
        Func<Task<string>>? checkUpdateAction = null,
        CloudflareTunnelService? tunnel = null)
    {
        _port = port;
        _db = db;
        _shutdownAction = shutdownAction;
        _checkUpdateAction = checkUpdateAction;
        _tunnel = tunnel;
        _uiCtx = SynchronizationContext.Current;

        var menu = new ContextMenuStrip();
        _urlMenuItem = new ToolStripMenuItem("URL Publik: Belum aktif", null, (_, _) => CopyPublicUrl());
        _urlMenuItem.Font = new Font(_urlMenuItem.Font, FontStyle.Bold);
        menu.Items.Add(_urlMenuItem);
        menu.Items.Add("Status & QR Pairing", null, (_, _) => ShowStatusWindow());
        _swaggerPublicItem = new ToolStripMenuItem("Buka Swagger Publik", null, (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_tunnel?.PublicUrl))
                OpenUrl($"{_tunnel.PublicUrl.TrimEnd('/')}/swagger");
        });
        menu.Items.Add(_swaggerPublicItem);
        menu.Items.Add("Buka Swagger Lokal", null, (_, _) => OpenUrl($"http://localhost:{_port}/swagger"));
        menu.Items.Add(new ToolStripSeparator());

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
        menu.Items.Add("Install Windows Service", null, (_, _) => RunSc("create KasirApiService binPath= \"" + Environment.ProcessPath + " --service\" start= auto"));
        menu.Items.Add("Uninstall Windows Service", null, (_, _) => RunSc("delete KasirApiService"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Keluar (Stop API)", null, async (_, _) => await ExitAsync());

        _trayIcon = new NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = $"Kasir API Service (Port {_port})",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => ShowStatusWindow();

        if (_tunnel is not null)
        {
            _tunnel.StateChanged += OnTunnelStateChanged;
            RefreshTunnelUi();
        }

        _trayIcon.ShowBalloonTip(3000, "Kasir API Service Aktif", $"API berjalan di port {_port}. Klik 2x ikon untuk QR Pairing.", ToolTipIcon.Info);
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
        if (_tunnel is null) return;
        var pub = _tunnel.PublicUrl;
        bool hasPub = !string.IsNullOrWhiteSpace(pub);

        _urlMenuItem.Text = hasPub ? $"Salin URL: {pub}" : $"Tunnel: {_tunnel.StatusText}";
        _urlMenuItem.Enabled = hasPub;
        _swaggerPublicItem.Enabled = hasPub;
        _toggleTunnelItem.Checked = _tunnel.IsEnabled;

        var tip = hasPub && _tunnel.IsConnected
            ? $"Kasir API — {pub}"
            : $"Kasir API (Port {_port}) — {_tunnel.StatusText}";
        // Windows NotifyIcon tooltip max length is 63 chars
        _trayIcon.Text = tip.Length > 63 ? tip[..63] : tip;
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
        if (string.IsNullOrWhiteSpace(_tunnel?.PublicUrl)) return;
        try
        {
            Clipboard.SetText(_tunnel.PublicUrl);
            _trayIcon.ShowBalloonTip(2000, "URL Disalin", _tunnel.PublicUrl, ToolTipIcon.Info);
        }
        catch { }
    }

    private void ShowStatusWindow()
    {
        if (_statusForm is null || _statusForm.IsDisposed)
            _statusForm = new StatusQrForm(_port, _db, _tunnel);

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

    private static void RunSc(string args)
    {
        try
        {
            Process.Start(new ProcessStartInfo("sc.exe", args) { UseShellExecute = true, Verb = "runas" });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Gagal menjalankan sc.exe: {ex.Message}", "Kasir API Service", MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
        await _shutdownAction();
        Application.Exit();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_tunnel is not null) _tunnel.StateChanged -= OnTunnelStateChanged;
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
    public StatusQrForm(int port, IFirebirdDbFactory db, CloudflareTunnelService? tunnel)
    {
        Text = "Kasir API Service — Status & QR Pairing";
        Icon = TrayApplicationContext.LoadAppIcon();
        Size = new Size(440, 520);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        var lanIp = TrayApplicationContext.GetLanIpAddress();
        var lanUrl = $"http://{lanIp}:{port}";
        var pubUrl = tunnel?.PublicUrl ?? "";
        var qrUrl = !string.IsNullOrWhiteSpace(pubUrl) && (tunnel?.IsConnected == true) ? pubUrl : lanUrl;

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
            Text = tunnel is null ? "Tunnel: -" : $"Tunnel: {tunnel.StatusText}",
            Dock = DockStyle.Top,
            Height = 24,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = tunnel?.IsConnected == true ? Color.DarkGreen : Color.DimGray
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
            var (ok, ver, err) = await db.PingAsync();
            lblDb.Text = ok
                ? $"Firebird OK ({ver})"
                : $"Firebird Error: {err}";
            lblDb.ForeColor = ok ? Color.DarkGreen : Color.DarkRed;
        };
    }
}

public sealed class TunnelSettingsForm : Form
{
    public TunnelSettingsForm(CloudflareTunnelService tunnel)
    {
        Text = "Pengaturan Cloudflare Auto-Tunnel";
        Icon = TrayApplicationContext.LoadAppIcon();
        Size = new Size(460, 310);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        var chkEnabled = new CheckBox
        {
            Text = "Aktifkan Auto-Tunnel Cloudflare saat API berjalan",
            Checked = tunnel.IsEnabled,
            Location = new Point(16, 16),
            AutoSize = true,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold)
        };

        var lblProvUrl = new Label { Text = "Provision URL (Cloudflare Worker):", Location = new Point(16, 50), AutoSize = true };
        var txtProvUrl = new TextBox { Text = tunnel.ProvisionUrl, Location = new Point(16, 70), Width = 412 };

        var lblKey = new Label { Text = "Provision Key:", Location = new Point(16, 102), AutoSize = true };
        var txtKey = new TextBox { Text = tunnel.ProvisionKey, Location = new Point(16, 122), Width = 412, UseSystemPasswordChar = true };

        var lblStatus = new Label { Text = $"Status: {tunnel.StatusText}", Location = new Point(16, 158), Width = 412, Height = 20 };
        var txtUrl = new TextBox { Text = tunnel.PublicUrl, Location = new Point(16, 180), Width = 326, ReadOnly = true };
        var btnCopy = new Button { Text = "Salin", Location = new Point(348, 178), Width = 80 };
        btnCopy.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(tunnel.PublicUrl))
            {
                try { Clipboard.SetText(tunnel.PublicUrl); MessageBox.Show("URL publik disalin!"); }
                catch { }
            }
        };

        var btnSave = new Button { Text = "Simpan & Terapkan", Location = new Point(16, 222), Width = 135 };
        btnSave.Click += async (_, _) =>
        {
            btnSave.Enabled = false;
            await tunnel.SaveSettingsAsync(chkEnabled.Checked, txtProvUrl.Text, txtKey.Text);
            lblStatus.Text = $"Status: {tunnel.StatusText}";
            txtUrl.Text = tunnel.PublicUrl;
            btnSave.Enabled = true;
        };

        var btnRestart = new Button { Text = "Restart", Location = new Point(158, 222), Width = 80 };
        btnRestart.Click += async (_, _) =>
        {
            await tunnel.RestartTunnelAsync();
            lblStatus.Text = $"Status: {tunnel.StatusText}";
            txtUrl.Text = tunnel.PublicUrl;
        };

        var btnReset = new Button { Text = "Reset Subdomain", Location = new Point(244, 222), Width = 112 };
        btnReset.Click += async (_, _) =>
        {
            if (MessageBox.Show("Reset subdomain lokal dan daftar ulang ke Worker?", "Konfirmasi", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            await tunnel.ResetRegistrationAsync();
            lblStatus.Text = $"Status: {tunnel.StatusText}";
            txtUrl.Text = tunnel.PublicUrl;
        };

        var btnClose = new Button { Text = "Tutup", Location = new Point(362, 222), Width = 66 };
        btnClose.Click += (_, _) => Close();

        Controls.AddRange([chkEnabled, lblProvUrl, txtProvUrl, lblKey, txtKey, lblStatus, txtUrl, btnCopy, btnSave, btnRestart, btnReset, btnClose]);
    }
}
