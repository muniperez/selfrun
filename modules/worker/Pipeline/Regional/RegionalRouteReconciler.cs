using System.Text.Json;
using Selfrun.Common.Data;
using Selfrun.Common.Providers.LoadBalancing;
using Selfrun.Common.Services;

namespace Selfrun.Worker.Pipeline.Regional;

internal sealed class RegionalRouteReconciler(
    ILoadBalancingProvider provider, RegionalHostnameRoute row, Func<CancellationToken, Task> checkFence,
    Func<CancellationToken, Task> persist, TimeProvider clock)
{
    public RegionalRouteState State { get; } = JsonSerializer.Deserialize<RegionalRouteState>(row.StateJson)
        ?? throw new InvalidOperationException("Regional routing state is missing.");
    public LoadBalancingScope Scope { get; } = new(row.ZoneId, row.AccountId, row.Hostname, row.OwnerId);

    public async Task CheckInventoryAsync(CancellationToken ct, bool recover = true)
    {
        var owned = await provider.FindOwnedResourcesAsync(Scope, ct);
        var pending = State.PendingCreate;
        if (owned.MonitorIds.Count > 1 ||
            (State.MonitorId is not null && !owned.MonitorIds.Contains(State.MonitorId, StringComparer.Ordinal)) ||
            (State.MonitorId is null && owned.MonitorIds.Count != 0 && pending != "monitor") ||
            (State.BalancerId is not null && State.BalancerId != owned.BalancerId) ||
            (State.BalancerId is null && owned.BalancerId is not null && pending != "balancer"))
            throw Conflict("Regional routing provider inventory differs from saved ownership.");

        foreach (var (key, id) in owned.PoolIdsByPlacement)
            if ((!State.Pools.TryGetValue(key, out var pool) || pool.Id != id) && pending != "pool:" + key)
                throw Conflict("A regional pool is not registered to its saved placement.");
        foreach (var (key, pool) in State.Pools.ToArray())
        {
            if (pool.Id is not { } id || owned.PoolIdsByPlacement.GetValueOrDefault(key) == id)
                continue;
            if (!pool.PendingDelete || !State.CanDeletePool(pool) || !await PoolAbsentAsync(id, ct))
                throw Conflict("A saved regional pool is missing or was replaced.");
            State.Pools.Remove(key);
            if (recover)
                await SaveAsync(ct);
        }

        if (pending is null)
            return;
        if (pending == "monitor" && owned.MonitorIds.Count == 1)
            State.MonitorId = owned.MonitorIds[0];
        else if (pending == "balancer" && owned.BalancerId is not null)
            State.BalancerId = owned.BalancerId;
        else if (pending.StartsWith("pool:", StringComparison.Ordinal) &&
                 State.Pools.TryGetValue(pending[5..], out var pendingPool) &&
                 owned.PoolIdsByPlacement.TryGetValue(pending[5..], out var poolId))
            pendingPool.Id = poolId;
        else
            throw new LoadBalancingException(LoadBalancingError.AmbiguousWrite,
                "A previous regional create has not been resolved. No replacement create was attempted.");
        State.PendingCreate = null;
        if (recover)
            await SaveAsync(ct);
    }

    public async Task VerifyConfigurationAsync(CancellationToken ct, bool recover = true)
    {
        if (State.MonitorId is not null && (await provider.GetMonitorAsync(Scope, State.MonitorId, ct)).Spec != State.Monitor)
            throw Conflict("The regional monitor has changed outside Selfrun.");

        foreach (var (key, pool) in State.Pools.Where(x => x.Value.Id is not null))
        {
            var actual = (await provider.GetPoolAsync(Scope, pool.Id!, ct)).Spec;
            if (actual.PlacementKey != key || actual.MonitorId != State.MonitorId || !actual.Enabled ||
                !(actual.CheckRegions ?? ["WNAM"]).SequenceEqual(State.CheckRegions ?? ["WNAM"]))
                throw Conflict("A regional pool or disabled endpoint no longer matches saved ownership.");
            if (pool.PendingEndpoints is { } pending && Matches(actual, pending))
            {
                pool.Endpoints = pending;
                pool.PendingEndpoints = null;
                if (recover)
                    await SaveAsync(ct);
            }
            else if (!Matches(actual, pool.Endpoints))
                throw Conflict("A regional pool or disabled endpoint no longer matches saved ownership.");
        }

        if (State.BalancerId is not null)
        {
            var actual = (await provider.GetBalancerAsync(Scope, State.BalancerId, ct)).Spec;
            if (actual.Policy != State.Policy)
                throw Conflict("The regional balancer differs from saved routing; it was not overwritten.");
            if (State.PendingPublication is { } pending && actual.Enabled &&
                actual.FallbackPoolId == pending.Fallback && actual.PoolIds.SequenceEqual(pending.Pools))
            {
                State.Published = true;
                State.PublishedPools = pending.Pools;
                State.FallbackPoolId = pending.Fallback;
                State.PendingPublication = null;
                if (recover)
                    await SaveAsync(ct);
            }
            else if (actual.Enabled != State.Published || actual.FallbackPoolId != State.FallbackPoolId ||
                !actual.PoolIds.SequenceEqual(State.PublishedPools))
                throw Conflict("The regional balancer differs from saved routing; it was not overwritten.");
        }
    }

    public void VerifyEndpointAdmission(string placementId, string targetId, string address)
    {
        if (!State.DesiredPlacements.Any(p => p.Id == placementId))
            throw Conflict("The target placement is no longer desired.");
        if (State.Pools.Any(x => x.Key != placementId && x.Value.Endpoints.ContainsKey(targetId)))
            throw Conflict("The endpoint moved to another placement.");
        if (State.Pools.TryGetValue(placementId, out var pool))
        {
            if (pool.PendingDelete || pool.Draining.Contains(targetId))
                throw Conflict("An intentional regional drain has not been acknowledged.");
            if (pool.Endpoints.TryGetValue(targetId, out var endpoint) && endpoint.Address != address)
                throw Conflict("The address of the registered regional endpoint changed.");
        }
    }

    public async Task PrepareEndpointAsync(string placementId, string targetId, string address, CancellationToken ct)
    {
        if (State.MonitorId is null)
            await CreateAsync("monitor", async () => State.MonitorId =
                (await provider.CreateMonitorAsync(Scope, State.Monitor, ct)).Id, ct);

        if (!State.Pools.TryGetValue(placementId, out var pool))
            State.Pools.Add(placementId, pool = new RegionalRoutePool());
        if (!pool.Endpoints.ContainsKey(targetId))
        {
            var endpoints = new Dictionary<string, RegionalRouteEndpoint>(pool.Endpoints)
            {
                [targetId] = new(address, true)
            };
            if (pool.Id is null)
            {
                // Record the expected pool contents before POST so an ambiguous create can be recovered exactly.
                pool.Endpoints = endpoints;
                await CreateAsync("pool:" + placementId, async () => pool.Id =
                    (await provider.CreatePoolAsync(Scope, PoolSpec(placementId, endpoints), ct)).Id, ct);
            }
            else
            {
                await UpdateEndpointsAsync(placementId, pool, endpoints, ct);
            }
        }
        else if (!pool.Endpoints[targetId].Enabled)
        {
            await UpdateEndpointsAsync(placementId, pool, new(pool.Endpoints) { [targetId] = new(address, true) }, ct);
        }

    }

    public async Task WaitForHealthyEndpointAsync(string placementId, string targetId, CancellationToken ct)
    {
        var poolId = State.Pools[placementId].Id!;
        var maximumWait = TimeSpan.FromSeconds(Math.Clamp(
            (long)State.Monitor.IntervalSeconds * State.Monitor.ConsecutiveUp + State.Monitor.TimeoutSeconds, 30, 180));
        var started = clock.GetTimestamp();
        var notFoundDelay = TimeSpan.FromSeconds(1);
        do
        {
            await checkFence(ct);
            LoadBalancingPoolHealth health;
            try
            {
                health = await provider.GetPoolHealthAsync(Scope, poolId, ct);
            }
            catch (LoadBalancingException ex) when (ex.Error == LoadBalancingError.NotFound &&
                clock.GetElapsedTime(started) < maximumWait)
            {
                await Task.Delay(notFoundDelay, clock, ct);
                notFoundDelay = TimeSpan.FromSeconds(Math.Min(notFoundDelay.TotalSeconds * 2, 10));
                continue;
            }
            var endpoint = health.Endpoints.GetValueOrDefault(targetId);
            if (health.Health == LoadBalancingHealth.Healthy && endpoint == LoadBalancingHealth.Healthy)
                return;
            if (endpoint is LoadBalancingHealth.Unhealthy or LoadBalancingHealth.Disabled ||
                health.Health == LoadBalancingHealth.Unhealthy || clock.GetElapsedTime(started) >= maximumWait)
                break;
            await Task.Delay(TimeSpan.FromSeconds(10), clock, ct);
        } while (true);
        throw new LoadBalancingException(LoadBalancingError.Unavailable,
            "The regional endpoint is not healthy at the provider. Existing routing was not replaced.");
    }

    public async Task PublishEndpointAsync(string placementId, CancellationToken ct)
    {
        var poolId = State.Pools[placementId].Id!;
        var ordered = State.DesiredPlacements.Select(p => State.Pools.GetValueOrDefault(p.Id)?.Id)
            .OfType<string>().Where(id => id == poolId || State.PublishedPools.Contains(id, StringComparer.Ordinal))
            .Concat(State.PublishedPools).Distinct(StringComparer.Ordinal).ToList();
        // Keep an established fallback until a specific healthy replacement is verified.
        var fallback = State.FallbackPoolId ?? poolId;

        if (State.BalancerId is null)
        {
            State.PublishedPools = ordered;
            State.FallbackPoolId = fallback;
            await CreateAsync("balancer", async () => State.BalancerId =
                (await provider.CreateBalancerAsync(Scope, new(State.Policy, ordered, fallback, Enabled: false), ct)).Id, ct);
        }
        await PublishAsync(ordered, fallback, ct);
    }

    public async Task<IReadOnlyList<RegionalServingOrigin>> ServingAsync(CancellationToken ct)
    {
        var result = new List<RegionalServingOrigin>();
        if (!State.Published)
            return result;
        foreach (var pool in State.Pools.Values.Where(p => p.Id is not null && State.PublishedPools.Contains(p.Id)))
        {
            var config = await provider.GetPoolAsync(Scope, pool.Id!, ct);
            var health = await provider.GetPoolHealthAsync(Scope, pool.Id!, ct);
            foreach (var endpoint in config.Spec.Endpoints.Where(x => x.Enabled))
                result.Add(new(endpoint.Name, Scope.Hostname, health.Health == LoadBalancingHealth.Healthy &&
                    health.Endpoints.GetValueOrDefault(endpoint.Name) == LoadBalancingHealth.Healthy));
        }
        return result;
    }

    public async Task DisableEndpointAsync(string targetId, CancellationToken ct)
    {
        var pool = State.Pools.Values.SingleOrDefault(p => p.Endpoints.ContainsKey(targetId));
        if (pool?.Id is null)
            return;
        // Persist drain intent before the write. Recovery always completes the disable, never re-enables it.
        if (pool.Draining.Add(targetId))
            await SaveAsync(ct);
        if (pool.Endpoints[targetId].Enabled)
        {
            if (State.PublishedPools.Contains(pool.Id) && !pool.Endpoints.Any(x => x.Key != targetId && x.Value.Enabled))
            {
                var serving = await ServingAsync(ct);
                var pools = State.PublishedPools.Where(id => id != pool.Id).ToList();
                var replacement = pools.FirstOrDefault(id =>
                    State.Pools.Values.Any(candidate => candidate.Id == id && candidate.Endpoints.Keys.Any(target =>
                        serving.Any(origin => origin.TargetId == target && origin.Healthy))));
                if (replacement is null)
                    throw Conflict("No verified healthy fallback pool can replace the draining fallback.");
                await PublishAsync(pools, pool.Id == State.FallbackPoolId ? replacement : State.FallbackPoolId!, ct);
            }
            var placementId = State.Pools.Single(x => x.Value == pool).Key;
            var endpoints = new Dictionary<string, RegionalRouteEndpoint>(pool.Endpoints)
            {
                [targetId] = pool.Endpoints[targetId] with { Enabled = false }
            };
            await UpdateEndpointsAsync(placementId, pool, endpoints, ct, targetId);
        }
    }

    public async Task AcknowledgeDrainAsync(string targetId, CancellationToken ct)
    {
        var pool = State.Pools.Values.SingleOrDefault(p => p.Draining.Contains(targetId));
        if (pool is not null)
        {
            pool.Draining.Remove(targetId);
            await SaveAsync(ct);
        }
    }

    public async Task RemoveWithdrawnEndpointAsync(string targetId, CancellationToken ct)
    {
        var (key, pool) = State.Pools.SingleOrDefault(x => x.Value.Endpoints.ContainsKey(targetId));
        if (pool?.Id is not { } id)
            return;
        if (pool.Endpoints[targetId].Enabled || pool.Draining.Contains(targetId))
            throw Conflict("Only an acknowledged, disabled regional endpoint can be removed.");

        if (pool.Endpoints.Count > 1)
        {
            var endpoints = new Dictionary<string, RegionalRouteEndpoint>(pool.Endpoints);
            endpoints.Remove(targetId);
            await UpdateEndpointsAsync(key, pool, endpoints, ct);
            return;
        }

        if (!State.CanDeletePool(pool))
            throw Conflict("The empty regional pool still has a routing reference or unconfirmed change.");
        pool.PendingDelete = true;
        await SaveAsync(ct);
        await checkFence(ct);
        await provider.DeletePoolAsync(Scope, id, ct);
        if (!await PoolAbsentAsync(id, ct))
            throw new LoadBalancingException(LoadBalancingError.AmbiguousWrite,
                "The provider has not confirmed regional pool deletion.");
        State.Pools.Remove(key);
        await SaveAsync(ct);
    }

    private async Task<bool> PoolAbsentAsync(string poolId, CancellationToken ct)
    {
        try { await provider.GetPoolAsync(Scope, poolId, ct); }
        catch (LoadBalancingException ex) when (ex.Error == LoadBalancingError.NotFound) { return true; }
        return false;
    }

    public async Task SaveAsync(CancellationToken ct)
    {
        row.StateJson = JsonSerializer.Serialize(State);
        await persist(ct);
    }

    private LoadBalancingPoolSpec PoolSpec(string placementId, Dictionary<string, RegionalRouteEndpoint> endpoints) =>
        new(placementId, State.MonitorId!, endpoints.Select(x => new LoadBalancingEndpoint(x.Key, x.Value.Address, x.Value.Enabled)).ToArray(),
            CheckRegions: State.CheckRegions);

    private async Task PublishAsync(List<string> pools, string fallback, CancellationToken ct)
    {
        if (State.Published && State.FallbackPoolId == fallback && State.PublishedPools.SequenceEqual(pools))
            return;
        if (State.PendingPublication is { } pending && (pending.Fallback != fallback || !pending.Pools.SequenceEqual(pools)))
            throw Conflict("Another regional publication is awaiting reconciliation.");
        State.PendingPublication = new(pools, fallback);
        await SaveAsync(ct);
        await checkFence(ct);
        try
        {
            await provider.UpdateBalancerAsync(Scope, State.BalancerId!, new(State.Policy, pools, fallback), ct);
        }
        catch (LoadBalancingException ex) when (DefinitelyRejected(ex.Error))
        {
            State.PendingPublication = null;
            await SaveAsync(ct);
            throw;
        }
        State.Published = true;
        State.PublishedPools = pools;
        State.FallbackPoolId = fallback;
        State.PendingPublication = null;
        await SaveAsync(ct);
    }

    private static bool Matches(LoadBalancingPoolSpec actual, Dictionary<string, RegionalRouteEndpoint> endpoints) =>
        actual.Endpoints.Count == endpoints.Count && actual.Endpoints.All(x =>
            endpoints.TryGetValue(x.Name, out var saved) && saved.Address == x.Address && saved.Enabled == x.Enabled);

    private async Task UpdateEndpointsAsync(string placementId, RegionalRoutePool pool,
        Dictionary<string, RegionalRouteEndpoint> endpoints, CancellationToken ct, string? disableTarget = null)
    {
        if (pool.PendingEndpoints is { } pending &&
            (pending.Count != endpoints.Count || pending.Any(pair => endpoints.GetValueOrDefault(pair.Key) != pair.Value)))
            throw Conflict("Another regional membership update is awaiting reconciliation.");
        pool.PendingEndpoints = endpoints;
        await SaveAsync(ct);
        await checkFence(ct);
        try
        {
            if (disableTarget is null)
            {
                var updated = await provider.UpdatePoolAsync(Scope, pool.Id!, PoolSpec(placementId, endpoints), ct);
                if (!Matches(updated.Spec, endpoints))
                    throw new LoadBalancingException(LoadBalancingError.AmbiguousWrite,
                        "The provider did not confirm the requested regional endpoints.");
            }
            else
                await provider.SetEndpointEnabledAsync(Scope, pool.Id!, disableTarget, enabled: false, ct);
        }
        catch (LoadBalancingException ex) when (DefinitelyRejected(ex.Error))
        {
            pool.PendingEndpoints = null;
            await SaveAsync(ct);
            throw;
        }
        pool.Endpoints = endpoints;
        pool.PendingEndpoints = null;
        await SaveAsync(ct);
    }

    private async Task CreateAsync(string marker, Func<Task> create, CancellationToken ct)
    {
        State.PendingCreate = marker;
        await SaveAsync(ct);
        await checkFence(ct);
        try
        {
            await create();
        }
        catch (LoadBalancingException ex) when (DefinitelyRejected(ex.Error))
        {
            State.PendingCreate = null;
            if (marker.StartsWith("pool:", StringComparison.Ordinal))
                State.Pools.Remove(marker[5..]);
            await SaveAsync(ct);
            throw;
        }
        State.PendingCreate = null;
        await SaveAsync(ct);
    }

    private static bool DefinitelyRejected(LoadBalancingError error) => error is LoadBalancingError.Configuration
        or LoadBalancingError.Conflict or LoadBalancingError.Rejected or LoadBalancingError.PermissionDenied
        or LoadBalancingError.LimitExceeded or LoadBalancingError.CapabilityUnavailable or LoadBalancingError.RateLimited;

    private static LoadBalancingException Conflict(string message) => new(LoadBalancingError.Conflict, message);
}
