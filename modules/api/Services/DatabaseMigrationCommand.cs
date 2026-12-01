// SPDX-License-Identifier: AGPL-3.0-only
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Selfrun.Common.Data;

namespace Selfrun.Api.Services;

public static class DatabaseMigrationCommand
{
    public static SelfrunDatabaseOptions ResolveOptions(IConfiguration configuration, string environmentName)
    {
        var options = new SelfrunDatabaseOptions
        {
            Provider = configuration["Database:Provider"] ?? (environmentName == "Development" ? "Sqlite" : "Postgres"),
            SelfrunConnectionString = configuration.GetConnectionString("Selfrun"),
            DefaultConnectionString = configuration.GetConnectionString("DefaultConnection"),
            DatabaseConnectionString = configuration.GetConnectionString("Database"),
            DatabaseUrl = configuration["DATABASE_URL"],
            PasswordFile = configuration["Database:PasswordFile"]
        };
        if (options.Provider.Equals("Sqlite", StringComparison.OrdinalIgnoreCase))
            options.FallbackConnectionString = "Data Source=selfrun-dev.db";
        return options;
    }

    public static async Task RunAsync(
        IConfiguration configuration,
        string environmentName,
        CancellationToken cancellationToken = default)
    {
        var options = ResolveOptions(configuration, environmentName);
        var connectionString = SelfrunDatabase.ResolveConnectionString(options);
        var dbOptions = new DbContextOptionsBuilder<SelfrunDbContext>();
        SelfrunDatabase.ConfigureDbContext(dbOptions, options.Provider, connectionString);
        await using var db = new SelfrunDbContext(dbOptions.Options);
        if (db.Database.IsSqlite())
        {
            await SqliteDatabaseConfigurator.ConfigureDatabaseAsync(db);
            await SqliteDatabaseInitializer.InitializeAsync(db, cancellationToken);
            return;
        }

        if (!db.Database.IsNpgsql())
        {
            await db.Database.MigrateAsync(cancellationToken);
            return;
        }

        await MigratePostgresAsync(db, cancellationToken);
    }

    internal static async Task MigratePostgresAsync(SelfrunDbContext db, CancellationToken cancellationToken = default)
    {
        // EF's history-table lock does not cover first-run schema creation, so concurrent
        // one-shot migrators serialize on a session advisory lock held on this connection.
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            // A blocking advisory-lock query holds a transaction snapshot while
            // it waits. That can deadlock with CREATE INDEX CONCURRENTLY.
            while (!await db.Database.SqlQueryRaw<bool>(
                       """SELECT pg_try_advisory_lock(5577006791947779410) AS "Value" """)
                       .SingleAsync(cancellationToken))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            }
            try
            {
                await RejectUnrecognizedStateAsync(db, cancellationToken);
                await db.Database.MigrateAsync(cancellationToken);
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_unlock(5577006791947779410)", CancellationToken.None);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    // Refuse to adopt a populated database that this release did not create, or one
    // already migrated by a newer release.
    public static async Task RejectUnrecognizedStateAsync(SelfrunDbContext db, CancellationToken cancellationToken)
    {
        if (!db.Database.IsNpgsql() || !await db.Database.CanConnectAsync(cancellationToken))
        {
            return;
        }

        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT
                    to_regclass('public."__EFMigrationsHistory"') IS NOT NULL,
                    EXISTS (
                        SELECT 1 FROM pg_catalog.pg_class c
                        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                        WHERE n.nspname = 'public' AND c.relkind IN ('r', 'p', 'v', 'm', 'S', 'f'))
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            var hasHistory = reader.GetBoolean(0);
            var hasObjects = reader.GetBoolean(1);
            if (!hasHistory && hasObjects)
            {
                throw new InvalidOperationException(
                    "The Selfrun database contains objects without migration history; refusing to adopt unknown populated state.");
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }

        var known = db.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);
        var unmatched = (await db.Database.GetAppliedMigrationsAsync(cancellationToken))
            .Where(id => !known.Contains(id));
        await RetiredWorkspaceMigrationGuard.ValidateUnmatchedMigrationsAsync(db, unmatched, cancellationToken);
    }
}
