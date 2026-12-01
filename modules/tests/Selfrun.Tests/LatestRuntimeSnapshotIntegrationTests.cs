using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Selfrun.Api.Controllers;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;

namespace Selfrun.Tests;

public sealed partial class ApplicationEnvironmentMigrationPostgresTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotRetentionBatchesBacklogAndKeepsBothWinnersDuringIngest(bool postgres)
    {
        if (postgres)
        {
            await WithPostgres(CheckAsync);
        }
        else
        {
            var connectionString = $"Data Source=retention-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
            await using var anchor = new SqliteConnection(connectionString);
            await anchor.OpenAsync();
            await CheckAsync(new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(connectionString).Options);
        }

        async Task CheckAsync(DbContextOptions<SelfrunDbContext> options)
        {
            var now = new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero);
            var observed = now.AddTicks(1_234_560);
            var offset = postgres ? TimeSpan.Zero : TimeSpan.FromHours(-5);
            await using (var seed = new SelfrunDbContext(options))
            {
                if (postgres) await seed.Database.EnsureCreatedAsync();
                else await SqliteDatabaseInitializer.InitializeAsync(seed);
                seed.RuntimeStatusSnapshots.AddRange(Enumerable.Range(1, 5_002).Select(i =>
                    Snapshot($"backlog_{i:D5}", "active", now.AddSeconds(-i), now.AddSeconds(-i), "unhealthy")));
                seed.RuntimeStatusSnapshots.AddRange(
                    Snapshot("observed_z", "active", observed.ToOffset(offset), now, "healthy"),
                    Snapshot("observed_a", "active", observed, now, "unhealthy"),
                    Snapshot("received_a", "active", now, now.AddSeconds(1), "unhealthy"),
                    Snapshot("offline", "silent", now.AddMonths(-2), now.AddMonths(-2), "healthy"));
                await seed.SaveChangesAsync();
            }

            var batch = new AfterFirstDelete(async () =>
            {
                await using var ingest = new SelfrunDbContext(options);
                ingest.RuntimeStatusSnapshots.AddRange(
                    Snapshot("received_z", "active", now.AddMinutes(-1), now.AddSeconds(1).ToOffset(offset), "healthy"),
                    Snapshot("out_of_order", "active", observed.AddTicks(-10), now, "unhealthy"));
                await ingest.SaveChangesAsync();
            });
            var materializations = new SnapshotMaterializationCounter();
            await using var db = new SelfrunDbContext(new DbContextOptionsBuilder<SelfrunDbContext>(options)
                .AddInterceptors(batch, materializations).EnableServiceProviderCaching(false).Options);
            Assert.Equal(5_005, await RuntimeSnapshotRetention.PruneAsync(db, default));
            Assert.Equal([5_000, 5, 0], batch.Deleted);
            Assert.Equal(0, materializations.Materialized);
            Assert.Empty(db.ChangeTracker.Entries<RuntimeStatusSnapshot>());
            Assert.Equal(["observed_z", "offline", "received_z"],
                (await db.RuntimeStatusSnapshots.Select(s => s.Id).ToListAsync()).Order(StringComparer.Ordinal));
            Assert.Equal(0, await RuntimeSnapshotRetention.PruneAsync(db, default));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LatestRuntimeSnapshotsAreBoundedAndPreserveConsumerOrdering(bool postgres)
    {
        if (postgres)
        {
            await WithPostgres(CheckAsync);
        }
        else
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await CheckAsync(new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(connection).Options);
        }

        async Task CheckAsync(DbContextOptions<SelfrunDbContext> options)
        {
            var count = new SnapshotMaterializationCounter();
            await using var db = new SelfrunDbContext(new DbContextOptionsBuilder<SelfrunDbContext>(options)
                .AddInterceptors(count).EnableServiceProviderCaching(false).Options);
            await db.Database.EnsureCreatedAsync();
            var now = new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero);
            var observed = now.AddTicks(1_234_560);
            var received = now.AddSeconds(5);
            var offset = postgres ? TimeSpan.Zero : TimeSpan.FromHours(-5);
            db.Organizations.Add(new Organization { Id = "org", Name = "Org", Slug = "org" });
            db.Apps.AddRange(new[] { "main", "empty", "other" }.Select(id => new SelfrunApp
            {
                Id = id, OrganizationId = "org", Name = id, Slug = id, CreatedAt = now, UpdatedAt = now
            }));
            db.RuntimeServers.AddRange(Server("newer", "main", now), Server("older", "main", now.AddMinutes(-1)),
                Server("silent", "empty", null), Server("unrelated", "other", now));
            db.Deployments.Add(new Deployment
            {
                Id = "deployment", OrganizationId = "org", AppId = "main", Status = DeploymentStatus.Succeeded,
                CreatedAt = now, UpdatedAt = now,
                Services = [new DeploymentService { Id = "service", Name = "web", Image = "fixture",
                    Port = 8080, Path = "/", HealthPath = "/" }]
            });
            foreach (var server in new[] { "newer", "older" })
            {
                db.RuntimeStatusSnapshots.AddRange(Enumerable.Range(1, 200).Select(i =>
                    Snapshot($"{server}_{i:D3}", server, now.AddSeconds(-i), now.AddSeconds(-i), "unhealthy")));
            }
            db.RuntimeStatusSnapshots.AddRange(
                Snapshot("observed_a", "newer", observed.ToOffset(offset), now, "unhealthy"),
                Snapshot("observed_z", "newer", observed, now, "healthy"),
                Snapshot("z_less_precise", "newer", observed.AddTicks(-10), now, "unhealthy"),
                Snapshot("z_previous_second", "newer", now.AddTicks(-10).ToOffset(offset), now, "unhealthy"),
                Snapshot("received_a", "older", now.AddSeconds(-3), received.ToOffset(offset), "healthy"),
                Snapshot("received_z", "older", now.AddSeconds(-2), received, "unhealthy"),
                Snapshot("unrelated", "unrelated", now.AddMinutes(1), now.AddMinutes(1), "unhealthy", "other"));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var observations = await ApplicationsController.BuildObservationsByEnvIdAsync(db, ["main", "empty"], now.AddSeconds(1), default);
            Assert.Equal(2, count.Materialized);
            Assert.Equal(observed, observations["main"].ObservedAt);
            Assert.Equal("healthy", observations["main"].State);
            Assert.Null(observations["empty"].ObservedAt);

            var authorization = new ControlPlaneAuthorization(db);
            var runtime = new RuntimeController { ControllerContext = Context() };
            count.Materialized = 0;
            var status = Value<RuntimeStatusResponse>(await runtime.GetRuntimeStatus("main", db, authorization, TimeProvider.System, default));
            Assert.Equal(1, count.Materialized);
            Assert.Equal("newer", status.ServerId);
            Assert.Equal(observed, status.ObservedAt);
            Assert.Equal("healthy", Assert.Single(status.Services).Health);

            count.Materialized = 0;
            var empty = Value<RuntimeStatusResponse>(await runtime.GetRuntimeStatus("empty", db, authorization, TimeProvider.System, default));
            Assert.Equal(0, count.Materialized);
            Assert.Equal("silent", empty.ServerId);
            Assert.Null(empty.ObservedAt);
            Assert.Empty(empty.Services);

            var domains = new DomainsController { ControllerContext = Context() };
            var inventory = Assert.Single(Value<IEnumerable<AppServiceInventoryResponse>>(
                await domains.GetServices("main", db, authorization, new DeploymentServiceSetService(), default)));
            Assert.Equal(1, count.Materialized);
            Assert.Equal(now.AddSeconds(-2), inventory.RuntimeObservedAt);
            Assert.Equal("unhealthy", inventory.Runtime?.Health);
            Assert.Empty(db.ChangeTracker.Entries<RuntimeStatusSnapshot>());

            RuntimeServer Server(string id, string appId, DateTimeOffset? seen) => new()
            {
                Id = id, AppId = appId, OrganizationId = "org", Provider = "fixture",
                CreatedAt = now.AddMinutes(-2), UpdatedAt = now, LastSeenAt = seen
            };
        }
    }

    private static RuntimeStatusSnapshot Snapshot(
        string id, string server, DateTimeOffset observed, DateTimeOffset received, string health, string appId = "main") => new()
    {
        Id = id, RuntimeServerId = server, OrganizationId = "org", AppId = appId, ObservedAt = observed, ReceivedAt = received,
        StatusJson = JsonSerializer.Serialize(new
        {
            observedAt = observed,
            services = new[] { new { name = "web", state = "running", health } }
        })
    };

    private static ControllerContext Context() => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim("auth_kind", "api_key"), new Claim("organization_id", "org"),
                new Claim("api_key_id", "fixture"), new Claim("scope", ApiKeyScopes.AppsRead),
                new Claim("scope", ApiKeyScopes.DeploymentsRead)
            ], "fixture"))
        }
    };

    private static T Value<T>(IResult result) => Assert.IsAssignableFrom<T>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);

    private sealed class SnapshotMaterializationCounter : IMaterializationInterceptor
    {
        public int Materialized { get; set; }

        public object InitializedInstance(MaterializationInterceptionData data, object instance)
        {
            if (instance is RuntimeStatusSnapshot) Materialized++;
            return instance;
        }
    }

    private sealed class AfterFirstDelete(Func<Task> ingest) : DbCommandInterceptor
    {
        public List<int> Deleted { get; } = [];

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("DELETE FROM runtime_status_snapshots", StringComparison.Ordinal))
            {
                Deleted.Add(result);
                if (Deleted.Count == 1) await ingest();
            }
            return result;
        }
    }
}
