namespace Selfrun.Worker.Pipeline.Regional;

public sealed record RegionalRolloutFence(string OrganizationId, string AppId, string DeploymentId,
    string OwnershipToken, long PlacementRevision);

public sealed record RegionalServiceHost(string ServiceName, string Hostname, string ReadinessPath);

public sealed record RegionalServingOrigin(string TargetId, string Hostname, bool Healthy);

public sealed record RegionalOrigin(string TargetId, string PlacementId, string Address);

public interface IRegionalTraffic
{
    // Preflight makes no provider writes. It reserves the environment's routes for this rollout.
    Task EnsureReadyAsync(RegionalRolloutFence fence, IReadOnlyList<RegionalServiceHost> hosts, CancellationToken ct);

    // Include all published origins. Unknown health is not healthy;
    // unknown membership must fail, not return an empty or partial set.
    Task<IReadOnlyList<RegionalServingOrigin>> GetServingAsync(RegionalRolloutFence fence, CancellationToken ct);

    // Idempotent for retries; preserve healthy capacity and acknowledge edge withdrawal and the bounded drain.
    Task WithdrawAsync(RegionalRolloutFence fence, string targetId, CancellationToken ct);

    Task RemoveWithdrawnOriginAsync(RegionalRolloutFence fence, string targetId, CancellationToken ct);

    // Probe each host directly against the origin (including TLS hostname verification),
    // then reconcile and acknowledge publication. Never use the public balancer for the probe.
    Task VerifyAndAdmitAsync(RegionalRolloutFence fence, RegionalOrigin origin, IReadOnlyList<RegionalServiceHost> hosts,
        CancellationToken ct);
}

internal sealed class UnavailableRegionalTraffic : IRegionalTraffic
{
    internal static UnavailableRegionalTraffic Instance { get; } = new();

    public Task EnsureReadyAsync(RegionalRolloutFence fence, IReadOnlyList<RegionalServiceHost> hosts, CancellationToken ct) =>
        Task.FromException(RegionalRolloutExecutor.Unavailable());

    public Task<IReadOnlyList<RegionalServingOrigin>> GetServingAsync(RegionalRolloutFence fence, CancellationToken ct) =>
        Task.FromException<IReadOnlyList<RegionalServingOrigin>>(RegionalRolloutExecutor.Unavailable());

    public Task WithdrawAsync(RegionalRolloutFence fence, string targetId, CancellationToken ct) =>
        Task.FromException(RegionalRolloutExecutor.Unavailable());

    public Task RemoveWithdrawnOriginAsync(RegionalRolloutFence fence, string targetId, CancellationToken ct) =>
        Task.FromException(RegionalRolloutExecutor.Unavailable());

    public Task VerifyAndAdmitAsync(RegionalRolloutFence fence, RegionalOrigin origin, IReadOnlyList<RegionalServiceHost> hosts,
        CancellationToken ct) => Task.FromException(RegionalRolloutExecutor.Unavailable());
}
