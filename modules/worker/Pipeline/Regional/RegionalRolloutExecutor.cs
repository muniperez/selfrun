using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Registry;
using Selfrun.Common.Services;
using Selfrun.Common.Validation;
using Selfrun.Worker.Pipeline.Steps;
using Selfrun.Worker.Ssh;

namespace Selfrun.Worker.Pipeline.Regional;

public sealed class RegionalRolloutExecutor
{
    private const string InsufficientCapacity = "regional_insufficient_capacity";
    private readonly IServiceScopeFactory _scopes;
    private readonly IRegionalTargetRuntime _runtime;
    private readonly DnsSetupStep _hostnames;
    private readonly TimeProvider _clock;
    private readonly IRegionalTraffic _traffic;

    public RegionalRolloutExecutor(IServiceScopeFactory scopes, ResolveProvisionServerStep provision, SshDeployStep ssh,
        DnsSetupStep hostnames, TimeProvider clock, IRegionalTraffic? traffic = null)
        : this(scopes, new RegionalTargetRuntime(provision, ssh), hostnames, clock, traffic) { }

    internal RegionalRolloutExecutor(IServiceScopeFactory scopes, IRegionalTargetRuntime runtime, DnsSetupStep hostnames,
        TimeProvider clock, IRegionalTraffic? traffic)
    {
        _scopes = scopes;
        _runtime = runtime;
        _hostnames = hostnames;
        _clock = clock;
        _traffic = traffic ?? UnavailableRegionalTraffic.Instance;
    }

    internal async Task ExecuteAsync(PipelineStepContext context, CancellationToken ct)
    {
        var traffic = _traffic;
        DeploymentTarget[] snapshots;
        Deployment deployment;
        string? managedImageScope;
        await using (var scope = _scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            snapshots = await db.DeploymentTargets.AsNoTracking().Where(x => x.DeploymentId == context.DeploymentId &&
                x.AppId == context.AppId && x.OrganizationId == context.OrganizationId)
                .OrderBy(x => x.PlacementPosition).ThenBy(x => x.TargetOrdinal).ToArrayAsync(ct);
            deployment = await db.Deployments.AsNoTracking().Include(x => x.Services).ThenInclude(x => x.ImagePublication)
                .Include(x => x.App).ThenInclude(x => x.Organization)
                .SingleAsync(x => x.Id == context.DeploymentId && x.AppId == context.AppId &&
                    x.OrganizationId == context.OrganizationId, ct);
            managedImageScope = deployment.Services.Any(x => x.ImagePublicationId is not null) &&
                    scope.ServiceProvider.GetService<ImagePublicationService>() is { Enabled: true } images
                ? images.RepositoryScope(context.OrganizationId, context.AppId)
                : null;
        }
        if (snapshots.Length == 0 || snapshots.Any(x => x.PlacementRevision != snapshots[0].PlacementRevision))
            throw Unavailable();
        var fence = new RegionalRolloutFence(context.OrganizationId, context.AppId, context.DeploymentId,
            context.OwnershipToken, snapshots[0].PlacementRevision);
        await CheckCurrentAsync(fence, ct);
        ValidateImages(deployment, snapshots, managedImageScope);

        // Resolve ingress names for the SSH payload; do not execute the legacy DNS step.
        await _hostnames.ResolveAndAssignHostnamesAsync(context, ct);
        var hosts = deployment.Services.Where(x => x.Public).SelectMany(service =>
            context.ServiceHostnames.GetValueOrDefault(service.Name, []).Select(host =>
                new RegionalServiceHost(service.Name, host, string.IsNullOrWhiteSpace(service.HealthPath) ? "/health" : service.HealthPath)))
            .ToArray();
        if (hosts.Length == 0 || deployment.Services.Any(s => s.Public && !hosts.Any(x => x.ServiceName == s.Name)) ||
            hosts.Select(x => x.Hostname).Distinct(StringComparer.OrdinalIgnoreCase).Count() != hosts.Length)
            throw new PipelineStepException("regional_ingress_invalid", "Every public service needs a distinct supported hostname.");
        await traffic.EnsureReadyAsync(fence, hosts, ct);
        var targets = await ReadTargetsAsync(fence, ct);
        var wanted = snapshots.Select(x => x.TargetId).ToHashSet(StringComparer.Ordinal);
        if (!wanted.SetEquals(targets.Where(x => x.Desired).Select(x => x.Id)))
            throw new PipelineStepException("regional_revision_conflict", "The desired targets do not match this release snapshot.");
        var byId = targets.ToDictionary(x => x.Id, StringComparer.Ordinal);

        var pending = snapshots.ToList();
        while (pending.Count > 0)
        {
            var serving = await GetServingAsync(traffic, fence, byId, hosts, ct);
            pending.RemoveAll(x => byId[x.TargetId].ServingDeploymentId == fence.DeploymentId &&
                byId[x.TargetId].Status == RegionalTargetStatuses.Ready && IsServing(x.TargetId, hosts, serving));
            if (pending.Count == 0) break;

            // Restore an already interrupted target first; next prepare additions before draining in-place updates.
            var next = pending.FirstOrDefault(x => byId[x.TargetId].ServerInstanceId is not null &&
                    !serving.Any(s => s.TargetId == x.TargetId))
                ?? pending.FirstOrDefault(x => byId[x.TargetId].ServerInstanceId is null)
                ?? pending.FirstOrDefault(x => CanWithdraw(x.TargetId, hosts, serving) &&
                    !IsServing(x.TargetId, hosts, serving))
                ?? pending.FirstOrDefault(x => CanWithdraw(x.TargetId, hosts, serving))
                ?? pending[0];
            var target = byId[next.TargetId];
            try
            {
                if (target.ServerInstanceId is not null || serving.Any(x => x.TargetId == target.Id))
                    await WithdrawAsync(traffic, fence, target.Id, serving, hosts, desired: true, ct);
                else
                    await SetStatusAsync(fence, target.Id, RegionalTargetStatuses.Provisioning, ct);

                var origin = CreateContext(context, deployment, fence, next.BuildPlatform);
                await _runtime.ResolveAsync(origin, fence, next, ct);
                await SetStatusAsync(fence, target.Id, RegionalTargetStatuses.Deploying, ct);
                await _runtime.DeployAsync(origin, ct);
                await SetStatusAsync(fence, target.Id, RegionalTargetStatuses.Verifying, ct);
                await traffic.VerifyAndAdmitAsync(fence, new RegionalOrigin(target.Id, target.PlacementId, origin.ServerIp), hosts, ct);
                await SetStatusAsync(fence, target.Id, RegionalTargetStatuses.Ready, ct);
                pending.Remove(next);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or RemoteQuiescenceException))
            {
                var failureCode = ex is PipelineStepException failure ? failure.FailureCode : "regional_target_failed";
                await SetStatusAsync(fence, target.Id, RegionalTargetStatuses.Failed, ct, failureCode,
                    preserveEnvironmentTarget: failureCode == InsufficientCapacity);
                throw;
            }
        }

        foreach (var removed in targets.Where(x => !x.Desired && x.Status != RegionalTargetStatuses.Retired))
        {
            var serving = await GetServingAsync(traffic, fence, byId, hosts, ct);
            RequireAllServing(wanted, hosts, serving);
            await WithdrawAsync(traffic, fence, removed.Id, serving, hosts, desired: false, ct);
            await traffic.RemoveWithdrawnOriginAsync(fence, removed.Id, ct);
            await _runtime.RetireAsync(fence, removed.Id, ct);
        }

        await PipelineDb.ExecuteInTransactionAsync(_scopes, async (db, token) =>
        {
            var deployment = await RegionalRolloutState.RequireCurrentAsync(db, fence, token);
            deployment.Status = DeploymentStatus.Verifying;
            PipelineDb.Touch(deployment, _clock.GetUtcNow());
        }, ct);
        var finalServing = await GetServingAsync(traffic, fence, byId, hosts, ct);
        RequireAllServing(wanted, hosts, finalServing);
        if (finalServing.Any(x => !wanted.Contains(x.TargetId)))
            throw new PipelineStepException("regional_withdrawal_unconfirmed", "A retired target still appears in published membership.");
        await CompleteAsync(fence, ct);
    }

    private async Task WithdrawAsync(IRegionalTraffic traffic, RegionalRolloutFence fence, string targetId,
        IReadOnlyList<RegionalServingOrigin> serving, IReadOnlyList<RegionalServiceHost> hosts, bool desired, CancellationToken ct)
    {
        if (!CanWithdraw(targetId, hosts, serving))
            throw new PipelineStepException(InsufficientCapacity,
                "Withdrawing this target would leave a public service without healthy capacity. Add capacity before retrying.");
        await SetStatusAsync(fence, targetId, RegionalTargetStatuses.Draining, ct);
        await traffic.WithdrawAsync(fence, targetId, ct);
        await CheckCurrentAsync(fence, ct);
        if ((await traffic.GetServingAsync(fence, ct)).Any(x => x.TargetId == targetId))
            throw new PipelineStepException("regional_withdrawal_unconfirmed", "The target still appears in published membership.");
        await SetStatusAsync(fence, targetId, desired ? RegionalTargetStatuses.Provisioning : RegionalTargetStatuses.Draining,
            ct, clearServing: true);
    }

    private async Task<IReadOnlyList<RegionalServingOrigin>> GetServingAsync(IRegionalTraffic traffic,
        RegionalRolloutFence fence, IReadOnlyDictionary<string, EnvironmentTarget> targets,
        IReadOnlyList<RegionalServiceHost> hosts, CancellationToken ct)
    {
        await CheckCurrentAsync(fence, ct);
        var serving = await traffic.GetServingAsync(fence, ct);
        if (serving.Any(x => !targets.TryGetValue(x.TargetId, out var t) || t.Status == RegionalTargetStatuses.Retired ||
                !hosts.Any(host => HostEquals(x, host))))
            throw new PipelineStepException("regional_membership_conflict",
                "Published membership differs from the environment's supported hostnames or targets.");
        return serving;
    }

    private static bool HostEquals(RegionalServingOrigin origin, RegionalServiceHost host) =>
        origin.Hostname.Equals(host.Hostname, StringComparison.OrdinalIgnoreCase);

    private static bool IsServing(string id, IReadOnlyList<RegionalServiceHost> hosts, IReadOnlyList<RegionalServingOrigin> serving) =>
        hosts.All(host => serving.Any(x => x.TargetId == id && x.Healthy && HostEquals(x, host)));

    private static bool CanWithdraw(string id, IReadOnlyList<RegionalServiceHost> hosts, IReadOnlyList<RegionalServingOrigin> serving) =>
        hosts.All(host => !serving.Any(x => x.TargetId == id && HostEquals(x, host)) ||
            serving.Any(x => x.TargetId != id && x.Healthy && HostEquals(x, host)));

    private static void RequireAllServing(IEnumerable<string> wanted, IReadOnlyList<RegionalServiceHost> hosts,
        IReadOnlyList<RegionalServingOrigin> serving)
    {
        if (!wanted.All(id => IsServing(id, hosts, serving)))
            throw new PipelineStepException("regional_readiness_unconfirmed", "Not all desired targets are confirmed serving this release.");
    }

    private static void ValidateImages(Deployment deployment, IReadOnlyList<DeploymentTarget> snapshots, string? managedImageScope)
    {
        if (deployment.AssetReleaseId is not null || deployment.Database != DatabaseMode.None || deployment.Services.Count == 0 ||
            deployment.Services.Any(x => !string.IsNullOrEmpty(x.ArtifactId) || x.StorageJson is not null || x.AssetMountsJson is not null))
            throw new PipelineStepException("regional_workload_unsupported", "Regional rollouts require stateless registry-backed services.");
        var platforms = snapshots.Select(x => x.BuildPlatform).Distinct(StringComparer.Ordinal).ToArray();
        if (platforms.Any(x => !ImagePublicationValidation.IsPlatform(x)))
            throw new PipelineStepException("regional_image_platform", "A target architecture is not supported.");
        foreach (var service in deployment.Services)
        {
            var reference = service.Image ?? string.Empty;
            var digestSeparator = reference.LastIndexOf('@');
            var digest = digestSeparator > 0 ? reference[(digestSeparator + 1)..] : null;
            if (!ImagePublicationValidation.IsDigest(digest) || reference.Count(x => x == '@') != 1 ||
                reference.Any(char.IsWhiteSpace) || reference.Contains("://", StringComparison.Ordinal))
                throw new PipelineStepException("regional_image_not_pinned", "Regional images must be pinned to immutable registry digests.");
            if (service.ImagePublicationId is not null)
            {
                var image = service.ImagePublication;
                if (managedImageScope is null)
                    throw new PipelineStepException("regional_image_unavailable", "Managed registry pull support is disabled for this worker.");
                if (image is null || image.OrganizationId != deployment.OrganizationId || image.AppId != deployment.AppId ||
                    image.ServiceName != service.Name || image.Status != ImagePublicationStatus.Ready || image.RetiredAt is not null ||
                    image.ManifestDigest != digest || service.ImageDigest != digest ||
                    !reference.StartsWith(managedImageScope, StringComparison.Ordinal) ||
                    !reference[..digestSeparator].EndsWith("/" + image.Repository, StringComparison.Ordinal))
                    throw new PipelineStepException("regional_image_unavailable", "A managed image is unavailable or no longer matches its pinned digest.");
                if (platforms.Any(p => p != image.Platform))
                    throw new PipelineStepException("regional_image_platform",
                        "A managed publication is single-platform and does not cover all target architectures.");
            }
        }
    }

    private static PipelineStepContext CreateContext(PipelineStepContext source, Deployment deployment,
        RegionalRolloutFence fence, string platform)
    {
        var context = new PipelineStepContext
        {
            DeploymentId = source.DeploymentId, AppId = source.AppId, OrganizationId = source.OrganizationId,
            OwnershipToken = source.OwnershipToken, CommitSha = source.CommitSha, AppSlug = deployment.App.Slug,
            OrganizationSlug = deployment.App.Organization.Slug, Hostnames = [..source.Hostnames],
            DnsHostnamesResolved = true, RegionalFence = fence, ExpectedBuildPlatform = platform
        };
        foreach (var (name, hosts) in source.ServiceHostnames)
            context.ServiceHostnames.Add(name, hosts);
        return context;
    }

    private async Task<EnvironmentTarget[]> ReadTargetsAsync(RegionalRolloutFence fence, CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        return await RegionalRolloutState.Targets(db, fence).AsNoTracking().OrderBy(x => x.Id).ToArrayAsync(ct);
    }

    private Task CheckCurrentAsync(RegionalRolloutFence fence, CancellationToken ct) =>
        PipelineDb.ExecuteInTransactionAsync(_scopes, async (db, token) =>
            await RegionalRolloutState.RequireCurrentAsync(db, fence, token), ct);

    private Task SetStatusAsync(RegionalRolloutFence fence, string targetId, string status, CancellationToken ct,
        string? failureCode = null, bool clearServing = false, bool preserveEnvironmentTarget = false) =>
        PipelineDb.ExecuteInTransactionAsync(_scopes, async (db, token) =>
        {
            var deployment = await RegionalRolloutState.RequireCurrentAsync(db, fence, token);
            var target = await RegionalRolloutState.Targets(db, fence).SingleAsync(x => x.Id == targetId, token);
            var now = _clock.GetUtcNow();
            if (!preserveEnvironmentTarget)
            {
                target.Status = status;
                target.UpdatedAt = now;
                target.Health = status == RegionalTargetStatuses.Ready ? RegionalTargetHealth.Healthy : RegionalTargetHealth.Unknown;
                if (clearServing) target.ServingDeploymentId = null;
                if (status == RegionalTargetStatuses.Ready) target.ServingDeploymentId = fence.DeploymentId;
            }

            if (target.Desired)
            {
                var row = await RegionalRolloutState.Release(db, fence).SingleAsync(x => x.TargetId == targetId, token);
                row.Status = status;
                row.FailureCode = failureCode;
                row.UpdatedAt = now;
            }
            if (status == RegionalTargetStatuses.Deploying && deployment.Status == DeploymentStatus.Provisioning)
                deployment.Status = DeploymentStatus.Deploying;
            PipelineDb.Touch(deployment, now);
        }, ct);

    private Task CompleteAsync(RegionalRolloutFence fence, CancellationToken ct) =>
        PipelineDb.ExecuteInTransactionAsync(_scopes, async (db, token) =>
        {
            var deployment = await RegionalRolloutState.RequireCurrentAsync(db, fence, token);
            if (await RegionalRolloutState.Release(db, fence).AnyAsync(x => x.Status != RegionalTargetStatuses.Ready, token) ||
                await RegionalRolloutState.Targets(db, fence).AnyAsync(x =>
                    x.Desired ? x.ServingDeploymentId != fence.DeploymentId || x.Status != RegionalTargetStatuses.Ready
                        : x.Status != RegionalTargetStatuses.Retired, token))
                throw new PipelineStepException("regional_rollout_incomplete", "The regional release or capacity removal is incomplete.");
            var now = _clock.GetUtcNow();
            deployment.Status = DeploymentStatus.Succeeded;
            deployment.CompletedAt = now;
            deployment.WorkerId = null;
            deployment.OwnershipToken = null;
            deployment.OwnershipAcquiredAt = null;
            await DeploymentMutation.RecordEnvironmentActivityAsync(db, fence.AppId, now, token);
            PipelineDb.Touch(deployment, now);
            PipelineDb.AddEvent(db, deployment.Id, EventLevel.Info, "All desired regional targets serving; scale-in confirmed.", now);
        }, ct);

    internal static PipelineStepException Unavailable() =>
        new(RegionalPlacementService.DeploymentUnavailable, RegionalPlacementService.DeploymentUnavailableMessage);
}
