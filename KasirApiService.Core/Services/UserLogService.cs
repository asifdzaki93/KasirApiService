using System.Data;
using Dapper;

namespace KasirApiService.Core.Services;

/// <summary>
/// Mencatat aktivitas mutasi master data ke tabel audit bawaan KASIR.exe (USR_LOG).
/// Trigger USR_LOG_BI mengisi IDLOG secara otomatis bila NULL.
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
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];
}

