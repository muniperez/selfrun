using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;

namespace Selfrun.Tests;

public sealed partial class ApplicationEnvironmentIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SleepStatus_SelectsAtMostOneOperationAndPreservesPrecedence(bool postgres)
    {
        if (!postgres)
        {
            await VerifyAsync(_factory!, _sleepOperationReadProbe);
            return;
        }

        await ApplicationEnvironmentMigrationPostgresTests.WithPostgres(async options =>
        {
            await using var db = new SelfrunDbContext(options);
            var probe = new SleepOperationReadProbe();
            await using var factory = new ApiFactory(null, db.Database.GetConnectionString(), probe);
            await db.Database.EnsureCreatedAsync();
            await VerifyAsync(factory, probe);
        });

        async Task VerifyAsync(ApiFactory factory, SleepOperationReadProbe probe)
        {
            var now = DateTimeOffset.UtcNow;
            using var client = factory.CreateClient();
            var (orgId, appId, envId) = await SeedSleepStatusEnvironmentAsync(factory, client, now);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var terminalSleep = PowerOperation("power_a", orgId, envId, now);
            var terminalDto = new EnvironmentPowerOperationResponse(
                terminalSleep.Id, "sleep", EnvironmentPowerOperationStatuses.Completed, "finished", "idle");

            var empty = await ReadAsync(0);
            Assert.Null(empty.Operation);

            db.EnvironmentPowerOperations.Add(terminalSleep);
            await db.SaveChangesAsync();
            Assert.Equal(terminalDto, (await ReadAsync(1, "1 history row")).Operation);

            db.EnvironmentPowerOperations.AddRange(Enumerable.Range(0, 9_996).Select(i =>
                PowerOperation($"power_history_{i:D5}", orgId, envId, now.AddMinutes(-1))));
            db.EnvironmentPowerOperations.AddRange(
                PowerOperation("power_zzz", orgId, envId, now, createdAt: now.AddSeconds(-1)),
                PowerOperation("power_Z", orgId, envId, now),
                PowerOperation("power_z", orgId, envId, now));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("ANALYZE environment_power_operations");
            Assert.Equal(terminalDto with { Id = "power_z" }, (await ReadAsync(1, "10,000 history rows")).Operation);

            var wake = PowerOperation("power_old_wake", orgId, envId, now.AddHours(-1), "wake",
                EnvironmentPowerOperationStatuses.Running);
            var foreignWake = PowerOperation("power_foreign_wake", "foreign", "foreign-env", now.AddHours(1), "wake",
                EnvironmentPowerOperationStatuses.Queued);
            db.Organizations.Add(new Organization { Id = "foreign", Name = "Foreign", Slug = "foreign" });
            db.Apps.Add(new SelfrunApp { Id = "foreign-env", OrganizationId = "foreign", Name = "Foreign", Slug = "foreign" });
            db.EnvironmentPowerOperations.AddRange(wake, foreignWake);
            await db.SaveChangesAsync();

            var wakeDto = terminalDto with { Id = wake.Id, Kind = "wake" };
            foreach (var activeStatus in new[] { EnvironmentPowerOperationStatuses.Running,
                         EnvironmentPowerOperationStatuses.Cancelling, EnvironmentPowerOperationStatuses.Queued })
            {
                wake.Status = activeStatus;
                await db.SaveChangesAsync();
                Assert.Equal(wakeDto with { Status = activeStatus },
                    (await ReadAsync(1, activeStatus == EnvironmentPowerOperationStatuses.Running ? "active wake" : null)).Operation);
            }

            wake.Status = EnvironmentPowerOperationStatuses.Failed;
            var queuedSleep = PowerOperation("power_queued_sleep", orgId, envId, now.AddMinutes(1),
                status: EnvironmentPowerOperationStatuses.Queued);
            db.EnvironmentPowerOperations.Add(queuedSleep);
            var settings = await db.EnvironmentSleepSettings.SingleOrDefaultAsync(x => x.EnvironmentId == envId);
            if (settings is null)
            {
                settings = new EnvironmentSleepSettings { EnvironmentId = envId, StateChangedAt = now };
                db.EnvironmentSleepSettings.Add(settings);
            }
            settings.KeepAwakeUntil = now.AddHours(1);
            settings.LastErrorCode = "synthetic_error";
            settings.LastErrorMessage = "synthetic message";
            await db.SaveChangesAsync();

            var suppressed = await ReadAsync(1);
            Assert.Null(suppressed.Operation);
            Assert.Equal(new EnvironmentSleepErrorResponse("synthetic_error", "synthetic message"), suppressed.LastError);

            async Task<EnvironmentSleepResponse> ReadAsync(int materialized, string? explain = null)
            {
                probe.BeginRead();
                var response = await ReadSleepStatusAsync(client, appId, envId);
                var command = Assert.Single(probe.Commands);
                Assert.Equal(materialized, probe.Materialized);
                probe.EndRead();
                if (explain is not null)
                    await WriteSleepOperationPlanAsync(db, command, explain);
                return response;
            }
        }
    }

    [Fact]
    public async Task SleepStatus_SqliteOrdersMixedOffsetsWithoutRoundingTicksAcrossSeconds()
    {
        using var client = _factory!.CreateClient();
        var utcSecond = new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
        var (orgId, appId, envId) = await SeedSleepStatusEnvironmentAsync(_factory!, client, utcSecond);
        static DateTimeOffset Ahead(DateTimeOffset value) => value.ToOffset(TimeSpan.FromHours(14));
        static DateTimeOffset Behind(DateTimeOffset value) => value.ToOffset(TimeSpan.FromHours(-10));

        await using var scope = _factory!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        db.EnvironmentPowerOperations.AddRange(
            PowerOperation("power_winner", orgId, envId, Behind(utcSecond.AddTicks(1)),
                createdAt: Behind(utcSecond.AddTicks(-1))),
            PowerOperation("power_z_previous_second", orgId, envId, Ahead(utcSecond.AddTicks(-1))),
            PowerOperation("power_z_previous_tick", orgId, envId, Ahead(utcSecond)),
            PowerOperation("power_z_earlier_creation", orgId, envId, Ahead(utcSecond.AddTicks(1)),
                createdAt: Ahead(utcSecond.AddTicks(-2))));
        await db.SaveChangesAsync();
        Assert.Equal("power_winner", (await ReadSleepStatusAsync(client, appId, envId)).Operation?.Id);
    }

    private async Task<(string OrgId, string AppId, string EnvId)> SeedSleepStatusEnvironmentAsync(
        ApiFactory factory, HttpClient client, DateTimeOffset now)
    {
        var org = await SeedOrgWithCatalogAsync("org_sleep_status", now, factory);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", org.ApiKeyToken);
        using var created = await client.PostAsJsonAsync("/api/apps", new CreateApplicationRequest(
            org.OrganizationId, "Sleep status", "sleep-status",
            new CreateInitialEnvironmentRequest("production", "p0", "sqlite")));
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var app = (await created.Content.ReadFromJsonAsync<ApplicationResponse>())!;
        return (org.OrganizationId, app.Id, Assert.Single(app.Environments).Id);
    }

    private static async Task<EnvironmentSleepResponse> ReadSleepStatusAsync(HttpClient client, string appId, string envId)
    {
        var detail = await client.GetFromJsonAsync<ApplicationEnvironmentResponse>(
            $"/api/apps/{appId}/environments/{envId}");
        return Assert.IsType<EnvironmentSleepResponse>(detail!.Sleep);
    }

    private static EnvironmentPowerOperation PowerOperation(
        string id, string orgId, string envId, DateTimeOffset updatedAt, string kind = "sleep",
        string status = EnvironmentPowerOperationStatuses.Completed, DateTimeOffset? createdAt = null) =>
        new()
        {
            Id = id, OrganizationId = orgId, EnvironmentId = envId, Kind = kind, Status = status,
            Step = "finished", Trigger = "idle", CreatedAt = createdAt ?? updatedAt, UpdatedAt = updatedAt
        };

    private async Task WriteSleepOperationPlanAsync(SelfrunDbContext db, CapturedSleepQuery query, string label)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = (db.Database.IsSqlite()
                ? "EXPLAIN QUERY PLAN "
                : "EXPLAIN (ANALYZE, BUFFERS, COSTS OFF, TIMING OFF, SUMMARY OFF) ") + query.Sql;
            foreach (var (name, value) in query.Parameters)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }

            _output.WriteLine($"{db.Database.ProviderName}: {label}");
            await using var plan = await command.ExecuteReaderAsync();
            while (await plan.ReadAsync())
                _output.WriteLine(plan.GetString(db.Database.IsSqlite() ? 3 : 0));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private sealed record CapturedSleepQuery(string Sql, (string Name, object? Value)[] Parameters);

    private sealed class SleepOperationReadProbe : DbCommandInterceptor, IMaterializationInterceptor
    {
        private bool _reading;
        public List<CapturedSleepQuery> Commands { get; } = [];
        public int Materialized { get; private set; }

        public void BeginRead()
        {
            Commands.Clear();
            Materialized = 0;
            _reading = true;
        }

        public void EndRead() => _reading = false;

        public object InitializedInstance(MaterializationInterceptionData data, object entity)
        {
            if (_reading && entity is EnvironmentPowerOperation)
                Materialized++;
            return entity;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (_reading && command.CommandText.Contains("environment_power_operations", StringComparison.OrdinalIgnoreCase))
                Commands.Add(new(command.CommandText, command.Parameters.Cast<DbParameter>()
                    .Select(x => (x.ParameterName, x.Value)).ToArray()));
            return ValueTask.FromResult(result);
        }
    }
}
