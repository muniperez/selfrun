using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Selfrun.Api.Services;
using Selfrun.Common.Auth;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Registry;
using Selfrun.Common.Services;

namespace Selfrun.Tests;

public sealed partial class ApplicationEnvironmentMigrationPostgresTests
{
    [Fact]
    public async Task ConcurrentCommittedWakeRetriesJoinOriginalOperationUnderEnvironmentLock()
    {
        // An explicitly supplied disposable database also permits Linux runs without a Docker socket.
        if (Environment.GetEnvironmentVariable("SELFRUN_TEST_POSTGRES_CONNECTION_STRING") is { Length: > 0 } connection)
            await VerifyConcurrentWakeRetries(new DbContextOptionsBuilder<SelfrunDbContext>().UseNpgsql(connection).Options);
        else
            await WithPostgres(VerifyConcurrentWakeRetries);
    }

    private static async Task VerifyConcurrentWakeRetries(DbContextOptions<SelfrunDbContext> options)
    {
        var now = DateTimeOffset.UtcNow;
        await using (var setup = new SelfrunDbContext(options))
        {
            await setup.Database.MigrateAsync();
            setup.Organizations.Add(new Organization { Id = "org", Name = "Org", Slug = "org" });
            setup.Apps.Add(new SelfrunApp { Id = "env", OrganizationId = "org", Name = "Env", Slug = "env" });
            setup.ProviderAccounts.Add(new ProviderAccount
            {
                Id = "account", OrganizationId = "org", Name = "Synthetic", ProviderType = CloudProvider.Hetzner,
                CredentialPath = "synthetic", CredentialGeneration = "test"
            });
            setup.ServerInstances.Add(new ServerInstance
            {
                Id = "registration", AppId = "env", OrganizationId = "org", ProviderAccountId = "account",
                Provider = "hetzner", ProviderServerId = "acknowledged-server", Region = "nbg1", Sku = "cx22",
                Status = "active", BootstrapStatus = "ready", HostKeyFingerprint = "SHA256:synthetic",
                HostKeyVerifiedAt = now
            });
            setup.RuntimeServers.Add(new RuntimeServer
            {
                Id = "runtime", AppId = "env", OrganizationId = "org", ProviderAccountId = "account",
                Provider = "hetzner", ProviderServerId = "acknowledged-server"
            });
            setup.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
            {
                EnvironmentId = "env", PowerState = EnvironmentPowerStates.WakeFailed,
                AddressMode = EnvironmentAddressModes.Dynamic, Revision = 7,
                LastErrorCode = "environment_restore_failed"
            });
            setup.EnvironmentSnapshots.Add(new EnvironmentSnapshot
            {
                Id = "snapshot", EnvironmentId = "env", OrganizationId = "org", ProviderAccountId = "account",
                Provider = "hetzner", ProviderImageId = "image", Region = "nbg1", Sku = "cx22",
                ServerName = "synthetic", AddressMode = EnvironmentAddressModes.Dynamic,
                Status = EnvironmentSnapshotStatuses.Current, CreatedAt = now.AddMinutes(-3),
                PlacementJson = JsonSerializer.Serialize(new
                {
                    buildTarget = new ImageBuildTargetSnapshotLineage(1, "source", "source-server", "source",
                        "source-server", "account", "hetzner", "nbg1", "cx22", "linux/amd64", now,
                        "registration", "acknowledged-server")
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            });
            setup.EnvironmentPowerOperations.AddRange(
                new EnvironmentPowerOperation
                {
                    Id = "original", EnvironmentId = "env", OrganizationId = "org", Kind = "wake",
                    Trigger = "manual_cli", Status = EnvironmentPowerOperationStatuses.Failed,
                    Step = "start_services", RestoreDispatchState = EnvironmentRestoreDispatchStates.Acknowledged,
                    RestoreProviderServerId = "acknowledged-server", AttemptCount = 1,
                    CreatedAt = now.AddMinutes(-2), UpdatedAt = now.AddMinutes(-2), CompletedAt = now.AddMinutes(-2)
                },
                new EnvironmentPowerOperation
                {
                    Id = "later-restore-only", EnvironmentId = "env", OrganizationId = "org", Kind = "wake",
                    Trigger = "manual_cli", Status = EnvironmentPowerOperationStatuses.Failed, Step = "restore_server",
                    CreatedAt = now.AddMinutes(-1), UpdatedAt = now.AddMinutes(-1)
                });
            await setup.SaveChangesAsync();
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await using var firstDb = new SelfrunDbContext(options);
        var interceptor = new WakeRetryLockInterceptor();
        await using var secondDb = new SelfrunDbContext(new DbContextOptionsBuilder<SelfrunDbContext>(options)
            .AddInterceptors(interceptor).Options);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Admit(firstDb, async () =>
        {
            admitted.SetResult();
            await release.Task.WaitAsync(ct);
        });
        await admitted.Task.WaitAsync(ct);
        var second = Admit(secondDb);
        await interceptor.Attempted.Task.WaitAsync(ct);
        Assert.False(second.IsCompleted);
        release.SetResult();
        Assert.Equal(new[] { "original", "original" }, await Task.WhenAll(first, second).WaitAsync(ct));

        await using var verify = new SelfrunDbContext(options);
        Assert.Equal(2, await verify.EnvironmentPowerOperations.CountAsync(ct));
        var queued = await verify.EnvironmentPowerOperations.SingleAsync(x =>
            x.Status == EnvironmentPowerOperationStatuses.Queued, ct);
        Assert.Equal("original", queued.Id);
        Assert.Equal(1, queued.AttemptCount);
        Assert.Null(queued.OwnershipToken);
        Assert.Null(queued.LeaseExpiresAt);
        Assert.Equal(7, (await verify.EnvironmentSleepSettings.SingleAsync(ct)).Revision);
        Assert.Single(await verify.AuditEvents.Where(x => x.Action == "environment.wake_retried").ToListAsync(ct));

        async Task<string> Admit(SelfrunDbContext db, Func<Task>? beforeCommit = null)
        {
            var preparations = new DeploymentPreparationService(db,
                new DeploymentLifecycleService(new IdGenerator(), TimeProvider.System), TimeProvider.System);
            return await preparations.LockedAsync("env", async () =>
            {
                var policy = new EnvironmentSleepPolicyService(db, new IdGenerator(), TimeProvider.System,
                    null!, null!, new ManagedDomainDnsOwnershipService(db), preparations, null!, null!,
                    Options.Create(new ManagedDomainOptions()), new NotConfiguredManagedDns());
                var actor = new ActorIdentity("api_key", null, "retry", "org", new HashSet<string>());
                var operation = await policy.RequestWakeAsync(await db.Apps.SingleAsync(ct), actor, null, ct);
                if (beforeCommit is not null)
                    await beforeCommit();
                return operation!.Id;
            }, ct);
        }
    }

    private sealed class WakeRetryLockInterceptor : DbCommandInterceptor
    {
        public TaskCompletionSource Attempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM apps", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase))
                Attempted.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }
}

file sealed class NotConfiguredManagedDns : Selfrun.Common.Providers.Dns.IManagedDnsCredentialProvider
{
    public Task<Selfrun.Common.Providers.Dns.ManagedDnsCredentialResolution?> ResolveAsync(CancellationToken ct) =>
        Task.FromResult<Selfrun.Common.Providers.Dns.ManagedDnsCredentialResolution?>(null);

    public Task<string> GetSourceAsync(CancellationToken ct) => Task.FromResult(Selfrun.Common.Contracts.ManagedDnsSources.None);
}
