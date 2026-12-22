using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;

namespace Selfrun.Common.Registry;

internal sealed class ImageRetentionPolicy(SelfrunDbContext db, RegistryOptions options, TimeProvider clock)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal async Task<List<RegistrySession>> UnrevokedPushSessionsAsync(string? appId, CancellationToken ct) =>
        await db.RegistrySessions.Where(x => x.Kind == RegistrySessionKind.Push && x.RevokedAt == null &&
            (appId == null || x.AppId == appId)).ToListAsync(ct);

    // All callers hold the publication transaction lock. Physical reclamation is separate.
    internal async Task<(int Count, HashSet<(string Repository, string Digest)> ProtectedManifests)> RetireAsync(string? appId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var scope = db.ImagePublications.Where(x => appId == null || x.AppId == appId);
        var candidates = await scope.Where(x => x.RetiredAt == null && x.App.DeletionStatus == null).ToListAsync(ct);
        var appIds = await scope.Select(x => x.AppId).Distinct().ToArrayAsync(ct);
        if (appIds.Length == 0) { return (0, []); }
        var bindings = await db.DeploymentServices.AsNoTracking()
            .Where(x => appIds.Contains(x.Deployment.AppId) && x.Deployment.AssetReleaseId == null)
            .Select(x => new
            {
                Service = new ReleaseService(x.Name, x.ImagePublicationId, x.Image),
                x.DeploymentId, x.Deployment.AppId, x.Deployment.CreatedAt, x.Deployment.CompletedAt,
                x.Deployment.Status, x.Deployment.OwnershipToken
            }).ToListAsync(ct);
        var successful = bindings.Where(x => x.Status == DeploymentStatus.Succeeded)
            .GroupBy(x => new { x.DeploymentId, x.AppId, x.CreatedAt, x.CompletedAt })
            .Select(g => new SuccessfulRelease(g.Key.DeploymentId, g.Key.AppId, g.Key.CreatedAt,
                g.Key.CompletedAt ?? g.Key.CreatedAt, g.Select(x => x.Service).ToArray())).ToArray();
        var snapshots = await db.Deployments.AsNoTracking()
            .Where(x => appIds.Contains(x.AppId) && x.LastSuccessfulServiceSetJson != null)
            .Select(x => new { x.Id, x.AppId, x.CreatedAt, x.LastSuccessfulServiceSetJson }).ToListAsync(ct);
        var history = successful.Concat(snapshots.Select(x =>
        {
            var set = DeploymentServiceSetService.ReadSuccessfulServiceSet(x.LastSuccessfulServiceSetJson!);
            return new SuccessfulRelease(x.Id, x.AppId, x.CreatedAt, set.SucceededAt,
                set.Services.Select(x => new ReleaseService(x.Name, x.ImagePublicationId, x.Image)).ToArray());
        })).ToArray();
        var active = bindings.Where(x => !DeploymentMutation.IsTerminal(x.Status) || x.OwnershipToken != null)
            .Select(x => x.Service).ToArray();
        var keep = active.Where(x => x.PublicationId != null).Select(x => x.PublicationId!).ToHashSet(StringComparer.Ordinal);
        keep.UnionWith((await UnrevokedPushSessionsAsync(appId, ct))
            .Where(x => x.ExpiresAt > now && x.ImagePublicationId != null).Select(x => x.ImagePublicationId!));

        var byId = candidates.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var authority = Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var uri) ? uri.Authority + "/" : null;
        var protectedManifests = new HashSet<(string Repository, string Digest)>();
        (string Repository, string Digest)? ManifestReference(string? reference)
        {
            if (reference is null || authority is null || !reference.StartsWith(authority, StringComparison.OrdinalIgnoreCase)) { return null; }
            var split = reference.IndexOf('@', authority.Length);
            return split > authority.Length && reference.Length > split + 1
                ? (reference[authority.Length..split], reference[(split + 1)..]) : null;
        }

        foreach (var service in active)
        {
            if (ManifestReference(service.Image) is { } manifest) { protectedManifests.Add(manifest); }
        }
        var currentAt = new Dictionary<(string AppId, string Name), DateTimeOffset>();
        foreach (var group in history.SelectMany(x => x.Services.Select(s => (Release: x, Service: s)))
            .GroupBy(x => (x.Release.AppId, x.Service.Name)))
        {
            var ordered = group.OrderByDescending(x => x.Release.SucceededAt).ThenByDescending(x => x.Release.CreatedAt)
                .ThenByDescending(x => x.Release.Id, StringComparer.Ordinal).ToArray();
            var current = ordered[0];
            currentAt[group.Key] = current.Release.SucceededAt;
            var seen = new HashSet<(string Repository, string Digest)>();
            if (ManifestReference(current.Service.Image) is { } manifest)
            {
                protectedManifests.Add(manifest);
                if (current.Service.PublicationId is null || !byId.ContainsKey(current.Service.PublicationId))
                { seen.Add(manifest); }
            }
            var remaining = options.PreviousImagesToKeep;
            for (var i = 0; i < ordered.Length; i++)
            {
                if (i > 0 && remaining <= 0) { break; }
                var id = ordered[i].Service.PublicationId;
                if (id is null || !byId.TryGetValue(id, out var publication) || publication.Status != ImagePublicationStatus.Ready) { continue; }
                if (publication.ManifestDigest is not { } digest || !seen.Add((publication.Repository, digest))) { continue; }
                keep.Add(id);
                if (i > 0) { remaining--; }
            }
        }

        var serverIds = await db.RuntimeServers.AsNoTracking().Where(x => appIds.Contains(x.AppId) && x.ProviderServerId != null &&
            db.ServerInstances.Any(s => s.AppId == x.AppId && s.OrganizationId == x.OrganizationId &&
                s.Provider == x.Provider && s.ProviderAccountId == x.ProviderAccountId && s.ProviderServerId == x.ProviderServerId &&
                s.Status != ServerInstance.RetiredStatus)).Select(x => x.Id).ToArrayAsync(ct);
        foreach (var snapshot in await new RuntimeSnapshotReader(db).LatestObservedByServerAsync(serverIds, ct))
        {
            var runtime = JsonSerializer.Deserialize<StoredRuntimeStatus>(snapshot.StatusJson, JsonOptions);
            foreach (var service in runtime?.Services ?? [])
            {
                if (service.State is ("running" or "restarting" or "paused") &&
                    (!currentAt.TryGetValue((snapshot.AppId, service.Name), out var succeededAt) || snapshot.ObservedAt >= succeededAt) &&
                    ManifestReference(service.Image) is { } manifest)
                { protectedManifests.Add(manifest); }
            }
        }

        // A digest-only runtime reference protects the manifest, not every alias ever published for it.
        foreach (var aliases in candidates.Where(x => x.ManifestDigest != null && protectedManifests.Contains((x.Repository, x.ManifestDigest)))
            .GroupBy(x => (x.Repository, x.ManifestDigest)))
        {
            if (!aliases.Any(x => keep.Contains(x.Id)))
            { keep.Add(aliases.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id, StringComparer.Ordinal).First().Id); }
        }

        var bound = bindings.Where(x => x.Service.PublicationId != null).Select(x => x.Service.PublicationId!).ToHashSet(StringComparer.Ordinal);
        bound.UnionWith(history.SelectMany(x => x.Services).Where(x => x.PublicationId != null).Select(x => x.PublicationId!));
        var retiredManifests = new HashSet<(string Repository, string Digest)>();
        var retiredCount = 0;
        foreach (var publication in candidates)
        {
            if (keep.Contains(publication.Id) || (!bound.Contains(publication.Id) && publication.ExpiresAt > now &&
                publication.Status is not (ImagePublicationStatus.Failed or ImagePublicationStatus.Canceled or ImagePublicationStatus.Expired)))
            { continue; }

            publication.RetiredAt = now;
            retiredCount++;
            publication.Revision++;
            publication.UpdatedAt = now;
            if (publication.ManifestDigest is { } digest) { retiredManifests.Add((publication.Repository, digest)); }
            if (publication.Status is ImagePublicationStatus.Pending or ImagePublicationStatus.Uploading)
            { publication.Status = ImagePublicationStatus.Expired; }
            db.AuditEvents.Add(new AuditEvent
            {
                Id = Guid.NewGuid().ToString("N"),
                OrganizationId = publication.OrganizationId,
                AppId = publication.AppId,
                Actor = "image-retention",
                Action = "image_publication.retired",
                Details = publication.Id,
                CreatedAt = now
            });
        }
        retiredManifests.ExceptWith(candidates.Where(x => x.RetiredAt == null && x.ManifestDigest != null)
            .Select(x => (x.Repository, x.ManifestDigest!)));
        foreach (var (repository, digest) in retiredManifests)
        {
            db.RegistryGarbageCandidates.Add(new RegistryGarbageCandidate
            {
                Id = Guid.NewGuid().ToString("N"), Repository = repository, ManifestDigest = digest, CreatedAt = now
            });
        }
        return (retiredCount, protectedManifests);
    }

    private sealed record SuccessfulRelease(string Id, string AppId, DateTimeOffset CreatedAt, DateTimeOffset SucceededAt, ReleaseService[] Services);
    private sealed record ReleaseService(string Name, string? PublicationId, string? Image);
}
