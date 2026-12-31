using System.Data;
using System.Text.Json;
using Dapper;

namespace KasirApiService.Core.Services;

/// <summary>
/// Mencatat aktivitas mutasi master data &amp; audit POS ke tabel bawaan KASIR.exe (USR_LOG),
/// sekaligus mematuhi SETING.AKTIF_USER_LOG, SETING.LOG_MAKS, dan SETING.BACKUP_LOG_SBLMHAPUS.
/// </summary>
public static class UserLogService
{
    public static async Task WriteAsync(
        IDbConnection conn,
        IDbTransaction tx,
        string? userId,
        string? noRef,
        string activity,
        string typeLog)
    {
        var usr = Truncate(string.IsNullOrWhiteSpace(userId) ? "API" : userId.Trim(), 20);
        var refCode = Truncate(noRef?.Trim() ?? string.Empty, 20);
        var act = Truncate(activity.Trim(), 300);
        var typ = Truncate(typeLog.Trim(), 20);

        bool aktifLog = true;
        int logMaks = 1000;
        bool backupBeforeDelete = true;

        try
        {
            var cfg = await conn.QueryFirstOrDefaultAsync<dynamic>("""
                SELECT FIRST 1
                    COALESCE(AKTIF_USER_LOG, 1) AS AKTIF_LOG,
                    COALESCE(LOG_MAKS, 1000) AS LOG_MAKS,
                    COALESCE(BACKUP_LOG_SBLMHAPUS, 1) AS BACKUP_LOG
                FROM SETING
                """, transaction: tx);
            if (cfg is not null)
            {
                aktifLog = Convert.ToInt32(cfg.AKTIF_LOG ?? 1) != 0;
                logMaks = Convert.ToInt32(cfg.LOG_MAKS ?? 1000);
                backupBeforeDelete = Convert.ToInt32(cfg.BACKUP_LOG ?? 1) != 0;
            }
        }
        catch
        {
            // Abaikan bila tabel SETING/kolom tidak tersedia pada environment test minimal
        }

        bool isSecurityAudit = typ.Equals("OVERRIDE", StringComparison.OrdinalIgnoreCase)
            || typ.Equals("DELETE", StringComparison.OrdinalIgnoreCase);
        if (!aktifLog && !isSecurityAudit)
            return;

        await conn.ExecuteAsync("""
            INSERT INTO USR_LOG (IDLOG, IDUSER, NOREF, ACTIVITY, DATELOG, TIMELOG, TYPELOG)
            VALUES (NULL, @IdUser, @NoRef, @Activity, CURRENT_DATE, CURRENT_TIME, @TypeLog)
            """,
            new
            {
                IdUser = usr,
                NoRef = refCode,
                Activity = act,
                TypeLog = typ
            },
            tx);

        if (logMaks >= 50)
        {
            try
            {
                int count = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM USR_LOG", transaction: tx);
                int excess = count - logMaks;
                if (excess > 0)
                {
                    var oldest = (await conn.QueryAsync<dynamic>($"""
                        SELECT FIRST {excess} IDLOG, IDUSER, NOREF, ACTIVITY, DATELOG, TIMELOG, TYPELOG
                        FROM USR_LOG
                        ORDER BY IDLOG ASC
                        """, transaction: tx)).ToList();
                    if (oldest.Count > 0)
                    {
                        long maxId = oldest.Max(r => Convert.ToInt64(r.IDLOG));
                        if (backupBeforeDelete)
                            TryArchiveLogs(oldest);
                        await conn.ExecuteAsync("DELETE FROM USR_LOG WHERE IDLOG <= @MaxId", new { MaxId = maxId }, tx);
                    }
                }
            }
            catch
            {
                // Jangan gagalkan transaksi utama bila rotasi/arsip log terkendala IO
            }
        }
    }

    private static void TryArchiveLogs(List<dynamic> rows)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "KasirApiService",
                "_log_backup");
            Directory.CreateDirectory(dir);
            var filePath = Path.Combine(dir, $"usr_log_{DateTime.Now:yyyyMMdd_HHmmss_fff}.json");
            var payload = rows.Select(r => new
            {
                IdLog = Convert.ToInt64(r.IDLOG),
                IdUser = Convert.ToString(r.IDUSER)?.Trim(),
                NoRef = Convert.ToString(r.NOREF)?.Trim(),
                Activity = Convert.ToString(r.ACTIVITY)?.Trim(),
                DateLog = Convert.ToString(r.DATELOG),
                TimeLog = Convert.ToString(r.TIMELOG),
                TypeLog = Convert.ToString(r.TYPELOG)?.Trim()
            }).ToList();
            File.WriteAllText(filePath, JsonSerializer.Serialize(payload));
        }
        catch
        {
            // Abaikan error IO arsip log
        }
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];
}

