using System.Data;
using FirebirdSql.Data.FirebirdClient;
using KasirApiService.Core.Config;
using KasirApiService.Core.Services;

namespace KasirApiService.Core.Data;

public interface IFirebirdDbFactory
{
    FirebirdSettings Settings { get; }
    FbConnection CreateConnection();
    Task<T> ExecuteInTransactionAsync<T>(Func<FbConnection, FbTransaction, Task<T>> action);
    Task ExecuteInTransactionAsync(Func<FbConnection, FbTransaction, Task> action);
    Task<(bool Connected, string? ServerVersion, string? Error)> PingAsync();
}

public sealed class FirebirdDbFactory : IFirebirdDbFactory
{
    private readonly string _connectionString;
    public FirebirdSettings Settings { get; }

    public FirebirdDbFactory(FirebirdSettings settings)
    {
        Settings = settings;
        _connectionString = settings.BuildConnectionString();
    }

    public FbConnection CreateConnection() => new(_connectionString);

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

