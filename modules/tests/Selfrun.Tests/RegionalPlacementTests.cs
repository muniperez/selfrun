using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Selfrun.Api.Services;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers;
using Selfrun.Common.Services;

namespace Selfrun.Tests;

public sealed class RegionalPlacementTests
{
    private const string PreviousMigration = "20261213160801_ClassifyMinicloudRuntimeServers";
    private const string Zone = "example.test";
    private static readonly SetEnvironmentPlacementsRequest TwoRegions = new(0,
        [new("Europe", "eu", 1, 2), new("US", "us", 1, 2)]);
    private static readonly DeploymentServiceRequest Web = new("web", "registry.example.test/web:latest", 8080, true,
        "/", "/ready", Workload: RegionalPlacementService.StatelessHttp);

    [Fact]
    public Task PostgresUpgradePreservesSingleHostDataAndSerializesEdits() =>
        ApplicationEnvironmentMigrationPostgresTests.WithPostgres(async options =>
        {
            await using var db = new SelfrunDbContext(options);
            await db.GetService<IMigrator>().MigrateAsync(PreviousMigration);
            var app = await SeedAsync(db);
            var deployment = Release(app, "dep_legacy");
            db.Deployments.Add(deployment);
            db.ServerInstances.Add(new ServerInstance { Id = "server_legacy", AppId = app.Id, OrganizationId = app.OrganizationId,
                Provider = "Hetzner", ProviderServerId = "synthetic-123", Region = "fsn1", Status = "running", BootstrapStatus = "ready" });
            await db.SaveChangesAsync();
            var number = deployment.Number;
            db.ChangeTracker.Clear();

            await DatabaseMigrationCommand.MigratePostgresAsync(db);
            Assert.False(db.Database.HasPendingModelChanges());
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.Equal(number, (await db.Deployments.SingleAsync()).Number);
            Assert.Equal("synthetic-123", (await db.ServerInstances.SingleAsync()).ProviderServerId);
            Assert.Equal(0, (await Service(db).ReadAsync(app.Id, app.OrganizationId, default)).Revision);

            async Task<string> SaveAsync()
            {
                await using var concurrent = new SelfrunDbContext(options);
                try
                {
                    await Preps(concurrent).LockedAsync(app.Id, async () => await Service(concurrent)
                        .ReplaceAsync(await concurrent.Apps.SingleAsync(), TwoRegions, Zone, default), default);
                    return "saved";
                }
                catch (RegionalPlacementException ex) { return ex.Code; }
            }
            Assert.Equal(["revision_conflict", "saved"], (await Task.WhenAll(SaveAsync(), SaveAsync())).Order());
            var config = await Service(db).ReadAsync(app.Id, app.OrganizationId, default);
            Assert.Equal(1, config.Revision);
            Assert.Equal(["Europe", "US"], config.Placements.Select(p => p.Name));
            Assert.Empty(await db.EnvironmentTargets.ToListAsync());
            Assert.Equal(number, (await db.Deployments.SingleAsync()).Number);
        });

    [Fact]
    public async Task SqliteUpgradeAndRegionalReleasesPreserveTargetIdentityAcrossScaleIn()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SelfrunDbContext(new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var app = await SeedAsync(db);
        var legacy = Release(app, "dep_legacy");
        legacy.Services.Add(new DeploymentService { Id = "svc_legacy", Name = "web", Image = "example/web:latest", Port = 80,
            Public = true, Path = "/", HealthPath = "/" });
        db.Deployments.Add(legacy);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("""
            DROP TABLE deployment_targets;
            DROP TABLE environment_targets;
            DROP TABLE environment_placements;
            DROP TABLE environment_placement_configurations;
            ALTER TABLE deployment_services DROP COLUMN workload;
            """);
        db.ChangeTracker.Clear();
        await SqliteDatabaseInitializer.InitializeAsync(db);
        await SqliteDatabaseInitializer.InitializeAsync(db);
        Assert.Equal("dep_legacy", (await db.Deployments.SingleAsync()).Id);
        var legacyService = await db.DeploymentServices.SingleAsync();
        Assert.Equal(("svc_legacy", "example/web:latest", null), (legacyService.Id, legacyService.Image, legacyService.Workload));
        var service = Service(db);
        var config = await Preps(db).LockedAsync(app.Id, () => service.ReplaceAsync(app, TwoRegions, Zone, default), default);
        Assert.Equal(["linux/amd64", "linux/arm64"], config.Placements.Select(p => p.BuildPlatform));
        Assert.False(await db.EnvironmentTargets.AnyAsync());

        var first = Release(app, "dep_first");
        var start = await Preps(db).LockedAsync(app.Id, async () =>
        {
            db.Deployments.Add(first);
            return await service.MaterializeReleaseAsync(app, first, 1, [Web], Zone, default);
        }, default);
        Assert.Equal(4, start.Count);
        Assert.Equal(["fsn1", "fsn1", "nyc3", "nyc3"], start.Select(x => x.Region));
        Assert.Equal([1, 2, 1, 2], start.Select(x => x.TargetOrdinal));
        Assert.All(start, x => Assert.Equal(RegionalTargetStatuses.Pending, x.Status));
        Assert.Equal(start.Select(x => x.TargetId), (await Preps(db).LockedAsync(app.Id,
            () => service.MaterializeReleaseAsync(app, first, 1, [Web], Zone, default), default)).Select(x => x.TargetId));

        var plans = await db.ProviderPlans.AsNoTracking().ToDictionaryAsync(x => x.Id);
        var update = new SetEnvironmentPlacementsRequest(1,
            [new("US", "us", plans["us"].Revision, 2), new("Europe", "eu", plans["eu"].Revision, 1)]);
        await Preps(db).LockedAsync(app.Id, () => service.ReplaceAsync(app, update, Zone, default), default);
        var second = Release(app, "dep_second");
        var old = await Assert.ThrowsAsync<RegionalPlacementException>(() => Preps(db).LockedAsync(app.Id,
            () => service.MaterializeReleaseAsync(app, first, 1, [Web], Zone, default), default));
        Assert.Equal("revision_conflict", old.Code);
        var next = await Preps(db).LockedAsync(app.Id, async () =>
        {
            db.Deployments.Add(second);
            return await service.MaterializeReleaseAsync(app, second, 2, [Web], Zone, default);
        }, default);
        Assert.Equal([start[2].TargetId, start[3].TargetId, start[0].TargetId], next.Select(x => x.TargetId));
        Assert.False((await db.EnvironmentTargets.SingleAsync(x => x.Id == start[1].TargetId)).Desired);
        Assert.Equal(4, (await service.ReadReleaseAsync(first, default)).Count);
        Assert.Equal(3, (await service.ReadReleaseAsync(second, default)).Count);
    }

    [Theory]
    [InlineData("worker")]
    [InlineData("source")]
    [InlineData("postgres")]
    [InlineData("sqlite")]
    [InlineData("sleep")]
    [InlineData("dns")]
    public async Task AdmissionRejectsUnsupportedWorkloadsWithoutTargetOrPlanMutation(string scenario)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SelfrunDbContext(new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var app = await SeedAsync(db);
        var service = Service(db);
        await Preps(db).LockedAsync(app.Id, () => service.ReplaceAsync(app, TwoRegions, Zone, default), default);
        var deployment = Release(app, "dep_invalid");
        var workload = Web;
        switch (scenario)
        {
            case "worker": workload = Web with { Workload = null }; break;
            case "source": workload = Web with { Image = null, ArtifactId = "artifact_source" }; break;
            case "postgres": deployment.Database = DatabaseMode.Postgres; break;
            case "sqlite": deployment.Database = DatabaseMode.Sqlite; break;
            case "sleep":
                db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings { EnvironmentId = app.Id, SleepAfterMinutes = 60 });
                await db.SaveChangesAsync();
                break;
            case "dns":
                db.Domains.Add(new Domain { Id = "domain_external", AppId = app.Id, OrganizationId = app.OrganizationId,
                    ServiceName = Web.Name, Hostname = "web.external.test", Kind = DomainBindingService.KindCustomDomain,
                    Status = DomainBindingService.StatusPendingApply, ApplyStatus = DomainBindingService.ApplyPending,
                    DnsStatus = DomainBindingService.DnsVerified, SslStatus = DomainBindingService.SslPending });
                await db.SaveChangesAsync();
                break;
        }
        var error = await Assert.ThrowsAsync<RegionalPlacementException>(() => Preps(db).LockedAsync(app.Id,
            () => service.MaterializeReleaseAsync(app, deployment, 1, [workload], Zone, default), default));
        Assert.Equal("invalid_regional_placement", error.Code);
        Assert.False(await db.EnvironmentTargets.AnyAsync());
        Assert.False(await db.ProviderPlans.AnyAsync(x => x.ProvisioningLockedAt != null));
    }

    internal static async Task<SelfrunApp> SeedAsync(SelfrunDbContext db, string organizationId = "org_regional")
    {
        if (!await db.Organizations.AnyAsync(x => x.Id == organizationId))
            db.Organizations.Add(new Organization { Id = organizationId, Name = organizationId, Slug = organizationId });
        var app = new SelfrunApp { Id = "app_regional", OrganizationId = organizationId, Name = "Regional", Slug = "regional", Database = DatabaseMode.None };
        db.Apps.Add(app);
        foreach (var (key, region, provider, platform) in new[]
        {
            ("eu", "fsn1", CloudProvider.Hetzner, "linux/amd64"),
            ("us", "nyc3", CloudProvider.DigitalOcean, "linux/arm64")
        })
        {
            var account = new ProviderAccount { Id = "account_" + key, OrganizationId = organizationId, Name = key,
                ProviderType = provider, CredentialPath = "fixture/" + key, CredentialGeneration = "synthetic" };
            db.ProviderAccounts.Add(account);
            db.ProviderPlans.Add(new ProviderPlan { Id = key, OrganizationId = organizationId, ProviderAccount = account,
                Name = key, NormalizedName = key.ToUpperInvariant(), Region = region, Sku = "synthetic-sku", BuildPlatform = platform });
        }
        await db.SaveChangesAsync();
        return app;
    }

    private static Deployment Release(SelfrunApp app, string id) => new()
    {
        Id = id, AppId = app.Id, OrganizationId = app.OrganizationId, Database = DatabaseMode.None,
        Status = DeploymentStatus.Succeeded, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
    };

    private static DeploymentPreparationService Preps(SelfrunDbContext db) =>
        new(db, new DeploymentLifecycleService(new IdGenerator(), TimeProvider.System), TimeProvider.System);

    private static RegionalPlacementService Service(SelfrunDbContext db) =>
        new(db, new IdGenerator(), TimeProvider.System, new ProviderCatalogService(db, new IdGenerator(), TimeProvider.System), Preps(db));
}
