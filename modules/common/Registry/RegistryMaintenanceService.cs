using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Data;
using Selfrun.Common.Models;

namespace Selfrun.Common.Registry;

public sealed class RegistryMaintenanceService(SelfrunDbContext db, ImagePublicationService publications, RegistryClient registry, TimeProvider clock)
{
    public Task<string?> BeginAsync(CancellationToken ct) => publications.LockedAsync(async () =>
    {
        var now = clock.GetUtcNow();
        var sessions = await publications.Retention.UnrevokedPushSessionsAsync(null, ct);
        // An upload may be between pushing blobs and publishing its manifest. Offline GC
        // cannot discover those blobs, so defer collection rather than revoking a live push.
        if (sessions.Any(x => x.ExpiresAt > now))
        {
            await publications.Retention.RetireAsync(null, ct);
            return null;
        }
        var state = await db.RegistryMaintenanceStates.SingleOrDefaultAsync(x => x.Id == "registry", ct);
        if (state is null) { state = new RegistryMaintenanceState(); db.RegistryMaintenanceStates.Add(state); }
        state.WritesBlocked = true;
        state.OwnerToken ??= RegistryTokens.NewSecret();
        state.Revision++;
        state.UpdatedAt = now;
        foreach (var session in sessions)
        { session.RevokedAt = now; session.Revision++; }
        return state.OwnerToken;
    }, ct);

    public async Task<int> SweepAsync(string owner, CancellationToken ct)
    {
        var (_, protectedManifests) = await publications.LockedAsync(async () =>
        {
            await RequireOwnerAsync(owner, ct);
            return await publications.Retention.RetireAsync(null, ct);
        }, ct);
        // Retirement commits before physical deletion. Hold the lock again so Finish cannot
        // reopen writes between the last reference check and manifest deletion.
        return await publications.LockedAsync(async () =>
        {
            await RequireOwnerAsync(owner, ct);
            var live = await db.ImagePublications.AsNoTracking().Where(x => x.RetiredAt == null && x.ManifestDigest != null)
                .Select(x => new { x.Repository, x.ManifestDigest }).Distinct().ToListAsync(ct);
            protectedManifests.UnionWith(live.Select(x => (x.Repository, x.ManifestDigest!)));
            var garbage = await db.RegistryGarbageCandidates.ToListAsync(ct);
            var reclaimable = garbage.Select(x => (x.Repository, Digest: x.ManifestDigest))
                .Where(x => !protectedManifests.Contains(x)).Distinct().ToArray();
            foreach (var image in reclaimable)
            { await registry.DeleteAsync(image.Repository, "manifests", image.Digest, ct); }
            db.RegistryGarbageCandidates.RemoveRange(garbage.Where(x => !protectedManifests.Contains((x.Repository, x.ManifestDigest))));
            var oldUploads = await db.RegistryUploads.Include(x => x.Session).ThenInclude(x => x.ImagePublication)
                .Where(x => x.Session.RevokedAt != null).ToListAsync(ct);
            foreach (var upload in oldUploads)
            {
                await registry.DeleteAsync(upload.Session.ImagePublication!.Repository, "blobs/uploads", upload.Id, ct);
                db.RegistryUploads.Remove(upload);
            }
            return reclaimable.Length;
        }, ct);
    }

    public Task<bool> FinishAsync(string owner, CancellationToken ct, bool collected = true) => publications.LockedAsync(async () =>
    {
        var state = await RequireOwnerAsync(owner, ct);
        await registry.PingAsync(ct);
        var old = collected ? await db.RegistrySessions.Where(x => x.Kind == RegistrySessionKind.Push && x.RevokedAt != null && x.ReclaimedAt == null)
            .Where(x => !db.RegistryUploads.Any(u => u.SessionId == x.Id)).ToListAsync(ct)
            : new List<RegistrySession>();
        foreach (var session in old) { session.ReclaimedAt = clock.GetUtcNow(); session.Revision++; }
        state.WritesBlocked = false;
        state.OwnerToken = null;
        state.Revision++;
        state.UpdatedAt = clock.GetUtcNow();
        return true;
    }, ct);

    private async Task<RegistryMaintenanceState> RequireOwnerAsync(string owner, CancellationToken ct)
    {
        var state = await db.RegistryMaintenanceStates.SingleAsync(x => x.Id == "registry", ct);
        await db.Entry(state).ReloadAsync(ct);
        if (!state.WritesBlocked || state.OwnerToken != owner) { throw new UnauthorizedAccessException("Registry maintenance ownership changed."); }
        return state;
    }
}
