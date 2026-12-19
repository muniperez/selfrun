using System.Text.Json;
using Selfrun.Common.Data;
using Selfrun.Common.Providers.LoadBalancing;

namespace Selfrun.Worker.Pipeline.Regional;

internal static class StagedRegionalRouteCleanup
{
    public static async Task<Func<CancellationToken, Task>> PrepareAsync(
        ILoadBalancingProvider provider, RegionalHostnameRoute row, CancellationToken ct)
    {
        var state = JsonSerializer.Deserialize<RegionalRouteState>(row.StateJson)
            ?? throw Conflict();
        if (state.Published || state.PendingPublication is not null ||
            state.Pools.Values.Any(p => p.PendingEndpoints is not null || p.Draining.Count != 0))
            throw Conflict();

        var scope = new LoadBalancingScope(row.ZoneId, row.AccountId, row.Hostname, row.OwnerId);
        if (await provider.ResolveScopeAsync(row.Hostname, row.OwnerId, ct) != scope)
            throw Conflict();
        var owned = await provider.FindOwnedResourcesAsync(scope, ct);

        var pendingMonitor = state.PendingCreate == "monitor";
        var pendingBalancer = state.PendingCreate == "balancer";
        var pendingPool = state.PendingCreate is { } marker && marker.StartsWith("pool:", StringComparison.Ordinal)
            ? marker["pool:".Length..] : null;
        var pendingPoolIsValid = pendingPool is not null && !string.IsNullOrEmpty(pendingPool) &&
            state.Pools.TryGetValue(pendingPool, out var pendingPoolState) && pendingPoolState.Id is null &&
            state.MonitorId is not null && pendingPoolState.Endpoints.Count != 0 &&
            state.DesiredPlacements.Any(x => x.Id == pendingPool);
        if (state.PendingCreate is not null && !(pendingMonitor && state.MonitorId is null &&
                state.Pools.Count == 0 && state.BalancerId is null ||
            pendingBalancer && state.BalancerId is null && state.MonitorId is not null &&
                state.PublishedPools.Count != 0 && state.FallbackPoolId is not null ||
            pendingPoolIsValid))
            throw Conflict();

        // Missing saved resources may be the result of a partially completed cleanup. Never adopt a replacement.
        if (owned.MonitorIds.Count > 1 ||
            (owned.MonitorIds.Count != 0 && (state.MonitorId is null
                ? !pendingMonitor
                : owned.MonitorIds[0] != state.MonitorId)) ||
            (pendingMonitor && owned.MonitorIds.Count != 1) ||
            (owned.BalancerId is not null && (state.BalancerId is null
                ? !pendingBalancer
                : owned.BalancerId != state.BalancerId)) ||
            (pendingBalancer && owned.BalancerId is null) ||
            owned.PoolIdsByPlacement.Any(x => state.Pools.GetValueOrDefault(x.Key)?.Id != x.Value &&
                !(pendingPool == x.Key && state.Pools.GetValueOrDefault(x.Key)?.Id is null)) ||
            (pendingPool is not null && !owned.PoolIdsByPlacement.ContainsKey(pendingPool)))
            throw Conflict();

        if (state.PendingCreate is not null &&
            (state.MonitorId is { } savedMonitor && !owned.MonitorIds.Contains(savedMonitor, StringComparer.Ordinal) ||
             state.BalancerId is { } savedBalancer && owned.BalancerId != savedBalancer ||
             state.Pools.Any(x => x.Value.Id is { } savedPool &&
                 owned.PoolIdsByPlacement.GetValueOrDefault(x.Key) != savedPool)))
            throw Conflict();

        if (owned.MonitorIds.SingleOrDefault() is { } monitor)
        {
            var actual = await provider.GetMonitorAsync(scope, monitor, ct);
            if (actual.Id != monitor || actual.Spec != state.Monitor)
                throw Conflict();
        }
        foreach (var (placement, poolId) in owned.PoolIdsByPlacement)
        {
            var saved = state.Pools[placement];
            var actual = await provider.GetPoolAsync(scope, poolId, ct);
            if (saved.Id is not null && saved.Id != poolId || actual.Id != poolId ||
                state.MonitorId is null || !MatchesPool(actual.Spec, placement, state.MonitorId, saved, state.CheckRegions))
                throw Conflict();
        }
        if (owned.BalancerId is { } balancer)
        {
            var actual = await provider.GetBalancerAsync(scope, balancer, ct);
            if (actual.Id != balancer || actual.Spec.Enabled || actual.Spec.Policy != state.Policy ||
                actual.Spec.FallbackPoolId != state.FallbackPoolId ||
                !actual.Spec.PoolIds.SequenceEqual(state.PublishedPools, StringComparer.Ordinal))
                throw Conflict();
        }

        return async token =>
        {
            if (owned.BalancerId is { } balancer)
                await provider.DeleteBalancerAsync(scope, balancer, token);
            foreach (var pool in owned.PoolIdsByPlacement.Values)
                await provider.DeletePoolAsync(scope, pool, token);
            if (owned.MonitorIds.SingleOrDefault() is { } monitor)
                await provider.DeleteMonitorAsync(scope, monitor, token);
        };
    }

    private static bool MatchesPool(LoadBalancingPoolSpec actual, string placement, string monitorId,
        RegionalRoutePool saved, IReadOnlyList<string>? checkRegions) =>
        actual.PlacementKey == placement && actual.MonitorId == monitorId && actual.Enabled &&
        (checkRegions is null
            ? actual.CheckRegions is null || actual.CheckRegions.SequenceEqual(["WNAM"])
            : (actual.CheckRegions ?? []).SequenceEqual(checkRegions)) &&
        actual.Endpoints.Count == saved.Endpoints.Count && actual.Endpoints.All(endpoint =>
            saved.Endpoints.TryGetValue(endpoint.Name, out var expected) &&
            expected.Address == endpoint.Address && expected.Enabled == endpoint.Enabled);

    private static LoadBalancingException Conflict() => new(LoadBalancingError.Conflict,
        "Only confirmed unpublished, owned routing resources can be deleted without a verified replacement.");
}
