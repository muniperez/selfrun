using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Data;
using Selfrun.Common.Models;

namespace Selfrun.Common.Services;

public static class DeploymentMutation
{
    // Call inside a transaction. All lifecycle writers share this row lock.
    public static async Task<Deployment?> LockAsync(SelfrunDbContext db, string id, CancellationToken ct)
    {
        var deployment = db.Database.IsNpgsql()
            ? await db.Deployments.FromSqlInterpolated($"SELECT * FROM deployments WHERE id = {id} FOR UPDATE").SingleOrDefaultAsync(ct)
            : await db.Deployments.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (deployment is not null) { await db.Entry(deployment).ReloadAsync(ct); }
        return deployment;
    }

    public static bool IsTerminal(DeploymentStatus status) =>
        status is DeploymentStatus.Succeeded or DeploymentStatus.Failed or DeploymentStatus.Canceled;

    public static async Task RecordEnvironmentActivityAsync(
        SelfrunDbContext db,
        string appId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var settings = await db.EnvironmentSleepSettings
            .SingleOrDefaultAsync(x => x.EnvironmentId == appId, ct);
        if (settings is null)
            return;
        if (settings.LastActivityAt is not { } previous)
        {
            settings.LastActivityAt = now;
            settings.LastActivityKind = "deployment";
        }
        else if (now >= previous)
        {
            settings.LastActivityAt = now;
            settings.LastActivityKind = "deployment";
        }
    }
}
