using Selfrun.Common.Providers.LoadBalancing;

namespace Selfrun.Worker.Pipeline.Regional;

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
