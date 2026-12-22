using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Selfrun.Common.Data;
using Selfrun.Common.Models;

namespace Selfrun.Tests;

public sealed class MigrationConsistencyTests
{
    private static SelfrunDbContext CreateContext() => new(
        new DbContextOptionsBuilder<SelfrunDbContext>()
            .UseNpgsql("Host=localhost;Database=migration_validation")
            .Options);

    [Fact]
    public void PostgresModelMatchesMigrationSnapshot()
    {
        using var db = CreateContext();
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.NotNull(db.Model.FindEntityType(typeof(EnvironmentRetainedAddress))!
            .FindProperty(nameof(EnvironmentRetainedAddress.AllocationIntentId)));
        Assert.Null(db.Model.FindEntityType(typeof(ApiKey))!
            .FindProperty(nameof(EnvironmentRetainedAddress.AllocationIntentId)));
    }

    [Fact]
    public void ServerReleaseDescriptorTracksTheLatestApplicationMigration()
    {
        using var db = CreateContext();
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Selfrun.slnx")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);

        using var release = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(root!.FullName, "packaging/server/release.json")));
        Assert.Equal(
            db.Database.GetMigrations().Last(),
            release.RootElement.GetProperty("applicationMigration").GetString());
    }

    [Fact]
    public void RestoreReconciliationFollowsTheRetainedAddressAndRetrySchemaUnion()
    {
        using var db = CreateContext();
        const string retainedAddressMigration = "20261129032200_AddRetainedAddressRecoveryIntent";
        const string retryMigration = "20261129035539_AppDeletionRetryScheduling";
        const string restoreMigration = "20261129040703_EnvironmentPowerRestoreReconciliation";
        var migrations = db.Database.GetMigrations().ToArray();

        Assert.Equal(
            [retainedAddressMigration, retryMigration, restoreMigration],
            migrations.Where(id => id is retainedAddressMigration or retryMigration or restoreMigration));

        var assembly = db.GetService<IMigrationsAssembly>();
        var retryTarget = assembly.CreateMigration(assembly.Migrations[retryMigration], db.Database.ProviderName!)
            .TargetModel;
        var restoreTarget = assembly.CreateMigration(assembly.Migrations[restoreMigration], db.Database.ProviderName!)
            .TargetModel;
        foreach (var target in new[] { retryTarget, restoreTarget })
        {
            var retainedAddress = target.FindEntityType(typeof(EnvironmentRetainedAddress))!;
            Assert.NotNull(retainedAddress.FindProperty(nameof(EnvironmentRetainedAddress.AllocationIntentId)));
            Assert.NotNull(retainedAddress.FindProperty(nameof(EnvironmentRetainedAddress.LastErrorCode)));
            Assert.NotNull(retainedAddress.FindProperty(nameof(EnvironmentRetainedAddress.LastErrorMessage)));
            Assert.NotNull(target.FindEntityType(typeof(SelfrunApp))!
                .FindProperty(nameof(SelfrunApp.DeletionNextAttemptAt)));
        }
    }

    [Fact]
    public void FreshPostgresMigrationIncludesPortalSessionsAndExcludesWorkspaceTables()
    {
        using var db = CreateContext();
        var script = db.GetService<IMigrator>().GenerateScript();

        Assert.Contains("ALTER TABLE browser_sessions ADD renewed_at", script);
        Assert.DoesNotContain("development_workspace", script);
    }

    [Fact]
    public void EnvironmentPowerPostgresUpgradeIsAdditiveAndBackfillsDisabledAwakeSettings()
    {
        using var db = CreateContext();
        var migrator = db.GetService<IMigrator>();
        const string previous = "20261123163018_ServerHostKeyEnrollment";
        const string migration = "20261128131911_EnvironmentPowerPersistence";
        var upgrade = migrator.GenerateScript(previous, migration);
        Assert.Contains("sleep_after_minutes integer,", upgrade);
        Assert.Contains("http_traffic_is_activity boolean NOT NULL DEFAULT TRUE", upgrade);
        Assert.Contains("power_state text NOT NULL DEFAULT 'awake'", upgrade);
        Assert.Contains("SELECT id, 0, updated_at FROM apps;", upgrade);
        Assert.Contains("WHERE status NOT IN ('completed', 'failed', 'cancelled')", upgrade);
        Assert.Contains("WHERE status = 'current'", upgrade);
        Assert.Contains("ON environment_retained_addresses (provider_account_id, ipv4) WHERE state <> 'released'", upgrade);
        Assert.DoesNotContain("ALTER TABLE", upgrade);
        Assert.DoesNotContain("DROP TABLE", upgrade);
        Assert.Equal(4, migrator.GenerateScript(migration, previous).Split("DROP TABLE environment_").Length - 1);
    }

    [Fact]
    public void WakeQueueMigrationAllowsOneActiveOperationPerKind()
    {
        using var db = CreateContext();
        var upgrade = db.GetService<IMigrator>().GenerateScript(
            "20261128131911_EnvironmentPowerPersistence",
            "20261128144912_EnvironmentPowerWakeQueue");

        Assert.Contains("DROP INDEX ux_environment_power_operations_active", upgrade);
        Assert.Contains("CREATE UNIQUE INDEX ux_environment_power_operations_active_kind", upgrade);
        Assert.Contains("(environment_id, kind)", upgrade);
        Assert.Contains("WHERE status NOT IN ('completed', 'failed', 'cancelled')", upgrade);
    }

    [Fact]
    public void RetainedAddressRecoveryMigrationIsDiscoverableAndAdditive()
    {
        using var db = CreateContext();
        const string previous = "20261128144912_EnvironmentPowerWakeQueue";
        const string migration = "20261129032200_AddRetainedAddressRecoveryIntent";

        Assert.Contains(migration, db.Database.GetMigrations());
        var upgrade = db.GetService<IMigrator>().GenerateScript(previous, migration);
        Assert.Contains("ALTER TABLE environment_retained_addresses ADD allocation_intent_id", upgrade);
        Assert.Contains("ALTER TABLE environment_retained_addresses ADD last_error_code", upgrade);
        Assert.Contains("ALTER TABLE environment_retained_addresses ADD last_error_message", upgrade);
        Assert.DoesNotContain("DROP TABLE", upgrade);
    }

    [Fact]
    public async Task RetainedAddressRecoveryMigrationUpgradesAnExistingSqliteRow()
    {
        const string previous = "20261128144912_EnvironmentPowerWakeQueue";
        const string migration = "20261129032200_AddRetainedAddressRecoveryIntent";
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = """
                CREATE TABLE "__EFMigrationsHistory" (
                    "MigrationId" TEXT NOT NULL PRIMARY KEY,
                    "ProductVersion" TEXT NOT NULL
                );
                CREATE TABLE environment_retained_addresses (
                    id TEXT NOT NULL PRIMARY KEY,
                    environment_id TEXT NOT NULL,
                    organization_id TEXT NOT NULL,
                    provider TEXT NOT NULL,
                    provider_account_id TEXT NOT NULL,
                    provider_address_id TEXT NOT NULL,
                    ipv4 TEXT NOT NULL,
                    region TEXT NOT NULL,
                    datacenter TEXT NULL,
                    previous_ipv4 TEXT NULL,
                    state TEXT NOT NULL,
                    created_at TEXT NOT NULL,
                    released_at TEXT NULL
                );
                INSERT INTO environment_retained_addresses
                    (id, environment_id, organization_id, provider, provider_account_id,
                     provider_address_id, ipv4, region, datacenter, previous_ipv4, state,
                     created_at, released_at)
                VALUES ('retained_existing', 'env_existing', 'org_existing', 'hetzner',
                        'account_existing', 'address_existing', '192.0.2.20', 'nbg1',
                        NULL, NULL, 'assigned', '2026-11-28T00:00:00Z', NULL);
                """;
            await setup.ExecuteNonQueryAsync();
        }

        await using var db = new SelfrunDbContext(
            new DbContextOptionsBuilder<SelfrunDbContext>()
                .UseSqlite(connection)
                .Options);
        foreach (var applied in db.Database.GetMigrations().Where(id =>
                     string.CompareOrdinal(id, previous) <= 0))
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ({applied}, '10.0.5')");
        }

        await db.Database.MigrateAsync(migration);

        var retained = await db.EnvironmentRetainedAddresses.AsNoTracking().SingleAsync();
        Assert.Equal("retained_existing", retained.Id);
        Assert.Equal("address_existing", retained.ProviderAddressId);
        Assert.Equal("192.0.2.20", retained.Ipv4);
        Assert.Null(retained.AllocationIntentId);
        Assert.Null(retained.LastErrorCode);
        Assert.Null(retained.LastErrorMessage);
        Assert.Contains(migration, await db.Database.GetAppliedMigrationsAsync());
    }

    [Fact]
    public void AppDeletionRetryScheduleMigrationAddsOnlyTheDueTimeColumn()
    {
        using var db = CreateContext();
        var upgrade = db.GetService<IMigrator>().GenerateScript(
            "20261129032200_AddRetainedAddressRecoveryIntent",
            "20261129035539_AppDeletionRetryScheduling");

        Assert.Contains("deletion_next_attempt_at", upgrade);
        Assert.DoesNotContain("DROP TABLE apps", upgrade);
    }

    [Fact]
    public async Task AppDeletionRetryScheduleMigrationPreservesHistoricalSqliteRows()
    {
        const string previousMigration = "20261129032200_AddRetainedAddressRecoveryIntent";
        const string currentMigration = "20261129035539_AppDeletionRetryScheduling";
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = """
                CREATE TABLE "__EFMigrationsHistory" (
                    "MigrationId" TEXT NOT NULL PRIMARY KEY,
                    "ProductVersion" TEXT NOT NULL
                );
                CREATE TABLE apps (
                    id TEXT NOT NULL PRIMARY KEY,
                    deletion_status TEXT NULL,
                    deletion_error TEXT NULL
                );
                INSERT INTO apps (id, deletion_status, deletion_error)
                    VALUES ('app_existing', 'queued', 'waiting for provider confirmation');
                """;
            await setup.ExecuteNonQueryAsync();
        }

        await using var db = new SelfrunDbContext(
            new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(connection).Options);
        foreach (var migration in db.Database.GetMigrations().Where(migration =>
                     string.CompareOrdinal(migration, previousMigration) <= 0))
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ({migration}, '10.0.5')");
        }
        Assert.Contains(previousMigration, await db.Database.GetAppliedMigrationsAsync());

        await db.Database.MigrateAsync(currentMigration);

        await using var verify = connection.CreateCommand();
        verify.CommandText = """
            SELECT deletion_status, deletion_error, deletion_next_attempt_at
            FROM apps WHERE id = 'app_existing'
            """;
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("queued", reader.GetString(0));
        Assert.Equal("waiting for provider confirmation", reader.GetString(1));
        Assert.True(reader.IsDBNull(2));
        Assert.Contains(currentMigration, await db.Database.GetAppliedMigrationsAsync());
    }

    [Fact]
    public void DomainMigrationCreatesColumnOnceAndReconciliationPreservesIt()
    {
        using var db = CreateContext();
        var migrator = db.GetService<IMigrator>();
        const string original = "20260914143000_AddDomainIsPrimary";
        const string repair = "20260918084933_ReconcileDomainModelSnapshot";
        var upgrade = migrator.GenerateScript("20260914121500_AddDeploymentServiceSha256", repair);
        Assert.Equal(1, upgrade.Split("ADD is_primary").Length - 1);
        var reconciliation = migrator.GenerateScript(original, repair);
        Assert.DoesNotContain("ALTER TABLE", reconciliation);
        var rollback = migrator.GenerateScript(repair, original);
        Assert.DoesNotContain("DROP COLUMN", rollback);
    }
}
