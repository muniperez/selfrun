using Selfrun.Common.Models;
using Selfrun.Worker.Pipeline.Steps;

namespace Selfrun.Worker.Pipeline.Regional;

internal interface IRegionalTargetRuntime
{
    Task CheckFreshProviderTargetAsync(RegionalRolloutFence fence, DeploymentTarget target, CancellationToken ct);
    Task ResolveAsync(PipelineStepContext context, RegionalRolloutFence fence, DeploymentTarget target, bool freshOnly, CancellationToken ct);
    Task DeployAsync(PipelineStepContext context, CancellationToken ct);
    Task RetireAsync(RegionalRolloutFence fence, string targetId, CancellationToken ct);
}

internal sealed class RegionalTargetRuntime(ResolveProvisionServerStep provision, SshDeployStep ssh) : IRegionalTargetRuntime
{
    public Task CheckFreshProviderTargetAsync(RegionalRolloutFence fence, DeploymentTarget target, CancellationToken ct) =>
        provision.CheckFreshRegionalProviderTargetAsync(fence, target, ct);

    public Task ResolveAsync(PipelineStepContext context, RegionalRolloutFence fence, DeploymentTarget target, bool freshOnly, CancellationToken ct) =>
        provision.ResolveRegionalAsync(context, fence, target, ct, freshOnly);

    public Task DeployAsync(PipelineStepContext context, CancellationToken ct) => ssh.ExecuteAsync(context, ct);

    public Task RetireAsync(RegionalRolloutFence fence, string targetId, CancellationToken ct) =>
        provision.RetireRegionalAsync(fence, targetId, ct);
}
