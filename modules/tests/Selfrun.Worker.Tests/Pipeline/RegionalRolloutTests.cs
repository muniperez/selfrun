using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Selfrun.Common.Models;
using Selfrun.Common.Providers;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Providers.Models;
using Selfrun.Common.Services;
using Selfrun.Worker.Pipeline;
using Selfrun.Worker.Pipeline.Regional;
using Selfrun.Worker.Pipeline.Steps;

namespace Selfrun.Worker.Tests.Pipeline;

public sealed class RegionalRolloutTests(WorkerSqliteTestHarness harness) : IClassFixture<WorkerSqliteTestHarness>
{
    private const string Digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string PreviousDigest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public async Task BootstrapTwoTargetsThenAddsAnotherRegionBeforeScaleIn()
    {
        var context = await SeedAsync("regional-bootstrap", [("eu-a", "eu", true), ("eu-b", "eu", true)]);
        var traffic = new FakeTraffic();
        var runtime = new FakeRuntime(harness, traffic);
        await Executor(runtime, traffic).ExecuteAsync(context, default);

        Assert.Equal(["resolve:eu-a", "deploy:eu-a", "admit:eu-a", "resolve:eu-b", "deploy:eu-b", "admit:eu-b"], traffic.Operations);
        Assert.Equal(DeploymentStatus.Succeeded, await StatusAsync(context));

        var updated = await NextAsync(context, ["eu-a"], [("us-a", "us", true)], desiredCount: 2);
        traffic.Operations.Clear();
        traffic.FailWithdrawal = "eu-a";
        var error = await Assert.ThrowsAsync<PipelineStepException>(() => Executor(runtime, traffic).ExecuteAsync(updated, default));
        Assert.Equal("regional_withdrawal_unconfirmed", error.FailureCode);

        Assert.Equal(["resolve:us-a", "deploy:us-a", "admit:us-a", "withdraw:eu-b", "resolve:eu-b", "deploy:eu-b", "admit:eu-b",
            "withdraw:eu-a"], traffic.Operations);
        Assert.Equal(RegionalTargetStatuses.Draining, (await ReadTargetAsync(context, "eu-a")).Status);
        Assert.NotEqual(DeploymentStatus.Succeeded, await StatusAsync(updated));

        var retry = await ReclaimAsync(updated);
        traffic.Operations.Clear();
        traffic.FailWithdrawal = null;
        await Executor(runtime, traffic).ExecuteAsync(retry, default);
        Assert.Equal(["withdraw:eu-a", "retire:eu-a"], traffic.Operations);
        Assert.Equal(DeploymentStatus.Succeeded, await StatusAsync(updated));
        Assert.Equal(RegionalTargetStatuses.Retired, (await ReadTargetAsync(context, "eu-a")).Status);
        Assert.Equal(updated.DeploymentId, (await ReadTargetAsync(context, "eu-b")).ServingDeploymentId);
        Assert.Equal(updated.DeploymentId, (await ReadTargetAsync(context, "us-a")).ServingDeploymentId);
    }

    [Fact]
    public async Task AHealthyTargetForOneHostnameCannotSubstituteForAnotherService()
    {
        var context = await SeedAsync("regional-capacity", [("a", "eu", true), ("b", "eu", true)], serving: true);
        var traffic = new FakeTraffic();
        traffic.SetServing("a", true, Host(context, "api"));
        traffic.SetServing("a", false, Host(context, "web"));
        traffic.SetServing("b", true, Host(context, "web"));
        traffic.SetServing("b", false, Host(context, "api"));
        var error = await Assert.ThrowsAsync<PipelineStepException>(() =>
            Executor(new FakeRuntime(harness, traffic), traffic).ExecuteAsync(context, default));

        Assert.Equal("regional_insufficient_capacity", error.FailureCode);
        Assert.Empty(traffic.Operations);
        Assert.Equal("prior", (await ReadTargetAsync(context, "a")).ServingDeploymentId);
    }

    [Fact]
    public async Task ReadinessFailureStopsMixedRolloutAndRetryRestoresDrainedTargetFirst()
    {
        var context = await SeedAsync("regional-retry", [("a", "eu", true), ("b", "eu", true), ("c", "us", true)], serving: true);
        var traffic = new FakeTraffic { FailReadiness = "b" };
        foreach (var slot in new[] { "a", "b", "c" })
            traffic.SetServing(slot, true, Host(context, "api"), Host(context, "web"));
        var runtime = new FakeRuntime(harness, traffic);
        var error = await Assert.ThrowsAsync<PipelineStepException>(() => Executor(runtime, traffic).ExecuteAsync(context, default));

        Assert.Equal("regional_readiness_failed", error.FailureCode);
        Assert.DoesNotContain("withdraw:c", traffic.Operations);
        Assert.Equal(context.DeploymentId, (await ReadTargetAsync(context, "a")).ServingDeploymentId);
        Assert.Null((await ReadTargetAsync(context, "b")).ServingDeploymentId);
        Assert.Equal("prior", (await ReadTargetAsync(context, "c")).ServingDeploymentId);
        Assert.NotEqual(DeploymentStatus.Succeeded, await StatusAsync(context));

        var retry = await ReclaimAsync(context);
        traffic.FailReadiness = null;
        traffic.Operations.Clear();
        await Executor(runtime, traffic).ExecuteAsync(retry, default);
        Assert.Equal(["withdraw:b", "resolve:b", "deploy:b", "admit:b", "withdraw:c", "resolve:c", "deploy:c", "admit:c"], traffic.Operations);
        Assert.Equal(DeploymentStatus.Succeeded, await StatusAsync(retry));

        var rollback = await NextAsync(context, [], [], desiredCount: 3, digest: PreviousDigest);
        await Executor(runtime, traffic).ExecuteAsync(rollback, default);
        Assert.Equal(DeploymentStatus.Succeeded, await StatusAsync(rollback));
        foreach (var slot in new[] { "a", "b", "c" })
            Assert.Equal(rollback.DeploymentId, (await ReadTargetAsync(context, slot)).ServingDeploymentId);
    }

    [Fact]
    public async Task CancellationOrLostOwnershipCannotAdmitOrCommitStaleTarget()
    {
        var context = await SeedAsync("regional-fence", [("a", "eu", true), ("b", "us", true)], serving: true);
        var traffic = new FakeTraffic();
        foreach (var slot in new[] { "a", "b" })
            traffic.SetServing(slot, true, Host(context, "api"), Host(context, "web"));
        var runtime = new FakeRuntime(harness, traffic)
        {
            OnDeploy = async _ =>
            {
                await using var db = harness.CreateDbContext();
                var deployment = await db.Deployments.SingleAsync(x => x.Id == context.DeploymentId);
                deployment.CancellationRequestedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Executor(runtime, traffic).ExecuteAsync(context, default));
        Assert.DoesNotContain("admit:a", traffic.Operations);
        Assert.DoesNotContain("withdraw:b", traffic.Operations);
        Assert.Equal("prior", (await ReadTargetAsync(context, "b")).ServingDeploymentId);

        await ReclaimAsync(context);
        traffic.Operations.Clear();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Executor(runtime, traffic).ExecuteAsync(context, default));
        Assert.Empty(traffic.Operations);
    }

    [Fact]
    public async Task MissingTrafficAdapterAndMutableImageFailBeforeProvisioning()
    {
        var context = await SeedAsync("regional-gate", [("a", "eu", true)]);
        var traffic = new FakeTraffic();
        var runtime = new FakeRuntime(harness, traffic);
        var gate = await Assert.ThrowsAsync<PipelineStepException>(() => Executor(runtime, null).ExecuteAsync(context, default));
        Assert.Equal(RegionalPlacementService.DeploymentUnavailable, gate.FailureCode);
        await using (var db = harness.CreateDbContext())
        {
            var service = await db.DeploymentServices.SingleAsync(x => x.DeploymentId == context.DeploymentId && x.Name == "web");
            service.Image = "registry.example.test/fixture:latest";
            await db.SaveChangesAsync();
        }
        var image = await Assert.ThrowsAsync<PipelineStepException>(() => Executor(runtime, traffic).ExecuteAsync(context, default));
        Assert.Equal("regional_image_not_pinned", image.FailureCode);
        Assert.Empty(traffic.Operations);
        Assert.False(traffic.Preflight);
    }

    [Fact]
    public async Task ManagedPublicationNeedsWorkerPullSupportBeforeProvisioning()
    {
        var context = await SeedAsync("regional-registry-disabled", [("a", "eu", true)]);
        await using (var db = harness.CreateDbContext())
        {
            var service = await db.DeploymentServices.SingleAsync(x => x.DeploymentId == context.DeploymentId && x.Name == "web");
            db.ImagePublications.Add(new ImagePublication
            {
                Id = "fixture-publication", OrganizationId = context.OrganizationId, AppId = context.AppId, ServiceName = service.Name,
                Status = ImagePublicationStatus.Ready, Platform = "linux/amd64", ManifestDigest = Digest,
                IdempotencyKey = "fixture", Repository = "fixture/web", CandidateTag = "fixture",
                TargetVersion = "fixture", InputSha256 = new string('a', 64)
            });
            service.ImagePublicationId = "fixture-publication";
            service.ImageDigest = Digest;
            service.Image = "registry.example.test/fixture/web@" + Digest;
            await db.SaveChangesAsync();
        }
        var traffic = new FakeTraffic();
        var failure = await Assert.ThrowsAsync<PipelineStepException>(() =>
            Executor(new FakeRuntime(harness, traffic), traffic).ExecuteAsync(context, default));
        Assert.Equal("regional_image_unavailable", failure.FailureCode);
        Assert.False(traffic.Preflight);
        Assert.Empty(traffic.Operations);
    }

    [Fact]
    public async Task AmbiguousProviderCreateCannotCreateAgainButMayRecoverItsExactTaggedServer()
    {
        var context = await SeedAsync("regional-allocate", [("a", "eu", true)]);
        var fence = Fence(context, 1);
        var provider = new FakeProvider();
        var scopes = harness.CreateScopeFactory(services => services.AddSingleton<ProviderAccountClientFactory>(new AccountFactory(provider)));
        var step = new ResolveProvisionServerStep(scopes, _ => throw new InvalidOperationException("Global provider forbidden."),
            new DeploymentPipelineOptions { SshPublicKey = "ssh-ed25519 TEST", SshReadyTimeout = TimeSpan.Zero }, TimeProvider.System,
            sshProbe: (_, _, _) => Task.FromResult(true));
        await using var db = harness.CreateDbContext();
        var snapshot = await db.DeploymentTargets.AsNoTracking().SingleAsync(x => x.DeploymentId == context.DeploymentId);

        await step.CheckFreshRegionalProviderTargetAsync(fence, snapshot, default);
        await Assert.ThrowsAsync<HttpRequestException>(() => step.ResolveRegionalAsync(context, fence, snapshot, default));
        var reserved = await db.ServerInstances.AsNoTracking().SingleAsync(x => x.Id == snapshot.TargetId);
        Assert.Null(reserved.ProviderServerId);
        Assert.Equal(snapshot.ProviderAccountId, reserved.ProviderAccountId);
        var retry = await ReclaimAsync(context);
        var ambiguous = await Assert.ThrowsAsync<PipelineStepException>(() => step.ResolveRegionalAsync(retry, Fence(retry, 1), snapshot, default));
        Assert.Contains("unresolved", ambiguous.Message);
        Assert.Equal(1, provider.Creations);

        provider.Discovered = new ProviderServerInfo("server", provider.Request!.Name, "192.0.2.10", "running",
            Labels: provider.Request.Labels);
        await Assert.ThrowsAsync<PipelineStepException>(() => step.CheckFreshRegionalProviderTargetAsync(Fence(retry, 1), snapshot, default));
        await Assert.ThrowsAsync<PipelineStepException>(() => step.ResolveRegionalAsync(retry, Fence(retry, 1), snapshot, default, freshOnly: true));
        Assert.Null((await db.ServerInstances.AsNoTracking().SingleAsync(x => x.Id == snapshot.TargetId)).ProviderServerId);
        Assert.Equal(1, provider.Creations);
        await step.ResolveRegionalAsync(retry, Fence(retry, 1), snapshot, default);
        Assert.Equal("server", (await db.ServerInstances.AsNoTracking().SingleAsync(x => x.Id == snapshot.TargetId)).ProviderServerId);
        db.RuntimeServers.Add(new RuntimeServer { Id = "runtime-" + snapshot.TargetId, AppId = fence.AppId,
            OrganizationId = fence.OrganizationId, Provider = "hetzner", ProviderAccountId = snapshot.ProviderAccountId,
            ProviderServerId = "server" });
        db.RuntimeTokens.Add(new RuntimeToken { Id = "runtime-token", RuntimeServerId = "runtime-" + snapshot.TargetId,
            TokenPrefix = "fixture-prefix", TokenHash = "fixture-hash" });
        await db.SaveChangesAsync();
        await step.ResolveRegionalAsync(retry, Fence(retry, 1), snapshot, default);
        Assert.Equal(1, provider.Creations);

        var target = await db.EnvironmentTargets.SingleAsync(x => x.Id == snapshot.TargetId);
        target.Desired = false;
        target.Status = RegionalTargetStatuses.Draining;
        await db.SaveChangesAsync();
        await step.RetireRegionalAsync(Fence(retry, 1), target.Id, default);
        Assert.Equal("server", provider.DeletedServer);
        Assert.Equal(ServerInstance.RetiredStatus,
            (await db.ServerInstances.AsNoTracking().SingleAsync(x => x.Id == target.Id)).Status);
        Assert.NotNull((await db.RuntimeTokens.AsNoTracking().SingleAsync()).RevokedAt);
    }

    private RegionalRolloutExecutor Executor(FakeRuntime runtime, FakeTraffic? traffic)
    {
        var scopes = harness.CreateScopeFactory();
        return new RegionalRolloutExecutor(scopes, runtime,
            new DnsSetupStep(scopes, new ForbiddenDns(), new DeploymentPipelineOptions(), TimeProvider.System), TimeProvider.System, traffic);
    }

    private async Task<PipelineStepContext> SeedAsync(string name, (string Slot, string Region, bool Desired)[] targets, bool serving = false)
    {
        var (org, app) = await harness.SeedOrgAndAppAsync(name);
        var context = new PipelineStepContext { AppId = app.Id, OrganizationId = org.Id, DeploymentId = name, OwnershipToken = name + "-owner" };
        await using var db = harness.CreateDbContext();
        db.EnvironmentPlacementConfigurations.Add(new() { AppId = app.Id, OrganizationId = org.Id, Revision = 1 });
        db.ProviderAccounts.Add(new() { Id = Account(context), OrganizationId = org.Id, Name = "Synthetic",
            CredentialPath = "fixture", CredentialGeneration = "synthetic", ProviderType = CloudProvider.Hetzner, Enabled = true });
        foreach (var region in new[] { "eu", "us" })
        {
            db.ProviderPlans.Add(new() { Id = Plan(context, region), OrganizationId = org.Id, ProviderAccountId = Account(context),
                Name = region, NormalizedName = region.ToUpperInvariant(), Sku = "fixture", Region = region, Enabled = true });
            db.EnvironmentPlacements.Add(new() { Id = Placement(context, region), AppId = app.Id, OrganizationId = org.Id,
                Name = region, NormalizedName = region.ToUpperInvariant(), Position = region == "eu" ? 0 : 1, DesiredCount = 2,
                Active = true, PlanId = Plan(context, region), PlanRevision = 1, ProviderAccountId = Account(context),
                ProviderType = "Hetzner", Sku = "fixture", Region = region, BuildPlatform = "linux/amd64" });
        }
        foreach (var service in new[] { "api", "web" })
            db.Domains.Add(new() { Id = $"{name}-{service}", AppId = app.Id, OrganizationId = org.Id, Hostname = Host(context, service),
                ServiceName = service, Status = "active", Kind = DomainBindingService.KindSelfrunSubdomain,
                DnsStatus = "pending", ApplyStatus = "pending", SslStatus = "pending" });
        AddRelease(db, context, 1, targets, targets.Length, newServers: targets.Select(x => x.Slot).ToHashSet(), serving);
        await db.SaveChangesAsync();
        return context;
    }

    private async Task<PipelineStepContext> NextAsync(PipelineStepContext previous, string[] remove,
        (string Slot, string Region, bool Desired)[] add, int desiredCount, string digest = Digest)
    {
        await using var db = harness.CreateDbContext();
        var config = await db.EnvironmentPlacementConfigurations.SingleAsync(x => x.AppId == previous.AppId);
        config.Revision++;
        var targets = await db.EnvironmentTargets.Where(x => x.AppId == previous.AppId).OrderBy(x => x.Ordinal).ToArrayAsync();
        foreach (var target in targets.Where(x => remove.Contains(Slot(x.Id)))) target.Desired = false;
        var current = new PipelineStepContext { AppId = previous.AppId, OrganizationId = previous.OrganizationId,
            DeploymentId = $"{previous.DeploymentId}-{config.Revision}", OwnershipToken = $"owner-{config.Revision}" };
        AddRelease(db, current, config.Revision, targets.Select(x => (Slot(x.Id), x.PlacementId.Split('/')[1], x.Desired))
            .Concat(add).ToArray(), desiredCount, newServers: add.Select(x => x.Slot).ToHashSet(), serving: false, digest);
        await db.SaveChangesAsync();
        return current;
    }

    private static void AddRelease(Selfrun.Common.Data.SelfrunDbContext db, PipelineStepContext context, long revision,
        (string Slot, string Region, bool Desired)[] slots, int desiredCount, HashSet<string> newServers, bool serving, string digest = Digest)
    {
        var now = DateTimeOffset.UtcNow;
        db.Deployments.Add(new() { Id = context.DeploymentId, AppId = context.AppId, OrganizationId = context.OrganizationId,
            OwnershipToken = context.OwnershipToken, Status = DeploymentStatus.Provisioning, Database = DatabaseMode.None,
            CreatedAt = now, UpdatedAt = now });
        foreach (var service in new[] { "api", "web" })
            db.DeploymentServices.Add(new() { Id = $"{context.DeploymentId}-{service}", DeploymentId = context.DeploymentId,
                Name = service, Public = true, Image = $"registry.example.test/{service}@{digest}", Port = 8080, Path = "/", HealthPath = "/ready" });
        for (var i = 0; i < slots.Length; i++)
        {
            var (slot, region, desired) = slots[i];
            var targetId = Target(context, slot);
            if (newServers.Contains(slot))
                db.EnvironmentTargets.Add(new() { Id = targetId, AppId = context.AppId, OrganizationId = context.OrganizationId,
                    PlacementId = Placement(context, region), Desired = desired, Ordinal = i + 1,
                    Status = serving ? RegionalTargetStatuses.Ready : RegionalTargetStatuses.Pending,
                    ServingDeploymentId = serving ? "prior" : null, ServerInstanceId = serving ? targetId : null, UpdatedAt = now });
            if (desired)
                db.DeploymentTargets.Add(new() { DeploymentId = context.DeploymentId, TargetId = targetId,
                    AppId = context.AppId, OrganizationId = context.OrganizationId, PlacementId = Placement(context, region),
                    PlacementName = region, PlacementRevision = revision, PlacementPosition = region == "eu" ? 0 : 1,
                    TargetOrdinal = i + 1, DesiredCount = desiredCount, PlanId = Plan(context, region), PlanRevision = 1,
                    ProviderAccountId = Account(context), ProviderType = "Hetzner", Region = region, Sku = "fixture",
                    BuildPlatform = "linux/amd64", UpdatedAt = now });
        }
    }

    private async Task<PipelineStepContext> ReclaimAsync(PipelineStepContext previous)
    {
        await using var db = harness.CreateDbContext();
        var deployment = await db.Deployments.SingleAsync(x => x.Id == previous.DeploymentId);
        deployment.OwnershipToken = Guid.NewGuid().ToString("N");
        deployment.CancellationRequestedAt = null;
        deployment.Status = DeploymentStatus.Provisioning;
        await db.SaveChangesAsync();
        return new PipelineStepContext { AppId = previous.AppId, OrganizationId = previous.OrganizationId,
            DeploymentId = previous.DeploymentId, OwnershipToken = deployment.OwnershipToken };
    }

    private async Task<EnvironmentTarget> ReadTargetAsync(PipelineStepContext context, string slot)
    {
        await using var db = harness.CreateDbContext();
        return await db.EnvironmentTargets.SingleAsync(x => x.Id == Target(context, slot));
    }

    private async Task<DeploymentStatus> StatusAsync(PipelineStepContext context)
    {
        await using var db = harness.CreateDbContext();
        return await db.Deployments.Where(x => x.Id == context.DeploymentId).Select(x => x.Status).SingleAsync();
    }

    private static string Account(PipelineStepContext context) => context.AppId + "-account";
    private static string Plan(PipelineStepContext context, string region) => context.AppId + "-plan-" + region;
    private static string Placement(PipelineStepContext context, string region) => context.AppId + "/" + region;
    private static string Target(PipelineStepContext context, string slot) => context.AppId + "/" + slot;
    private static string Slot(string targetId) => targetId.Split('/')[1];
    private static string Host(PipelineStepContext context, string service) => $"{service}.{context.AppId.Replace('_', '-')}.example.test";
    private static RegionalRolloutFence Fence(PipelineStepContext c, long revision) => new(c.OrganizationId, c.AppId, c.DeploymentId, c.OwnershipToken, revision);

    private sealed class FakeTraffic : IRegionalTraffic
    {
        private readonly Dictionary<(string Slot, string Host), bool> _serving = new();
        public List<string> Operations { get; } = [];
        public string? FailReadiness { get; set; }
        public string? FailWithdrawal { get; set; }
        public bool Preflight { get; private set; }
        public void SetServing(string slot, bool healthy, params string[] hosts)
        {
            foreach (var host in hosts) _serving[(slot, host)] = healthy;
        }
        public Task<bool> EnsureReadyAsync(RegionalRolloutFence fence, IReadOnlyList<RegionalServiceHost> hosts, CancellationToken ct,
            Func<IReadOnlyList<DeploymentTarget>, CancellationToken, Task>? checkFreshProviderTargets = null)
        {
            Preflight = true;
            Assert.All(hosts, host => Assert.Equal("/ready", host.ReadinessPath));
            return Task.FromResult(false);
        }
        public Task<IReadOnlyList<RegionalServingOrigin>> GetServingAsync(RegionalRolloutFence fence, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RegionalServingOrigin>>(_serving.Select(x =>
                new RegionalServingOrigin(fence.AppId + "/" + x.Key.Slot, x.Key.Host, x.Value)).ToArray());
        public Task WithdrawAsync(RegionalRolloutFence fence, string targetId, CancellationToken ct)
        {
            var slot = Slot(targetId);
            Operations.Add("withdraw:" + slot);
            if (slot == FailWithdrawal)
                throw new PipelineStepException("regional_withdrawal_unconfirmed", "Synthetic withdrawal not confirmed.");
            foreach (var key in _serving.Keys.Where(x => x.Slot == slot).ToArray()) _serving.Remove(key);
            return Task.CompletedTask;
        }
        public Task VerifyAndAdmitAsync(RegionalRolloutFence fence, RegionalOrigin origin, IReadOnlyList<RegionalServiceHost> hosts, CancellationToken ct)
        {
            var slot = Slot(origin.TargetId);
            if (slot == FailReadiness) throw new PipelineStepException("regional_readiness_failed", "Synthetic probe failure.");
            Assert.Equal("192.0.2.10", origin.Address);
            Operations.Add("admit:" + slot);
            SetServing(slot, true, hosts.Select(x => x.Hostname).ToArray());
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRuntime(WorkerSqliteTestHarness harness, FakeTraffic traffic) : IRegionalTargetRuntime
    {
        public Func<PipelineStepContext, Task>? OnDeploy { get; init; }
        public Task CheckFreshProviderTargetAsync(RegionalRolloutFence fence, DeploymentTarget target, CancellationToken ct) =>
            throw new InvalidOperationException("This test does not opt into the fresh staging exception.");
        public async Task ResolveAsync(PipelineStepContext context, RegionalRolloutFence fence, DeploymentTarget target, bool freshOnly, CancellationToken ct)
        {
            Assert.False(freshOnly);
            Assert.True(traffic.Preflight);
            traffic.Operations.Add("resolve:" + Slot(target.TargetId));
            context.ServerInstanceId = target.TargetId;
            context.ServerIp = "192.0.2.10";
            await using var db = harness.CreateDbContext();
            var environmentTarget = await db.EnvironmentTargets.SingleAsync(x => x.Id == target.TargetId, ct);
            environmentTarget.ServerInstanceId = target.TargetId;
            await db.SaveChangesAsync(ct);
        }
        public async Task DeployAsync(PipelineStepContext context, CancellationToken ct)
        {
            traffic.Operations.Add("deploy:" + Slot(context.ServerInstanceId));
            if (OnDeploy is not null) await OnDeploy(context);
        }
        public async Task RetireAsync(RegionalRolloutFence fence, string targetId, CancellationToken ct)
        {
            traffic.Operations.Add("retire:" + Slot(targetId));
            await using var db = harness.CreateDbContext();
            var target = await db.EnvironmentTargets.SingleAsync(x => x.Id == targetId, ct);
            Assert.Equal(RegionalTargetStatuses.Draining, target.Status);
            Assert.Null(target.ServingDeploymentId);
            target.Status = RegionalTargetStatuses.Retired;
            await db.SaveChangesAsync(ct);
        }
    }

    private sealed class ForbiddenDns : ICloudflareDnsClient
    {
        public Task DeleteDnsRecordsAsync(string hostname, CancellationToken ct) => throw new InvalidOperationException("Legacy DNS is forbidden.");
        public Task UpsertDnsRecordAsync(string hostname, string ip, CancellationToken ct) => throw new InvalidOperationException("Legacy DNS is forbidden.");
        public Task WaitForPropagationAsync(string hostname, string ip, TimeSpan timeout, CancellationToken ct) => throw new InvalidOperationException("Legacy DNS is forbidden.");
    }

    private sealed class AccountFactory(IVpsProviderClient provider) : ProviderAccountClientFactory(null!, null!, null!, null!, null!, null!, null!)
    {
        public override Task<IVpsProviderClient> CreateAsync(string organizationId, string providerAccountId, CancellationToken ct,
            bool allowDisabled = true) => Task.FromResult(provider);
    }

    private sealed class FakeProvider : IVpsProviderClient
    {
        public CloudProvider Provider => CloudProvider.Hetzner;
        public ProviderServerInfo? Discovered { get; set; }
        public CreateServerRequest? Request { get; private set; }
        public int Creations { get; private set; }
        public string? DeletedServer { get; private set; }
        public Task<ProviderServerInfo?> FindServerAsync(string serverName, CancellationToken ct) => Task.FromResult(Discovered);
        public Task<ProviderServerInfo> CreateServerAsync(CreateServerRequest request, CancellationToken ct)
        {
            Request = request;
            Creations++;
            throw new HttpRequestException("Synthetic response lost.");
        }
        public Task<ProviderServerStatus> GetServerStatusAsync(string serverId, CancellationToken ct) =>
            Task.FromResult(DeletedServer == serverId
                ? new ProviderServerStatus(serverId, "not_found", RawStatus: "404")
                : new ProviderServerStatus(serverId, "running", "192.0.2.10", IsRunning: true));
        public Task DeleteServerAsync(string serverId, CancellationToken ct)
        {
            DeletedServer = serverId;
            return Task.CompletedTask;
        }
    }
}
