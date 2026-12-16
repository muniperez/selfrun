using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers.LoadBalancing;
using Selfrun.Common.Services;
using Selfrun.Worker.Pipeline.Regional;

namespace Selfrun.Worker.Tests.Pipeline;

public sealed class RegionalTrafficTests : IAsyncLifetime
{
    private readonly WorkerSqliteTestHarness fixture = new();
    private static readonly RegionalServiceHost[] Hosts =
        [new("web", "web.apps.example.test", "/ready"), new("admin", "admin.apps.example.test", "/health")];
    private static readonly RegionalOrigin East = new("target-east", "east", "192.0.2.10");
    private static readonly RegionalOrigin West = new("target-west", "west", "192.0.2.11");
    private static CancellationToken Ct => CancellationToken.None;

    public Task InitializeAsync() => fixture.InitializeAsync();
    public Task DisposeAsync() => fixture.DisposeAsync();

    [Fact]
    public async Task Two_hosts_get_independent_ordered_pools_and_stale_ownership_cannot_republish()
    {
        var fence = await SeedAsync();
        var cloud = new Provider();
        var probe = new Probe();
        await using var db = fixture.CreateDbContext();
        await Traffic(db, cloud, probe).EnsureReadyAsync(fence, Hosts, Ct);
        Assert.Empty(cloud.Writes);
        // Admit in reverse placement order. The incumbent fallback remains serving.
        await Traffic(db, cloud, probe).VerifyAndAdmitAsync(fence, West, Hosts, Ct);
        await Traffic(db, cloud, probe).VerifyAndAdmitAsync(fence, East, Hosts, Ct);
        var rows = await db.RegionalHostnameRoutes.Where(x => x.AppId == fence.AppId).ToListAsync(Ct);
        Assert.Equal(2, rows.Select(r => r.OwnerId).Distinct().Count());
        foreach (var row in rows)
        {
            var cloudRoute = cloud.Routes[row.Hostname];
            Assert.Equal([cloudRoute.Pools["east"].Id, cloudRoute.Pools["west"].Id], cloudRoute.Balancer!.Spec.PoolIds);
            Assert.Equal(cloudRoute.Pools["west"].Id, cloudRoute.Balancer.Spec.FallbackPoolId);
        }
        Assert.Contains((Hosts[1].Hostname, Hosts[1].ReadinessPath, East.Address), probe.Calls);
        var before = cloud.Writes.Count;
        await db.Deployments.Where(x => x.Id == fence.DeploymentId).ExecuteUpdateAsync(
            s => s.SetProperty(x => x.OwnershipToken, "new-owner"), Ct);
        await Assert.ThrowsAsync<LoadBalancingException>(() => Traffic(db, cloud).VerifyAndAdmitAsync(fence, East, Hosts, Ct));
        Assert.Equal(before, cloud.Writes.Count);
        cloud.ZoneId = "different-zone";
        await Assert.ThrowsAsync<LoadBalancingException>(() =>
            Traffic(db, cloud).EnsureReadyAsync(fence with { OwnershipToken = "new-owner" }, Hosts, Ct));
        Assert.Equal(before, cloud.Writes.Count);
    }

    [Theory]
    [InlineData(LoadBalancingError.PermissionDenied)]
    [InlineData(LoadBalancingError.Conflict)]
    [InlineData(LoadBalancingError.LimitExceeded)]
    public async Task Rejected_preflight_creates_neither_routes_nor_provider_resources(LoadBalancingError error)
    {
        var fence = await SeedAsync();
        var cloud = new Provider { Rejection = error };
        await using var db = fixture.CreateDbContext();
        var failure = await Assert.ThrowsAsync<LoadBalancingException>(() => Traffic(db, cloud).EnsureReadyAsync(fence, Hosts, Ct));
        Assert.Equal(error, failure.Error);
        Assert.Empty(cloud.Writes);
        Assert.False(await db.RegionalHostnameRoutes.AnyAsync(r => r.AppId == fence.AppId, Ct));
    }

    [Fact]
    public async Task Failed_direct_tls_and_conflicting_dns_never_activate_route()
    {
        var fence = await SeedAsync();
        var cloud = new Provider();
        await using var db = fixture.CreateDbContext();
        await Traffic(db, cloud).EnsureReadyAsync(fence, Hosts, Ct);
        var probe = new Probe { FailHost = Hosts[1].Hostname };
        await Assert.ThrowsAsync<HttpRequestException>(() => Traffic(db, cloud, probe).VerifyAndAdmitAsync(fence, East, Hosts, Ct));
        Assert.Empty(cloud.Writes);
        cloud.Rejection = LoadBalancingError.Conflict;
        await Assert.ThrowsAsync<LoadBalancingException>(() =>
            Traffic(db, cloud).VerifyAndAdmitAsync(fence, East, Hosts, Ct));
        Assert.Empty(cloud.Writes);

        cloud.Rejection = null;
        cloud.Health = LoadBalancingHealth.Unhealthy;
        await Assert.ThrowsAsync<LoadBalancingException>(() => Traffic(db, cloud).VerifyAndAdmitAsync(fence, East, Hosts, Ct));
        Assert.DoesNotContain("activate", cloud.Writes);
        Assert.Null(cloud.Routes[Hosts[0].Hostname].Balancer);
    }

    [Fact]
    public async Task Intentional_drain_is_not_acknowledged_or_reenabled_when_edge_wait_fails()
    {
        var fence = await SeedAsync();
        var cloud = new Provider();
        var drain = new Drain { Unavailable = true };
        await using var db = fixture.CreateDbContext();
        var traffic = Traffic(db, cloud, drain: drain);
        await traffic.EnsureReadyAsync(fence, Hosts, Ct);
        await traffic.VerifyAndAdmitAsync(fence, East, Hosts, Ct);
        await db.EnvironmentTargets.Where(x => x.Id == East.TargetId).ExecuteUpdateAsync(
            x => x.SetProperty(t => t.Status, RegionalTargetStatuses.Draining), Ct);
        await Assert.ThrowsAsync<LoadBalancingException>(() => traffic.WithdrawAsync(fence, East.TargetId, Ct));
        Assert.DoesNotContain("disable", cloud.Writes);
        await traffic.VerifyAndAdmitAsync(fence, West, Hosts, Ct);
        await Assert.ThrowsAsync<TimeoutException>(() => traffic.WithdrawAsync(fence, East.TargetId, Ct));
        Assert.Equal(1, drain.WaitCalls);
        var writeCount = cloud.Writes.Count;
        await Assert.ThrowsAsync<LoadBalancingException>(() => traffic.VerifyAndAdmitAsync(fence, East, Hosts, Ct));
        Assert.Equal(writeCount, cloud.Writes.Count);
        drain.Unavailable = false;
        await traffic.WithdrawAsync(fence, East.TargetId, Ct);
        Assert.DoesNotContain(await traffic.GetServingAsync(fence, Ct), x => x.TargetId == East.TargetId);
    }

    [Fact]
    public async Task Failed_balancer_activation_leaves_prior_route_and_cleanup_cannot_delete_unowned_resources()
    {
        var fence = await SeedAsync();
        var cloud = new Provider { RejectActivation = true };
        await using var db = fixture.CreateDbContext();
        var traffic = Traffic(db, cloud);
        await traffic.EnsureReadyAsync(fence, Hosts, Ct);
        await Assert.ThrowsAsync<LoadBalancingException>(() => traffic.VerifyAndAdmitAsync(fence, East, Hosts, Ct));
        var row = await db.RegionalHostnameRoutes.SingleAsync(x => x.AppId == fence.AppId && x.Hostname == Hosts[1].Hostname, Ct);
        Assert.False(cloud.Routes[row.Hostname].Balancer!.Spec.Enabled);
        var before = cloud.Writes.Count;
        await Assert.ThrowsAsync<LoadBalancingException>(() => StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct));
        Assert.Equal(before, cloud.Writes.Count);
        cloud.RejectActivation = false;
        await traffic.VerifyAndAdmitAsync(fence, East, Hosts, Ct);
        await Assert.ThrowsAsync<LoadBalancingException>(() => StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct));
        Assert.DoesNotContain("delete-balancer", cloud.Writes);
    }

    [Fact]
    public async Task Staged_cleanup_retries_partial_cleanup_by_id_only()
    {
        var fence = await SeedAsync();
        var cloud = new Provider { Health = LoadBalancingHealth.Unhealthy };
        await using var db = fixture.CreateDbContext();
        var traffic = Traffic(db, cloud);
        await traffic.EnsureReadyAsync(fence, Hosts, Ct);
        await Assert.ThrowsAsync<LoadBalancingException>(() => traffic.VerifyAndAdmitAsync(fence, East, Hosts, Ct));
        var row = await db.RegionalHostnameRoutes.SingleAsync(x => x.AppId == fence.AppId && x.Hostname == Hosts[1].Hostname, Ct);
        var scope = await cloud.ResolveScopeAsync(row.Hostname, row.OwnerId, Ct);
        var resources = await cloud.FindOwnedResourcesAsync(scope, Ct);
        var pool = cloud.Routes[row.Hostname].Pools["east"];
        cloud.Routes[row.Hostname].Pools["east"] = pool with { Id = "replacement" };
        await Assert.ThrowsAsync<LoadBalancingException>(() => StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct));
        cloud.Routes[row.Hostname].Pools["east"] = pool;
        await cloud.DeletePoolAsync(scope, resources.PoolIdsByPlacement["east"], Ct);
        await (await StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct))(Ct);
        Assert.Single(cloud.Writes, x => x == "delete-monitor");
        Assert.Single(cloud.Writes, x => x == "delete-pool");
    }

    [Fact]
    public async Task Ambiguous_monitor_creation_recovers_owned_id_without_replaying_create()
    {
        var fence = await SeedAsync();
        var cloud = new Provider { LoseMonitorResponse = true };
        await using (var db = fixture.CreateDbContext())
        {
            var traffic = Traffic(db, cloud);
            await traffic.EnsureReadyAsync(fence, Hosts, Ct);
            await Assert.ThrowsAsync<LoadBalancingException>(() => traffic.VerifyAndAdmitAsync(fence, East, Hosts, Ct));
        }
        await using (var db = fixture.CreateDbContext())
        {
            await Traffic(db, cloud).VerifyAndAdmitAsync(fence, East, Hosts, Ct);
            Assert.Equal(2, cloud.Writes.Count(x => x == "monitor"));
        }
    }

    [Fact]
    public async Task SQLite_adds_routing_storage_without_rebuilding_existing_bindings()
    {
        var fence = await SeedAsync();
        await using var db = fixture.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE regional_hostname_routes", Ct);
        await SqliteDatabaseInitializer.InitializeAsync(db, Ct);
        Assert.Empty(await db.RegionalHostnameRoutes.ToListAsync(Ct));
        Assert.Equal(2, await db.Domains.CountAsync(x => x.AppId == fence.AppId, Ct));
    }

    private async Task<RegionalRolloutFence> SeedAsync()
    {
        var (_, app) = await fixture.SeedOrgAndAppAsync(Guid.NewGuid().ToString("N"));
        await using var db = fixture.CreateDbContext();
        var now = DateTimeOffset.UtcNow;
        var id = $"dep_{app.Id}";
        var fence = new RegionalRolloutFence(app.OrganizationId, app.Id, id, "owner", 1);
        db.Deployments.Add(new()
        {
            Id = id, OrganizationId = app.OrganizationId, AppId = app.Id, Status = DeploymentStatus.Verifying,
            OwnershipToken = fence.OwnershipToken, CreatedAt = now, UpdatedAt = now,
            Services = Hosts.Select(h => new DeploymentService { Id = $"{id}-{h.ServiceName}", Name = h.ServiceName,
                Image = "example/image", Public = true, Path = "/", HealthPath = h.ReadinessPath }).ToList()
        });
        db.Domains.AddRange(Hosts.Select(h => new Domain
        {
            Id = $"{app.Id}-{h.ServiceName}", AppId = app.Id, OrganizationId = app.OrganizationId, Hostname = h.Hostname,
            ServiceName = h.ServiceName, Kind = DomainBindingService.KindSelfrunSubdomain,
            Status = "pending", DnsStatus = "pending", ApplyStatus = "pending", SslStatus = "pending", CreatedAt = now, UpdatedAt = now
        }));
        db.EnvironmentPlacementConfigurations.Add(new() { AppId = app.Id, OrganizationId = app.OrganizationId, Revision = 1 });
        await db.SaveChangesAsync(Ct);
        foreach (var (origin, index) in new[] { East, West }.Select((o, index) => (o, index)))
        {
            var placementId = origin.PlacementId;
            db.EnvironmentPlacements.Add(new() { Id = placementId, AppId = app.Id, OrganizationId = app.OrganizationId,
                Name = placementId, NormalizedName = placementId.ToUpperInvariant(), Position = index, DesiredCount = 1,
                Active = true, PlanId = "plan", PlanRevision = 1, ProviderAccountId = "provider", ProviderType = "Hetzner",
                Region = placementId, Sku = "small", BuildPlatform = "linux/amd64" });
            var serverId = $"{app.Id}-{origin.TargetId}";
            db.ServerInstances.Add(new() { Id = serverId, AppId = app.Id, OrganizationId = app.OrganizationId,
                Provider = "Hetzner", ProviderServerId = serverId, IpAddress = origin.Address, Region = placementId,
                Status = "active", BootstrapStatus = "done", CreatedAt = now, UpdatedAt = now });
            db.EnvironmentTargets.Add(new() { Id = origin.TargetId, PlacementId = placementId, AppId = app.Id,
                OrganizationId = app.OrganizationId, Ordinal = 1, ServerInstanceId = serverId, Desired = true, UpdatedAt = now });
            db.DeploymentTargets.Add(new() { DeploymentId = id, TargetId = origin.TargetId, PlacementId = placementId,
                AppId = app.Id, OrganizationId = app.OrganizationId, PlacementRevision = 1, PlanRevision = 1,
                PlanId = "plan", PlacementName = placementId, PlacementPosition = index, TargetOrdinal = 1,
                DesiredCount = 1, ProviderAccountId = "provider", ProviderType = "Hetzner", Region = placementId, Sku = "small",
                BuildPlatform = "linux/amd64", Status = RegionalTargetStatuses.Verifying, UpdatedAt = now });
        }
        await db.SaveChangesAsync(Ct);
        return fence;
    }

    private static RegionalTraffic Traffic(SelfrunDbContext db, Provider provider, Probe? probe = null, Drain? drain = null) =>
        new(db, new(db, new(new IdGenerator(), TimeProvider.System), TimeProvider.System), provider, probe ?? new(),
            Options.Create(new RegionalRoutingOptions { Policy = LoadBalancingSteeringPolicy.OrderedFailover,
                OriginIngressQualified = true, Approval = new("zone", "account", true, true, true, true, true, 10, 10, 10, 100, 20, 60) }),
            Options.Create(new ManagedDomainOptions { Suffix = "apps.example.test" }), new Ingress(), drain ?? new());

    private sealed class Ingress : IRegionalOriginIngress
    {
        public Task<RegionalOriginPackage> PrepareAsync(IReadOnlyList<RegionalServiceHost> hosts, CancellationToken ct) =>
            Task.FromResult(new RegionalOriginPackage(new Dictionary<string, RegionalOriginRoute>(), []));
    }

    private sealed class Probe : IRegionalOriginProbe
    {
        public string? FailHost { get; init; }
        public List<(string Host, string Path, string Ip)> Calls { get; } = [];
        public Task VerifyAsync(string hostname, string path, IPAddress address, CancellationToken ct)
        {
            Calls.Add((hostname, path, address.ToString()));
            return hostname == FailHost ? Task.FromException(new HttpRequestException("TLS certificate mismatch")) : Task.CompletedTask;
        }
    }

    private sealed class Drain : IRegionalEdgeDrain
    {
        public bool Unavailable { get; set; }
        public int WaitCalls { get; private set; }
        public Task EnsureAvailableAsync(CancellationToken ct) => Task.CompletedTask;
        public Task WaitAsync(LoadBalancingScope scope, string targetId, CancellationToken ct)
        {
            WaitCalls++;
            return Unavailable ? Task.FromException(new TimeoutException("edge convergence not confirmed")) : Task.CompletedTask;
        }
    }

    private sealed class Provider : ILoadBalancingProvider
    {
        public LoadBalancingError? Rejection { get; set; }
        public bool RejectActivation { get; set; }
        public bool LoseMonitorResponse { get; set; }
        public string ZoneId { get; set; } = "zone";
        public LoadBalancingHealth Health { get; set; } = LoadBalancingHealth.Healthy;
        public List<string> Writes { get; } = [];
        public Dictionary<string, Route> Routes { get; } = [];
        public sealed class Route
        {
            public LoadBalancingMonitor? Monitor { get; set; }
            public Dictionary<string, LoadBalancingPool> Pools { get; } = [];
            public LoadBalancingBalancer? Balancer { get; set; }
        }
        private Route For(LoadBalancingScope scope) => Routes.TryGetValue(scope.Hostname, out var route)
            ? route : Routes[scope.Hostname] = new();
        public Task<LoadBalancingScope> ResolveScopeAsync(string hostname, Guid ownerId, CancellationToken ct) =>
            Task.FromResult(new LoadBalancingScope(ZoneId, "account", hostname, ownerId));
        public Task PreflightAsync(LoadBalancingScope scope, LoadBalancingPreflight request, CancellationToken ct)
        {
            Assert.Empty(request.KnownDnsRecordIds!);
            return Rejection is { } error ? Task.FromException(new LoadBalancingException(error, "preflight rejected")) : Task.CompletedTask;
        }
        public Task<LoadBalancingResources> FindOwnedResourcesAsync(LoadBalancingScope scope, CancellationToken ct) =>
            Task.FromResult(new LoadBalancingResources(For(scope).Monitor is { } monitor ? [monitor.Id] : [],
                For(scope).Pools.ToDictionary(x => x.Key, x => x.Value.Id), For(scope).Balancer?.Id));
        public Task<LoadBalancingMonitor> CreateMonitorAsync(LoadBalancingScope scope, LoadBalancingMonitorSpec spec, CancellationToken ct)
        {
            Writes.Add("monitor");
            var monitor = For(scope).Monitor = new($"{scope.OwnerId}-monitor", spec);
            if (LoseMonitorResponse)
            {
                LoseMonitorResponse = false;
                throw new LoadBalancingException(LoadBalancingError.AmbiguousWrite, "monitor response lost");
            }
            return Task.FromResult(monitor);
        }
        public Task<LoadBalancingMonitor> GetMonitorAsync(LoadBalancingScope scope, string monitorId, CancellationToken ct) =>
            Task.FromResult(For(scope).Monitor!);
        public Task<LoadBalancingMonitor> UpdateMonitorAsync(LoadBalancingScope scope, string monitorId, LoadBalancingMonitorSpec spec, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task DeleteMonitorAsync(LoadBalancingScope scope, string monitorId, CancellationToken ct)
        {
            Assert.Equal(monitorId, For(scope).Monitor!.Id);
            Writes.Add("delete-monitor");
            For(scope).Monitor = null;
            return Task.CompletedTask;
        }
        public Task<LoadBalancingPool> CreatePoolAsync(LoadBalancingScope scope, LoadBalancingPoolSpec spec, CancellationToken ct)
        {
            Writes.Add("pool");
            return Task.FromResult(For(scope).Pools[spec.PlacementKey] = new($"{scope.OwnerId}-{spec.PlacementKey}", spec));
        }
        public Task<LoadBalancingPool> GetPoolAsync(LoadBalancingScope scope, string poolId, CancellationToken ct) =>
            Task.FromResult(For(scope).Pools.Values.Single(p => p.Id == poolId));
        public Task<LoadBalancingPool> UpdatePoolAsync(LoadBalancingScope scope, string poolId, LoadBalancingPoolSpec spec, CancellationToken ct)
        {
            Assert.Equal(poolId, For(scope).Pools[spec.PlacementKey].Id);
            Writes.Add("update-pool");
            return Task.FromResult(For(scope).Pools[spec.PlacementKey] = new(poolId, spec));
        }
        public Task DeletePoolAsync(LoadBalancingScope scope, string poolId, CancellationToken ct)
        {
            Writes.Add("delete-pool");
            For(scope).Pools.Remove(For(scope).Pools.Single(x => x.Value.Id == poolId).Key);
            return Task.CompletedTask;
        }
        public async Task<LoadBalancingPoolHealth> GetPoolHealthAsync(LoadBalancingScope scope, string poolId, CancellationToken ct)
        {
            var pool = await GetPoolAsync(scope, poolId, ct);
            return new(poolId, pool.Spec.Endpoints.ToDictionary(x => x.Name, x => x.Enabled ? Health : LoadBalancingHealth.Disabled), Health);
        }
        public async Task SetEndpointEnabledAsync(LoadBalancingScope scope, string poolId, string endpointName, bool enabled, CancellationToken ct)
        {
            Writes.Add("disable");
            var pool = await GetPoolAsync(scope, poolId, ct);
            For(scope).Pools[pool.Spec.PlacementKey] = pool with { Spec = pool.Spec with
            { Endpoints = pool.Spec.Endpoints.Select(e => e.Name == endpointName ? e with { Enabled = enabled } : e).ToList() } };
        }
        public Task<LoadBalancingBalancer> CreateBalancerAsync(LoadBalancingScope scope, LoadBalancingBalancerSpec spec, CancellationToken ct)
        {
            Assert.False(spec.Enabled);
            Writes.Add("stage-balancer");
            return Task.FromResult(For(scope).Balancer = new($"{scope.OwnerId}-balancer", spec));
        }
        public Task<LoadBalancingBalancer> GetBalancerAsync(LoadBalancingScope scope, string balancerId, CancellationToken ct) =>
            Task.FromResult(For(scope).Balancer!);
        public Task<LoadBalancingBalancer> UpdateBalancerAsync(LoadBalancingScope scope, string balancerId, LoadBalancingBalancerSpec spec, CancellationToken ct)
        {
            Assert.Equal(For(scope).Balancer!.Id, balancerId);
            if (RejectActivation)
                throw new LoadBalancingException(LoadBalancingError.Unavailable, "could not confirm activation");
            Writes.Add("activate");
            return Task.FromResult(For(scope).Balancer = new(balancerId, spec));
        }
        public Task DeleteBalancerAsync(LoadBalancingScope scope, string balancerId, CancellationToken ct)
        {
            Assert.False(For(scope).Balancer!.Spec.Enabled);
            Assert.Equal(For(scope).Balancer!.Id, balancerId);
            Writes.Add("delete-balancer");
            For(scope).Balancer = null;
            return Task.CompletedTask;
        }
    }
}
