using Selfrun.Common.Providers.LoadBalancing;

namespace Selfrun.Worker.Pipeline.Regional;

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
}

internal sealed record RegionalRoutePlacement(string Id, int Targets);
internal sealed record RegionalRoutePublication(List<string> Pools, string Fallback);

internal sealed class RegionalRoutePool
{
    public string? Id { get; set; }
    public Dictionary<string, RegionalRouteEndpoint> Endpoints { get; set; } = [];
    public Dictionary<string, RegionalRouteEndpoint>? PendingEndpoints { get; set; }
    public HashSet<string> Draining { get; set; } = [];
}

internal sealed record RegionalRouteEndpoint(string Address, bool Enabled);

internal sealed class RegionalRoutingOptions
{
    public const string SectionName = "Worker:RegionalRouting";

    // This is an operator assertion, not automatic certificate/firewall provisioning.
    public bool OriginIngressQualified { get; set; }
    public LoadBalancingSteeringPolicy? Policy { get; set; }
    public LoadBalancingApproval? Approval { get; set; }
    public FreshStagingLaunchOptions FreshStagingLaunch { get; set; } = new();
}

internal sealed class FreshStagingLaunchOptions
{
    public bool Enabled { get; set; }
    public string? OrganizationId { get; set; }
    public string? EnvironmentId { get; set; }

    public bool Matches(RegionalRolloutFence fence) =>
        Enabled && !string.IsNullOrWhiteSpace(OrganizationId) && !string.IsNullOrWhiteSpace(EnvironmentId) &&
        OrganizationId == fence.OrganizationId && EnvironmentId == fence.AppId;
}
