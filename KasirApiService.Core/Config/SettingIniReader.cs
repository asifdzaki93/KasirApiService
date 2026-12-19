namespace KasirApiService.Core.Config;

public sealed class FirebirdSettings
{
    public string ComputerName { get; set; } = "localhost";
    public int Port { get; set; } = 3050;
    public string DatabaseLoc { get; set; } = @"C:\Program Files (x86)\Software Kasir\_data\DATA.FDB";
    public string UserId { get; set; } = "SYSDBA";
    public string Password { get; set; } = "masterkey";
    public string ServerFirebird { get; set; } = @"C:\Program Files (x86)\Firebird\Firebird_2_5\";
    public string BackUpDataLoc { get; set; } = @"C:\Program Files (x86)\Software Kasir\_backup";
    public string LokasiGbrProduk { get; set; } = @"C:\Program Files (x86)\Software Kasir\_image";

    public string BuildConnectionString()
    {
        // Hindari timeout TCP SYN 2 detik IPv6 [::1]:3050 pada Windows saat Firebird hanya listen IPv4
        var host = string.Equals(ComputerName?.Trim(), "localhost", StringComparison.OrdinalIgnoreCase)
            ? "127.0.0.1"
            : ComputerName?.Trim();
        return $"User={UserId};Password={Password};Database={DatabaseLoc};DataSource={host};Port={Port};Dialect=3;Charset=NONE;Role=;Connection lifetime=300;Pooling=true;MinPoolSize=4;MaxPoolSize=32;Packet Size=8192;ServerType=0;";
    }
}

public static class SettingIniReader
{
    public static FirebirdSettings Load(string? iniPath = null)
    {
        var settings = new FirebirdSettings();
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(iniPath))
            candidates.Add(iniPath);

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "Setting.ini"));
        candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "Setting.ini"));
        candidates.Add(@"c:\Program Files (x86)\Software Kasir\Setting.ini");

        var found = candidates.FirstOrDefault(File.Exists);
        if (found is null)
            return settings;

        string? section = null;
        foreach (var rawLine in File.ReadAllLines(found))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith(';') || line.StartsWith('#'))
                continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;

            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();

            if (string.Equals(section, "PathLoc", StringComparison.OrdinalIgnoreCase))
            {
                switch (key)
                {
                    case "ComputerName":
                        if (!string.IsNullOrEmpty(val)) settings.ComputerName = val;
                        break;
                    case "Port":
                        if (int.TryParse(val, out var p)) settings.Port = p;
                        break;
                    case "DatabaseLoc":
                        if (!string.IsNullOrEmpty(val) && File.Exists(val)) settings.DatabaseLoc = val;
                        break;
                    case "BackUpDataLoc":
                        if (!string.IsNullOrEmpty(val)) settings.BackUpDataLoc = val;
                        break;
                    case "LokasiGbrProduk":
                        if (!string.IsNullOrEmpty(val)) settings.LokasiGbrProduk = val;
                        break;
                }
            }
            else if (string.Equals(section, "Application", StringComparison.OrdinalIgnoreCase))
            {
                if (key == "ServerFirebird" && !string.IsNullOrEmpty(val))
                    settings.ServerFirebird = val;
            }
        }

        return settings;
    }
}

