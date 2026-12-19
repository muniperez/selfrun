using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers.LoadBalancing;
using Selfrun.Common.Services;

namespace Selfrun.Worker.Pipeline.Regional;

// An implementation must observe edge withdrawal and allow the qualified connection-drain window.
// A Cloudflare configuration read-back alone does not implement this contract.
internal interface IRegionalEdgeDrain
{
    Task EnsureAvailableAsync(CancellationToken ct);
    Task WaitAsync(LoadBalancingScope scope, string targetId, CancellationToken ct);
}

internal sealed class RegionalTraffic(
    SelfrunDbContext db, DeploymentPreparationService preparations, ILoadBalancingProvider provider,
    IRegionalOriginProbe probe, IOptions<RegionalRoutingOptions> options, IOptions<ManagedDomainOptions> domains,
    IRegionalOriginIngress ingress, IRegionalEdgeDrain? edgeDrain = null, TimeProvider? clock = null) : IRegionalTraffic
{
    // Only the worker scope that reserved the empty routes may continue this attempt.
    private RegionalRolloutFence? _freshLaunch;

    public async Task<bool> EnsureReadyAsync(RegionalRolloutFence fence, IReadOnlyList<RegionalServiceHost> hosts, CancellationToken ct,
        Func<IReadOnlyList<DeploymentTarget>, CancellationToken, Task>? checkFreshProviderTargets = null)
    {
        var config = options.Value;
        if (!domains.Value.ManageDnsRecords || !config.OriginIngressQualified ||
            config.Policy is not { } policy || !Enum.IsDefined(policy) || config.Approval is not { } approval)
            throw Blocked("Regional routing requires managed DNS, explicit steering and billing approval, and qualified origin ingress.");
        if (edgeDrain is not null)
            await edgeDrain.EnsureAvailableAsync(ct);
        else if (!config.FreshStagingLaunch.Matches(fence) || checkFreshProviderTargets is null)
            throw Blocked("Regional routing requires a qualified edge drain outside an explicitly scoped fresh staging launch.");

        await using var held = await LockAsync(fence, ct);
        await CheckFenceAsync(fence, ct);
        var bindings = await ResolveBindingsAsync(fence, hosts, ct);
        if (edgeDrain is null)
        {
            var freshTargets = await RequireFreshEnvironmentAsync(fence, bindings, ct);
            await checkFreshProviderTargets!(freshTargets, ct);
        }
        var placements = await db.DeploymentTargets.AsNoTracking()
            .Where(x => x.DeploymentId == fence.DeploymentId && x.AppId == fence.AppId &&
                x.OrganizationId == fence.OrganizationId && x.PlacementRevision == fence.PlacementRevision)
            .GroupBy(x => new { x.PlacementId, x.PlacementPosition })
            .OrderBy(g => g.Key.PlacementPosition)
            .Select(g => new RegionalRoutePlacement(g.Key.PlacementId, g.Count())).ToListAsync(ct);
        if (placements.Count == 0)
            throw Blocked("No current placement targets are available for regional routing.");

        await ingress.PrepareAsync(hosts, ct);
        var existing = await ReadRowsAsync(fence, ct);
        if (existing.Any(row => !bindings.Any(binding => binding.Id == row.BindingId && binding.Hostname == row.Hostname)))
            throw Blocked("An existing regional hostname was removed or replaced without a verified cutover.");

        var plans = new List<(RegionalHostnameRoute Row, RegionalRouteReconciler Route, bool New)>();
        foreach (var (host, binding) in hosts.Zip(bindings))
        {
            var row = existing.SingleOrDefault(r => r.Hostname == host.Hostname);
            var ownerId = row?.OwnerId ?? Guid.NewGuid();
            var scope = await provider.ResolveScopeAsync(host.Hostname, ownerId, ct);
            if (scope.Hostname != host.Hostname || scope.OwnerId != ownerId ||
                (row is not null && (row.ZoneId != scope.ZoneId || row.AccountId != scope.AccountId || row.BindingId != binding.Id)))
                throw Blocked("The managed Cloudflare scope changed; resources in either scope were not touched.");
            var isNew = row is null;
            var monitor = new LoadBalancingMonitorSpec(host.ReadinessPath, Math.Max(60, approval.MinimumMonitorIntervalSeconds));
            row ??= new()
            {
                Hostname = binding.Hostname, BindingId = binding.Id, AppId = fence.AppId, OrganizationId = fence.OrganizationId,
                ZoneId = scope.ZoneId, AccountId = scope.AccountId, OwnerId = scope.OwnerId,
                StateJson = JsonSerializer.Serialize(new RegionalRouteState { Policy = policy, Monitor = monitor })
            };
            var route = ForRow(row, fence);
            if (route.State.Policy != policy || route.State.Monitor != monitor)
                throw Blocked("Changing an active route's steering or monitor requires an explicit routing migration.");
            plans.Add((row, route, isNew));
        }

        var addBalancers = plans.Count(p => p.Route.State.BalancerId is null);
        var addMonitors = plans.Count(p => p.Route.State.MonitorId is null);
        var addPools = plans.Sum(p => placements.Count(x => p.Route.State.Pools.GetValueOrDefault(x.Id)?.Id is null));
        // Existing drained endpoints still occupy provider quota. Count exact new target IDs, not a size difference.
        var targets = await db.DeploymentTargets.AsNoTracking().Where(x => x.DeploymentId == fence.DeploymentId &&
            x.AppId == fence.AppId && x.OrganizationId == fence.OrganizationId && x.PlacementRevision == fence.PlacementRevision)
            .Select(x => new { x.PlacementId, x.TargetId }).ToListAsync(ct);
        var addEndpoints = plans.Sum(p => targets.Count(t =>
            !p.Route.State.Pools.TryGetValue(t.PlacementId, out var pool) || !pool.Endpoints.ContainsKey(t.TargetId)));
        var largestPool = plans.SelectMany(p => placements.Select(placement =>
            (p.Route.State.Pools.GetValueOrDefault(placement.Id)?.Endpoints.Keys ?? Enumerable.Empty<string>())
                .Union(targets.Where(t => t.PlacementId == placement.Id).Select(t => t.TargetId)).Count()))
            .DefaultIfEmpty(0).Max();
        foreach (var (_, route, _) in plans)
        {
            // Do not authorize any direct A/AAAA/CNAME record to be shadowed by an initial balancer.
            await provider.PreflightAsync(route.Scope, new(approval, policy, route.State.Monitor, addBalancers,
                addMonitors, addPools, addEndpoints, largestPool, KnownDnsRecordIds: [], CheckRegions: route.State.CheckRegions), ct);
            await route.CheckInventoryAsync(ct, recover: false);
            await route.VerifyConfigurationAsync(ct, recover: false);
        }

        // Reserve only after all read-only checks pass. The row lock shared with legacy DNS writers
        // prevents them from publishing on the same binding after the reservation is committed.
        await preparations.LockedAsync(fence.AppId, async () =>
        {
            await CheckFenceAsync(fence, ct);
            var currentBindings = await ResolveBindingsAsync(fence, hosts, ct);
            if (edgeDrain is null)
            {
                if (!currentBindings.Select(x => x.Id).SequenceEqual(bindings.Select(x => x.Id)))
                    throw FreshEnvironmentRequired();
                await RequireFreshEnvironmentAsync(fence, currentBindings, ct);
            }
            foreach (var (row, route, isNew) in plans)
            {
                if (isNew)
                    db.RegionalHostnameRoutes.Add(row);
                if (row.DeploymentId != fence.DeploymentId || row.OwnershipToken != fence.OwnershipToken)
                    row.Generation++;
                row.DeploymentId = fence.DeploymentId;
                row.OwnershipToken = fence.OwnershipToken;
                row.PlacementRevision = fence.PlacementRevision;
                route.State.DesiredPlacements = placements;
                row.StateJson = JsonSerializer.Serialize(route.State);
            }
            return true;
        }, ct);
        if (edgeDrain is null)
            _freshLaunch = fence;
        return edgeDrain is null;
    }

    public async Task<IReadOnlyList<RegionalServingOrigin>> GetServingAsync(RegionalRolloutFence fence, CancellationToken ct)
    {
        await using var held = await LockAsync(fence, ct);
        await RequireFreshLaunchOwnerAsync(fence, ct);
        var routes = await ReadCurrentRoutesAsync(fence, ct);
        var result = new List<RegionalServingOrigin>();
        foreach (var route in routes)
            result.AddRange(await route.ServingAsync(ct));
        return result;
    }

    public async Task VerifyAndAdmitAsync(RegionalRolloutFence fence, RegionalOrigin origin,
        IReadOnlyList<RegionalServiceHost> hosts, CancellationToken ct)
    {
        await using var held = await LockAsync(fence, ct);
        await RequireFreshLaunchOwnerAsync(fence, ct);
        var routes = await ReadCurrentRoutesAsync(fence, ct);
        await ResolveBindingsAsync(fence, hosts, ct);
        if (routes.Count != hosts.Count || !routes.All(route => hosts.Any(h =>
            h.Hostname == route.Scope.Hostname && h.ReadinessPath == route.State.Monitor.Path)))
            throw Blocked("Regional service hostnames changed after preflight.");
        if (!IPAddress.TryParse(origin.Address, out var address) || address.IsIPv4MappedToIPv6 ||
            !await (from release in db.DeploymentTargets
                    join target in db.EnvironmentTargets on release.TargetId equals target.Id
                    join server in db.ServerInstances on target.ServerInstanceId equals server.Id
                    where release.DeploymentId == fence.DeploymentId && release.PlacementRevision == fence.PlacementRevision &&
                        release.TargetId == origin.TargetId && release.PlacementId == origin.PlacementId &&
                        release.AppId == fence.AppId && release.OrganizationId == fence.OrganizationId &&
                        release.Status == RegionalTargetStatuses.Verifying &&
                        target.AppId == fence.AppId && target.OrganizationId == fence.OrganizationId &&
                        target.PlacementId == origin.PlacementId && target.Desired &&
                        server.AppId == fence.AppId && server.OrganizationId == fence.OrganizationId &&
                        server.Status != ServerInstance.RetiredStatus && server.IpAddress == origin.Address
                    select server.Id).AnyAsync(ct))
            throw Blocked("The exact address and placement are not registered to the current regional target.");
        foreach (var host in hosts)
            await probe.VerifyAsync(host.Hostname, host.ReadinessPath, address, ct);
        var addBalancers = routes.Count(route => route.State.BalancerId is null);
        var addMonitors = routes.Count(route => route.State.MonitorId is null);
        var addPools = routes.Count(route => route.State.Pools.GetValueOrDefault(origin.PlacementId)?.Id is null);
        var addEndpoints = routes.Count(route =>
            route.State.Pools.GetValueOrDefault(origin.PlacementId)?.Endpoints.ContainsKey(origin.TargetId) != true);
        foreach (var route in routes)
        {
            route.VerifyEndpointAdmission(origin.PlacementId, origin.TargetId, address.ToString());
            await PreWriteAsync(route, ct, addBalancers, addMonitors, addPools, addEndpoints,
                additionalEndpointPlacementId: origin.PlacementId);
        }
        foreach (var route in routes)
            await route.PrepareEndpointAsync(origin.PlacementId, origin.TargetId, address.ToString(), ct);
        foreach (var route in routes)
            await route.WaitForHealthyEndpointAsync(origin.PlacementId, origin.TargetId, ct);
        foreach (var route in routes)
            await route.PublishEndpointAsync(origin.PlacementId, ct);
    }

    public async Task WithdrawAsync(RegionalRolloutFence fence, string targetId, CancellationToken ct)
    {
        var drain = edgeDrain ?? throw Blocked("Regional edge withdrawal is not qualified.");
        await using var held = await LockAsync(fence, ct);
        var routes = await ReadCurrentRoutesAsync(fence, ct);
        if (!await db.EnvironmentTargets.AsNoTracking().AnyAsync(x => x.Id == targetId && x.AppId == fence.AppId &&
                x.OrganizationId == fence.OrganizationId && x.Status == RegionalTargetStatuses.Draining, ct))
            throw Blocked("The target is not in the current regional drain phase.");
        var affected = routes.Where(r => r.State.Published &&
            r.State.Pools.Values.Any(p => p.Endpoints.ContainsKey(targetId))).ToList();
        foreach (var route in affected)
        {
            if (!(await route.ServingAsync(ct)).Any(x => x.TargetId != targetId && x.Healthy))
                throw Blocked("Withdrawal would leave a service without a verified healthy origin.");
            await PreWriteAsync(route, ct);
        }
        foreach (var route in affected)
        {
            await route.DisableEndpointAsync(targetId, ct);
            await drain.WaitAsync(route.Scope, targetId, ct);
            await CheckFenceAsync(fence, ct);
            await route.AcknowledgeDrainAsync(targetId, ct);
        }
    }

    private async Task PreWriteAsync(RegionalRouteReconciler route, CancellationToken ct,
        int additionalBalancers = 0, int additionalMonitors = 0, int additionalPools = 0, int additionalEndpoints = 0,
        string? additionalEndpointPlacementId = null)
    {
        var config = options.Value;
        if (!domains.Value.ManageDnsRecords || !config.OriginIngressQualified || config.Approval is not { } approval ||
            config.Policy != route.State.Policy)
            throw Blocked("Regional routing approval changed after preflight.");
        var desiredPlacementIds = route.State.DesiredPlacements.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        var largest = route.State.DesiredPlacements.Select(placement =>
                Math.Max(placement.Targets,
                    (route.State.Pools.GetValueOrDefault(placement.Id)?.Endpoints.Count ?? 0) +
                    (placement.Id == additionalEndpointPlacementId && additionalEndpoints > 0 ? 1 : 0)))
            .Concat(route.State.Pools.Where(pool => !desiredPlacementIds.Contains(pool.Key))
                .Select(pool => pool.Value.Endpoints.Count))
            .DefaultIfEmpty(0).Max();
        await provider.PreflightAsync(route.Scope, new(approval, route.State.Policy, route.State.Monitor,
            additionalBalancers, additionalMonitors, additionalPools, additionalEndpoints, largest,
            KnownDnsRecordIds: [], CheckRegions: route.State.CheckRegions), ct);
    }

    private Task<IAsyncDisposable> LockAsync(RegionalRolloutFence fence, CancellationToken ct) =>
        RetainedAddressAdmissionLock.AcquireAsync(db, $"regional-routing:{fence.AppId}", ct);

    private async Task CheckFenceAsync(RegionalRolloutFence fence, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fence.OwnershipToken) ||
            !await db.Deployments.AsNoTracking().AnyAsync(d => d.Id == fence.DeploymentId && d.AppId == fence.AppId &&
                d.OrganizationId == fence.OrganizationId && d.OwnershipToken == fence.OwnershipToken &&
                d.Status != DeploymentStatus.Succeeded && d.Status != DeploymentStatus.Failed && d.Status != DeploymentStatus.Canceled &&
                d.CancellationRequestedAt == null && d.App.DeletionStatus == null, ct) ||
            !await db.EnvironmentPlacementConfigurations.AsNoTracking().AnyAsync(x => x.AppId == fence.AppId &&
                x.OrganizationId == fence.OrganizationId && x.Revision == fence.PlacementRevision, ct))
            throw Blocked("The regional rollout no longer owns this environment generation.");
    }

    private async Task<List<DeploymentTarget>> RequireFreshEnvironmentAsync(RegionalRolloutFence fence,
        IReadOnlyList<Domain> bindings, CancellationToken ct)
    {
        await RequireSoleDeploymentAsync(fence, ct);
        var bindingIds = bindings.Select(x => x.Id).ToArray();
        if (!options.Value.FreshStagingLaunch.Matches(fence) ||
            await db.RegionalHostnameRoutes.AsNoTracking().AnyAsync(x => x.AppId == fence.AppId, ct) ||
            await db.ServerInstances.AsNoTracking().AnyAsync(x => x.AppId == fence.AppId, ct) ||
            await db.RuntimeServers.AsNoTracking().AnyAsync(x => x.AppId == fence.AppId, ct) ||
            await db.Deployments.AsNoTracking().AnyAsync(x => x.Id == fence.DeploymentId &&
                (x.WebsiteUrl != null || x.ProviderCreationAttempted), ct) ||
            await db.Domains.AsNoTracking().AnyAsync(x => x.AppId == fence.AppId &&
                (!bindingIds.Contains(x.Id) || x.TargetIp != null || x.LastAppliedAt != null ||
                 x.Status != DomainBindingService.StatusPendingApply || x.DnsStatus != DomainBindingService.DnsPending ||
                 x.ApplyStatus != DomainBindingService.ApplyPending || x.SslStatus != DomainBindingService.SslPending), ct))
            throw FreshEnvironmentRequired();

        var targets = await db.EnvironmentTargets.AsNoTracking().Where(x => x.AppId == fence.AppId).ToListAsync(ct);
        var snapshots = await db.DeploymentTargets.AsNoTracking().Where(x => x.AppId == fence.AppId ||
            x.DeploymentId == fence.DeploymentId).ToListAsync(ct);
        if (targets.Count == 0 || targets.Count != snapshots.Count ||
            targets.Any(x => x.OrganizationId != fence.OrganizationId || !x.Desired || x.ServerInstanceId != null ||
                x.ServingDeploymentId != null || x.Status != RegionalTargetStatuses.Pending || x.Health != RegionalTargetHealth.Unknown) ||
            snapshots.Any(x => x.AppId != fence.AppId || x.OrganizationId != fence.OrganizationId ||
                x.DeploymentId != fence.DeploymentId || x.PlacementRevision != fence.PlacementRevision ||
                x.Status != RegionalTargetStatuses.Pending || x.FailureCode != null) ||
            !targets.Select(x => (x.Id, x.PlacementId)).ToHashSet().SetEquals(snapshots.Select(x => (x.TargetId, x.PlacementId))))
            throw FreshEnvironmentRequired();
        return snapshots;
    }

    private async Task RequireFreshLaunchOwnerAsync(RegionalRolloutFence fence, CancellationToken ct)
    {
        if (edgeDrain is not null)
            return;
        if (_freshLaunch != fence || !options.Value.FreshStagingLaunch.Matches(fence))
            throw FreshEnvironmentRequired();
        await RequireSoleDeploymentAsync(fence, ct);
    }

    private async Task RequireSoleDeploymentAsync(RegionalRolloutFence fence, CancellationToken ct)
    {
        if (await db.Deployments.AsNoTracking().AnyAsync(x => x.AppId == fence.AppId && x.Id != fence.DeploymentId, ct))
            throw FreshEnvironmentRequired();
    }

    private async Task<List<Domain>> ResolveBindingsAsync(RegionalRolloutFence fence, IReadOnlyList<RegionalServiceHost> hosts,
        CancellationToken ct)
    {
        if (hosts.Count == 0 || hosts.Select(h => h.Hostname).Distinct(StringComparer.Ordinal).Count() != hosts.Count)
            throw Blocked("Regional routing requires nonempty, unique public hostnames.");
        var result = new List<Domain>();
        foreach (var host in hosts)
        {
            _ = RegionalOriginProbe.ReadinessUri(host.Hostname, host.ReadinessPath);
            if (!domains.Value.Contains(host.Hostname))
                throw Blocked("Regional routing only supports the instance-managed Cloudflare domain.");
            var binding = await db.Domains.AsNoTracking().SingleOrDefaultAsync(x => x.Hostname == host.Hostname, ct);
            if (binding is null || binding.AppId != fence.AppId || binding.OrganizationId != fence.OrganizationId ||
                binding.Kind != DomainBindingService.KindSelfrunSubdomain ||
                binding.Status == DomainBindingService.StatusDisabled || binding.ServiceName != host.ServiceName ||
                !await db.DeploymentServices.AsNoTracking().AnyAsync(x => x.DeploymentId == fence.DeploymentId &&
                    x.Name == host.ServiceName && x.Public &&
                    (x.HealthPath == host.ReadinessPath || (x.HealthPath.Trim() == "" && host.ReadinessPath == "/health")), ct))
                throw Blocked("The regional hostname does not match a current managed public service.");
            result.Add(binding);
        }
        return result;
    }

    private Task<List<RegionalHostnameRoute>> ReadRowsAsync(RegionalRolloutFence fence, CancellationToken ct) =>
        db.RegionalHostnameRoutes.Where(x => x.AppId == fence.AppId && x.OrganizationId == fence.OrganizationId)
            .OrderBy(x => x.Hostname).ToListAsync(ct);

    private async Task<List<RegionalRouteReconciler>> ReadCurrentRoutesAsync(RegionalRolloutFence fence, CancellationToken ct)
    {
        await CheckFenceAsync(fence, ct);
        var routes = new List<RegionalRouteReconciler>();
        foreach (var row in await ReadRowsAsync(fence, ct))
        {
            if (row.DeploymentId != fence.DeploymentId || row.OwnershipToken != fence.OwnershipToken ||
                row.PlacementRevision != fence.PlacementRevision ||
                !await db.Domains.AsNoTracking().AnyAsync(d => d.Id == row.BindingId && d.Hostname == row.Hostname &&
                    d.AppId == fence.AppId && d.OrganizationId == fence.OrganizationId &&
                    d.Kind == DomainBindingService.KindSelfrunSubdomain && d.Status != DomainBindingService.StatusDisabled, ct))
                throw Blocked("The rollout does not own the current regional hostname generation.");
            var route = ForRow(row, fence);
            if (await provider.ResolveScopeAsync(row.Hostname, row.OwnerId, ct) != route.Scope)
                throw Blocked("The managed Cloudflare scope changed.");
            await route.CheckInventoryAsync(ct);
            await route.VerifyConfigurationAsync(ct);
            routes.Add(route);
        }
        return routes;
    }

    private RegionalRouteReconciler ForRow(RegionalHostnameRoute row, RegionalRolloutFence fence) =>
        new(provider, row, async ct =>
        {
            await CheckFenceAsync(fence, ct);
            await RequireFreshLaunchOwnerAsync(fence, ct);
            if (!await db.RegionalHostnameRoutes.AsNoTracking().AnyAsync(r => r.Hostname == row.Hostname &&
                    r.OwnerId == row.OwnerId && r.Generation == row.Generation && r.OwnershipToken == fence.OwnershipToken, ct) ||
                !await db.Domains.AsNoTracking().AnyAsync(d => d.Id == row.BindingId && d.Hostname == row.Hostname &&
                    d.AppId == row.AppId && d.OrganizationId == row.OrganizationId && d.Status != DomainBindingService.StatusDisabled, ct))
                throw Blocked("The saved regional hostname changed before the provider write.");
        }, ct => db.SaveChangesAsync(ct), clock ?? TimeProvider.System);

    private static LoadBalancingException Blocked(string message) => new(LoadBalancingError.Conflict, message);
    private static LoadBalancingException FreshEnvironmentRequired() =>
        Blocked("Fresh staging launch requires the sole deployment in a clean environment. A started attempt cannot be resumed without qualified edge drain.");
}
