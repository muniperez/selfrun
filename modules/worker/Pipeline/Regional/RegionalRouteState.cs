using Selfrun.Common.Providers.LoadBalancing;

namespace Selfrun.Worker.Pipeline.Regional;

internal sealed class RegionalRoutingOptions
{
    public const string SectionName = "Worker:RegionalRouting";

    // This is an operator assertion, not automatic certificate/firewall provisioning.
    public bool OriginIngressQualified { get; set; }
    public LoadBalancingSteeringPolicy? Policy { get; set; }
    public LoadBalancingApproval? Approval { get; set; }
    // Seconds to keep a disabled origin running after Cloudflare confirms it is disabled,
    // so in-flight requests finish before the origin is updated or retired.
    public int EdgeDrainSeconds { get; set; } = 30;
}
