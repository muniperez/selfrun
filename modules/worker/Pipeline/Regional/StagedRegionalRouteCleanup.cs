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
        if (state.Published || state.PendingCreate is not null || state.PendingPublication is not null ||
            state.Pools.Values.Any(p => p.PendingEndpoints is not null || p.Draining.Count != 0))
            throw Conflict();

        var scope = new LoadBalancingScope(row.ZoneId, row.AccountId, row.Hostname, row.OwnerId);
        if (await provider.ResolveScopeAsync(row.Hostname, row.OwnerId, ct) != scope)
            throw Conflict();
        var owned = await provider.FindOwnedResourcesAsync(scope, ct);
        // Missing saved resources may be the result of a partially completed cleanup. Never adopt a replacement.
        if (owned.MonitorIds.Count > 1 || owned.MonitorIds.Any(id => id != state.MonitorId) ||
            (owned.BalancerId is not null && owned.BalancerId != state.BalancerId) ||
            owned.PoolIdsByPlacement.Any(x => state.Pools.GetValueOrDefault(x.Key)?.Id != x.Value))
            throw Conflict();
        if (owned.BalancerId is { } balancer && (await provider.GetBalancerAsync(scope, balancer, ct)).Spec.Enabled)
            throw Conflict();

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

    private static LoadBalancingException Conflict() => new(LoadBalancingError.Conflict,
        "Only confirmed unpublished, owned routing resources can be deleted without a verified replacement.");
}
