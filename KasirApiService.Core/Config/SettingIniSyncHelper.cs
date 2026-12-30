using System.Text;

namespace KasirApiService.Core.Config;

/// <summary>
/// Membaca &amp; menyinkronkan 7 flag [Application] di Setting.ini milik KASIR.exe
/// tanpa merusak section, komentar, urutan, maupun key lainnya.
/// </summary>
public static class SettingIniSyncHelper
{
    public static readonly IReadOnlyDictionary<string, string> ApiToIniKeyMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["blockBelowCost"] = "HargaLbhRendah",
            ["updateJmlBarangSama"] = "TambahJmlBrgSama",
            ["proteksiDeleteKasir"] = "Protek",
            ["tampilBhpTransaksi"] = "KonfirmasiBHP",
            ["aktifHargaBertingkat"] = "TINGKAT",
            ["aktifDualDisplay"] = "LAYAR",
            ["aktifAndroidOnline"] = "ONLINE"
        };

    public static string? FindSettingIniPath(string? configuredPath = null)
        => SettingIniReader.FindSettingIniPath(configuredPath);

    public static bool WritePathLoc(string? computerName, int? port, string? databaseLoc, string? iniPath = null)
    {
        var updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(computerName)) updates["ComputerName"] = computerName.Trim();
        if (port is > 0) updates["Port"] = port.Value.ToString();
        if (!string.IsNullOrWhiteSpace(databaseLoc)) updates["DatabaseLoc"] = databaseLoc.Trim();
        if (updates.Count == 0) return false;

        var path = FindSettingIniPath(iniPath);
        if (path is null) return false;

        try
        {
            var rawLines = File.ReadAllLines(path).ToList();
            var lineEnding = File.ReadAllText(path).Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

            int secStart = -1;
            int secEnd = rawLines.Count;
            for (int i = 0; i < rawLines.Count; i++)
            {
                var t = rawLines[i].Trim();
                if (t.StartsWith('[') && t.EndsWith(']'))
                {
                    var secName = t[1..^1].Trim();
                    if (secStart < 0 && string.Equals(secName, "PathLoc", StringComparison.OrdinalIgnoreCase))
                        secStart = i;
                    else if (secStart >= 0)
                    {
                        secEnd = i;
                        break;
                    }
                }
            }

            if (secStart < 0)
            {
                rawLines.Insert(0, "[PathLoc]");
                int idx = 1;
                foreach (var (k, v) in updates)
                    rawLines.Insert(idx++, $"{k}={v}");
            }
            else
            {
                var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = secStart + 1; i < secEnd; i++)
                {
                    var line = rawLines[i];
                    var trimmed = line.Trim();
                    if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';') || trimmed.StartsWith('#'))
                        continue;
                    var eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var key = line[..eq].Trim();
                    if (updates.TryGetValue(key, out var val))
                    {
                        rawLines[i] = $"{key}={val}";
                        written.Add(key);
                    }
                }

                int insertAt = secEnd;
                while (insertAt > secStart + 1 && string.IsNullOrWhiteSpace(rawLines[insertAt - 1]))
                    insertAt--;
                foreach (var (k, v) in updates)
                {
                    if (!written.Contains(k))
                        rawLines.Insert(insertAt++, $"{k}={v}");
                }
            }

            var tmp = path + ".tmp";
            File.WriteAllText(tmp, string.Join(lineEnding, rawLines) + lineEnding, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static Dictionary<string, string> ReadApplicationFlags(string? iniPath = null)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var path = FindSettingIniPath(iniPath);
        if (path is null) return result;

        var iniToApi = ApiToIniKeyMap.ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.OrdinalIgnoreCase);
        string? section = null;
        try
        {
            foreach (var rawLine in File.ReadAllLines(path))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith(';') || line.StartsWith('#'))
                    continue;
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    section = line[1..^1].Trim();
                    continue;
                }
                if (!string.Equals(section, "Application", StringComparison.OrdinalIgnoreCase))
                    continue;

                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim();
                var val = line[(eq + 1)..].Trim();
                if (iniToApi.TryGetValue(key, out var apiKey))
                {
                    result[apiKey] = NormalizeFlag(val);
                }
            }
        }
        catch
        {
            // Jangan gagalkan startup / pembacaan bila Setting.ini terkunci
        }
        return result;
    }

    public static bool WriteApplicationFlags(IReadOnlyDictionary<string, string?> updates, string? iniPath = null)
    {
        var toWrite = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (apiKey, rawVal) in updates)
        {
            if (ApiToIniKeyMap.TryGetValue(apiKey, out var iniKey) && rawVal is not null)
                toWrite[iniKey] = NormalizeFlag(rawVal);
        }
        if (toWrite.Count == 0) return false;

        var path = FindSettingIniPath(iniPath);
        if (path is null) return false;

        try
        {
            var rawLines = File.ReadAllLines(path).ToList();
            var lineEnding = File.ReadAllText(path).Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

            int appStart = -1;
            int appEnd = rawLines.Count;
            for (int i = 0; i < rawLines.Count; i++)
            {
                var t = rawLines[i].Trim();
                if (t.StartsWith('[') && t.EndsWith(']'))
                {
                    var secName = t[1..^1].Trim();
                    if (appStart < 0 && string.Equals(secName, "Application", StringComparison.OrdinalIgnoreCase))
                    {
                        appStart = i;
                    }
                    else if (appStart >= 0)
                    {
                        appEnd = i;
                        break;
                    }
                }
            }

            if (appStart < 0)
            {
                if (rawLines.Count > 0 && !string.IsNullOrEmpty(rawLines[^1]))
                    rawLines.Add(string.Empty);
                rawLines.Add("[Application]");
                foreach (var (iniKey, normVal) in toWrite)
                    rawLines.Add($"{iniKey}={normVal}");
            }
            else
            {
                var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = appStart + 1; i < appEnd; i++)
                {
                    var line = rawLines[i];
                    var trimmed = line.Trim();
                    if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';') || trimmed.StartsWith('#'))
                        continue;
                    var eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var key = line[..eq].Trim();
                    if (toWrite.TryGetValue(key, out var normVal))
                    {
                        rawLines[i] = $"{key}={normVal}";
                        written.Add(key);
                    }
                }

                int insertAt = appEnd;
                while (insertAt > appStart + 1 && string.IsNullOrWhiteSpace(rawLines[insertAt - 1]))
                    insertAt--;

                foreach (var (iniKey, normVal) in toWrite)
                {
                    if (!written.Contains(iniKey))
                    {
                        rawLines.Insert(insertAt, $"{iniKey}={normVal}");
                        insertAt++;
                    }
                }
            }

            var tmp = path + ".tmp";
            var content = string.Join(lineEnding, rawLines) + lineEnding;
            File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch
        {
            // Environment read-only / file locked: jangan throw 500
            return false;
        }
    }

    private static string NormalizeFlag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "0";
        var t = raw.Trim();
        if (t == "1" || t.Equals("true", StringComparison.OrdinalIgnoreCase)) return "1";
        if (t == "0" || t.Equals("false", StringComparison.OrdinalIgnoreCase)) return "0";
        return int.TryParse(t, out var n) && n != 0 ? "1" : "0";
    }
}

