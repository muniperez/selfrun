using Selfrun.Common.Models;
using Selfrun.Worker.Pipeline.Steps;

namespace Selfrun.Worker.Pipeline.Regional;

internal interface IRegionalTargetRuntime
{
    Task ResolveAsync(PipelineStepContext context, RegionalRolloutFence fence, DeploymentTarget target, CancellationToken ct);
    Task DeployAsync(PipelineStepContext context, CancellationToken ct);
    Task RetireAsync(RegionalRolloutFence fence, string targetId, CancellationToken ct);
}

internal sealed class RegionalTargetRuntime(ResolveProvisionServerStep provision, SshDeployStep ssh) : IRegionalTargetRuntime
{
    public Task ResolveAsync(PipelineStepContext context, RegionalRolloutFence fence, DeploymentTarget target, CancellationToken ct) =>
        provision.ResolveRegionalAsync(context, fence, target, ct);

    public Task DeployAsync(PipelineStepContext context, CancellationToken ct) => ssh.ExecuteAsync(context, ct);

    public Task RetireAsync(RegionalRolloutFence fence, string targetId, CancellationToken ct) =>
        provision.RetireRegionalAsync(fence, targetId, ct);
}
