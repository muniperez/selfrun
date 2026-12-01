using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Selfrun.Api.Services;
using Selfrun.Common.Data;
using Selfrun.Common.Models;

namespace Selfrun.Tests;

public sealed class ControlPlaneReadIndexesMigrationTests
{
    private const string BeforeSnapshotIndexes = "20261201200116_ControlPlaneReadIndexes";

    [Fact]
    public async Task PostgresUpgradeAddsReadIndexesWithoutPruningExistingRows()
    {
        await ApplicationEnvironmentMigrationPostgresTests.WithPostgres(async options =>
        {
            await using var db = new SelfrunDbContext(options);
            await db.GetService<IMigrator>().MigrateAsync("20261129040703_EnvironmentPowerRestoreReconciliation");
            await SeedAsync(db);

            await DatabaseMigrationCommand.MigratePostgresAsync(db);

            Assert.Equal(2, await db.RuntimeStatusSnapshots.CountAsync());
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.False(db.Database.HasPendingModelChanges());
            Assert.Equal(4, await db.Database.SqlQueryRaw<int>("""
                SELECT count(*)::int AS "Value" FROM pg_indexes WHERE indexname IN (
                    'ix_runtime_status_snapshots_server_observed', 'ix_runtime_status_snapshots_server_received',
                    'ix_environment_power_operations_display_history', 'ux_environment_power_operations_active_kind')
                """).SingleAsync());
        });
    }

    [Fact]
    public async Task PostgresRetryRecreatesAnInvalidSnapshotIndexAndKeepsTheValidOne()
    {
        await ApplicationEnvironmentMigrationPostgresTests.WithPostgres(async options =>
        {
            await using var db = new SelfrunDbContext(options);
            await db.GetService<IMigrator>().MigrateAsync(BeforeSnapshotIndexes);
            await SeedAsync(db);

            var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("""
                CREATE UNIQUE INDEX CONCURRENTLY ix_runtime_status_snapshots_server_observed
                    ON runtime_status_snapshots (runtime_server_id)
                """));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, failure.SqlState);
            Assert.False(await db.Database.SqlQueryRaw<bool>("""
                SELECT indisvalid AS "Value" FROM pg_index
                WHERE indexrelid = 'ix_runtime_status_snapshots_server_observed'::regclass
                """).SingleAsync());

            await db.Database.ExecuteSqlRawAsync("""
                CREATE INDEX CONCURRENTLY ix_runtime_status_snapshots_server_received
                    ON runtime_status_snapshots (runtime_server_id, received_at DESC, id DESC)
                """);
            const string receivedOidSql = """
                SELECT 'ix_runtime_status_snapshots_server_received'::regclass::oid::text AS "Value"
                """;
            var receivedOid = await db.Database.SqlQueryRaw<string>(receivedOidSql).SingleAsync();

            await DatabaseMigrationCommand.MigratePostgresAsync(db);
            Assert.Equal(receivedOid, await db.Database.SqlQueryRaw<string>(receivedOidSql).SingleAsync());
            var observedDefinition = await db.Database.SqlQueryRaw<string>("""
                SELECT pg_get_indexdef(indexrelid) AS "Value" FROM pg_index
                WHERE indexrelid = 'ix_runtime_status_snapshots_server_observed'::regclass AND indisvalid
                """).SingleAsync();
            Assert.Contains("(runtime_server_id, observed_at DESC, id DESC)", observedDefinition);
            Assert.Equal(2, await db.RuntimeStatusSnapshots.CountAsync());
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        });
    }

    [Fact]
    public async Task PostgresSnapshotIndexBuildAllowsOtherSnapshotWriters()
    {
        await ApplicationEnvironmentMigrationPostgresTests.WithPostgres(async options =>
        {
            await using var migrator = new SelfrunDbContext(options);
            await migrator.GetService<IMigrator>().MigrateAsync(BeforeSnapshotIndexes);
            await using var writer = new SelfrunDbContext(options);
            await using var probe = new SelfrunDbContext(options);
            await using var transaction = await writer.Database.BeginTransactionAsync();
            await writer.Database.ExecuteSqlRawAsync("LOCK TABLE runtime_status_snapshots IN ROW EXCLUSIVE MODE");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var migration = DatabaseMigrationCommand.MigratePostgresAsync(migrator, timeout.Token);
            try
            {
                while (!await probe.Database.SqlQueryRaw<bool>("""
                    SELECT EXISTS (
                        SELECT 1 FROM pg_stat_progress_create_index
                        WHERE relid = 'runtime_status_snapshots'::regclass
                          AND phase = 'waiting for writers before build'
                    ) AS "Value"
                    """).SingleAsync(timeout.Token))
                {
                    Assert.False(migration.IsCompleted, "Expected the index build to wait for the first writer.");
                    await Task.Delay(50, timeout.Token);
                }

                await SeedAsync(probe, timeout.Token);
            }
            finally
            {
                await transaction.RollbackAsync();
                await migration;
            }
            Assert.Equal(2, await probe.RuntimeStatusSnapshots.CountAsync());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SqliteInitializerInstallsIndexesAndRecognizesTheResultOnRetry(bool preExisting)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SelfrunDbContext(new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(connection).Options);
        if (preExisting)
        {
            await db.Database.EnsureCreatedAsync();
            await SeedAsync(db);
        }

        await SqliteDatabaseInitializer.InitializeAsync(db);
        await SqliteDatabaseInitializer.InitializeAsync(db);

        Assert.Equal(preExisting ? 2 : 0, await db.RuntimeStatusSnapshots.CountAsync());
        Assert.Equal(9L, await db.Database.SqlQueryRaw<long>("""
            SELECT count(*) AS "Value" FROM sqlite_schema WHERE name IN (
                'ix_runtime_status_snapshots_server_observed', 'ix_runtime_status_snapshots_server_received',
                'ix_deployments_organization_paging', 'ix_deployments_app_paging',
                'ix_runtime_log_records_app_observed_ticks', 'ix_deployment_logs_created_ticks', 'ix_deployment_events_created_ticks',
                'ix_environment_power_operations_display_history', 'ux_environment_power_operations_active_kind')
            """).SingleAsync());
    }

    private static Task SeedAsync(SelfrunDbContext db, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        db.RuntimeStatusSnapshots.AddRange(new[] { "old", "new" }.Select(id => new RuntimeStatusSnapshot
        {
            Id = id, RuntimeServerId = "server", OrganizationId = "org", AppId = "app",
            ObservedAt = now, ReceivedAt = now, StatusJson = "{}"
        }));
        return db.SaveChangesAsync(cancellationToken);
    }
}
