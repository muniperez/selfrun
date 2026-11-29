using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Selfrun.Common.Data;

namespace Selfrun.Common.Services;

public static class RetainedAddressAdmissionLock
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> LocalLocks = new(StringComparer.Ordinal);

    public static async Task<IAsyncDisposable> AcquireAsync(SelfrunDbContext db, string environmentId, CancellationToken ct)
    {
        while (true)
        {
            var result = await TryAcquireAsync(db, environmentId, ct);
            if (result is not null) return result;
            await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
        }
    }

    public static async Task<IAsyncDisposable?> TryAcquireAsync(SelfrunDbContext db, string environmentId, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
        {
            var connection = db.Database.GetDbConnection();
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                await using var command = connection.CreateCommand();
                command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
                command.CommandText = "SELECT pg_try_advisory_lock(hashtextextended(@environmentId, 0))";
                var parameter = command.CreateParameter();
                parameter.ParameterName = "@environmentId";
                parameter.Value = environmentId;
                command.Parameters.Add(parameter);
                if (Convert.ToBoolean(await command.ExecuteScalarAsync(ct)))
                    return new PostgresLock(db, environmentId);
                await db.Database.CloseConnectionAsync();
                return null;
            }
            catch
            {
                await db.Database.CloseConnectionAsync();
                throw;
            }
        }

        if (!db.Database.IsSqlite())
            throw new InvalidOperationException("Retained-address admission locking is not configured for this database provider.");

        var settings = new SqliteConnectionStringBuilder(db.Database.GetConnectionString());
        var memory = settings.Mode == SqliteOpenMode.Memory || settings.DataSource == ":memory:";
        var source = memory ? settings.DataSource : Path.GetFullPath(settings.DataSource);
        var key = source + "\n" + environmentId;
        var semaphore = LocalLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        if (!await semaphore.WaitAsync(0, ct)) return null;
        FileStream? file = null;
        try
        {
            if (!memory)
            {
                // Keep the sidecar inode stable across commits and process restarts.
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(environmentId)));
                var options = new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None
                };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                try { file = new FileStream(source + ".retained-" + hash + ".lock", options); }
                catch (IOException ex) when ((ex.HResult & 0xFFFF) is 11 or 32 or 33)
                {
                    semaphore.Release();
                    return null;
                }
            }
            return new SqliteLock(semaphore, file);
        }
        catch
        {
            if (file is not null) await file.DisposeAsync();
            semaphore.Release();
            throw;
        }
    }

    private sealed class PostgresLock(SelfrunDbContext db, string environmentId) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = db.Database.GetDbConnection().CreateCommand();
                var transaction = db.Database.CurrentTransaction?.GetDbTransaction();
                if (transaction?.Connection is not null) command.Transaction = transaction;
                command.CommandText = "SELECT pg_advisory_unlock(hashtextextended(@environmentId, 0))";
                var parameter = command.CreateParameter();
                parameter.ParameterName = "@environmentId";
                parameter.Value = environmentId;
                command.Parameters.Add(parameter);
                if (!Convert.ToBoolean(await command.ExecuteScalarAsync(CancellationToken.None)))
                    throw new InvalidOperationException("Retained-address admission lock was not held during release.");
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }

    private sealed class SqliteLock(SemaphoreSlim semaphore, FileStream? file) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                if (file is not null)
                    await file.DisposeAsync();
            }
            finally { semaphore.Release(); }
        }
    }
}
