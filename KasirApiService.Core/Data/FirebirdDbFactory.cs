using System.Data;
using FirebirdSql.Data.FirebirdClient;
using KasirApiService.Core.Config;
using KasirApiService.Core.Services;

namespace KasirApiService.Core.Data;

public interface IFirebirdDbFactory
{
    FirebirdSettings Settings { get; }
    FbConnection CreateConnection();
    void UpdateSettings(FirebirdSettings newSettings);
    Task<T> ExecuteInTransactionAsync<T>(Func<FbConnection, FbTransaction, Task<T>> action);
    Task ExecuteInTransactionAsync(Func<FbConnection, FbTransaction, Task> action);
    Task<(bool Connected, string? ServerVersion, string? Error)> PingAsync();
}

public sealed class FirebirdDbFactory : IFirebirdDbFactory
{
    private readonly object _sync = new();
    private FirebirdSettings _settings;
    private string _connectionString;

    public FirebirdSettings Settings
    {
        get { lock (_sync) return _settings; }
    }

    public FirebirdDbFactory(FirebirdSettings settings)
    {
        _settings = settings;
        _connectionString = settings.BuildConnectionString();
    }

    public FbConnection CreateConnection()
    {
        string cs;
        lock (_sync) cs = _connectionString;
        return new FbConnection(cs);
    }

    public void UpdateSettings(FirebirdSettings newSettings)
    {
        lock (_sync)
        {
            _settings = newSettings;
            _connectionString = newSettings.BuildConnectionString();
        }
        try { FbConnection.ClearAllPools(); } catch { }
        MasterCatalogService.InvalidateGlobal();
    }

    public async Task<T> ExecuteInTransactionAsync<T>(Func<FbConnection, FbTransaction, Task<T>> action)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        try
        {
            var result = await action(conn, tx);
            await tx.CommitAsync();
            MasterCatalogService.InvalidateGlobal();
            return result;
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }
    }

    public Task ExecuteInTransactionAsync(Func<FbConnection, FbTransaction, Task> action) =>
        ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await action(conn, tx);
            return true;
        });

    public async Task<(bool Connected, string? ServerVersion, string? Error)> PingAsync()
    {
        try
        {
            await using var conn = CreateConnection();
            await conn.OpenAsync();
            return (true, conn.ServerVersion, null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }
}
