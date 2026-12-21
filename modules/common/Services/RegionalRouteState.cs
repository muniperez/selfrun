using Selfrun.Common.Providers.LoadBalancing;

namespace Selfrun.Common.Services;

internal sealed class RegionalRouteState
{
    public string? MonitorId { get; set; }
    public string? BalancerId { get; set; }
    public string? PendingCreate { get; set; }
    public LoadBalancingSteeringPolicy Policy { get; set; }
    public LoadBalancingMonitorSpec Monitor { get; set; } = null!;
    public List<RegionalRoutePlacement> DesiredPlacements { get; set; } = [];
    public Dictionary<string, RegionalRoutePool> Pools { get; set; } = [];
    public List<string> PublishedPools { get; set; } = [];
    public string? FallbackPoolId { get; set; }
    public bool Published { get; set; }
    public RegionalRoutePublication? PendingPublication { get; set; }

    public string[]? CheckRegions => Policy == LoadBalancingSteeringPolicy.Dynamic ? ["ALL_REGIONS"] : null;

    public bool CanDeletePool(RegionalRoutePool pool) =>
        pool.Id is { } id && pool.Endpoints.Count == 1 && !pool.Endpoints.Values.Single().Enabled &&
        pool.Draining.Count == 0 && pool.PendingEndpoints is null && PendingPublication is null &&
        FallbackPoolId != id && !PublishedPools.Contains(id, StringComparer.Ordinal);
}

internal sealed record RegionalRoutePlacement(string Id, int Targets);
internal sealed record RegionalRoutePublication(List<string> Pools, string Fallback);

internal sealed class RegionalRoutePool
{
    public string? Id { get; set; }
    public Dictionary<string, RegionalRouteEndpoint> Endpoints { get; set; } = [];
    public Dictionary<string, RegionalRouteEndpoint>? PendingEndpoints { get; set; }
    public HashSet<string> Draining { get; set; } = [];
    public bool PendingDelete { get; set; }
}

internal sealed record RegionalRouteEndpoint(string Address, bool Enabled);
