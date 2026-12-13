using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Data;
using Selfrun.Common.Contracts;
using Selfrun.Common.Models;
using Selfrun.Common.Services;

namespace Selfrun.Tests;

public sealed class DeploymentServiceSetServiceTests : IClassFixture<SqliteTestHarness>
{
    private readonly SqliteTestHarness _harness;

    public DeploymentServiceSetServiceTests(SqliteTestHarness harness)
    {
        _harness = harness;
    }

    [Fact]
    public async Task BuildMergedServicesAsync_ReplaysSuccessfulDeploymentsAndReplacesRequestedService()
    {
        await using var db = _harness.CreateDbContext();
        var app = App("app_service_set_1", "org_service_set_1", "teamcore");
        db.Apps.Add(app);
        db.Deployments.Add(SucceededDeployment("dep_frontend_1", app, new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero),
            Service("frontend", "ghcr.io/teamcore/frontend:a", 3000, true, "/", "/", """{"NODE_ENV":"production"}""")));
        db.Deployments.Add(SucceededDeployment("dep_backend_1", app, new DateTimeOffset(2026, 5, 1, 11, 0, 0, TimeSpan.Zero),
            Service("backend", "ghcr.io/teamcore/backend:a", 8080, true, "/", "/health")));
        var persisted = db.ChangeTracker.Entries<Deployment>().SelectMany(x => x.Entity.Services).FirstOrDefault(x => x.Name == "frontend");
        if (persisted is not null) { persisted.StorageJson = """{"uploads":{"sizeGb":20,"mountPath":"/app/uploads","uid":1000,"gid":1000}}"""; }
        await db.SaveChangesAsync();

        var service = new DeploymentServiceSetService();
        var merged = await service.BuildMergedServicesAsync(
            db,
            app.Id,
            [
                new DeploymentServiceRequest("backend", "ghcr.io/teamcore/backend:b", 8080, true, "/", "/health")
            ],
            CancellationToken.None);

        Assert.Equal(2, merged.Count);
        var frontend = Assert.Single(merged, x => x.Name == "frontend");
        var backend = Assert.Single(merged, x => x.Name == "backend");
        Assert.Equal("ghcr.io/teamcore/frontend:a", frontend.Image);
        Assert.Equal("production", frontend.Env?["NODE_ENV"]);
        Assert.Equal(20, frontend.Storage?["uploads"].SizeGb);
        Assert.Equal("ghcr.io/teamcore/backend:b", backend.Image);
    }

    [Fact]
    public async Task BuildMergedServicesAsync_IgnoresFailedDeployments()
    {
        await using var db = _harness.CreateDbContext();
        var app = App("app_service_set_2", "org_service_set_2", "teamcore-2");
        db.Apps.Add(app);
        db.Deployments.Add(SucceededDeployment("dep_backend_2a", app, new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero),
            Service("backend", "ghcr.io/teamcore/backend:a", 8080, true, "/", "/health")));
        db.Deployments.Add(Deployment("dep_backend_2b", app, DeploymentStatus.Failed, new DateTimeOffset(2026, 5, 1, 11, 0, 0, TimeSpan.Zero),
            Service("backend", "ghcr.io/teamcore/backend:bad", 8080, true, "/", "/health")));
        await db.SaveChangesAsync();

        var service = new DeploymentServiceSetService();
        var merged = await service.BuildMergedServicesAsync(db, app.Id, Array.Empty<DeploymentServiceRequest>(), CancellationToken.None);

        var backend = Assert.Single(merged);
        Assert.Equal("ghcr.io/teamcore/backend:a", backend.Image);
    }

    [Fact]
    public async Task BuildActiveServicesAsync_NormalizesLegacyArtifactImageToLocalTag()
    {
        await using var db = _harness.CreateDbContext();
        var app = App("app_service_set_local", "org_service_set_local", "teamcore-local");
        var createdAt = new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero);
        db.Apps.Add(app);
        db.DeploymentArtifacts.Add(new DeploymentArtifact
        {
            Id = "art_local_1",
            OrganizationId = app.OrganizationId,
            AppId = app.Id,
            ServiceName = "web",
            FileName = "web.zip",
            ContentType = "application/zip",
            SizeBytes = 3,
            Sha256 = "abc123",
            ManifestJson = "{}",
            StoragePath = "artifacts/art_local_1.zip",
            Status = DeploymentArtifactStatus.Ready,
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
            ExpiresAt = createdAt.AddDays(1),
            UploadedAt = createdAt
        });
        db.Deployments.Add(SucceededDeployment(
            "dep_local_1",
            app,
            createdAt,
            Service(
                "web",
                "ghcr.io/muniventures/teamcore-local/web:legacy",
                3000,
                true,
                "/",
                "/health",
                artifactId: "art_local_1")));
        await db.SaveChangesAsync();

        var active = await new DeploymentServiceSetService().BuildActiveServicesAsync(
            db,
            app.Id,
            CancellationToken.None);

        var web = Assert.Single(active);
        Assert.Equal("selfrun/teamcore-local-web:dep_local_1", web.Image);
    }

    private static SelfrunApp App(string appId, string organizationId, string slug) =>
        new()
        {
            Id = appId,
            OrganizationId = organizationId,
            Organization = new Organization { Id = organizationId, Name = slug, Slug = slug },
            Name = slug,
            Slug = slug,
            Plan = AppPlan.P0,
            Database = DatabaseMode.Postgres,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

    private static Deployment SucceededDeployment(string id, SelfrunApp app, DateTimeOffset createdAt, params DeploymentService[] services) =>
        Deployment(id, app, DeploymentStatus.Succeeded, createdAt, services);

    private static Deployment Deployment(string id, SelfrunApp app, DeploymentStatus status, DateTimeOffset createdAt, params DeploymentService[] services) =>
        new()
        {
            Id = id,
            OrganizationId = app.OrganizationId,
            AppId = app.Id,
            App = app,
            Database = DatabaseMode.Postgres,
            Status = status,
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
            Services = services.ToList()
        };

    [Fact]
    public async Task BuildMergedServicesAsync_PreservesAndReplacesSha256()
    {
        await using var db = _harness.CreateDbContext();
        var app = App("app_service_set_3", "org_service_set_3", "teamcore-3");
        db.Apps.Add(app);
        db.Deployments.Add(SucceededDeployment("dep_frontend_3", app, new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero),
            Service("frontend", "ghcr.io/teamcore/frontend:a", 3000, true, "/", "/", sha256: "hash_frontend_a")));
        db.Deployments.Add(SucceededDeployment("dep_backend_3", app, new DateTimeOffset(2026, 5, 1, 11, 0, 0, TimeSpan.Zero),
            Service("backend", "ghcr.io/teamcore/backend:a", 8080, true, "/", "/health", sha256: "hash_backend_a")));
        await db.SaveChangesAsync();

        var service = new DeploymentServiceSetService();
        var merged = await service.BuildMergedServicesAsync(
            db,
            app.Id,
            [
                new DeploymentServiceRequest("backend", "ghcr.io/teamcore/backend:b", 8080, true, "/", "/health", Sha256: "hash_backend_b")
            ],
            CancellationToken.None);

        Assert.Equal(2, merged.Count);
        var frontend = Assert.Single(merged, x => x.Name == "frontend");
        var backend = Assert.Single(merged, x => x.Name == "backend");
        Assert.Equal("hash_frontend_a", frontend.Sha256);
        Assert.Equal("hash_backend_b", backend.Sha256);
    }

    [Fact]
    public async Task BuildMergedServicesAsync_ReplaysSuccessivePartialDeploymentsAndPreservesMixedServiceShape()
    {
        await using var db = _harness.CreateDbContext();
        var app = App("app_service_set_4", "org_service_set_4", "teamcore-4");
        db.Apps.Add(app);
        db.Deployments.Add(SucceededDeployment("dep_initial_4", app, new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero),
            Service("web", "selfrun/teamcore-4-web:dep-initial", 3000, true, "/", "/ready", "{\"MODE\":\"production\"}"),
            Service("cache", "redis:7-alpine", 6379, false, "/", "/health")));
        db.Deployments.Add(SucceededDeployment("dep_api_4", app, new DateTimeOffset(2026, 5, 1, 11, 0, 0, TimeSpan.Zero),
            Service("api", "selfrun/teamcore-4-api:dep-api", 8080, false, "/api", "/health", "{\"FEATURE\":\"on\"}")));
        db.Deployments.Add(SucceededDeployment("dep_web_4", app, new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero),
            Service("web", "selfrun/teamcore-4-web:dep-web", 3001, true, "/", "/ready", "{\"MODE\":\"updated\"}")));
        await db.SaveChangesAsync();

        var merged = await new DeploymentServiceSetService().BuildMergedServicesAsync(
            db, app.Id,
            [new DeploymentServiceRequest("api", null, 8081, false, "/api", "/ready", ArtifactId: "art_api_2")],
            CancellationToken.None);

        Assert.Equal(3, merged.Count);
        var web = Assert.Single(merged, x => x.Name == "web");
        Assert.Equal("selfrun/teamcore-4-web:dep-web", web.Image);
        Assert.Equal(3001, web.Port);
        Assert.Equal("updated", web.Env?["MODE"]);
        var cache = Assert.Single(merged, x => x.Name == "cache");
        Assert.Equal("redis:7-alpine", cache.Image);
        Assert.False(cache.Public);
        var api = Assert.Single(merged, x => x.Name == "api");
        Assert.Equal("art_api_2", api.ArtifactId);
        Assert.Equal(8081, api.Port);
        Assert.False(api.Public);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BuildActiveServicesAsync_SelectsOneEligibleWinnerPerName(bool postgres) =>
        WithProviderAsync(postgres, async db =>
        {
            var app = App("app_active", "org_active", "active");
            var now = new DateTimeOffset(2026, 5, 1, 23, 0, 0, TimeSpan.Zero);
            DateTimeOffset Stored(DateTimeOffset utc, int offsetHours) =>
                postgres ? utc : utc.ToOffset(TimeSpan.FromHours(offsetHours));

            var artifact = new DeploymentArtifact
            {
                Id = "art_active",
                OrganizationId = app.OrganizationId,
                AppId = app.Id,
                ServiceName = "worker",
                FileName = "worker.zip",
                ContentType = "application/zip",
                Sha256 = "artifact-sha",
                ManifestJson = "{}",
                StoragePath = "worker.zip",
                Status = DeploymentArtifactStatus.Ready,
                CreatedAt = now,
                UpdatedAt = now,
                ExpiresAt = now.AddDays(1)
            };
            var release = new AssetRelease
            {
                Id = "asset_active",
                OrganizationId = app.OrganizationId,
                AppId = app.Id,
                Name = "static",
                Artifact = artifact,
                InputSha256 = "release-sha",
                OutputPath = "public",
                CreatedAt = now
            };
            var retained = Service("worker", "legacy:tag", 9000, false, "/", "/ready", artifactId: artifact.Id);
            retained.AssetMountsJson = """{"static":{"releaseId":"asset_active","mountPath":"/srv/static","protocolVersion":2}}""";
            retained.SecretEnvJson = """{"TOKEN":"worker-token"}""";
            retained.StorageJson = """{"uploads":{"sizeGb":20,"mountPath":"/srv/uploads","uid":1000,"gid":1001}}""";
            var winner = Service("web", "selfrun/active-web:already-local", 3001, true, "/web", "/alive",
                """{"MODE":"production"}""", sha256: "service-sha", artifactId: artifact.Id);
            var superseded = Service("web", "old:tag", 3000, true, "/", "/", "{");
            var assetDeployment = SucceededDeployment("dep_asset", app, now.AddMinutes(2),
                Service("web", "asset:tag", 3002, true, "/", "/", "{"));
            assetDeployment.AssetRelease = release;

            db.Apps.Add(app);
            db.DeploymentArtifacts.Add(artifact);
            db.Deployments.AddRange(
                SucceededDeployment("dep_original", app, Stored(now.AddTicks(-1), 2), retained, superseded),
                SucceededDeployment("dep_a", app, Stored(now, 2), Service("web", "tie:loser", 3000, true, "/", "/", "{")),
                SucceededDeployment("dep_z", app, Stored(now, -5), winner),
                Deployment("dep_failed", app, DeploymentStatus.Failed, now.AddMinutes(1),
                    Service("web", "failed:tag", 3002, true, "/", "/", "{")),
                assetDeployment);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var active = await new DeploymentServiceSetService().BuildActiveServicesAsync(db, app.Id, default);
            Assert.Collection(active, web =>
            {
                Assert.Equal("web", web.Name);
                Assert.Equal("selfrun/active-web:already-local", web.Image);
                Assert.Equal(3001, web.Port);
                Assert.True(web.Public);
                Assert.Equal("/web", web.Path);
                Assert.Equal("/alive", web.HealthPath);
                Assert.Equal("production", web.Env?["MODE"]);
                Assert.Equal("service-sha", web.Sha256);
            }, worker =>
            {
                Assert.Equal("worker", worker.Name);
                Assert.Equal("selfrun/active-worker:dep_original", worker.Image);
                Assert.Equal(artifact.Id, worker.ArtifactId);
                Assert.Equal("artifact-sha", worker.Sha256);
                Assert.Equal("worker-token", worker.SecretEnv?["TOKEN"]);
                Assert.Equal(new AssetMountRequest(release.Id, "/srv/static", 2), worker.AssetMounts?["static"]);
                var mount = Assert.Single(worker.Storage!).Value;
                Assert.Equal("/srv/uploads", mount.MountPath);
                Assert.Equal(20, mount.SizeGb);
                Assert.Equal(1000, mount.Uid);
                Assert.Equal(1001, mount.Gid);
            });
        });

    [Fact]
    public async Task BuildActiveServicesAsync_PreservesSqliteSubMicrosecondTimestampOrder()
    {
        await using var db = _harness.CreateDbContext();
        var app = App("app_precise", "org_precise", "precise");
        var now = new DateTimeOffset(2026, 5, 1, 23, 0, 0, TimeSpan.Zero);
        db.Apps.Add(app);
        db.Deployments.AddRange(
            SucceededDeployment("dep_precise_z", app, now.AddTicks(1).ToOffset(TimeSpan.FromHours(2)),
                Service("web", "old:tag", 3000, true, "/", "/")),
            SucceededDeployment("dep_precise_a", app, now.AddTicks(2).ToOffset(TimeSpan.FromHours(-5)),
                Service("web", "new:tag", 3000, true, "/", "/")));
        await db.SaveChangesAsync();

        var active = await new DeploymentServiceSetService().BuildActiveServicesAsync(db, app.Id, default);
        Assert.Equal("new:tag", Assert.Single(active).Image);
    }

    private async Task WithProviderAsync(bool postgres, Func<SelfrunDbContext, Task> test)
    {
        if (postgres)
        {
            await ApplicationEnvironmentMigrationPostgresTests.WithPostgres(async options =>
            {
                await using var db = new SelfrunDbContext(options);
                await db.Database.MigrateAsync();
                await test(db);
            });
            return;
        }

        await using var sqlite = _harness.CreateDbContext();
        await test(sqlite);
    }

    private static DeploymentService Service(
        string name,
        string image,
        int port,
        bool isPublic,
        string path,
        string healthPath,
        string? envJson = null,
        string? sha256 = null,
        string? artifactId = null) =>
        new()
        {
            Id = $"svc_{Guid.NewGuid():N}",
            Name = name,
            Image = image,
            Port = port,
            Public = isPublic,
            Path = path,
            HealthPath = healthPath,
            EnvJson = envJson,
            Sha256 = sha256,
            ArtifactId = artifactId
        };
}
