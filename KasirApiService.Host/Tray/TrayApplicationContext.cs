using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using KasirApiService.Core.Data;
using QRCoder;

namespace KasirApiService.Host.Tray;

public sealed class TrayApplicationContext : ApplicationContext
{
    private readonly NotifyIcon _trayIcon;
    private readonly int _port;
    private readonly IFirebirdDbFactory _db;
    private readonly Func<Task> _shutdownAction;
    private StatusQrForm? _statusForm;

    public TrayApplicationContext(int port, IFirebirdDbFactory db, Func<Task> shutdownAction)
    {
        _port = port;
        _db = db;
        _shutdownAction = shutdownAction;

        var menu = new ContextMenuStrip();
        menu.Items.Add("Status & QR Pairing", null, (_, _) => ShowStatusWindow());
        menu.Items.Add("Buka Swagger API Docs", null, (_, _) => OpenUrl($"http://localhost:{_port}/swagger"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Install Windows Service", null, (_, _) => RunSc("create KasirApiService binPath= \"" + Environment.ProcessPath + " --service\" start= auto"));
        menu.Items.Add("Uninstall Windows Service", null, (_, _) => RunSc("delete KasirApiService"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Keluar (Stop API)", null, async (_, _) => await ExitAsync());

        _trayIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = $"Kasir API Service (Port {_port})",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => ShowStatusWindow();
        _trayIcon.ShowBalloonTip(3000, "Kasir API Service Aktif", $"API berjalan di port {_port}. Klik 2x ikon untuk QR Pairing.", ToolTipIcon.Info);
    }

    private void ShowStatusWindow()
    {
        if (_statusForm is null || _statusForm.IsDisposed)
            _statusForm = new StatusQrForm(_port, _db);

        _statusForm.Show();
        _statusForm.BringToFront();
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
            _trayIcon.Dispose();
            _statusForm?.Dispose();
        }
        base.Dispose(disposing);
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
    public StatusQrForm(int port, IFirebirdDbFactory db)
    {
        Text = "Kasir API Service — Status & QR Pairing";
        Size = new Size(420, 480);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        var lanIp = TrayApplicationContext.GetLanIpAddress();
        var apiUrl = $"http://{lanIp}:{port}";

        var lblUrl = new Label
        {
            Text = $"URL LAN: {apiUrl}\nSwagger: {apiUrl}/swagger",
            Dock = DockStyle.Top,
            Height = 50,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI", 10, FontStyle.Bold)
        };

        var lblDb = new Label
        {
            Text = "Memeriksa koneksi Firebird...",
            Dock = DockStyle.Top,
            Height = 40,
            TextAlign = ContentAlignment.MiddleCenter
        };

        var picQr = new PictureBox
        {
            Dock = DockStyle.Fill,
            SizeMode = PictureBoxSizeMode.Zoom,
            Padding = new Padding(16)
        };

        using (var qrGen = new QRCodeGenerator())
        using (var data = qrGen.CreateQrCode(apiUrl, QRCodeGenerator.ECCLevel.Q))
        using (var qr = new PngByteQRCode(data))
        {
            var bytes = qr.GetGraphic(8);
            using var ms = new MemoryStream(bytes);
            picQr.Image = Image.FromStream(ms);
        }

        Controls.Add(picQr);
        Controls.Add(lblDb);
        Controls.Add(lblUrl);

        Shown += async (_, _) =>
        {
            var (ok, ver, err) = await db.PingAsync();
            lblDb.Text = ok
                ? $"Firebird Connected ({ver}) | {db.Settings.DatabaseLoc}"
                : $"Firebird Error: {err}";
            lblDb.ForeColor = ok ? Color.DarkGreen : Color.DarkRed;
        };
    }
}

