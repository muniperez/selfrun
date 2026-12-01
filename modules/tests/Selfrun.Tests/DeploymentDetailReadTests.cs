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
using Xunit.Abstractions;

namespace Selfrun.Tests;

public sealed class DeploymentDetailReadTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Created = new(2026, 12, 1, 15, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapsAndContinuationApplyInSqlWhileDefaultReturnsAllDeploymentRows(bool postgres)
    {
        await WithDeployment(postgres, async (db, deployment, count) =>
        {
            db.DeploymentLogs.AddRange(Enumerable.Range(0, 5000)
                .Select(i => Log($"log-{i:D4}", i < 1005 ? Created : Created.AddSeconds(i - 1004))));
            db.DeploymentEvents.AddRange(Enumerable.Range(0, 1005).Select(i => Event($"event-{i:D4}", Created)));
            db.RuntimeLogRecords.AddRange(Enumerable.Range(0, 2010).Select(i => Runtime($"runtime-{i:D4}", Created)));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var controller = Controller();
            var auth = new ControlPlaneAuthorization(db);

            var events = Value<IReadOnlyList<DeploymentEventResponse>>(await controller.GetDeploymentEvents(
                deployment.Number, "org", db, auth, default, since: Created, limit: 9000));
            Assert.Equal(1000, events.Count);
            Assert.Equal(1000, count.Events);
            Assert.Equal("event-0999", events[^1].Id);
            var nextEvents = Value<IReadOnlyList<DeploymentEventResponse>>(await controller.GetDeploymentEvents(
                deployment.Number, "org", db, auth, default, since: events[^1].CreatedAt, afterId: events[^1].Id));
            Assert.Equal(Enumerable.Range(1000, 5).Select(i => $"event-{i:D4}"), nextEvents.Select(x => x.Id));

            var capped = Body(await controller.GetDeploymentLogs(
                deployment.Number, "org", db, auth, default, since: Created, runtimeSince: Created, limit: 9000));
            Assert.Equal(1000, count.Logs);
            Assert.Equal(2000, count.Runtime);
            Assert.Equal(3000, capped.GetArrayLength());
            Assert.Equal("runtime-0010", Id(capped[1000]));
            Assert.True(capped[1000].GetProperty("runtime").GetBoolean());
            Assert.Equal("runtime-2009", Id(capped[2999]));
            var nextLogs = Body(await controller.GetDeploymentLogs(
                deployment.Number, "org", db, auth, default, since: Created, afterId: "log-0999", limit: 5));
            Assert.Equal(Enumerable.Range(1000, 5).Select(i => $"log-{i:D4}"), nextLogs.EnumerateArray().Select(Id));
            Assert.False(nextLogs[0].GetProperty("runtime").GetBoolean());
            Assert.Equal(2000, count.Runtime); // No runtime query on deployment continuation pages.

            var fullEvents = Value<IReadOnlyList<DeploymentEventResponse>>(await controller.GetDeploymentEvents(deployment.Number, "org", db, auth, default));
            Assert.Equal(1005, fullEvents.Count);
            var full = Body(await controller.GetDeploymentLogs(deployment.Number, "org", db, auth, default));
            Assert.Equal(5500, full.GetArrayLength());
            Assert.False(full[0].TryGetProperty("runtime", out _));
            Assert.Equal("runtime-1510", Id(full[1005]));
            Assert.Equal("log-4999", Id(full[5499]));

            var drain = Body(await controller.GetDeploymentLogs(
                deployment.Number, "org", db, auth, default, includeRuntimeFlag: true));
            Assert.Equal(full.EnumerateArray().Select(Id), drain.EnumerateArray().Select(Id));
            Assert.Equal(500, drain.EnumerateArray().Count(x => x.GetProperty("runtime").GetBoolean()));
            Assert.Empty(db.ChangeTracker.Entries());

            // Compare response bytes for a settled, 5k-line deploy stream (runtime volume is fixture dependent).
            var delta = Body(await controller.GetDeploymentLogs(
                deployment.Number, "org", db, auth, default, since: Created.AddSeconds(4999 - 1004),
                runtimeSince: Created.AddMinutes(5)));
            Assert.Single(delta.EnumerateArray());
            var fullDeploy = full.EnumerateArray().Where(x => x.GetProperty("source").GetString() == "build").ToArray();
            output.WriteLine($"5,000 deployment log lines: full={JsonSerializer.SerializeToUtf8Bytes(fullDeploy).Length} B; incremental={JsonSerializer.SerializeToUtf8Bytes(delta).Length} B.");
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InclusivePollReplaysEqualTicksAndLateRuntimeRowsInsideTheWindow(bool postgres)
    {
        await WithDeployment(postgres, async (db, deployment, _) =>
        {
            var offset = postgres ? TimeSpan.Zero : TimeSpan.FromHours(-5);
            var since = Created.AddTicks(1_234_560);
            var before = since.AddTicks(postgres ? -10 : -1);
            var runtimeCursor = Created.AddMinutes(9);
            var overlap = runtimeCursor.AddMinutes(-2);
            db.DeploymentEvents.AddRange(Event("event-lower", before), Event("event-z", since));
            db.DeploymentLogs.AddRange(Log("log-lower", before), Log("log-z", since));
            db.RuntimeLogRecords.AddRange(
                Runtime("runtime-window-lower", Created.AddMinutes(-5)),
                Runtime("runtime-before-window", Created.AddMinutes(-5).AddSeconds(-1)),
                Runtime("runtime-outside-overlap", overlap.AddTicks(postgres ? -10 : -1)),
                Runtime("runtime-cursor", runtimeCursor),
                Runtime("runtime-window-upper", Created.AddMinutes(12)),
                Runtime("runtime-after-window", Created.AddMinutes(12).AddSeconds(1)),
                Runtime("runtime-other-app", runtimeCursor, "other"));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var controller = Controller();
            var auth = new ControlPlaneAuthorization(db);

            var firstLogs = await Logs();
            Assert.Equal(["log-z", "runtime-cursor", "runtime-window-upper"], firstLogs);
            var firstEvents = await Events();
            Assert.Equal(["event-z"], firstEvents);

            db.DeploymentLogs.Add(Log("log-A", since.ToOffset(offset)));
            db.DeploymentEvents.Add(Event("event-A", since.ToOffset(offset)));
            db.RuntimeLogRecords.Add(Runtime("runtime-late", overlap.ToOffset(offset)));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            Assert.Equal(["log-A", "log-z", "runtime-late", "runtime-cursor", "runtime-window-upper"], await Logs());
            Assert.Equal(["event-A", "event-z"], await Events());
            Assert.Equal(["log-A", "runtime-late"], (await Logs()).Except(firstLogs));
            Assert.Equal(["event-A"], (await Events()).Except(firstEvents));

            var full = Body(await controller.GetDeploymentLogs(deployment.Number, "org", db, auth, default));
            Assert.Contains("runtime-window-lower", full.EnumerateArray().Select(Id));
            Assert.DoesNotContain("runtime-before-window", full.EnumerateArray().Select(Id));

            async Task<string[]> Logs() => Body(await controller.GetDeploymentLogs(
                deployment.Number, "org", db, auth, default, since: since.ToOffset(offset), runtimeSince: runtimeCursor))
                .EnumerateArray().Select(Id).ToArray();

            async Task<string[]> Events() => Value<IReadOnlyList<DeploymentEventResponse>>(await controller.GetDeploymentEvents(
                deployment.Number, "org", db, auth, default, since: since.ToOffset(offset))).Select(x => x.Id).ToArray();
        });
    }

    private static async Task WithDeployment(bool postgres, Func<SelfrunDbContext, Deployment, Counts, Task> test)
    {
        if (postgres)
        {
            await ApplicationEnvironmentMigrationPostgresTests.WithPostgres(Run);
        }
        else
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await Run(new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(connection).Options);
        }

        async Task Run(DbContextOptions<SelfrunDbContext> options)
        {
            var count = new Counts();
            await using var db = new SelfrunDbContext(new DbContextOptionsBuilder<SelfrunDbContext>(options)
                .AddInterceptors(count).EnableServiceProviderCaching(false).Options);
            await db.Database.EnsureCreatedAsync();
            var deployment = new Deployment
            {
                Id = "deploy", OrganizationId = "org", AppId = "app", Status = DeploymentStatus.Succeeded,
                CreatedAt = Created, UpdatedAt = Created.AddMinutes(10), CompletedAt = Created.AddMinutes(10)
            };
            db.AddRange(new Organization { Id = "org", Name = "Org", Slug = "org" }, deployment);
            foreach (var id in new[] { "app", "other" })
            {
                db.Add(new SelfrunApp { Id = id, OrganizationId = "org", Name = id, Slug = id, CreatedAt = Created, UpdatedAt = Created });
                db.Add(new RuntimeServer
                {
                    Id = $"server-{id}", OrganizationId = "org", AppId = id, Provider = "fixture",
                    CreatedAt = Created, UpdatedAt = Created
                });
            }
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await test(db, deployment, count);
        }
    }

    private static DeploymentEvent Event(string id, DateTimeOffset time) =>
        new() { Id = id, DeploymentId = "deploy", Level = EventLevel.Info, Message = id, CreatedAt = time };

    private static DeploymentLog Log(string id, DateTimeOffset time) =>
        new() { Id = id, DeploymentId = "deploy", Source = "build", Content = new string('x', 100), CreatedAt = time };

    private static RuntimeLogRecord Runtime(string id, DateTimeOffset time, string appId = "app") =>
        new() { Id = id, OrganizationId = "org", AppId = appId, RuntimeServerId = $"server-{appId}", Source = "service:web",
            Service = "web", Cursor = id, Stream = "stdout", Content = id, ObservedAt = time, ReceivedAt = Created.AddMinutes(13) };

    private static DeploymentsController Controller() => new()
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([
                    new Claim("auth_kind", "api_key"), new Claim("organization_id", "org"),
                    new Claim("api_key_id", "fixture"), new Claim("scope", ApiKeyScopes.DeploymentsRead)
                ], "fixture"))
            }
        }
    };

    private static T Value<T>(IResult result) => Assert.IsAssignableFrom<T>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
    private static JsonElement Body(IResult result) => JsonSerializer.SerializeToElement(Value<object>(result), Json);
    private static string Id(JsonElement row) => row.GetProperty("id").GetString()!;

    private sealed class Counts : IMaterializationInterceptor
    {
        public int Events { get; private set; }
        public int Logs { get; private set; }
        public int Runtime { get; private set; }

        public object InitializedInstance(MaterializationInterceptionData data, object instance)
        {
            if (instance is DeploymentEvent) Events++;
            if (instance is DeploymentLog) Logs++;
            if (instance is RuntimeLogRecord) Runtime++;
            return instance;
        }
    }
}
