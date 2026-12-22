namespace Selfrun.Common.Providers.LoadBalancing;

public enum LoadBalancingSteeringPolicy { Dynamic, OrderedFailover }
public enum LoadBalancingHealth { Unknown, Healthy, Unhealthy, Disabled }
public enum LoadBalancingError
{
    Configuration, PermissionDenied, CapabilityUnavailable, LimitExceeded, Conflict,
    NotFound, RateLimited, Rejected, Unavailable, InvalidResponse, AmbiguousWrite
}

public sealed class LoadBalancingException(
    LoadBalancingError error, string message, TimeSpan? retryAfter = null) : Exception(message)
{
    public LoadBalancingError Error { get; } = error;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public sealed record LoadBalancingScope(string ZoneId, string AccountId, string Hostname, Guid OwnerId);
public sealed record LoadBalancingMonitorSpec(
    string Path, int IntervalSeconds = 60, int TimeoutSeconds = 5, int ConsecutiveUp = 2, int ConsecutiveDown = 2);
public sealed record LoadBalancingEndpoint(string Name, string Address, bool Enabled = true);
public sealed record LoadBalancingPoolSpec(
    string PlacementKey, string MonitorId, IReadOnlyList<LoadBalancingEndpoint> Endpoints, bool Enabled = true,
    IReadOnlyList<string>? CheckRegions = null);
public sealed record LoadBalancingBalancerSpec(
    LoadBalancingSteeringPolicy Policy, IReadOnlyList<string> PoolIds, string FallbackPoolId, bool Enabled = true,
    IReadOnlyList<string>? KnownDnsRecordIds = null);

// Account-specific entitlements and token grants verified by the operator in Cloudflare.
public sealed record LoadBalancingApproval(
    string ZoneId, string AccountId, bool SubscriptionActive, bool BillableConfigurationApproved,
    bool ZoneBalancerWriteGranted, bool AccountMonitorsAndPoolsWriteGranted, bool DynamicSteeringAvailable,
    int MaxBalancers, int MaxMonitors, int MaxPools, int MaxEndpoints, int MaxEndpointsPerPool,
    int MinimumMonitorIntervalSeconds, int MaxMonitorRegions = 1, bool AllMonitorRegionsAvailable = false);
public sealed record LoadBalancingPreflight(
    LoadBalancingApproval Approval, LoadBalancingSteeringPolicy Policy, LoadBalancingMonitorSpec Monitor,
    int AdditionalBalancers, int AdditionalMonitors, int AdditionalPools, int AdditionalEndpoints,
    int LargestDesiredPool, IReadOnlyList<string>? KnownDnsRecordIds = null, IReadOnlyList<string>? CheckRegions = null);
public sealed record LoadBalancingMonitor(string Id, LoadBalancingMonitorSpec Spec);
public sealed record LoadBalancingPool(string Id, LoadBalancingPoolSpec Spec);
public sealed record LoadBalancingBalancer(string Id, LoadBalancingBalancerSpec Spec);
public sealed record LoadBalancingPoolHealth(string PoolId, IReadOnlyDictionary<string, LoadBalancingHealth> Endpoints,
    LoadBalancingHealth Health = LoadBalancingHealth.Unknown);
public sealed record LoadBalancingResources(
    IReadOnlyList<string> MonitorIds, IReadOnlyDictionary<string, string> PoolIdsByPlacement,
    string? BalancerId);

public interface ILoadBalancingProvider
{
    Task<LoadBalancingScope> ResolveScopeAsync(string hostname, Guid ownerId, CancellationToken ct);

    /// <summary>Read-only. Required before provisioning or changes that expand the approved configuration.</summary>
    Task PreflightAsync(LoadBalancingScope scope, LoadBalancingPreflight request, CancellationToken ct);

    /// <summary>Finds only deterministic ownership markers. Absence does not make an ambiguous POST safe to replay.</summary>
    Task<LoadBalancingResources> FindOwnedResourcesAsync(LoadBalancingScope scope, CancellationToken ct);

    Task<LoadBalancingMonitor> CreateMonitorAsync(LoadBalancingScope scope, LoadBalancingMonitorSpec spec, CancellationToken ct);
    Task<LoadBalancingMonitor> GetMonitorAsync(LoadBalancingScope scope, string monitorId, CancellationToken ct);
    Task<LoadBalancingMonitor> UpdateMonitorAsync(LoadBalancingScope scope, string monitorId, LoadBalancingMonitorSpec spec, CancellationToken ct);
    Task DeleteMonitorAsync(LoadBalancingScope scope, string monitorId, CancellationToken ct);

    Task<LoadBalancingPool> CreatePoolAsync(LoadBalancingScope scope, LoadBalancingPoolSpec spec, CancellationToken ct);
    Task<LoadBalancingPool> GetPoolAsync(LoadBalancingScope scope, string poolId, CancellationToken ct);
    Task<LoadBalancingPool> UpdatePoolAsync(LoadBalancingScope scope, string poolId, LoadBalancingPoolSpec spec, CancellationToken ct);
    Task DeletePoolAsync(LoadBalancingScope scope, string poolId, CancellationToken ct);
    Task<LoadBalancingPoolHealth> GetPoolHealthAsync(LoadBalancingScope scope, string poolId, CancellationToken ct);

    /// <summary>Confirms provider configuration only, not edge propagation or completion of connection draining.</summary>
    Task SetEndpointEnabledAsync(LoadBalancingScope scope, string poolId, string endpointName, bool enabled, CancellationToken ct);

    Task<LoadBalancingBalancer> CreateBalancerAsync(LoadBalancingScope scope, LoadBalancingBalancerSpec spec, CancellationToken ct);
    Task<LoadBalancingBalancer> GetBalancerAsync(LoadBalancingScope scope, string balancerId, CancellationToken ct);
    Task<LoadBalancingBalancer> UpdateBalancerAsync(LoadBalancingScope scope, string balancerId, LoadBalancingBalancerSpec spec, CancellationToken ct);
    Task DeleteBalancerAsync(LoadBalancingScope scope, string balancerId, CancellationToken ct);
}
