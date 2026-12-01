using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Selfrun.Api.Services;
using Selfrun.Common.Data;
using Selfrun.Common.Models;

namespace Selfrun.Tests;

public sealed class ControlPlaneReadIndexesMigrationTests
{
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

    private static Task SeedAsync(SelfrunDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        db.RuntimeStatusSnapshots.AddRange(new[] { "old", "new" }.Select(id => new RuntimeStatusSnapshot
        {
            Id = id, RuntimeServerId = "server", OrganizationId = "org", AppId = "app",
            ObservedAt = now, ReceivedAt = now, StatusJson = "{}"
        }));
        return db.SaveChangesAsync();
    }
}
