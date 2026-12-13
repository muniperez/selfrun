using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using Selfrun.Worker.Maintenance;

namespace Selfrun.Worker.Tests;

public sealed class RuntimeLogRetentionTests : IClassFixture<WorkerSqliteTestHarness>
{
    private readonly WorkerSqliteTestHarness _harness;

    public RuntimeLogRetentionTests(WorkerSqliteTestHarness harness)
    {
        _harness = harness;
    }

    [Fact]
    public async Task IdleAppsLoseExpiredLogsWhileBoundaryAndRecentRecordsSurvive()
    {
        var now = new DateTimeOffset(2026, 11, 2, 12, 0, 0, TimeSpan.Zero);
        var cutoff = now.AddDays(-2);
        var counter = new LogMaterializationCounter();
        DbContextOptions<SelfrunDbContext> instrumented;
        await using (var db = _harness.CreateDbContext())
        {
            instrumented = new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(db.Database.GetConnectionString())
                .AddInterceptors(counter).Options;
            foreach (var (id, app, observed) in new[]
            {
                ("expired-a", "app-a", cutoff.AddTicks(-1).ToOffset(TimeSpan.FromHours(5.5))),
                ("expired-b", "app-b", now.AddDays(-10)),
                ("boundary", "app-a", cutoff.ToOffset(TimeSpan.FromHours(-8))),
                ("recent", "app-b", cutoff.AddTicks(1).ToOffset(TimeSpan.FromHours(-8)))
            })
            {
                db.RuntimeLogRecords.Add(new RuntimeLogRecord
                {
                    Id = id, AppId = app, OrganizationId = "org", RuntimeServerId = "server",
                    Source = "service:api", Stream = "stdout", Cursor = id, Content = "log",
                    ObservedAt = observed, ReceivedAt = now
                });
            }
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"""
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < 50000)
                INSERT INTO runtime_log_records
                    (id, organization_id, app_id, runtime_server_id, source, stream, cursor, content, observed_at, received_at)
                SELECT 'bulk-' || i, 'other-org', 'quiet-app', 'other-server', 'caddy', 'stdout', i,
                    hex(zeroblob(128)), {cutoff.AddTicks(-2)}, {now} FROM n
                """);
        }
        var scopes = _harness.CreateScopeFactory(services => services.AddScoped(_ => new SelfrunDbContext(instrumented)));
        var worker = new RuntimeLogRetentionWorker(scopes, new FixedClock(now),
            NullLogger<RuntimeLogRetentionWorker>.Instance);
        await worker.PruneAsync(default);
        await worker.PruneAsync(default);
        Assert.Equal(0, counter.LogsRead);
        await using var check = _harness.CreateDbContext();
        Assert.Equal(new[] { "boundary", "recent" }, await check.RuntimeLogRecords.OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync());
        Assert.Equal(TimeSpan.FromDays(2), RuntimeIngestionLimits.LogRetention);
        Assert.Equal(TimeSpan.FromDays(2), TelemetryLimits.Retention);
    }

    private sealed class LogMaterializationCounter : IMaterializationInterceptor
    {
        public int LogsRead { get; private set; }

        public object InitializedInstance(MaterializationInterceptionData data, object entity)
        {
            if (entity is RuntimeLogRecord) LogsRead++;
            return entity;
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
