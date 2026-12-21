using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using Selfrun.Worker.Pipeline.Steps;

namespace Selfrun.Worker.Pipeline.Regional;

internal static class RegionalRolloutState
{
    internal static async Task<Deployment> RequireCurrentAsync(SelfrunDbContext db, RegionalRolloutFence fence,
        CancellationToken ct, bool allowCancellation = false)
    {
        // Placement updates take the app lock before inspecting running deployments.
        if (db.Database.IsNpgsql())
        {
            await db.Apps.FromSqlInterpolated($"SELECT * FROM apps WHERE id = {fence.AppId} FOR UPDATE")
                .AsNoTracking().SingleAsync(ct);
        }
        var deployment = await DeploymentMutation.LockAsync(db, fence.DeploymentId, ct);
        if (deployment is null || deployment.OrganizationId != fence.OrganizationId || deployment.AppId != fence.AppId ||
            deployment.OwnershipToken != fence.OwnershipToken ||
            deployment.Status is not (DeploymentStatus.Provisioning or DeploymentStatus.Deploying or DeploymentStatus.Verifying))
            throw new OperationCanceledException("Regional rollout ownership is no longer current.");
        if (deployment.CancellationRequestedAt is not null && !allowCancellation)
            throw new OperationCanceledException("Regional rollout was canceled.");
        if (!await db.EnvironmentPlacementConfigurations.AnyAsync(x => x.AppId == fence.AppId &&
                x.OrganizationId == fence.OrganizationId && x.Revision == fence.PlacementRevision, ct) ||
            await db.Apps.AnyAsync(x => x.Id == fence.AppId &&
                (x.DeletionStatus != null || (x.Application != null && x.Application.DeletionStatus != null)), ct))
            throw new PipelineStepException("regional_revision_conflict", "The regional placement or environment changed.");
        return deployment;
    }

    internal static IQueryable<EnvironmentTarget> Targets(SelfrunDbContext db, RegionalRolloutFence fence) =>
        db.EnvironmentTargets.Where(x => x.AppId == fence.AppId && x.OrganizationId == fence.OrganizationId);

    internal static IQueryable<DeploymentTarget> Release(SelfrunDbContext db, RegionalRolloutFence fence) =>
        db.DeploymentTargets.Where(x => x.AppId == fence.AppId && x.OrganizationId == fence.OrganizationId &&
            x.DeploymentId == fence.DeploymentId && x.PlacementRevision == fence.PlacementRevision);
}
