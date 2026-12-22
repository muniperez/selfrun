using System.Net;
using System.Text.Json;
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
    public async Task Newly_created_pool_retries_transient_not_found_before_publication()
    {
        var fence = await SeedAsync(fresh: true);
        var cloud = new Provider { HealthNotFoundReads = 1 };
        await using var db = fixture.CreateDbContext();
        var traffic = Traffic(db, cloud);
        await traffic.EnsureReadyAsync(fence, Hosts, Ct);
        await RegisterOriginAsync(db, fence, East);

        await traffic.VerifyAndAdmitAsync(fence, East, Hosts, Ct);

        Assert.Equal(0, cloud.HealthNotFoundReads);
        Assert.True(cloud.HealthReturnedHealthy);
        Assert.All(cloud.Routes.Values, route => Assert.True(route.Balancer?.Spec.Enabled));
    }

    [Fact]
    public async Task Cloudflare_default_check_regions_do_not_look_like_pool_drift()
    {
        var fence = await SeedAsync();
        var cloud = new Provider { DefaultsCheckRegionsToWnam = true };
        await using var db = fixture.CreateDbContext();
        var traffic = Traffic(db, cloud);
        await traffic.EnsureReadyAsync(fence, Hosts, Ct);
        await traffic.VerifyAndAdmitAsync(fence, East, Hosts, Ct);

        var row = await db.RegionalHostnameRoutes.SingleAsync(
            x => x.AppId == fence.AppId && x.Hostname == Hosts[0].Hostname, Ct);
        var state = JsonSerializer.Deserialize<RegionalRouteState>(row.StateJson)!;
        Assert.Null(state.CheckRegions);
        Assert.Equal(["WNAM"], cloud.Routes[row.Hostname].Pools["east"].Spec.CheckRegions);
        var writesBeforeReconciliation = cloud.Writes.Count;

        await traffic.VerifyAndAdmitAsync(fence, East, Hosts, Ct);

        Assert.Equal(writesBeforeReconciliation, cloud.Writes.Count);
    }

    [Theory]
    [InlineData(LoadBalancingError.Conflict)]
    [InlineData(LoadBalancingError.PermissionDenied)]
    [InlineData(LoadBalancingError.LimitExceeded)]
    public async Task Launch_retains_live_cloudflare_preflight(LoadBalancingError error)
    {
        var fence = await SeedAsync(fresh: true);
        var cloud = new Provider { Rejection = error };
        await using var db = fixture.CreateDbContext();
        var traffic = Traffic(db, cloud);
        var failure = await Assert.ThrowsAsync<LoadBalancingException>(() =>
            traffic.EnsureReadyAsync(fence, Hosts, Ct));
        Assert.Equal(error, failure.Error);
        Assert.Empty(cloud.Writes);
        Assert.Empty(await db.RegionalHostnameRoutes.ToListAsync(Ct));
    }

    [Fact]
    public async Task Bad_origin_TLS_blocks_provider_writes_and_lost_response_is_ambiguous()
    {
        var fence = await SeedAsync(fresh: true);
        var cloud = new Provider { LoseMonitorResponse = true };
        var probe = new Probe { FailHost = Hosts[1].Hostname };
        await using var db = fixture.CreateDbContext();
        var traffic = Traffic(db, cloud, probe);
        await traffic.EnsureReadyAsync(fence, Hosts, Ct);
        await RegisterOriginAsync(db, fence, East);
        await Assert.ThrowsAsync<HttpRequestException>(() => traffic.VerifyAndAdmitAsync(fence, East, Hosts, Ct));
        Assert.Empty(cloud.Writes);

        probe.FailHost = null;
        var failedWrite = await Assert.ThrowsAsync<LoadBalancingException>(() => traffic.VerifyAndAdmitAsync(fence, East, Hosts, Ct));
        Assert.Equal(LoadBalancingError.AmbiguousWrite, failedWrite.Error);
        Assert.Equal(["monitor"], cloud.Writes);
    }

    [Fact]
    public async Task Two_hosts_get_independent_ordered_pools_and_stale_ownership_cannot_republish()
    {
        var fence = await SeedAsync();
        var cloud = new Provider { MaximumLargestDesiredPool = 1 };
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
        Assert.All(cloud.PreflightPoolSizes, size => Assert.Equal(1, size));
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
    public async Task Next_release_takes_over_published_routes_and_updates_one_origin_at_a_time()
    {
        var first = await SeedAsync();
        var cloud = new Provider();
        var drain = new Drain();
        await using var db = fixture.CreateDbContext();
        var traffic = Traffic(db, cloud, drain: drain);
        await traffic.EnsureReadyAsync(first, Hosts, Ct);
        await traffic.VerifyAndAdmitAsync(first, East, Hosts, Ct);
        await traffic.VerifyAndAdmitAsync(first, West, Hosts, Ct);
        var next = await AddReleaseAsync(db, first, "dep-next");

        await using var nextDb = fixture.CreateDbContext();
        var rolling = Traffic(nextDb, cloud, drain: drain);
        await rolling.EnsureReadyAsync(next, Hosts, Ct);
        await Assert.ThrowsAsync<LoadBalancingException>(() => traffic.GetServingAsync(first, Ct));
        await nextDb.EnvironmentTargets.Where(x => x.Id == East.TargetId).ExecuteUpdateAsync(
            x => x.SetProperty(t => t.Status, RegionalTargetStatuses.Draining), Ct);
        await rolling.WithdrawAsync(next, East.TargetId, Ct);

        var serving = await rolling.GetServingAsync(next, Ct);
        Assert.DoesNotContain(serving, x => x.TargetId == East.TargetId);
        Assert.Equal(Hosts.Length, serving.Count(x => x.TargetId == West.TargetId && x.Healthy));
        Assert.Equal(Hosts.Length, drain.WaitCalls);
        await rolling.VerifyAndAdmitAsync(next, East, Hosts, Ct);
        Assert.Equal(Hosts.Length * 2, (await rolling.GetServingAsync(next, Ct)).Count(x => x.Healthy));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Retirement_removes_the_disabled_origin_and_recovers_a_lost_pool_delete_response(bool sharedPool, bool loseResponse)
    {
        var fence = await SeedAsync(sharedPool: sharedPool);
        var cloud = new Provider();
        await using var db = fixture.CreateDbContext();
        var traffic = Traffic(db, cloud);
        var survivor = sharedPool ? West with { PlacementId = East.PlacementId } : West;
        await traffic.EnsureReadyAsync(fence, Hosts, Ct);
        await traffic.VerifyAndAdmitAsync(fence, East, Hosts, Ct);
        await traffic.VerifyAndAdmitAsync(fence, survivor, Hosts, Ct);
        await db.EnvironmentTargets.Where(x => x.Id == East.TargetId).ExecuteUpdateAsync(
            s => s.SetProperty(x => x.Status, RegionalTargetStatuses.Draining).SetProperty(x => x.Desired, false), Ct);
        await db.DeploymentTargets.Where(x => x.TargetId == East.TargetId).ExecuteDeleteAsync(Ct);
        await traffic.WithdrawAsync(fence, East.TargetId, Ct);

        if (loseResponse)
        {
            cloud.LoseCleanupResponse = "delete-pool";
            var failure = await Assert.ThrowsAsync<LoadBalancingException>(() => traffic.RemoveWithdrawnOriginAsync(fence, East.TargetId, Ct));
            Assert.Equal(LoadBalancingError.AmbiguousWrite, failure.Error);
        }

        await using var retryDb = fixture.CreateDbContext();
        var retry = Traffic(retryDb, cloud);
        await retry.EnsureReadyAsync(fence, Hosts, Ct);
        await retry.RemoveWithdrawnOriginAsync(fence, East.TargetId, Ct);
        Assert.All(cloud.Routes.Values, route =>
        {
            var pool = Assert.Single(route.Pools);
            Assert.Equal(survivor.PlacementId, pool.Key);
            Assert.Equal(survivor.TargetId, Assert.Single(pool.Value.Spec.Endpoints).Name);
            Assert.Equal(pool.Value.Id, route.Balancer!.Spec.FallbackPoolId);
        });
        Assert.Equal(sharedPool ? 0 : Hosts.Length, cloud.Writes.Count(x => x == "delete-pool"));
    }

    [Fact]
    public async Task Edge_drain_requires_provider_confirmation_before_the_drain_window()
    {
        var fence = await SeedAsync();
        var cloud = new Provider();
        await using var db = fixture.CreateDbContext();
        var traffic = Traffic(db, cloud);
        await traffic.EnsureReadyAsync(fence, Hosts, Ct);
        await traffic.VerifyAndAdmitAsync(fence, East, Hosts, Ct);
        var row = await db.RegionalHostnameRoutes.SingleAsync(x => x.AppId == fence.AppId && x.Hostname == Hosts[0].Hostname, Ct);
        var scope = new LoadBalancingScope(row.ZoneId, row.AccountId, row.Hostname, row.OwnerId);
        var poolId = cloud.Routes[row.Hostname].Pools["east"].Id;
        var clock = new SteppingClock();
        var drain = new RegionalEdgeDrain(cloud, Options.Create(new RegionalRoutingOptions { EdgeDrainSeconds = 45 }), clock);

        await Assert.ThrowsAsync<TimeoutException>(() => drain.WaitAsync(scope, poolId, East.TargetId, Ct));
        Assert.DoesNotContain(TimeSpan.FromSeconds(45), clock.Delays);

        clock.Delays.Clear();
        await cloud.SetEndpointEnabledAsync(scope, poolId, East.TargetId, enabled: false, Ct);
        await drain.WaitAsync(scope, poolId, East.TargetId, Ct);
        Assert.Equal([TimeSpan.FromSeconds(45)], clock.Delays);

        var invalid = new RegionalEdgeDrain(cloud, Options.Create(new RegionalRoutingOptions { EdgeDrainSeconds = 0 }), clock);
        await Assert.ThrowsAsync<LoadBalancingException>(() => invalid.EnsureAvailableAsync(Ct));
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

    [Theory]
    [InlineData("monitor")]
    [InlineData("pool")]
    [InlineData("balancer")]
    public async Task Staged_cleanup_reconciles_exact_ambiguous_create_before_deleting(string resource)
    {
        var (row, cloud) = await CreateAmbiguousRouteAsync(resource);
        var before = cloud.Writes.Count;

        var cleanup = await StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct);

        Assert.Equal(before, cloud.Writes.Count);
        await cleanup(Ct);
        Assert.Contains("delete-monitor", cloud.Writes);
        if (resource is "pool" or "balancer")
            Assert.Contains("delete-pool", cloud.Writes);
        if (resource == "balancer")
            Assert.Contains("delete-balancer", cloud.Writes);
    }

    [Theory]
    [InlineData("mismatched")]
    [InlineData("extra")]
    public async Task Staged_cleanup_does_not_mutate_unresolved_or_extra_inventory(string problem)
    {
        var resource = "pool";
        var (row, cloud) = await CreateAmbiguousRouteAsync(resource);
        var route = cloud.Routes[row.Hostname];
        switch (problem)
        {
            case "mismatched":
                var existing = route.Pools["east"];
                route.Pools["east"] = existing with
                {
                    Spec = existing.Spec with { Endpoints = [new("target-east", "192.0.2.99")] }
                };
                break;
            case "extra":
                var state = JsonSerializer.Deserialize<RegionalRouteState>(row.StateJson)!;
                route.Pools["west"] = new($"{row.OwnerId}-west",
                    new("west", state.MonitorId!, [new("extra", "192.0.2.12")], CheckRegions: state.CheckRegions));
                break;
        }
        var before = cloud.Writes.Count;

        await Assert.ThrowsAsync<LoadBalancingException>(() => StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct));

        Assert.Equal(before, cloud.Writes.Count);
        Assert.DoesNotContain(cloud.Writes, x => x.StartsWith("delete-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Staged_cleanup_fails_closed_when_inventory_is_unavailable()
    {
        var (row, cloud) = await CreateAmbiguousRouteAsync("balancer");
        cloud.InventoryUnavailable = true;
        var before = cloud.Writes.Count;

        await Assert.ThrowsAsync<LoadBalancingException>(() => StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct));

        Assert.Equal(before, cloud.Writes.Count);
        Assert.DoesNotContain(cloud.Writes, x => x.StartsWith("delete-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Staged_cleanup_retries_when_pending_resource_is_deleted_before_later_delete_fails()
    {
        var (row, cloud) = await CreateAmbiguousRouteAsync("balancer");
        cloud.FailNextPoolDelete = true;
        var firstCleanup = await StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct);

        var failure = await Assert.ThrowsAsync<LoadBalancingException>(() => firstCleanup(Ct));

        Assert.Equal(LoadBalancingError.Unavailable, failure.Error);
        var inventory = await cloud.FindOwnedResourcesAsync(
            await cloud.ResolveScopeAsync(row.Hostname, row.OwnerId, Ct), Ct);
        Assert.Single(inventory.MonitorIds);
        Assert.Single(inventory.PoolIdsByPlacement);
        Assert.Null(inventory.BalancerId);

        var retryCleanup = await StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct);
        await retryCleanup(Ct);

        Assert.Single(cloud.Writes, x => x == "delete-balancer");
        Assert.Single(cloud.Writes, x => x == "delete-pool");
        Assert.Single(cloud.Writes, x => x == "delete-monitor");
    }

    [Theory]
    [InlineData("pending-publication")]
    [InlineData("pending-endpoints")]
    [InlineData("draining")]
    public async Task Staged_cleanup_refuses_in_flight_routing_state(string pendingState)
    {
        var (row, cloud) = await CreateAmbiguousRouteAsync("monitor");
        var state = JsonSerializer.Deserialize<RegionalRouteState>(row.StateJson)!;
        switch (pendingState)
        {
            case "pending-publication":
                state.PendingPublication = new([], "pool");
                break;
            case "pending-endpoints":
                state.Pools["east"] = new()
                {
                    PendingEndpoints = new() { ["target-east"] = new("192.0.2.10", true) }
                };
                break;
            case "draining":
                state.Pools["east"] = new();
                state.Pools["east"].Draining.Add("target-east");
                break;
        }
        row.StateJson = JsonSerializer.Serialize(state);
        var before = cloud.Writes.Count;

        await Assert.ThrowsAsync<LoadBalancingException>(() => StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct));

        Assert.Equal(before, cloud.Writes.Count);
    }

    [Fact]
    public async Task Staged_cleanup_never_mutates_a_published_route()
    {
        var (row, cloud) = await CreatePublishedRouteAsync();
        var before = cloud.Writes.Count;

        await Assert.ThrowsAsync<LoadBalancingException>(() => StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct));

        Assert.Equal(before, cloud.Writes.Count);
        Assert.DoesNotContain(cloud.Writes, x => x.StartsWith("delete-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Published_retirement_confirms_disabled_configuration_and_absence_before_deleting_dependencies()
    {
        var (row, cloud) = await CreatePublishedRouteAsync();
        var route = cloud.Routes[row.Hostname];
        var balancer = route.Balancer!;
        var current = balancer.Spec with { KnownDnsRecordIds = ["known-dns"] };
        route.Balancer = balancer with { Spec = current };
        var expected = current with { Enabled = false };
        var saved = row.StateJson;
        var before = cloud.Writes.Count;

        var cleanup = await StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct, allowPublishedRetirement: true);

        Assert.Equal(before, cloud.Writes.Count);
        cloud.CleanupCalls.Clear();
        await cleanup(Ct);

        Assert.Equal(expected, cloud.LastDisabledSpec);
        Assert.Equal(["disable-balancer", "get-balancer", "delete-balancer", "inventory", "get-balancer",
            "delete-pool", "delete-pool", "delete-monitor", "inventory", "get-balancer"],
            cloud.CleanupCalls.SkipWhile(x => x != "disable-balancer"));
        Assert.Null(route.Balancer);
        Assert.Empty(route.Pools);
        Assert.Null(route.Monitor);
        Assert.Equal(saved, row.StateJson);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Published_retirement_handles_an_interrupted_create_for_an_unpublished_pool(bool created)
    {
        var (row, cloud) = await CreatePublishedRouteAsync();
        var route = cloud.Routes[row.Hostname];
        var state = JsonSerializer.Deserialize<RegionalRouteState>(row.StateJson)!;
        var placement = state.Pools.Keys.Last();
        var pool = state.Pools[placement];
        state.PublishedPools.Remove(pool.Id!);
        state.FallbackPoolId = state.PublishedPools.Single();
        route.Balancer = route.Balancer! with { Spec = route.Balancer!.Spec with
            { PoolIds = state.PublishedPools, FallbackPoolId = state.FallbackPoolId } };
        if (!created)
            route.Pools.Remove(placement);
        state.PendingCreate = $"pool:{placement}";
        pool.Id = null;
        row.StateJson = JsonSerializer.Serialize(state);

        var retire = await StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct, allowPublishedRetirement: true);
        await retire(Ct);

        Assert.Null(route.Balancer);
        Assert.Empty(route.Pools);
        Assert.Null(route.Monitor);
    }

    [Theory]
    [InlineData("disable-balancer")]
    [InlineData("delete-balancer")]
    [InlineData("delete-pool")]
    public async Task Published_retirement_retries_after_a_successful_write_with_a_lost_response(string write)
    {
        var (row, cloud) = await CreatePublishedRouteAsync();
        var before = cloud.Writes.Count;
        cloud.LoseCleanupResponse = write;
        var first = await StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct, allowPublishedRetirement: true);

        var error = await Assert.ThrowsAsync<LoadBalancingException>(() => first(Ct));

        Assert.Equal(LoadBalancingError.AmbiguousWrite, error.Error);
        Assert.Equal(write, cloud.Writes.Last());

        var retry = await StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct, allowPublishedRetirement: true);
        await retry(Ct);

        Assert.Equal(["disable-balancer", "delete-balancer", "delete-pool", "delete-pool", "delete-monitor"],
            cloud.Writes.Skip(before));
    }

    [Theory]
    [InlineData("disable-balancer")]
    [InlineData("delete-balancer")]
    public async Task Published_retirement_stops_if_provider_read_back_does_not_confirm_a_write(string write)
    {
        var (row, cloud) = await CreatePublishedRouteAsync();
        cloud.IgnoreCleanupWrite = write;
        var before = cloud.Writes.Count;
        var cleanup = await StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct, allowPublishedRetirement: true);

        var error = await Assert.ThrowsAsync<LoadBalancingException>(() => cleanup(Ct));

        Assert.Equal(LoadBalancingError.Conflict, error.Error);
        string[] expected = write == "disable-balancer" ? ["disable-balancer"] : ["disable-balancer", "delete-balancer"];
        Assert.Equal(expected, cloud.Writes.Skip(before));
    }

    [Fact]
    public async Task Published_retirement_checks_fresh_inventory_even_when_balancer_was_already_absent()
    {
        var (row, cloud) = await CreatePublishedRouteAsync();
        var route = cloud.Routes[row.Hostname];
        var original = route.Balancer!;
        route.Balancer = null;
        var before = cloud.Writes.Count;
        var cleanup = await StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct, allowPublishedRetirement: true);
        route.Balancer = original with { Id = "replacement" };

        await Assert.ThrowsAsync<LoadBalancingException>(() => cleanup(Ct));

        Assert.Equal(before, cloud.Writes.Count);
    }

    [Theory]
    [InlineData("scope")]
    [InlineData("replacement")]
    [InlineData("unlisted-balancer")]
    [InlineData("pool-order")]
    [InlineData("pool-endpoints")]
    [InlineData("missing-referenced-pool")]
    [InlineData("missing-referenced-monitor")]
    [InlineData("unregistered-published-pool")]
    [InlineData("inconsistent-fallback")]
    [InlineData("pending-create")]
    [InlineData("pending-publication")]
    [InlineData("pending-endpoints")]
    [InlineData("draining")]
    public async Task Published_retirement_rejects_drift_or_in_flight_state_before_writes(string problem)
    {
        var (row, cloud) = await CreatePublishedRouteAsync();
        var route = cloud.Routes[row.Hostname];
        var state = JsonSerializer.Deserialize<RegionalRouteState>(row.StateJson)!;
        var balancer = route.Balancer!;
        var pool = route.Pools["east"];
        switch (problem)
        {
            case "scope": cloud.ZoneId = "other-zone"; break;
            case "replacement": route.Balancer = balancer with { Id = "replacement" }; break;
            case "unlisted-balancer": cloud.OmitBalancerFromInventory = true; break;
            case "pool-order":
                route.Balancer = balancer with { Spec = balancer.Spec with { PoolIds = balancer.Spec.PoolIds.Reverse().ToArray() } };
                break;
            case "pool-endpoints":
                route.Pools["east"] = pool with { Spec = pool.Spec with { Endpoints = [new(East.TargetId, "192.0.2.99")] } };
                break;
            case "missing-referenced-pool": route.Pools.Remove("east"); break;
            case "missing-referenced-monitor":
                route.Balancer = null;
                route.Monitor = null;
                break;
            case "unregistered-published-pool": state.Pools.Remove("east"); route.Pools.Remove("east"); break;
            case "inconsistent-fallback": state.FallbackPoolId = "unknown-pool"; break;
            case "pending-create": state.PendingCreate = "pool:north"; break;
            case "pending-publication": state.PendingPublication = new(state.PublishedPools, state.FallbackPoolId!); break;
            case "pending-endpoints": state.Pools["east"].PendingEndpoints = new(state.Pools["east"].Endpoints); break;
            case "draining": state.Pools["east"].Draining.Add(East.TargetId); break;
        }
        row.StateJson = JsonSerializer.Serialize(state);
        var before = cloud.Writes.Count;

        var error = await Assert.ThrowsAsync<LoadBalancingException>(() =>
            StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct, allowPublishedRetirement: true));

        Assert.Equal(LoadBalancingError.Conflict, error.Error);
        Assert.Equal(before, cloud.Writes.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Staged_cleanup_rejects_an_enabled_balancer_even_when_saved_route_is_unpublished(bool allowPublishedRetirement)
    {
        var (row, cloud) = await CreatePublishedRouteAsync();
        var state = JsonSerializer.Deserialize<RegionalRouteState>(row.StateJson)!;
        state.Published = false;
        row.StateJson = JsonSerializer.Serialize(state);
        var before = cloud.Writes.Count;

        await Assert.ThrowsAsync<LoadBalancingException>(() =>
            StagedRegionalRouteCleanup.PrepareAsync(cloud, row, Ct, allowPublishedRetirement));

        Assert.Equal(before, cloud.Writes.Count);
        Assert.DoesNotContain(cloud.Writes, x => x.StartsWith("delete-", StringComparison.Ordinal));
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

    private async Task<(RegionalHostnameRoute Row, Provider Cloud)> CreatePublishedRouteAsync()
    {
        var fence = await SeedAsync();
        var cloud = new Provider();
        await using var db = fixture.CreateDbContext();
        var traffic = Traffic(db, cloud);
        await traffic.EnsureReadyAsync(fence, Hosts, Ct);
        await traffic.VerifyAndAdmitAsync(fence, East, Hosts, Ct);
        await traffic.VerifyAndAdmitAsync(fence, West, Hosts, Ct);
        var row = await db.RegionalHostnameRoutes.SingleAsync(x => x.AppId == fence.AppId &&
            x.Hostname == Hosts[0].Hostname, Ct);
        return (row, cloud);
    }

    private async Task<(RegionalHostnameRoute Row, Provider Cloud)> CreateAmbiguousRouteAsync(string resource)
    {
        var fence = await SeedAsync();
        var cloud = new Provider
        {
            LoseMonitorResponse = resource == "monitor",
            LosePoolResponse = resource == "pool",
            LoseBalancerResponse = resource == "balancer"
        };
        RegionalHostnameRoute row;
        await using (var db = fixture.CreateDbContext())
        {
            var traffic = Traffic(db, cloud);
            await traffic.EnsureReadyAsync(fence, Hosts, Ct);
            var error = await Assert.ThrowsAsync<LoadBalancingException>(() =>
                traffic.VerifyAndAdmitAsync(fence, East, Hosts, Ct));
            Assert.Equal(LoadBalancingError.AmbiguousWrite, error.Error);
            row = (await db.RegionalHostnameRoutes.ToListAsync(Ct))
                .Single(x => JsonSerializer.Deserialize<RegionalRouteState>(x.StateJson)?.PendingCreate is not null);
        }
        return (row, cloud);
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

    private async Task<RegionalRolloutFence> SeedAsync(bool fresh = false, bool sharedPool = false)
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
            Status = DomainBindingService.StatusPendingApply, DnsStatus = "pending", ApplyStatus = "pending", SslStatus = "pending",
            CreatedAt = now, UpdatedAt = now
        }));
        db.EnvironmentPlacementConfigurations.Add(new() { AppId = app.Id, OrganizationId = app.OrganizationId, Revision = 1 });
        await db.SaveChangesAsync(Ct);
        foreach (var (origin, index) in new[] { East, West }.Select((o, index) => (o, index)))
        {
            var placementId = sharedPool ? East.PlacementId : origin.PlacementId;
            var position = sharedPool ? 0 : index;
            var ordinal = sharedPool ? index + 1 : 1;
            var desiredCount = sharedPool ? 2 : 1;
            if (!sharedPool || index == 0)
                db.EnvironmentPlacements.Add(new() { Id = placementId, AppId = app.Id, OrganizationId = app.OrganizationId,
                    Name = placementId, NormalizedName = placementId.ToUpperInvariant(), Position = position, DesiredCount = desiredCount,
                    Active = true, PlanId = "plan", PlanRevision = 1, ProviderAccountId = "provider", ProviderType = "Hetzner",
                    Region = placementId, Sku = "small", BuildPlatform = "linux/amd64" });
            var server = Server(fence, origin);
            if (!fresh)
                db.ServerInstances.Add(server);
            db.EnvironmentTargets.Add(new() { Id = origin.TargetId, PlacementId = placementId, AppId = app.Id,
                OrganizationId = app.OrganizationId, Ordinal = ordinal, ServerInstanceId = fresh ? null : server.Id, Desired = true, UpdatedAt = now });
            db.DeploymentTargets.Add(new() { DeploymentId = id, TargetId = origin.TargetId, PlacementId = placementId,
                AppId = app.Id, OrganizationId = app.OrganizationId, PlacementRevision = 1, PlanRevision = 1,
                PlanId = "plan", PlacementName = placementId, PlacementPosition = position, TargetOrdinal = ordinal,
                DesiredCount = desiredCount, ProviderAccountId = "provider", ProviderType = "Hetzner", Region = placementId, Sku = "small",
                BuildPlatform = "linux/amd64", Status = fresh ? RegionalTargetStatuses.Pending : RegionalTargetStatuses.Verifying,
                UpdatedAt = now });
        }
        await db.SaveChangesAsync(Ct);
        return fence;
    }

    private static async Task<RegionalRolloutFence> AddReleaseAsync(SelfrunDbContext db, RegionalRolloutFence previous, string id)
    {
        var now = DateTimeOffset.UtcNow;
        await db.Deployments.Where(x => x.Id == previous.DeploymentId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, DeploymentStatus.Succeeded).SetProperty(x => x.OwnershipToken, (string?)null), Ct);
        var fence = previous with { DeploymentId = id, OwnershipToken = "next-owner" };
        db.Deployments.Add(new()
        {
            Id = id, OrganizationId = fence.OrganizationId, AppId = fence.AppId, Status = DeploymentStatus.Deploying,
            OwnershipToken = fence.OwnershipToken, CreatedAt = now, UpdatedAt = now,
            Services = Hosts.Select(h => new DeploymentService { Id = $"{id}-{h.ServiceName}", Name = h.ServiceName,
                Image = "example/image:next", Public = true, Path = "/", HealthPath = h.ReadinessPath }).ToList()
        });
        foreach (var target in await db.DeploymentTargets.AsNoTracking().Where(x => x.DeploymentId == previous.DeploymentId).ToListAsync(Ct))
            db.DeploymentTargets.Add(new() { DeploymentId = id, TargetId = target.TargetId, PlacementId = target.PlacementId,
                AppId = target.AppId, OrganizationId = target.OrganizationId, PlacementRevision = target.PlacementRevision,
                PlanRevision = target.PlanRevision, PlanId = target.PlanId, PlacementName = target.PlacementName,
                PlacementPosition = target.PlacementPosition, TargetOrdinal = target.TargetOrdinal, DesiredCount = target.DesiredCount,
                ProviderAccountId = target.ProviderAccountId, ProviderType = target.ProviderType, Region = target.Region,
                Sku = target.Sku, BuildPlatform = target.BuildPlatform, Status = RegionalTargetStatuses.Verifying, UpdatedAt = now });
        await db.SaveChangesAsync(Ct);
        return fence;
    }

    private static ServerInstance Server(RegionalRolloutFence fence, RegionalOrigin origin) => new()
    {
        Id = $"{fence.AppId}-{origin.TargetId}", AppId = fence.AppId, OrganizationId = fence.OrganizationId, Provider = "Hetzner",
        ProviderServerId = origin.TargetId, IpAddress = origin.Address, Region = origin.PlacementId,
        Status = "active", BootstrapStatus = "done", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
    };

    private static async Task RegisterOriginAsync(SelfrunDbContext db, RegionalRolloutFence fence, RegionalOrigin origin)
    {
        var server = Server(fence, origin);
        db.ServerInstances.Add(server);
        (await db.EnvironmentTargets.SingleAsync(x => x.Id == origin.TargetId, Ct)).ServerInstanceId = server.Id;
        (await db.DeploymentTargets.SingleAsync(x => x.TargetId == origin.TargetId, Ct)).Status = RegionalTargetStatuses.Verifying;
        await db.SaveChangesAsync(Ct);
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
        public string? FailHost { get; set; }
        public List<(string Host, string Path, string Ip)> Calls { get; } = [];
        public Task VerifyAsync(string hostname, string path, IPAddress address, CancellationToken ct)
        {
            Calls.Add((hostname, path, address.ToString()));
            return hostname == FailHost ? Task.FromException(new HttpRequestException("TLS certificate mismatch")) : Task.CompletedTask;
        }
    }

    private sealed class SteppingClock : TimeProvider
    {
        private long _ticks;
        public List<TimeSpan> Delays { get; } = [];
        public override long GetTimestamp() => _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                Delays.Add(dueTime);
                _ticks += dueTime.Ticks;
            }
            return System.CreateTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.Zero, period);
        }
    }

    private sealed class Drain : IRegionalEdgeDrain
    {
        public bool Unavailable { get; set; }
        public int WaitCalls { get; private set; }
        public Task EnsureAvailableAsync(CancellationToken ct) => Task.CompletedTask;
        public Task WaitAsync(LoadBalancingScope scope, string poolId, string targetId, CancellationToken ct)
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
        public bool LosePoolResponse { get; set; }
        public bool LoseBalancerResponse { get; set; }
        public bool FailNextPoolDelete { get; set; }
        public bool InventoryUnavailable { get; set; }
        public bool OmitBalancerFromInventory { get; set; }
        public string? LoseCleanupResponse { get; set; }
        public string? IgnoreCleanupWrite { get; set; }
        public LoadBalancingBalancerSpec? LastDisabledSpec { get; private set; }
        public List<string> CleanupCalls { get; } = [];
        public bool DefaultsCheckRegionsToWnam { get; set; }
        public int? MaximumLargestDesiredPool { get; set; }
        public List<int> PreflightPoolSizes { get; } = [];
        public int HealthNotFoundReads { get; set; }
        public bool HealthReturnedHealthy { get; private set; }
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
            PreflightPoolSizes.Add(request.LargestDesiredPool);
            if (MaximumLargestDesiredPool is { } maximum && request.LargestDesiredPool > maximum)
                return Task.FromException(new LoadBalancingException(LoadBalancingError.LimitExceeded, "pool size limit"));
            return Rejection is { } error ? Task.FromException(new LoadBalancingException(error, "preflight rejected")) : Task.CompletedTask;
        }
        public Task<LoadBalancingResources> FindOwnedResourcesAsync(LoadBalancingScope scope, CancellationToken ct)
        {
            CleanupCalls.Add("inventory");
            return InventoryUnavailable
                ? Task.FromException<LoadBalancingResources>(
                    new LoadBalancingException(LoadBalancingError.Unavailable, "inventory unavailable"))
                : Task.FromResult(new LoadBalancingResources(For(scope).Monitor is { } monitor ? [monitor.Id] : [],
                    For(scope).Pools.ToDictionary(x => x.Key, x => x.Value.Id),
                    OmitBalancerFromInventory ? null : For(scope).Balancer?.Id));
        }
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
            Task.FromResult(For(scope).Monitor is { } monitor && monitor.Id == monitorId ? monitor : throw ResourceMissing());
        public Task<LoadBalancingMonitor> UpdateMonitorAsync(LoadBalancingScope scope, string monitorId, LoadBalancingMonitorSpec spec, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task DeleteMonitorAsync(LoadBalancingScope scope, string monitorId, CancellationToken ct)
        {
            Assert.Equal(monitorId, For(scope).Monitor!.Id);
            Writes.Add("delete-monitor");
            CleanupCalls.Add("delete-monitor");
            For(scope).Monitor = null;
            return Task.CompletedTask;
        }
        public Task<LoadBalancingPool> CreatePoolAsync(LoadBalancingScope scope, LoadBalancingPoolSpec spec, CancellationToken ct)
        {
            Writes.Add("pool");
            if (DefaultsCheckRegionsToWnam && spec.CheckRegions is null)
                spec = spec with { CheckRegions = ["WNAM"] };
            var pool = For(scope).Pools[spec.PlacementKey] = new($"{scope.OwnerId}-{spec.PlacementKey}", spec);
            if (LosePoolResponse)
            {
                LosePoolResponse = false;
                throw new LoadBalancingException(LoadBalancingError.AmbiguousWrite, "pool response lost");
            }
            return Task.FromResult(pool);
        }
        public Task<LoadBalancingPool> GetPoolAsync(LoadBalancingScope scope, string poolId, CancellationToken ct) =>
            Task.FromResult(For(scope).Pools.Values.SingleOrDefault(p => p.Id == poolId) ?? throw ResourceMissing());
        public Task<LoadBalancingPool> UpdatePoolAsync(LoadBalancingScope scope, string poolId, LoadBalancingPoolSpec spec, CancellationToken ct)
        {
            Assert.Equal(poolId, For(scope).Pools[spec.PlacementKey].Id);
            Writes.Add("update-pool");
            if (DefaultsCheckRegionsToWnam && spec.CheckRegions is null)
                spec = spec with { CheckRegions = ["WNAM"] };
            return Task.FromResult(For(scope).Pools[spec.PlacementKey] = new(poolId, spec));
        }
        public Task DeletePoolAsync(LoadBalancingScope scope, string poolId, CancellationToken ct)
        {
            if (FailNextPoolDelete)
            {
                FailNextPoolDelete = false;
                throw new LoadBalancingException(LoadBalancingError.Unavailable, "pool delete failed");
            }
            Writes.Add("delete-pool");
            CleanupCalls.Add("delete-pool");
            For(scope).Pools.Remove(For(scope).Pools.Single(x => x.Value.Id == poolId).Key);
            ConfirmCleanupResponse("delete-pool");
            return Task.CompletedTask;
        }
        public async Task<LoadBalancingPoolHealth> GetPoolHealthAsync(LoadBalancingScope scope, string poolId, CancellationToken ct)
        {
            if (HealthNotFoundReads > 0)
            {
                HealthNotFoundReads--;
                throw new LoadBalancingException(LoadBalancingError.NotFound, "pool health is not yet available");
            }
            var pool = await GetPoolAsync(scope, poolId, ct);
            HealthReturnedHealthy = Health == LoadBalancingHealth.Healthy;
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
            Assert.True(HealthReturnedHealthy);
            Assert.False(spec.Enabled);
            Writes.Add("stage-balancer");
            var balancer = For(scope).Balancer = new($"{scope.OwnerId}-balancer", spec);
            if (LoseBalancerResponse)
            {
                LoseBalancerResponse = false;
                throw new LoadBalancingException(LoadBalancingError.AmbiguousWrite, "balancer response lost");
            }
            return Task.FromResult(balancer);
        }
        public Task<LoadBalancingBalancer> GetBalancerAsync(LoadBalancingScope scope, string balancerId, CancellationToken ct)
        {
            CleanupCalls.Add("get-balancer");
            return Task.FromResult(For(scope).Balancer is { } balancer && balancer.Id == balancerId
                ? balancer : throw ResourceMissing());
        }
        public Task<LoadBalancingBalancer> UpdateBalancerAsync(LoadBalancingScope scope, string balancerId, LoadBalancingBalancerSpec spec, CancellationToken ct)
        {
            Assert.Equal(For(scope).Balancer!.Id, balancerId);
            if (RejectActivation)
                throw new LoadBalancingException(LoadBalancingError.Unavailable, "could not confirm activation");
            var updated = new LoadBalancingBalancer(balancerId, spec);
            if (spec.Enabled)
            {
                Writes.Add("activate");
                For(scope).Balancer = updated;
            }
            else
            {
                Writes.Add("disable-balancer");
                CleanupCalls.Add("disable-balancer");
                LastDisabledSpec = spec;
                if (IgnoreCleanupWrite != "disable-balancer")
                    For(scope).Balancer = updated;
                ConfirmCleanupResponse("disable-balancer");
            }
            return Task.FromResult(updated);
        }
        public Task DeleteBalancerAsync(LoadBalancingScope scope, string balancerId, CancellationToken ct)
        {
            Assert.False(For(scope).Balancer!.Spec.Enabled);
            Assert.Equal(For(scope).Balancer!.Id, balancerId);
            Writes.Add("delete-balancer");
            CleanupCalls.Add("delete-balancer");
            if (IgnoreCleanupWrite != "delete-balancer")
                For(scope).Balancer = null;
            ConfirmCleanupResponse("delete-balancer");
            return Task.CompletedTask;
        }

        private static LoadBalancingException ResourceMissing() => new(LoadBalancingError.NotFound, "resource missing");

        private void ConfirmCleanupResponse(string write)
        {
            if (LoseCleanupResponse != write)
                return;
            LoseCleanupResponse = null;
            throw new LoadBalancingException(LoadBalancingError.AmbiguousWrite, "cleanup response lost");
        }
    }
}
