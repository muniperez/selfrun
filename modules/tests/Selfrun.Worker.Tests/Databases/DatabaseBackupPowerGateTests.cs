using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Auth;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using Selfrun.Worker.Databases;
using Selfrun.Worker.Ssh;

namespace Selfrun.Worker.Tests.Databases;

public sealed class DatabaseBackupPowerGateTests : IAsyncLifetime
{
    private readonly WorkerSqliteTestHarness _harness = new();
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));

    public Task InitializeAsync() => _harness.InitializeAsync();

    public Task DisposeAsync() => _harness.DisposeAsync();

    [Theory]
    [InlineData("source")]
    [InlineData("repository")]
    public async Task ScheduledBackup_RemainsDueWhileEitherEnvironmentSleeps_ThenQueuesAfterWake(string sleepingSide)
    {
        var (organization, sourceApp, repositoryApp, databaseId) = await SeedBackupAsync(sleepingSide);
        await using var db = _harness.CreateDbContext();
        var processor = CreateProcessor(db);

        await processor.ScheduleBackupsAsync(default);

        var deferredPolicy = await db.DatabaseBackupPolicies.SingleAsync(x => x.DatabaseId == databaseId);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(-1), deferredPolicy.NextDueAt);
        Assert.Empty(await db.DatabaseOperations.ToListAsync());

        var sleepingAppId = sleepingSide == "source" ? sourceApp.Id : repositoryApp.Id;
        await db.EnvironmentSleepSettings
            .Where(x => x.EnvironmentId == sleepingAppId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.PowerState, EnvironmentPowerStates.Awake));

        await processor.ScheduleBackupsAsync(default);

        var scheduled = await db.DatabaseOperations.SingleAsync();
        Assert.Equal(databaseId, scheduled.DatabaseId);
        Assert.Equal("backup", scheduled.Kind);
        Assert.Equal("queued", scheduled.Status);
        Assert.Equal(organization.Id, scheduled.OrganizationId);
    }

    [Fact]
    public async Task ScheduledBackup_ScansPastFiftyDeferredPoliciesAndResumesThemAfterWake()
    {
        const int deferredPolicyCount = 50;
        var (organization, firstDeferredSource) = await _harness.SeedOrgAndAppAsync("backup_starvation");
        var now = _clock.GetUtcNow();
        var deferredSources = new List<SelfrunApp> { firstDeferredSource };
        deferredSources.AddRange(Enumerable.Range(1, deferredPolicyCount - 1)
            .Select(index => CreateApp($"app_sleeping_source_{index:D2}", organization.Id, $"Sleeping source {index:D2}", $"sleeping-source-{index:D2}", now)));
        var sleepingRepository = CreateApp("app_sleeping_repository", organization.Id, "Sleeping repository", "sleeping-repository", now);
        var runnableSource = CreateApp("app_runnable_source", organization.Id, "Runnable source", "runnable-source", now);
        var runnableRepository = CreateApp("app_runnable_repository", organization.Id, "Runnable repository", "runnable-repository", now);
        const string runnableDatabaseId = "database_runnable";
        const string deferredDatabasePrefix = "database_deferred_";
        var dueAt = now.AddMinutes(-1);
        await using var db = _harness.CreateDbContext();
        db.Apps.AddRange(deferredSources.Skip(1).Concat([sleepingRepository, runnableSource, runnableRepository]));

        for (var index = 0; index < deferredPolicyCount; index++)
        {
            var databaseId = $"{deferredDatabasePrefix}{index:D2}";
            db.ManagedDatabases.Add(new ManagedDatabase
            {
                Id = databaseId,
                OrganizationId = organization.Id,
                Name = $"deferred-{index:D2}",
                Engine = "postgres",
                Status = "ready",
                AppId = deferredSources[index].Id,
                CreatedAt = now.AddDays(-2),
                UpdatedAt = now.AddDays(-2)
            });
            db.DatabaseBackupPolicies.Add(new DatabaseBackupPolicy
            {
                Id = $"policy_deferred_{index:D2}",
                OrganizationId = organization.Id,
                DatabaseId = databaseId,
                Enabled = true,
                RepositoryAppId = sleepingRepository.Id,
                NextDueAt = dueAt,
                CreatedAt = now.AddDays(-2),
                UpdatedAt = now.AddDays(-2)
            });
        }

        db.ManagedDatabases.Add(new ManagedDatabase
        {
            Id = runnableDatabaseId,
            OrganizationId = organization.Id,
            Name = "runnable",
            Engine = "postgres",
            Status = "ready",
            AppId = runnableSource.Id,
            CreatedAt = now.AddDays(-1),
            UpdatedAt = now.AddDays(-1)
        });
        db.DatabaseBackupPolicies.Add(new DatabaseBackupPolicy
        {
            Id = "policy_runnable",
            OrganizationId = organization.Id,
            DatabaseId = runnableDatabaseId,
            Enabled = true,
            RepositoryAppId = runnableRepository.Id,
            NextDueAt = dueAt,
            CreatedAt = now.AddDays(-1),
            UpdatedAt = now.AddDays(-1)
        });
        db.EnvironmentSleepSettings.AddRange(deferredSources.Select(source =>
            SleepSettings(source.Id, EnvironmentPowerStates.Asleep, now)));
        db.EnvironmentSleepSettings.AddRange(
            SleepSettings(sleepingRepository.Id, EnvironmentPowerStates.Awake, now),
            SleepSettings(runnableSource.Id, EnvironmentPowerStates.Awake, now),
            SleepSettings(runnableRepository.Id, EnvironmentPowerStates.Awake, now));
        await db.SaveChangesAsync();
        var processor = CreateProcessor(db);

        await processor.ScheduleBackupsAsync(default);

        var firstPass = await db.DatabaseOperations.AsNoTracking().ToListAsync();
        Assert.Equal(runnableDatabaseId, Assert.Single(firstPass).DatabaseId);
        var deferredPolicies = await db.DatabaseBackupPolicies
            .Where(x => x.Id.StartsWith("policy_deferred_"))
            .AsNoTracking()
            .ToListAsync();
        Assert.Equal(deferredPolicyCount, deferredPolicies.Count);
        Assert.All(deferredPolicies, policy => Assert.Equal(dueAt, policy.NextDueAt));

        var deferredSourceIds = deferredSources.Select(source => source.Id).ToArray();
        await db.EnvironmentSleepSettings
            .Where(x => deferredSourceIds.Contains(x.EnvironmentId))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.PowerState, EnvironmentPowerStates.Awake));

        await processor.ScheduleBackupsAsync(default);

        var allOperations = await db.DatabaseOperations.AsNoTracking().ToListAsync();
        Assert.Equal(deferredPolicyCount + 1, allOperations.Count);
        Assert.Equal(deferredPolicyCount, allOperations.Count(x => x.DatabaseId?.StartsWith(deferredDatabasePrefix) == true));
        Assert.Single(allOperations, x => x.DatabaseId == runnableDatabaseId);
    }

    private async Task<(Organization Organization, SelfrunApp Source, SelfrunApp Repository, string DatabaseId)> SeedBackupAsync(string sleepingSide)
    {
        var (organization, sourceApp) = await _harness.SeedOrgAndAppAsync(Guid.NewGuid().ToString("N"));
        var now = _clock.GetUtcNow();
        var repositoryApp = new SelfrunApp
        {
            Id = "app_backup_repository",
            OrganizationId = organization.Id,
            Name = "Backup repository",
            Slug = "backup-repository",
            Plan = AppPlan.P0V0,
            Database = DatabaseMode.None,
            CreatedAt = now,
            UpdatedAt = now
        };
        var databaseId = "database_source";
        await using var db = _harness.CreateDbContext();
        db.Apps.Add(repositoryApp);
        db.ManagedDatabases.Add(new ManagedDatabase
        {
            Id = databaseId,
            OrganizationId = organization.Id,
            Name = "source",
            Engine = "postgres",
            Status = "ready",
            AppId = sourceApp.Id,
            CreatedAt = now,
            UpdatedAt = now
        });
        db.DatabaseBackupPolicies.Add(new DatabaseBackupPolicy
        {
            Id = "backup_policy",
            OrganizationId = organization.Id,
            DatabaseId = databaseId,
            Enabled = true,
            RepositoryAppId = repositoryApp.Id,
            NextDueAt = now.AddMinutes(-1),
            CreatedAt = now.AddDays(-1),
            UpdatedAt = now.AddDays(-1)
        });

        var sleepingAppId = sleepingSide == "source" ? sourceApp.Id : repositoryApp.Id;
        db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
        {
            EnvironmentId = sleepingAppId,
            PowerState = EnvironmentPowerStates.Asleep,
            StateChangedAt = now
        });
        await db.SaveChangesAsync();
        return (organization, sourceApp, repositoryApp, databaseId);
    }

    private static SelfrunApp CreateApp(string id, string organizationId, string name, string slug, DateTimeOffset now) => new()
    {
        Id = id,
        OrganizationId = organizationId,
        Name = name,
        Slug = slug,
        Plan = AppPlan.P0V0,
        Database = DatabaseMode.None,
        CreatedAt = now,
        UpdatedAt = now
    };

    private static EnvironmentSleepSettings SleepSettings(string environmentId, string powerState, DateTimeOffset now) => new()
    {
        EnvironmentId = environmentId,
        PowerState = powerState,
        StateChangedAt = now
    };

    private DatabaseOperationProcessor CreateProcessor(Selfrun.Common.Data.SelfrunDbContext db) =>
        new(db, new ControlPlaneAuthorization(db), null!, null!, null!, null!, new IdGenerator(), _clock, null!,
            Options.Create(new SshDeploymentOptions()), Options.Create(new DatabasePlatformOptions()), null!,
            maintenance: new MaintenanceParticipant(null, "worker", null, _clock));

    private sealed class FakeClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
