using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Data;
using Selfrun.Common.Models;

namespace Selfrun.Common.Registry;

public sealed class RegistryMaintenanceService(
    SelfrunDbContext db,
    ImagePublicationService publications,
    RegistryClient registry,
    TimeProvider clock,
    IOptions<RegistryOptions>? options = null,
    IImageRelayStorage? relayStorage = null,
    IImageRelayResolver? relayResolver = null)
{
    private readonly RegistryOptions _options = options?.Value ?? new RegistryOptions();
    private readonly IImageRelayResolver? _relayResolver =
        relayResolver ?? (relayStorage is null ? null : new FixedImageRelayResolver(options?.Value ?? new RegistryOptions(), relayStorage));
    private IImageRelayStorage? _sweepStorage;
    private TimeSpan _urlLifetime;

    public Task<string> BeginAsync(CancellationToken ct) => publications.LockedAsync(async () =>
    {
        var state = await db.RegistryMaintenanceStates.SingleOrDefaultAsync(x => x.Id == "registry", ct);
        if (state is null) { state = new RegistryMaintenanceState(); db.RegistryMaintenanceStates.Add(state); }
        state.WritesBlocked = true;
        state.OwnerToken ??= RegistryTokens.NewSecret();
        state.Revision++;
        state.UpdatedAt = clock.GetUtcNow();
        foreach (var session in await db.RegistrySessions.Where(x => x.Kind == RegistrySessionKind.Push && x.RevokedAt == null).ToListAsync(ct))
        { session.RevokedAt = clock.GetUtcNow(); session.Revision++; }
        return state.OwnerToken;
    }, ct);

    public async Task<int> SweepAsync(string owner, CancellationToken ct)
    {
        var retired = await publications.LockedAsync(async () =>
        {
            await RequireOwnerAsync(owner, ct);
            var now = clock.GetUtcNow();
            var successful = await db.DeploymentServices.AsNoTracking()
                .Where(x => x.Deployment.Status == DeploymentStatus.Succeeded && x.Deployment.App.DeletionStatus == null)
                .Select(x => new { x.ImagePublicationId, x.Name, x.Deployment.AppId, x.Deployment.CreatedAt, x.Deployment.Id }).ToListAsync(ct);
            var keep = successful.GroupBy(x => new { x.AppId, x.Name }).SelectMany(g => g.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id, StringComparer.Ordinal).Take(1)
                .Where(x => x.ImagePublicationId != null).Select(x => x.ImagePublicationId!)).ToHashSet(StringComparer.Ordinal);
            var active = await db.DeploymentServices.AsNoTracking().Where(x => x.ImagePublicationId != null &&
                (x.Deployment.Status == DeploymentStatus.Queued || x.Deployment.Status == DeploymentStatus.Dispatching || x.Deployment.Status == DeploymentStatus.Provisioning || x.Deployment.Status == DeploymentStatus.Deploying || x.Deployment.Status == DeploymentStatus.Verifying))
                .Select(x => x.ImagePublicationId!).ToListAsync(ct);
            keep.UnionWith(active);
            var referenced = (await db.DeploymentServices.AsNoTracking().Where(x => x.ImagePublicationId != null)
                .Select(x => x.ImagePublicationId!).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            var all = await db.ImagePublications.Include(x => x.App).ToListAsync(ct);
            foreach (var publication in all.Where(x => x.RetiredAt == null))
            {
                var bound = referenced.Contains(publication.Id);
                var expired = !bound && publication.ExpiresAt <= now;
                if (!keep.Contains(publication.Id) && (expired || bound || publication.App.DeletionStatus is not null))
                {
                    db.AuditEvents.Add(new AuditEvent
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        OrganizationId = publication.OrganizationId,
                        AppId = publication.AppId,
                        Actor = "registry-maintenance",
                        Action = "image_publication.retired",
                        Details = publication.Id,
                        CreatedAt = now
                    });
                    publication.RetiredAt = now;
                    publication.Revision++;
                    publication.UpdatedAt = now;
                    if (publication.Status is ImagePublicationStatus.Pending or ImagePublicationStatus.Uploading) { publication.Status = ImagePublicationStatus.Expired; }
                }
            }
            return all.Where(x => x.RetiredAt != null && x.ManifestDigest != null && !all.Any(y => y.RetiredAt == null && y.Repository == x.Repository && y.ManifestDigest == x.ManifestDigest))
                .Select(x => new { x.Repository, Digest = x.ManifestDigest! }).Distinct().ToArray();
        }, ct);
        // Retirement commits before physical deletion: failed cleanup cannot restore a false rollback promise.
        foreach (var image in retired) { await registry.DeleteAsync(image.Repository, "manifests", image.Digest, ct); }
        foreach (var garbage in await db.RegistryGarbageCandidates.ToListAsync(ct))
        {
            if (!await db.ImagePublications.AnyAsync(x => x.Repository == garbage.Repository && x.ManifestDigest == garbage.ManifestDigest && x.RetiredAt == null, ct))
            { await registry.DeleteAsync(garbage.Repository, "manifests", garbage.ManifestDigest, ct); }
            db.RegistryGarbageCandidates.Remove(garbage);
        }
        var oldUploads = await db.RegistryUploads.Include(x => x.Session).ThenInclude(x => x.ImagePublication)
            .Where(x => x.Session.RevokedAt != null).ToListAsync(ct);
        foreach (var upload in oldUploads)
        {
            await registry.DeleteAsync(upload.Session.ImagePublication!.Repository, "blobs/uploads", upload.Id, ct);
            db.RegistryUploads.Remove(upload);
        }
        await db.SaveChangesAsync(ct);
        await SweepRelayAsync(ct);
        return retired.Length;
    }

    public async Task<int> SweepRelayAsync(CancellationToken ct)
    {
        if (!_options.Enabled || _relayResolver is null)
        {
            return 0;
        }

        // Last known settings let leftover objects be cleaned after the dashboard relay is disabled.
        var relay = await _relayResolver.ResolveLastKnownAsync(ct);
        if (relay is null)
        {
            return 0;
        }

        var relayStorage = _sweepStorage = relay.Storage;
        _urlLifetime = relay.Settings.UrlLifetime;
        var now = clock.GetUtcNow();
        var cutoff = now - relay.Settings.ObjectMaxAge;
        var rootPrefix = relay.Settings.Prefix.TrimEnd('/');
        if (rootPrefix.Length != 0)
        {
            rootPrefix += "/";
        }
        if (rootPrefix.Length == 0)
        {
            return 0;
        }

        var plans = await db.ImagePublicationRelayPlans
            .AsNoTracking()
            .Include(x => x.Publication)
            .Include(x => x.Blobs)
            .ToListAsync(ct);
        var plansByPrefix = plans
            .Where(x => IsPublicationPrefix(x.ObjectPrefix, rootPrefix))
            .ToDictionary(x => x.ObjectPrefix, StringComparer.Ordinal);
        var plansByObjectKey = plans
            .SelectMany(plan => plan.Blobs
                .Where(blob => blob.ObjectKey is not null)
                .Select(blob => (Blob: blob, Plan: plan)))
            .ToDictionary(x => x.Blob.ObjectKey!, x => (x.Plan, x.Blob), StringComparer.Ordinal);
        var cleanupPrefixes = plans
            .Where(plan => IsPublicationPrefix(plan.ObjectPrefix, rootPrefix)
                && RequiresRelayCleanup(plan, now))
            .Select(plan => plan.ObjectPrefix)
            .Where(prefix => !string.IsNullOrWhiteSpace(prefix))
            .ToHashSet(StringComparer.Ordinal);

        var objects = new List<ImageRelayListedObject>();
        await foreach (var item in relayStorage.ListObjectsByPrefixAsync(rootPrefix, ct))
        {
            objects.Add(item);
        }

        var uploads = new List<ImageRelayMultipartUpload>();
        await foreach (var upload in relayStorage.ListMultipartUploadsByPrefixAsync(rootPrefix, ct))
        {
            uploads.Add(upload);
        }

        var staleObjects = new HashSet<string>(StringComparer.Ordinal);
        var orphanPrefixes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in objects)
        {
            var publicationPrefix = PublicationPrefixForKey(item.Key, rootPrefix);
            if (publicationPrefix is null)
            {
                if (item.LastModified is null || item.LastModified <= cutoff)
                {
                    staleObjects.Add(item.Key);
                }
                continue;
            }

            if (plansByPrefix.TryGetValue(publicationPrefix, out var plan))
            {
                if (cleanupPrefixes.Contains(plan.ObjectPrefix))
                {
                    continue;
                }
                if (WithinSignedUrlGrace(plan, now))
                {
                    continue;
                }
                if (IsWorkerOwnedRelayPlan(plan))
                {
                    continue;
                }
                if (!IsActiveRelayPlan(plan, now))
                {
                    cleanupPrefixes.Add(plan.ObjectPrefix);
                    continue;
                }
                var knownBlob = plansByObjectKey.TryGetValue(item.Key, out var blobMatch)
                    && blobMatch.Plan.PublicationId == plan.PublicationId;
                if (!knownBlob && item.LastModified is { } lastModified && lastModified <= cutoff)
                {
                    staleObjects.Add(item.Key);
                }
                continue;
            }

            orphanPrefixes.Add(publicationPrefix);
        }

        var abortUploads = new HashSet<(string Key, string UploadId)>();
        foreach (var upload in uploads)
        {
            var publicationPrefix = PublicationPrefixForKey(upload.Key, rootPrefix);
            if (publicationPrefix is null || orphanPrefixes.Contains(publicationPrefix))
            {
                abortUploads.Add((upload.Key, upload.UploadId));
                if (publicationPrefix is not null)
                {
                    orphanPrefixes.Add(publicationPrefix);
                }
                continue;
            }

            if (plansByPrefix.TryGetValue(publicationPrefix, out var plan))
            {
                if (cleanupPrefixes.Contains(plan.ObjectPrefix))
                {
                    abortUploads.Add((upload.Key, upload.UploadId));
                    continue;
                }
                if (WithinSignedUrlGrace(plan, now))
                {
                    continue;
                }
                if (IsWorkerOwnedRelayPlan(plan))
                {
                    continue;
                }
                var matchingUpload = plansByObjectKey.TryGetValue(upload.Key, out var match)
                    && match.Plan.PublicationId == plan.PublicationId
                    && match.Blob.UploadId == upload.UploadId
                    && !match.Blob.MultipartCompleted;
                var agedUnmatched = !matchingUpload
                    && upload.InitiatedAt is { } initiatedAt
                    && initiatedAt <= cutoff;
                if (!IsActiveRelayPlan(plan, now) || agedUnmatched)
                {
                    abortUploads.Add((upload.Key, upload.UploadId));
                }
                continue;
            }

            orphanPrefixes.Add(publicationPrefix);
            abortUploads.Add((upload.Key, upload.UploadId));
        }

        var attemptedUploads = new HashSet<(string Key, string UploadId)>();
        foreach (var prefix in cleanupPrefixes)
        {
            if (plansByPrefix.TryGetValue(prefix, out var plan))
            {
                foreach (var blob in plan.Blobs.Where(x =>
                    !x.MultipartCompleted && x.ObjectKey is not null && x.UploadId is not null))
                {
                    attemptedUploads.Add((blob.ObjectKey!, blob.UploadId!));
                    await AbortMultipartAsync(blob.ObjectKey!, blob.UploadId!, ct);
                }
            }
        }

        foreach (var upload in abortUploads)
        {
            if (!attemptedUploads.Add(upload))
            {
                continue;
            }
            await AbortMultipartAsync(upload.Key, upload.UploadId, ct);
        }

        var deleted = staleObjects.Count;
        foreach (var key in staleObjects)
        {
            await relayStorage.DeleteObjectAsync(key, ct);
        }
        foreach (var prefix in cleanupPrefixes.Concat(orphanPrefixes).Distinct(StringComparer.Ordinal))
        {
            await relayStorage.DeleteObjectsByPrefixAsync(prefix, ct);
            deleted++;
        }

        return deleted + abortUploads.Count;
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
        if (!state.WritesBlocked || state.OwnerToken != owner) { throw new UnauthorizedAccessException("Registry maintenance ownership changed."); }
        return state;
    }

    private bool RequiresRelayCleanup(ImagePublicationRelayPlan plan, DateTimeOffset now)
    {
        var terminalPlan = plan.State is ImagePublicationRelayPlanState.Completed
            or ImagePublicationRelayPlanState.Failed
            or ImagePublicationRelayPlanState.Canceled;
        var expiredPlannedPlan = plan.State == ImagePublicationRelayPlanState.Planned
            && (plan.Publication.ExpiresAt <= now
                || plan.Publication.RetiredAt is not null
                || plan.Publication.Status is ImagePublicationStatus.Canceled
                    or ImagePublicationStatus.Expired
                    or ImagePublicationStatus.Failed);
        return (terminalPlan || expiredPlannedPlan) && !WithinSignedUrlGrace(plan, now);
    }

    private bool IsActiveRelayPlan(ImagePublicationRelayPlan plan, DateTimeOffset now) =>
        IsWorkerOwnedRelayPlan(plan)
        || WithinSignedUrlGrace(plan, now)
        || (plan.Publication.ExpiresAt > now
            && plan.Publication.RetiredAt is null
            && (plan.Publication.Status is ImagePublicationStatus.Pending
                or ImagePublicationStatus.Uploading
                or ImagePublicationStatus.Importing)
            && (plan.State is ImagePublicationRelayPlanState.Planned
                or ImagePublicationRelayPlanState.Sealed
                or ImagePublicationRelayPlanState.Importing
                or ImagePublicationRelayPlanState.CancelRequested));

    private static bool IsWorkerOwnedRelayPlan(ImagePublicationRelayPlan plan) =>
        plan.State is ImagePublicationRelayPlanState.Sealed
            or ImagePublicationRelayPlanState.Importing
            or ImagePublicationRelayPlanState.CancelRequested;

    private bool WithinSignedUrlGrace(ImagePublicationRelayPlan plan, DateTimeOffset now)
    {
        if (plan.State is ImagePublicationRelayPlanState.Completed
            or ImagePublicationRelayPlanState.Failed
            or ImagePublicationRelayPlanState.Canceled)
        {
            return plan.UpdatedAt.Add(_urlLifetime) > now;
        }

        if (plan.State != ImagePublicationRelayPlanState.Planned)
        {
            return false;
        }

        var expiredOrRetired = plan.Publication.ExpiresAt <= now
            || plan.Publication.RetiredAt is not null
            || plan.Publication.Status == ImagePublicationStatus.Expired;
        var graceAnchor = expiredOrRetired && plan.Publication.ExpiresAt > plan.UpdatedAt
            ? plan.Publication.ExpiresAt
            : plan.UpdatedAt;
        return (expiredOrRetired
                || plan.Publication.Status is ImagePublicationStatus.Canceled or ImagePublicationStatus.Failed)
            && graceAnchor.Add(_urlLifetime) > now;
    }

    private static string? PublicationPrefixForKey(string key, string rootPrefix)
    {
        if (!key.StartsWith(rootPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var segments = key[rootPrefix.Length..].Split('/');
        if (segments.Length != 5
            || segments.Take(3).Any(string.IsNullOrWhiteSpace)
            || segments[3] != "sha256"
            || segments[4].Length != 64
            || segments[4].Any(c => !Uri.IsHexDigit(c)))
        {
            return null;
        }

        return rootPrefix + string.Join('/', segments.Take(3)) + "/";
    }

    private static bool IsPublicationPrefix(string prefix, string rootPrefix)
    {
        if (!prefix.StartsWith(rootPrefix, StringComparison.Ordinal) || !prefix.EndsWith('/'))
        {
            return false;
        }

        var segments = prefix[rootPrefix.Length..^1].Split('/');
        return segments.Length == 3
            && segments.All(segment => !string.IsNullOrWhiteSpace(segment) && segment is not ("." or ".."));
    }

    private async Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct)
    {
        try
        {
            await _sweepStorage!.AbortMultipartUploadAsync(key, uploadId, ct);
        }
        catch (Amazon.S3.AmazonS3Exception error) when (
            error.StatusCode == System.Net.HttpStatusCode.NotFound
            || error.ErrorCode == "NoSuchUpload")
        {
        }
    }
}
