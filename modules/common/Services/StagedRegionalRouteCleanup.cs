using System.Text.Json;
using Selfrun.Common.Data;
using Selfrun.Common.Providers.LoadBalancing;

namespace Selfrun.Common.Services;

public static class StagedRegionalRouteCleanup
{
    public static async Task<Func<CancellationToken, Task>> PrepareAsync(
        ILoadBalancingProvider provider, RegionalHostnameRoute row, CancellationToken ct, bool allowPublishedRetirement = false)
    {
        var state = JsonSerializer.Deserialize<RegionalRouteState>(row.StateJson)
            ?? throw Conflict();
        var retiringPublished = state.Published && allowPublishedRetirement;
        if ((state.Published && (!allowPublishedRetirement || !HasConsistentPublication(state))) ||
            state.PendingPublication is not null ||
            state.Pools.Values.Any(p => p.PendingEndpoints is not null || p.Draining.Count != 0 ||
                (p.PendingDelete && !state.CanDeletePool(p))))
            throw Conflict(retiringPublished);

        var scope = new LoadBalancingScope(row.ZoneId, row.AccountId, row.Hostname, row.OwnerId);
        if (await provider.ResolveScopeAsync(row.Hostname, row.OwnerId, ct) != scope)
            throw Conflict(retiringPublished);
        if (retiringPublished)
            return await PreparePublishedRetirementAsync(provider, scope, state, ct);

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

        // A successful inventory may omit resources deleted by an earlier attempt; never adopt a replacement.
        if (owned.MonitorIds.Count > 1 ||
            (owned.MonitorIds.Count != 0 && (state.MonitorId is null
                ? !pendingMonitor
                : owned.MonitorIds[0] != state.MonitorId)) ||
            (owned.BalancerId is not null && (state.BalancerId is null
                ? !pendingBalancer
                : owned.BalancerId != state.BalancerId)) ||
            owned.PoolIdsByPlacement.Any(x => state.Pools.GetValueOrDefault(x.Key)?.Id != x.Value &&
                !(pendingPool == x.Key && state.Pools.GetValueOrDefault(x.Key)?.Id is null)))
            throw Conflict();

        await VerifyDependentsAsync(provider, scope, state, owned, ct);
        if (owned.BalancerId is { } balancer)
        {
            var actual = await provider.GetBalancerAsync(scope, balancer, ct);
            if (actual.Spec.Enabled || !MatchesBalancer(actual, balancer, state))
                throw Conflict();
        }

        return async token =>
        {
            if (owned.BalancerId is { } balancerId)
                await provider.DeleteBalancerAsync(scope, balancerId, token);
            await DeleteDependentsAsync(provider, scope, owned, token);
        };
    }

    private static bool HasConsistentPublication(RegionalRouteState state)
    {
        if (string.IsNullOrWhiteSpace(state.BalancerId) ||
            string.IsNullOrWhiteSpace(state.MonitorId) || state.Monitor is null || !Enum.IsDefined(state.Policy) ||
            state.Pools is null || state.PublishedPools is not { Count: > 0 } ||
            string.IsNullOrWhiteSpace(state.FallbackPoolId) ||
            state.Pools.Any(x => string.IsNullOrWhiteSpace(x.Key) || x.Value is null ||
                x.Value.Endpoints is not { Count: > 0 } || x.Value.Draining is null))
            return false;

        var unresolved = state.Pools.Where(x => x.Value.Id is null).Select(x => x.Key).ToArray();
        if (state.PendingCreate is null ? unresolved.Length != 0 :
            unresolved.Length != 1 || state.PendingCreate != "pool:" + unresolved[0] ||
            !state.DesiredPlacements.Any(x => x.Id == unresolved[0]))
            return false;
        var savedPoolIds = state.Pools.Values.Where(p => p.Id is not null).Select(p => p.Id!).ToHashSet(StringComparer.Ordinal);
        return savedPoolIds.Count == state.Pools.Count - unresolved.Length &&
            state.PublishedPools.Distinct(StringComparer.Ordinal).Count() == state.PublishedPools.Count &&
            state.PublishedPools.All(savedPoolIds.Contains) &&
            state.PublishedPools.Contains(state.FallbackPoolId, StringComparer.Ordinal);
    }

    private static async Task<Func<CancellationToken, Task>> PreparePublishedRetirementAsync(
        ILoadBalancingProvider provider, LoadBalancingScope scope, RegionalRouteState state, CancellationToken ct)
    {
        await InspectAsync(ct);

        return async token =>
        {
            var (owned, balancer) = await InspectAsync(token);
            if (balancer is not null)
            {
                if (balancer.Spec.Enabled)
                {
                    var disabledSpec = balancer.Spec with { Enabled = false };
                    await provider.UpdateBalancerAsync(scope, balancer.Id, disabledSpec, token);
                    var confirmed = await provider.GetBalancerAsync(scope, balancer.Id, token);
                    if (confirmed.Spec.Enabled || !MatchesBalancer(confirmed, balancer.Id, state) ||
                        !(confirmed.Spec.KnownDnsRecordIds ?? []).SequenceEqual(disabledSpec.KnownDnsRecordIds ?? [],
                            StringComparer.Ordinal))
                        throw Conflict(published: true);
                }

                // This confirms provider configuration, not edge convergence or a connection drain.
                await provider.DeleteBalancerAsync(scope, balancer.Id, token);
                (owned, _) = await InspectAsync(token, requireBalancerAbsent: true);
            }
            await DeleteDependentsAsync(provider, scope, owned, token);
            await InspectAsync(token, requireBalancerAbsent: true, requireDependentsAbsent: true);
        };

        async Task<(LoadBalancingResources Owned, LoadBalancingBalancer? Balancer)> InspectAsync(
            CancellationToken token, bool requireBalancerAbsent = false, bool requireDependentsAbsent = false)
        {
            var owned = await provider.FindOwnedResourcesAsync(scope, token);
            if ((requireDependentsAbsent && (owned.MonitorIds.Count != 0 || owned.PoolIdsByPlacement.Count != 0)) ||
                owned.MonitorIds.Count > 1 || owned.MonitorIds.Any(id => id != state.MonitorId) ||
                owned.PoolIdsByPlacement.Any(x => !state.Pools.TryGetValue(x.Key, out var saved) ||
                    (saved.Id is not null ? saved.Id != x.Value : state.PendingCreate != "pool:" + x.Key)) ||
                (owned.PoolIdsByPlacement.Count != 0 && owned.MonitorIds.Count == 0) ||
                (owned.BalancerId is { } ownedId && (requireBalancerAbsent || ownedId != state.BalancerId ||
                    owned.MonitorIds.Count != 1 || state.Pools.Any(x => x.Value.Id is not null &&
                        !x.Value.PendingDelete && !owned.PoolIdsByPlacement.ContainsKey(x.Key)))))
                throw Conflict(published: true);

            await VerifyDependentsAsync(provider, scope, state, owned, token);
            if (owned.BalancerId is { } id)
            {
                foreach (var (placement, pool) in state.Pools)
                    if (pool.PendingDelete && pool.Id is { } savedId && !owned.PoolIdsByPlacement.ContainsKey(placement))
                        await ConfirmAbsentAsync(() => provider.GetPoolAsync(scope, savedId, token));
                var balancer = await provider.GetBalancerAsync(scope, id, token);
                if (!MatchesBalancer(balancer, id, state))
                    throw Conflict(published: true);
                return (owned, balancer);
            }

            // An absent ownership marker alone cannot distinguish deletion from ownership drift.
            await ConfirmAbsentAsync(() => provider.GetBalancerAsync(scope, state.BalancerId!, token));
            foreach (var (placement, pool) in state.Pools)
                if (pool.Id is { } savedId && !owned.PoolIdsByPlacement.ContainsKey(placement))
                    await ConfirmAbsentAsync(() => provider.GetPoolAsync(scope, savedId, token));
            if (owned.MonitorIds.Count == 0)
                await ConfirmAbsentAsync(() => provider.GetMonitorAsync(scope, state.MonitorId!, token));
            if (await provider.ResolveScopeAsync(scope.Hostname, scope.OwnerId, token) != scope)
                throw Conflict(published: true);
            return (owned, null);
        }
    }

    private static async Task ConfirmAbsentAsync(Func<Task> get)
    {
        try { await get(); }
        catch (LoadBalancingException ex) when (ex.Error == LoadBalancingError.NotFound) { return; }
        throw Conflict(published: true);
    }

    private static bool MatchesBalancer(LoadBalancingBalancer actual, string id, RegionalRouteState state) =>
        actual.Id == id && actual.Spec.Policy == state.Policy &&
        actual.Spec.FallbackPoolId == state.FallbackPoolId &&
        actual.Spec.PoolIds.SequenceEqual(state.PublishedPools, StringComparer.Ordinal);

    private static async Task VerifyDependentsAsync(ILoadBalancingProvider provider, LoadBalancingScope scope,
        RegionalRouteState state, LoadBalancingResources owned, CancellationToken ct)
    {
        if (owned.MonitorIds.SingleOrDefault() is { } monitor)
        {
            var actual = await provider.GetMonitorAsync(scope, monitor, ct);
            if (actual.Id != monitor || actual.Spec != state.Monitor)
                throw Conflict(state.Published);
        }
        foreach (var (placement, poolId) in owned.PoolIdsByPlacement)
        {
            var saved = state.Pools[placement];
            var actual = await provider.GetPoolAsync(scope, poolId, ct);
            if (saved.Id is not null && saved.Id != poolId || actual.Id != poolId ||
                state.MonitorId is null || !MatchesPool(actual.Spec, placement, state.MonitorId, saved, state.CheckRegions))
                throw Conflict(state.Published);
        }
    }

    private static async Task DeleteDependentsAsync(ILoadBalancingProvider provider, LoadBalancingScope scope,
        LoadBalancingResources owned, CancellationToken ct)
    {
        foreach (var pool in owned.PoolIdsByPlacement.Values)
            await provider.DeletePoolAsync(scope, pool, ct);
        if (owned.MonitorIds.SingleOrDefault() is { } monitor)
            await provider.DeleteMonitorAsync(scope, monitor, ct);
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

    private static LoadBalancingException Conflict(bool published = false) => new(LoadBalancingError.Conflict, published
        ? "Published routing retirement requires exact saved ownership and configuration with no in-flight changes."
        : "Only confirmed unpublished, owned routing resources can be deleted without a verified replacement.");
}
