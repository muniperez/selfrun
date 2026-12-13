using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Worker.Power;

namespace Selfrun.Worker.Tests.Power;

public sealed partial class EnvironmentPowerProcessorTests
{
    private const string ReplacementOperationId = "power_0-new";
    private const string PreviousSnapshotId = "power_z-old";

    [Fact]
    public async Task PostgresSecondSleepPromotesLexicallyEarlierSnapshotBeforePurging()
    {
        await WithSnapshotPostgres(async options =>
        {
            var failures = new PromotionCommandFailures();
            await using var fixture = await CreateFixture(false, true,
                postgresOptions: new DbContextOptionsBuilder<SelfrunDbContext>(options)
                    .AddInterceptors(failures).Options,
                operationId: ReplacementOperationId, priorSnapshotId: PreviousSnapshotId);
            fixture.Provider.BeforeSnapshotDeleted = async () =>
            {
                await using var observer = new SelfrunDbContext(options);
                Assert.Equal(ReplacementOperationId, (await observer.EnvironmentSnapshots.SingleAsync(
                    x => x.Status == EnvironmentSnapshotStatuses.Current)).Id);
            };

            Assert.True(await fixture.Processor.ProcessNextAsync(default));
            Assert.True(failures.Errors.Count == 0,
                "PostgreSQL command failures: " + string.Join(", ", failures.Errors));
            await AssertReplacementCompleted(fixture);
            Assert.Single(fixture.Events, x => x == "create_snapshot");
        });
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("cancellation")]
    [InlineData("expired-lease")]
    public async Task PostgresFailedPromotionRollsBackDemotionAndResumesPendingSnapshot(string failureMode)
    {
        await WithSnapshotPostgres(async options =>
        {
            using var cancellation = new CancellationTokenSource();
            var clock = new PromotionClock();
            var failure = new FailPromotionSave(options, failureMode, cancellation, clock);
            await using var fixture = await CreateFixture(false, true,
                postgresOptions: new DbContextOptionsBuilder<SelfrunDbContext>(options)
                    .AddInterceptors(failure).Options,
                operationId: ReplacementOperationId, priorSnapshotId: PreviousSnapshotId, clock: clock);
            await SeedPendingReplacement(fixture);
            failure.Armed = true;

            if (failureMode == "cancellation")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    fixture.Processor.ProcessNextAsync(cancellation.Token));
            else
                Assert.True(await fixture.Processor.ProcessNextAsync(default));

            Assert.True(failure.ObservedUncommittedDemotion);
            await AssertPreviousPreserved(fixture);
            fixture.Db.ChangeTracker.Clear();
            var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
            Assert.Equal("purge_snapshot", operation.Step);
            if (failureMode == "cancellation")
            {
                operation.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
                await fixture.Db.SaveChangesAsync();
            }
            else if (failureMode == "failure")
            {
                Assert.Equal(EnvironmentPowerOperationStatuses.Queued, operation.Status);
                Assert.NotNull(operation.NextAttemptAt);
                clock.Offset += EnvironmentPowerProcessor.RetryDelay(operation.AttemptCount);
            }

            Assert.True(await fixture.Processor.ProcessNextAsync(default));
            await AssertReplacementCompleted(fixture);
            Assert.DoesNotContain("create_snapshot", fixture.Events);
            Assert.Equal(2, await fixture.Db.EnvironmentSnapshots.CountAsync());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PostgresSnapshotPromotionRejectsLostOwnershipOrMaintenanceAuthority(bool maintenance)
    {
        await WithSnapshotPostgres(async options =>
        {
            var fence = new FencePromotionTransaction(options, maintenance);
            await using var fixture = await CreateFixture(false, true,
                postgresOptions: new DbContextOptionsBuilder<SelfrunDbContext>(options)
                    .AddInterceptors(fence).Options,
                operationId: ReplacementOperationId, priorSnapshotId: PreviousSnapshotId);
            await SeedPendingReplacement(fixture);
            fence.Armed = true;

            Assert.True(await fixture.Processor.ProcessNextAsync(default));

            Assert.True(fence.Fenced);
            await AssertPreviousPreserved(fixture);
            Assert.DoesNotContain("create_snapshot", fixture.Events);
        });
    }

    private static async Task SeedPendingReplacement(Fixture fixture)
    {
        var previous = await fixture.Db.EnvironmentSnapshots.SingleAsync();
        var operation = await fixture.Db.EnvironmentPowerOperations.SingleAsync();
        operation.Step = "purge_snapshot";
        fixture.Provider.ServerRunning = false;
        fixture.Db.EnvironmentSnapshots.Add(new EnvironmentSnapshot
        {
            Id = operation.Id, EnvironmentId = operation.EnvironmentId, OrganizationId = operation.OrganizationId,
            Provider = previous.Provider, ProviderAccountId = previous.ProviderAccountId,
            ProviderImageId = fixture.Provider.NewSnapshotId, Region = previous.Region, Sku = previous.Sku,
            ServerName = previous.ServerName, AddressMode = previous.AddressMode,
            Status = EnvironmentSnapshotStatuses.Pending, CreatedAt = DateTimeOffset.UtcNow
        });
        fixture.Provider.AddSnapshot(fixture.Provider.NewSnapshotId, operation.Id,
            operation.OrganizationId, operation.EnvironmentId, DateTimeOffset.UtcNow);
        await fixture.Db.SaveChangesAsync();
    }

    private static async Task AssertPreviousPreserved(Fixture fixture)
    {
        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(PreviousSnapshotId, (await fixture.Db.EnvironmentSnapshots.SingleAsync(
            x => x.Status == EnvironmentSnapshotStatuses.Current)).Id);
        Assert.Equal(EnvironmentSnapshotStatuses.Pending,
            (await fixture.Db.EnvironmentSnapshots.SingleAsync(x => x.Id == ReplacementOperationId)).Status);
        Assert.True(fixture.Provider.ServerExists);
        Assert.False(fixture.Provider.ServerRunning);
        Assert.DoesNotContain("delete_snapshot:old-image", fixture.Events);
        Assert.NotNull(await fixture.Provider.GetSnapshotAsync("old-image", default));
        Assert.NotNull(await fixture.Provider.GetSnapshotAsync(fixture.Provider.NewSnapshotId, default));
    }

    private static async Task AssertReplacementCompleted(Fixture fixture)
    {
        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(EnvironmentPowerOperationStatuses.Completed,
            (await fixture.Db.EnvironmentPowerOperations.SingleAsync()).Status);
        Assert.Equal(EnvironmentPowerStates.Asleep,
            (await fixture.Db.EnvironmentSleepSettings.SingleAsync()).PowerState);
        Assert.Equal(ReplacementOperationId, (await fixture.Db.EnvironmentSnapshots.SingleAsync(
            x => x.Status == EnvironmentSnapshotStatuses.Current)).Id);
        Assert.Equal(EnvironmentSnapshotStatuses.Deleted,
            (await fixture.Db.EnvironmentSnapshots.SingleAsync(x => x.Id == PreviousSnapshotId)).Status);
        Assert.Single(fixture.Events, x => x == "delete_snapshot:old-image");
        Assert.False(fixture.Provider.ServerExists);
        Assert.NotNull(await fixture.Provider.GetSnapshotAsync(fixture.Provider.NewSnapshotId, default));
    }

    private sealed class PromotionCommandFailures : DbCommandInterceptor
    {
        public List<string> Errors { get; } = [];

        public override Task CommandFailedAsync(
            DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            Errors.Add(eventData.Exception is PostgresException pg
                ? $"{pg.SqlState} {pg.ConstraintName}" : eventData.Exception.GetType().Name);
            return Task.CompletedTask;
        }
    }

    private sealed class FailPromotionSave(
        DbContextOptions<SelfrunDbContext> observerOptions,
        string failureMode, CancellationTokenSource cancellation, PromotionClock clock) : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public bool ObservedUncommittedDemotion { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var db = (SelfrunDbContext)eventData.Context!;
            if (!Armed || !db.ChangeTracker.Entries<EnvironmentSnapshot>().Any(x =>
                x.Entity.Id == ReplacementOperationId && x.Entity.Status == EnvironmentSnapshotStatuses.Current))
                return result;
            Armed = false;
            // A second connection must still see the old current while this transaction has demoted it.
            await using var observer = new SelfrunDbContext(observerOptions);
            Assert.Equal(PreviousSnapshotId, (await observer.EnvironmentSnapshots.SingleAsync(
                x => x.Status == EnvironmentSnapshotStatuses.Current, cancellationToken)).Id);
            Assert.Equal(0, await db.EnvironmentSnapshots.AsNoTracking().CountAsync(
                x => x.Status == EnvironmentSnapshotStatuses.Current, cancellationToken));
            ObservedUncommittedDemotion = true;
            if (failureMode == "cancellation")
            {
                cancellation.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            throw new InvalidOperationException("Synthetic failure after demotion, before promotion.");
        }

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            var db = (SelfrunDbContext)eventData.Context!;
            if (failureMode != "expired-lease" || !Armed ||
                !db.ChangeTracker.Entries<EnvironmentSnapshot>().Any(x =>
                    x.Entity.Id == PreviousSnapshotId && x.Entity.Status == EnvironmentSnapshotStatuses.Superseded))
                return result;
            Armed = false;
            await using var observer = new SelfrunDbContext(observerOptions);
            Assert.Equal(PreviousSnapshotId, (await observer.EnvironmentSnapshots.SingleAsync(
                x => x.Status == EnvironmentSnapshotStatuses.Current, cancellationToken)).Id);
            Assert.Equal(0, await db.EnvironmentSnapshots.AsNoTracking().CountAsync(
                x => x.Status == EnvironmentSnapshotStatuses.Current, cancellationToken));
            ObservedUncommittedDemotion = true;
            clock.Offset = TimeSpan.FromMinutes(3);
            return result;
        }
    }

    private sealed class PromotionClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
    }

    private sealed class FencePromotionTransaction(
        DbContextOptions<SelfrunDbContext> observerOptions, bool maintenance) : DbTransactionInterceptor
    {
        public bool Armed { get; set; }
        public bool Fenced { get; private set; }

        public override async ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection, TransactionEndEventData eventData, DbTransaction result,
            CancellationToken cancellationToken = default)
        {
            if (!Armed)
                return result;
            await using var other = new SelfrunDbContext(observerOptions);
            if (!await other.EnvironmentPowerOperations.AnyAsync(x =>
                x.Id == ReplacementOperationId && x.Step == "purge_snapshot" &&
                x.Status == EnvironmentPowerOperationStatuses.Running, cancellationToken))
                return result;
            Armed = false;
            if (maintenance)
                await other.MaintenanceAuthorities.ExecuteUpdateAsync(
                    setters => setters.SetProperty(x => x.Epoch, x => x.Epoch + 1), cancellationToken);
            else
                await other.EnvironmentPowerOperations.Where(x => x.Id == ReplacementOperationId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.OwnershipToken, "different-worker"),
                        cancellationToken);
            Fenced = true;
            return result;
        }
    }

    private static async Task WithSnapshotPostgres(Func<DbContextOptions<SelfrunDbContext>, Task> test)
    {
        var supplied = Environment.GetEnvironmentVariable("SELFRUN_TEST_POSTGRES_CONNECTION_STRING");
        var name = "selfrun-snapshot-" + Guid.NewGuid().ToString("N");
        var database = "snapshot_" + Guid.NewGuid().ToString("N");
        var connectionString = supplied;
        try
        {
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                await SnapshotDocker("run", "--rm", "-d", "--name", name,
                    "-e", "POSTGRES_PASSWORD=" + name, "-p", "127.0.0.1::5432", "postgres:16-alpine");
                var port = (await SnapshotDocker("port", name, "5432/tcp")).Trim().Split(':')[^1];
                connectionString = $"Host=127.0.0.1;Port={port};Database=postgres;Username=postgres;Password={name}";
            }
            await using var admin = new NpgsqlConnection(connectionString);
            for (var attempt = 0; ; attempt++)
            {
                try { await admin.OpenAsync(); break; }
                catch (NpgsqlException) when (attempt < 59) { await Task.Delay(250); }
            }
            await using (var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin))
                await create.ExecuteNonQueryAsync();
            try
            {
                var builder = new NpgsqlConnectionStringBuilder(connectionString) { Database = database, Pooling = false };
                var options = new DbContextOptionsBuilder<SelfrunDbContext>().UseNpgsql(builder.ConnectionString).Options;
                await using (var schema = new SelfrunDbContext(options))
                    await schema.Database.MigrateAsync();
                await test(options);
            }
            finally
            {
                await using var drop = new NpgsqlCommand($"DROP DATABASE {database} WITH (FORCE)", admin);
                await drop.ExecuteNonQueryAsync();
            }
        }
        finally
        {
            if (string.IsNullOrWhiteSpace(supplied))
                await SnapshotDocker("rm", "-f", name);
        }
    }

    private static async Task<string> SnapshotDocker(params string[] args)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in args)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { process.Kill(entireProcessTree: true); throw; }
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Disposable PostgreSQL command failed: " + await stderr);
        return await stdout;
    }
}
