using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Auth;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using Selfrun.Common.Validation;

namespace Selfrun.Common.Registry;

public sealed class ImagePublicationService(
    SelfrunDbContext db, IOptions<RegistryOptions> options, ImageBuildTargetService targets,
    ImagePublicationLifecycleService lifecycle, RegistryClient registry, ControlPlaneAuthorization authorization,
    IIdGenerator ids, TimeProvider clock, AuditEventService audit,
    IImageRelayStorage? relayStorage = null, IImagePublicationRelayRepository? relayRepository = null,
    IImageRelayResolver? relayResolver = null)
{
    private readonly RegistryOptions _options = options.Value;
    private readonly IImageRelayResolver? _relayResolver =
        relayResolver ?? (relayStorage is null ? null : new FixedImageRelayResolver(options.Value, relayStorage));
    private readonly IImagePublicationRelayRepository? _relayRepository = relayRepository;
    internal ImageRetentionPolicy Retention { get; } = new(db, options.Value, clock);
    public bool Enabled => _options.Enabled;
    public string RepositoryScope(string organizationId, string appId) => new Uri(_options.PublicUrl).Authority + "/" + ImagePublicationValidation.Repository(organizationId, appId, "scope")[..^5];
    public const long LockKey = 714615415;
    private const long MaximumRelayBlobBytes = 5_000_000_000_000L;
    private const int MaximumMultipartParts = 10_000;

    public void RequireEnabled()
    {
        if (!_options.Enabled || !Uri.TryCreate(_options.PublicUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && !(_options.AllowInsecureLoopback && uri.Scheme == "http" && uri.IsLoopback)))
        {
            throw Error(ImagePublicationErrors.Unavailable, "Local image publication is not enabled. Retry with selfrun deploy --build-mode source, or set buildMode: source on each sourcePath service in selfrun.yml.");
        }
    }

    public async Task<ImageBuildTargetResponse> TargetResponseAsync(SelfrunApp app, CancellationToken ct)
    {
        var target = await targets.ResolveAsync(app, ct);
        var transports = new List<string> { ImagePublicationTransports.Direct };
        if (await IsRelayAvailableAsync(ct))
        {
            transports.Add(ImagePublicationTransports.Relay);
        }
        return new ImageBuildTargetResponse(target.Version, target.Platform, transports);
    }

    public async Task<ImageRelayPlanResponse> PlanRelayAsync(
        ImagePublication publication,
        PlanImageRelayRequest request,
        ActorIdentity actor,
        CancellationToken ct
    )
    {
        RequireEnabled();
        RequireRelayPublication(publication);
        var relay = await RequireRelayAsync(lastKnown: false, ct);
        var storage = relay.Storage;
        var relayOptions = relay.Settings;
        await CheckMaintenanceAsync(ct);
        await RequireActiveAppAsync(publication.AppId, ct);

        VerifiedRegistryImage verified;
        try
        {
            if (request.Manifest is null || request.Config is null || request.Layers is null)
            {
                throw Error(ImagePublicationErrors.Unsupported, "Image relay plan is incomplete.");
            }
            var manifestDigest = RegistryImageValidator.Digest(request.Manifest);
            verified = RegistryImageValidator.Verify(
                request.Manifest,
                request.Config,
                manifestDigest,
                publication.Platform
            );
            ValidateRelayDescriptors(request.Layers, verified);
            ValidateRelaySizes(verified, relayOptions);
            await RequireRelayProbeAsync(storage, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            await AuditRelayFailureAsync(publication, actor, ex, ct);
            throw;
        }

        var present = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            [verified.Config.Digest] = await registry.BlobExistsAsync(
                publication.Repository,
                verified.Config.Digest,
                verified.Config.Size,
                ct
            )
        };
        foreach (var layer in verified.Layers.DistinctBy(x => x.Digest))
        {
            present[layer.Digest] = await registry.BlobExistsAsync(
                publication.Repository,
                layer.Digest,
                layer.Size,
                ct
            );
        }

        var manifestDigestExpected = verified.ManifestDigest;
        var plan = await LockedAsync(async () =>
        {
            await CheckMaintenanceAsync(ct);
            await db.Entry(publication).ReloadAsync(ct);
            RequireRelayPublication(publication);
            if (publication.ExpiresAt <= clock.GetUtcNow()
                || publication.Status is not (ImagePublicationStatus.Pending or ImagePublicationStatus.Uploading))
            {
                throw Error(ImagePublicationErrors.Incomplete, "Image publication is no longer available for relay upload.");
            }

            var existing = await db.ImagePublicationRelayPlans
                .Include(x => x.Blobs)
                .SingleOrDefaultAsync(x => x.PublicationId == publication.Id, ct);
            if (existing is not null)
            {
                if (!SameRelayPlan(existing, request, verified))
                {
                    throw Error(ImagePublicationErrors.Unsupported, "A different relay plan already exists for this publication.");
                }
                if (existing.State != ImagePublicationRelayPlanState.Planned)
                {
                    throw Error(ImagePublicationErrors.Incomplete, "Image relay plan is no longer accepting uploads.");
                }
                return existing;
            }

            var now = clock.GetUtcNow();
            var openSessions = await db.RegistrySessions
                .Where(x => x.Kind == RegistrySessionKind.Push && x.ReclaimedAt == null)
                .ToListAsync(ct);
            var relayPublications = await db.ImagePublications
                .Where(x =>
                x.Transport == ImagePublicationTransports.Relay
                && (x.Status == ImagePublicationStatus.Uploading || x.Status == ImagePublicationStatus.Importing)
                && x.RetiredAt == null)
                .ToListAsync(ct);
            var openRelay = relayPublications.Count(x => x.ExpiresAt > now);
            if (openSessions.Count(x => x.RevokedAt == null && x.ExpiresAt > now) + openRelay >= 8
                || openSessions.Count(x => x.AppId == publication.AppId && x.RevokedAt == null && x.ExpiresAt > now)
                    + relayPublications.Count(x => x.AppId == publication.AppId && x.ExpiresAt > now) >= 2)
            {
                throw Error(ImagePublicationErrors.QuotaExceeded, "Too many active image uploads; retry later.");
            }

            var currentReservations = await CurrentStorageReservationsAsync(now, ct);
            CheckStorage(verified.SizeBytes, currentReservations);
            var objectPrefix = ImageRelayObjectKeys.PublicationPrefix(
                relayOptions.Prefix,
                publication.OrganizationId,
                publication.AppId,
                publication.Id
            );
            var layerBlobs = verified.Layers
                .DistinctBy(x => x.Digest)
                .Select(layer =>
                {
                    var alreadyPresent = present.TryGetValue(layer.Digest, out var exists) && exists;
                    return new ImagePublicationRelayBlob
                    {
                        PublicationId = publication.Id,
                        Digest = layer.Digest,
                        SizeBytes = layer.Size,
                        MediaType = layer.MediaType,
                        ObjectKey = alreadyPresent ? null : ImageRelayObjectKeys.BlobKey(
                            relayOptions.Prefix,
                            publication.OrganizationId,
                            publication.AppId,
                            publication.Id,
                            layer.Digest
                        ),
                        ImportState = alreadyPresent
                            ? ImagePublicationRelayBlobState.AlreadyPresent
                            : ImagePublicationRelayBlobState.Pending
                    };
                })
                .ToList();
            var descriptorsByDigest = new Dictionary<string, (long Size, bool Present)>(StringComparer.Ordinal)
            {
                [verified.ManifestDigest] = (request.Manifest.LongLength, false),
                [verified.Config.Digest] = (verified.Config.Size, present[verified.Config.Digest])
            };
            foreach (var layer in verified.Layers.DistinctBy(x => x.Digest))
            {
                descriptorsByDigest.TryAdd(layer.Digest, (layer.Size, present[layer.Digest]));
            }
            var reservedBytes = descriptorsByDigest.Values
                .Where(x => !x.Present)
                .Aggregate(0L, (total, x) => checked(total + x.Size));

            var created = new ImagePublicationRelayPlan
            {
                PublicationId = publication.Id,
                ManifestBytes = request.Manifest.ToArray(),
                ExpectedManifestDigest = manifestDigestExpected,
                ManifestSizeBytes = request.Manifest.LongLength,
                ManifestImportState = ImagePublicationRelayBlobState.Pending,
                ConfigBytes = request.Config.ToArray(),
                ConfigDigest = verified.Config.Digest,
                ConfigSizeBytes = verified.Config.Size,
                ConfigMediaType = verified.Config.MediaType,
                ConfigImportState = present[verified.Config.Digest]
                    ? ImagePublicationRelayBlobState.AlreadyPresent
                    : ImagePublicationRelayBlobState.Pending,
                TotalSizeBytes = verified.SizeBytes,
                ReservedBytes = reservedBytes,
                ObjectPrefix = objectPrefix,
                State = ImagePublicationRelayPlanState.Planned,
                CreatedAt = now,
                UpdatedAt = now,
                Revision = 1,
                Blobs = layerBlobs
            };
            lifecycle.BeginUpload(publication);
            db.ImagePublicationRelayPlans.Add(created);
            await audit.AppendAsync(
                publication.OrganizationId,
                publication.AppId,
                actor.Describe(),
                "image_publication.relay_planned",
                publication.Id + " " + manifestDigestExpected,
                ct
            );
            return created;
        }, ct);

        try
        {
            await EnsureRelayMultipartUploadsAsync(plan.PublicationId, relay, ct);
            return await CreateRelayPlanResponseAsync(plan.PublicationId, relay, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            throw Error(ImagePublicationErrors.RegistryUnavailable, "Image relay planning failed.");
        }
    }

    public async Task<RefreshImageRelayUrlsResponse> RefreshRelayUrlsAsync(
        ImagePublication publication,
        RefreshImageRelayUrlsRequest request,
        CancellationToken ct
    )
    {
        RequireEnabled();
        RequireRelayPublication(publication);
        // Uploads planned before the relay was disabled may still finish with the last known settings.
        var relay = await RequireRelayAsync(lastKnown: true, ct);
        var storage = relay.Storage;
        var relayOptions = relay.Settings;
        await CheckMaintenanceAsync(ct);
        await RequireActiveAppAsync(publication.AppId, ct);
        if (request?.Blobs is null || request.Blobs.Count == 0
            || request.Blobs.Select(x => x.Digest).Distinct(StringComparer.Ordinal).Count() != request.Blobs.Count)
        {
            throw Error(ImagePublicationErrors.Unsupported, "Image relay URL refresh request is invalid.");
        }

        return await LockedAsync(async () =>
        {
            await CheckMaintenanceAsync(ct);
            await db.Entry(publication).ReloadAsync(ct);
            var now = clock.GetUtcNow();
            var plan = await db.ImagePublicationRelayPlans
                .AsNoTracking()
                .Include(x => x.Blobs)
                .SingleOrDefaultAsync(x => x.PublicationId == publication.Id, ct);
            if (plan is null || plan.State != ImagePublicationRelayPlanState.Planned
                || publication.Status != ImagePublicationStatus.Uploading || publication.ExpiresAt <= now)
            {
                throw Error(ImagePublicationErrors.Incomplete, "Image relay plan is unavailable for URL refresh.");
            }

            await RequireRelayProbeAsync(storage, ct);
            var blobs = new List<ImageRelayBlobUrlsResponse>();
            foreach (var requested in request.Blobs)
            {
                var blob = plan.Blobs.SingleOrDefault(x => x.Digest == requested.Digest);
                if (blob is null || blob.ImportState == ImagePublicationRelayBlobState.AlreadyPresent)
                {
                    throw Error(ImagePublicationErrors.Unsupported, "Image relay URL refresh references an unavailable blob.");
                }

                if (blob.SizeBytes <= relayOptions.PartSizeBytes)
                {
                    if (requested.PartNumbers.Count != 0)
                    {
                        throw Error(ImagePublicationErrors.Unsupported, "Single-part relay uploads do not accept part numbers.");
                    }
                    blobs.Add(new ImageRelayBlobUrlsResponse(
                        blob.Digest,
                        storage.CreatePresignedPutUrl(
                            blob.ObjectKey!,
                            blob.MediaType,
                            blob.SizeBytes,
                            relayOptions.UrlLifetime
                        ),
                        []
                    ));
                    continue;
                }

                var partCount = PartCount(blob.SizeBytes, relayOptions.PartSizeBytes);
                if (blob.UploadId is null || blob.MultipartCompleted || requested.PartNumbers.Count == 0
                    || requested.PartNumbers.Distinct().Count() != requested.PartNumbers.Count
                    || requested.PartNumbers.Any(x => x < 1 || x > partCount))
                {
                    throw Error(ImagePublicationErrors.Unsupported, "Multipart relay URL refresh request is invalid.");
                }
                var parts = requested.PartNumbers.Order()
                    .Select(part => new ImageRelayPartUrl(
                        part,
                        PartSize(blob.SizeBytes, relayOptions.PartSizeBytes, part),
                        storage.CreatePresignedPartUrl(
                            blob.ObjectKey!,
                            blob.UploadId,
                            part,
                            PartSize(blob.SizeBytes, relayOptions.PartSizeBytes, part),
                            relayOptions.UrlLifetime
                        )
                    ))
                    .ToArray();
                blobs.Add(new ImageRelayBlobUrlsResponse(blob.Digest, null, parts));
            }

            return new RefreshImageRelayUrlsResponse(now.Add(relayOptions.UrlLifetime), blobs);
        }, ct);
    }

    public async Task<CompleteImageRelayResponse> CompleteRelayAsync(
        ImagePublication publication,
        CompleteImageRelayRequest request,
        ActorIdentity actor,
        CancellationToken ct
    )
    {
        RequireEnabled();
        RequireRelayPublication(publication);
        // Uploads planned before the relay was disabled may still finish with the last known settings.
        var relay = await RequireRelayAsync(lastKnown: true, ct);
        var storage = relay.Storage;
        var relayOptions = relay.Settings;
        await CheckMaintenanceAsync(ct);
        await RequireActiveAppAsync(publication.AppId, ct);
        if (request?.Uploads is null)
        {
            throw Error(ImagePublicationErrors.Unsupported, "Image relay completion request is invalid.");
        }

        return await LockedAsync(async () =>
        {
            await CheckMaintenanceAsync(ct);
            await db.Entry(publication).ReloadAsync(ct);
            var current = await db.ImagePublicationRelayPlans
                .Include(x => x.Publication)
                .Include(x => x.Blobs)
                .SingleOrDefaultAsync(x => x.PublicationId == publication.Id, ct);
            if (current is null || current.State != ImagePublicationRelayPlanState.Planned
                || current.Publication.Status != ImagePublicationStatus.Uploading
                || current.Publication.ExpiresAt <= clock.GetUtcNow())
            {
                throw Error(ImagePublicationErrors.Incomplete, "Image relay plan changed before it could be sealed.");
            }

            var multipart = current.Blobs
                .Where(x => x.ImportState != ImagePublicationRelayBlobState.AlreadyPresent
                    && x.SizeBytes > relayOptions.PartSizeBytes)
                .ToDictionary(x => x.Digest, StringComparer.Ordinal);
            if (request.Uploads.Select(x => x.Digest).Distinct(StringComparer.Ordinal).Count() != request.Uploads.Count
                || request.Uploads.Any(x => !multipart.ContainsKey(x.Digest)))
            {
                throw Error(ImagePublicationErrors.Unsupported, "Image relay completion contains an unexpected multipart upload.");
            }
            foreach (var (digest, blob) in multipart)
            {
                var upload = request.Uploads.SingleOrDefault(x => x.Digest == digest);
                if (blob.MultipartCompleted)
                {
                    if (upload is not null && upload.UploadId != blob.UploadId)
                    {
                        throw Error(ImagePublicationErrors.Unsupported, "Image relay multipart upload identity changed.");
                    }
                    continue;
                }
                if (blob.UploadId is null || upload is null || upload.UploadId != blob.UploadId
                    || !ValidCompletedParts(blob, upload.Parts, relayOptions.PartSizeBytes))
                {
                    throw Error(ImagePublicationErrors.Unsupported, "Image relay multipart completion is incomplete or invalid.");
                }
            }

            foreach (var upload in request.Uploads)
            {
                var blob = multipart[upload.Digest];
                if (blob.MultipartCompleted) { continue; }
                try
                {
                    await storage.CompleteMultipartUploadAsync(
                        blob.ObjectKey!,
                        blob.UploadId!,
                        upload.Parts.OrderBy(x => x.PartNumber).ToArray(),
                        ct
                    );
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception exception) when (
                    S3ImageRelayStorage.IsExpectedRelayNetworkFailure(exception)
                )
                {
                    if (!await RelayObjectHasSizeAsync(storage, blob.ObjectKey!, blob.SizeBytes, ct))
                    {
                        throw Error(ImagePublicationErrors.RegistryUnavailable, "Image relay multipart completion failed.");
                    }
                }
                blob.MultipartCompleted = true;
                Touch(current, clock.GetUtcNow());
            }

            foreach (var blob in current.Blobs.Where(x =>
                x.ImportState != ImagePublicationRelayBlobState.AlreadyPresent))
            {
                if (!await RelayObjectHasSizeAsync(storage, blob.ObjectKey!, blob.SizeBytes, ct))
                {
                    throw Error(ImagePublicationErrors.Incomplete, "An image relay layer is missing or has an invalid size.");
                }
            }

            if (current.Blobs.Any(x => x.SizeBytes > relayOptions.PartSizeBytes
                && x.ImportState != ImagePublicationRelayBlobState.AlreadyPresent
                && !x.MultipartCompleted))
            {
                throw Error(ImagePublicationErrors.Incomplete, "Image relay multipart uploads are not complete.");
            }
            current.State = ImagePublicationRelayPlanState.Sealed;
            current.SealedAt = clock.GetUtcNow();
            current.Publication.Status = ImagePublicationStatus.Importing;
            current.Publication.ManifestDigest = current.ExpectedManifestDigest;
            current.Publication.SizeBytes = current.TotalSizeBytes;
            current.Publication.UpdatedAt = current.SealedAt.Value;
            current.Publication.Revision++;
            Touch(current, current.SealedAt.Value);
            await audit.AppendAsync(
                current.Publication.OrganizationId,
                current.Publication.AppId,
                actor.Describe(),
                "image_publication.relay_sealed",
                current.PublicationId + " " + current.ExpectedManifestDigest,
                ct
            );
            return new CompleteImageRelayResponse(
                current.ExpectedManifestDigest,
                current.Publication.Status.ToString().ToLowerInvariant()
            );
        }, ct);
    }

    public Task<ImagePublicationRelayCancelResult> RequestRelayCancelAsync(
        ImagePublication publication,
        CancellationToken ct
    )
    {
        RequireRelayPublication(publication);
        return RequireRelayRepository().RequestCancelAsync(publication.Id, ct);
    }

    public Task LockAsync(CancellationToken ct) => LockAsync(db, ct);

    public static async Task LockAsync(SelfrunDbContext db, CancellationToken ct)
    {
        if (db.Database.IsNpgsql()) { await db.Database.ExecuteSqlRawAsync($"SELECT pg_advisory_xact_lock({LockKey})", ct); }
    }

    public async Task<T> LockedAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await LockAsync(ct);
            var result = await action();
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return result;
        });
    }

    public async Task CheckMaintenanceAsync(CancellationToken ct)
    {
        if (await db.RegistryMaintenanceStates.AnyAsync(x => x.Id == "registry" && x.WritesBlocked, ct))
        {
            throw Error(ImagePublicationErrors.Maintenance, "Registry maintenance is in progress; retry later.");
        }
    }

    public async Task<ImagePublication> CreateAsync(SelfrunApp app, CreateImagePublicationRequest request, ActorIdentity actor, CancellationToken ct)
    {
        RequireEnabled();
        if (!ImagePublicationValidation.Validate(request).IsValid) { throw Error(ImagePublicationErrors.Unsupported, "Invalid image publication request."); }
        if (request.Transport == ImagePublicationTransports.Relay && !await IsRelayEnabledAsync(ct))
        { throw Error(ImagePublicationErrors.Unavailable, "Image relay is not enabled on this registry."); }
        return await LockedAsync(async () =>
        {
            await CheckMaintenanceAsync(ct);
            var key = Guid.Parse(request.IdempotencyKey).ToString("D");
            var existing = await db.ImagePublications.SingleOrDefaultAsync(x => x.AppId == app.Id && x.IdempotencyKey == key, ct);
            if (existing is not null)
            {
                if (existing.ServiceName != request.ServiceName || existing.InputSha256 != request.InputSha256 || existing.TargetVersion != request.Target.Version || existing.Platform != request.Target.Platform || existing.Transport != request.Transport)
                { throw Error(ImagePublicationErrors.Unsupported, "Idempotency key was already used for different image inputs."); }
                return existing;
            }
            var count = await db.ImagePublications.CountAsync(x => x.AppId == app.Id && x.RetiredAt == null, ct);
            if (count >= 128)
            {
                var (retired, _) = await Retention.RetireAsync(app.Id, ct);
                if (count - retired >= 128)
                { throw Error(ImagePublicationErrors.QuotaExceeded, "App image publication limit reached."); }
            }
            var currentApp = await db.Apps.AsNoTracking().SingleAsync(x => x.Id == app.Id && x.OrganizationId == app.OrganizationId, ct);
            var target = await targets.ResolveAsync(currentApp, ct);
            var publication = lifecycle.Create(currentApp, request, target);
            db.ImagePublications.Add(publication);
            await audit.AppendAsync(app.OrganizationId, app.Id, actor.Describe(), "image_publication.created", publication.Id, ct);
            return publication;
        }, ct);
    }

    public Task RetireAfterSuccessAsync(string appId, CancellationToken ct) => LockedAsync(async () =>
    {
        await Retention.RetireAsync(appId, ct);
        return true;
    }, ct);

    public async Task<ImagePublicationCredentialsResponse> CredentialsAsync(ImagePublication publication, ActorIdentity actor, CancellationToken ct)
    {
        RequireEnabled();
        return await LockedAsync(async () =>
        {
            await CheckMaintenanceAsync(ct);
            await db.Entry(publication).ReloadAsync(ct);
            RequireDirectTransport(publication);
            await RequireActiveAppAsync(publication.AppId, ct);
            lifecycle.BeginUpload(publication);
            var now = clock.GetUtcNow();
            var open = await db.RegistrySessions.Where(x => x.Kind == RegistrySessionKind.Push && x.ReclaimedAt == null).ToListAsync(ct);
            var relayPublications = await db.ImagePublications
                .Where(x =>
                x.Transport == ImagePublicationTransports.Relay
                && (x.Status == ImagePublicationStatus.Uploading || x.Status == ImagePublicationStatus.Importing)
                && x.RetiredAt == null)
                .ToListAsync(ct);
            var relayInstanceUploads = relayPublications.Count(x => x.ExpiresAt > now);
            var relayAppUploads = relayPublications.Count(x =>
                x.AppId == publication.AppId && x.ExpiresAt > now);
            if (open.Count(x => x.RevokedAt == null && x.ExpiresAt > now) + relayInstanceUploads >= 8
                || open.Count(x => x.AppId == publication.AppId && x.RevokedAt == null && x.ExpiresAt > now) + relayAppUploads >= 2)
            { throw Error(ImagePublicationErrors.QuotaExceeded, "Too many active image uploads; retry later."); }
            CheckStorage(0, await CurrentStorageReservationsAsync(now, ct));
            var secret = RegistryTokens.NewSecret();
            var session = new RegistrySession
            {
                Id = ids.NewId("rs"),
                AppId = publication.AppId,
                OrganizationId = publication.OrganizationId,
                ImagePublicationId = publication.Id,
                SubjectId = actor.ApiKeyId ?? actor.UserId ?? throw new UnauthorizedAccessException(),
                SubjectKind = actor.Kind,
                Kind = RegistrySessionKind.Push,
                CredentialHash = RegistryTokens.Hash(secret),
                CreatedAt = now,
                ExpiresAt = now.AddHours(2)
            };
            db.RegistrySessions.Add(session);
            await db.SaveChangesAsync(ct);
            return new ImagePublicationCredentialsResponse(new Uri(_options.PublicUrl).Authority, publication.Repository, publication.CandidateTag, session.Id, secret, session.ExpiresAt);
        }, ct);
    }

    public void CheckStorage(long requiredBytes = 0, long existingReservations = 0)
    {
        if (!Directory.Exists(_options.StoragePath)) { throw Error(ImagePublicationErrors.RegistryUnavailable, "Registry storage volume is not mounted."); }
        if (requiredBytes < 0 || existingReservations < 0 || requiredBytes > long.MaxValue - existingReservations)
        { throw Error(ImagePublicationErrors.QuotaExceeded, "Registry shared-volume reserve is exhausted."); }
        var drive = new DriveInfo(_options.StoragePath);
        var floor = Math.Max(_options.MinFreeBytes, (long)(drive.TotalSize * 0.15));
        var reservation = requiredBytes + existingReservations;
        if (drive.AvailableFreeSpace < floor || drive.AvailableFreeSpace - floor < reservation)
        { throw Error(ImagePublicationErrors.QuotaExceeded, "Registry shared-volume reserve is exhausted."); }
    }

    public async Task<ImagePublication> CompleteAsync(ImagePublication publication, string digest, ActorIdentity actor, CancellationToken ct)
    {
        RequireEnabled();
        return await LockedAsync(async () =>
        {
            await CheckMaintenanceAsync(ct);
            await db.Entry(publication).ReloadAsync(ct);
            RequireDirectTransport(publication);
            await RequireActiveAppAsync(publication.AppId, ct);
            if (publication.RetiredAt is not null)
            { throw Error(ImagePublicationErrors.Expired, "Image publication has been retired."); }
            var verified = await registry.VerifyAsync(publication.Repository, digest, publication.Platform, ct);
            if (publication.Status != ImagePublicationStatus.Ready)
            {
                var app = await db.Apps.AsNoTracking().SingleAsync(x => x.Id == publication.AppId, ct);
                if (app.DeletionStatus is not null || (await targets.ResolveAsync(app, ct)) != new ImageBuildTarget(publication.TargetVersion, publication.Platform))
                { throw Error(ImagePublicationErrors.PlatformChanged, "Build target changed before image publication."); }
            }
            lifecycle.Complete(publication, verified.Manifest, verified.Config, digest);
            foreach (var session in await db.RegistrySessions.Where(x => x.ImagePublicationId == publication.Id && x.Kind == RegistrySessionKind.Push && x.RevokedAt == null).ToListAsync(ct))
            { session.RevokedAt = clock.GetUtcNow(); session.Revision++; }
            await audit.AppendAsync(publication.OrganizationId, publication.AppId, actor.Describe(), "image_publication.ready", publication.Id + " " + digest, ct);
            return publication;
        }, ct);
    }

    public async Task<RegistrySession?> ActiveSessionAsync(string id, CancellationToken ct)
    {
        if (!_options.Enabled) { return null; }
        var now = clock.GetUtcNow();
        var session = await db.RegistrySessions.AsNoTracking().Include(x => x.ImagePublication).Include(x => x.App)
            .SingleOrDefaultAsync(x => x.Id == id && x.RevokedAt == null, ct);
        if (session is null || session.ExpiresAt <= now || session.App.DeletionStatus is not null || session.ImagePublication is null || session.ImagePublication.RetiredAt is not null) { return null; }
        if (session.Kind == RegistrySessionKind.Pull)
        {
            return await db.Deployments.AnyAsync(x => x.Id == session.DeploymentId && x.AppId == session.AppId && x.OrganizationId == session.OrganizationId &&
                x.OwnershipToken == session.OwnershipToken && x.OwnershipToken != null && x.WorkerId == session.SubjectId &&
                db.ServerInstances.Any(server => server.Id == session.ServerId && server.AppId == session.AppId &&
                    server.OrganizationId == session.OrganizationId && server.Status != ServerInstance.RetiredStatus) &&
                (x.Status == DeploymentStatus.Provisioning || x.Status == DeploymentStatus.Deploying || x.Status == DeploymentStatus.Verifying), ct) ? session : null;
        }
        if (session.ImagePublication.Status is not (ImagePublicationStatus.Pending or ImagePublicationStatus.Uploading) || session.ImagePublication.ExpiresAt <= now) { return null; }
        if (session.SubjectKind == "api_key")
        {
            var key = await db.ApiKeys.AsNoTracking().SingleOrDefaultAsync(x => x.Id == session.SubjectId && x.OrganizationId == session.OrganizationId && x.RevokedAt == null, ct);
            if (key is null || key.ExpiresAt <= now) { return null; }
            var actor = new ActorIdentity("api_key", null, key.Id, key.OrganizationId, JsonSerializer.Deserialize<HashSet<string>>(key.ScopesJson) ?? []);
            return await authorization.CanAccessAppAsync(actor, session.AppId, OrganizationAction.CreateDeployments, ct) ? session : null;
        }
        var user = new ActorIdentity("browser_session", session.SubjectId, null, null, new HashSet<string>());
        return await authorization.CanAccessAppAsync(user, session.AppId, OrganizationAction.CreateDeployments, ct) ? session : null;
    }

    public async Task ChargeAsync(string id, int bytes, CancellationToken ct)
    {
        await CheckMaintenanceAsync(ct);
        var drive = new DriveInfo(_options.StoragePath);
        var now = clock.GetUtcNow();
        var reservations = await CurrentStorageReservationsAsync(now, ct);
        var floor = Math.Max(_options.MinFreeBytes, (long)(drive.TotalSize * 0.15));
        if (bytes < 0 || drive.AvailableFreeSpace < floor
            || drive.AvailableFreeSpace - floor < bytes
            || drive.AvailableFreeSpace - floor - bytes < reservations)
        { throw Error(ImagePublicationErrors.QuotaExceeded, "Registry shared-volume reserve is exhausted."); }
        var changed = await db.RegistrySessions.Where(x => x.Id == id && x.Kind == RegistrySessionKind.Push && x.RevokedAt == null && x.ExpiresAt > now && x.ChargedBytes <= long.MaxValue - bytes)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ChargedBytes, x => x.ChargedBytes + bytes).SetProperty(x => x.Revision, x => x.Revision + 1), ct);
        if (changed != 1) { throw Error(ImagePublicationErrors.QuotaExceeded, "Upload session is unavailable or byte accounting overflowed."); }
    }

    private async Task<ResolvedImageRelay> RequireRelayAsync(bool lastKnown, CancellationToken ct)
    {
        var relay = _relayResolver is null ? null
            : lastKnown ? await _relayResolver.ResolveLastKnownAsync(ct)
            : await _relayResolver.ResolveAsync(ct);
        return relay ?? throw Error(ImagePublicationErrors.Unavailable, "Image relay is not enabled on this registry.");
    }

    private async Task<bool> IsRelayEnabledAsync(CancellationToken ct) =>
        _relayResolver is not null && await _relayResolver.ResolveAsync(ct) is not null;

    private async Task<bool> IsRelayAvailableAsync(CancellationToken ct)
    {
        if (_relayResolver is null)
        {
            return false;
        }
        ResolvedImageRelay? relay;
        try
        {
            relay = await _relayResolver.ResolveAsync(ct);
        }
        catch (SecretStoreUnavailableException)
        {
            // Discovery degrades to direct transport while the relay credential cannot be read.
            return false;
        }
        return relay is not null && (await relay.Storage.ProbeAsync(ct)).Available;
    }

    private IImagePublicationRelayRepository RequireRelayRepository() =>
        _relayRepository ?? throw Error(ImagePublicationErrors.Unavailable, "Image relay persistence is unavailable.");

    private static void RequireRelayPublication(ImagePublication publication)
    {
        if (publication.Transport != ImagePublicationTransports.Relay)
        {
            throw Error(ImagePublicationErrors.Unsupported, "Image publication does not use relay transport.");
        }
    }

    private static void ValidateRelayDescriptors(
        IReadOnlyList<ImageRelayBlobDescriptor> requested,
        VerifiedRegistryImage verified
    )
    {
        if (requested.Count != verified.Layers.Count)
        {
            throw Error(ImagePublicationErrors.Incomplete, "Layer descriptors do not match the manifest.");
        }
        for (var index = 0; index < requested.Count; index++)
        {
            var actual = verified.Layers[index];
            var claimed = requested[index];
            if (claimed is null || claimed.Digest != actual.Digest
                || claimed.SizeBytes != actual.Size
                || claimed.MediaType != actual.MediaType)
            {
                throw Error(ImagePublicationErrors.Incomplete, "Layer descriptors do not match the manifest.");
            }
        }
    }

    private static void ValidateRelaySizes(VerifiedRegistryImage verified, ImageRelayStorageSettings relayOptions)
    {
        foreach (var blob in verified.Layers.DistinctBy(x => x.Digest))
        {
            if (blob.Size < 0 || blob.Size > MaximumRelayBlobBytes
                || (blob.Size > relayOptions.PartSizeBytes
                    && PartCount(blob.Size, relayOptions.PartSizeBytes) > MaximumMultipartParts))
            {
                throw Error(ImagePublicationErrors.Unsupported, "Image layer exceeds the relay size limit.");
            }
        }
    }

    private async Task RequireRelayProbeAsync(IImageRelayStorage storage, CancellationToken ct)
    {
        var probe = await storage.ProbeAsync(ct);
        if (!probe.Available)
        {
            throw Error(ImagePublicationErrors.RegistryUnavailable, "Image relay storage is temporarily unavailable.");
        }
    }

    private async Task<long> CurrentStorageReservationsAsync(DateTimeOffset now, CancellationToken ct)
    {
        var relayPlans = await db.ImagePublicationRelayPlans
            .Include(x => x.Publication)
            .Where(x => x.State == ImagePublicationRelayPlanState.Planned
                || x.State == ImagePublicationRelayPlanState.Sealed
                || x.State == ImagePublicationRelayPlanState.Importing
                || x.State == ImagePublicationRelayPlanState.CancelRequested)
            .ToListAsync(ct);
        var relay = relayPlans
            .Where(x => x.State != ImagePublicationRelayPlanState.Planned
                || x.Publication.ExpiresAt > now)
            .Sum(x => x.ReservedBytes);
        var openSessions = await db.RegistrySessions
            .Where(x => x.Kind == RegistrySessionKind.Push && x.RevokedAt == null
                && x.ReclaimedAt == null)
            .ToListAsync(ct);
        var sessions = openSessions.Where(x => x.ExpiresAt > now).Sum(x => x.ReservedBytes);
        if (relay > long.MaxValue - sessions)
        {
            throw Error(ImagePublicationErrors.QuotaExceeded, "Registry shared-volume reserve is exhausted.");
        }
        return relay + sessions;
    }

    private static bool SameRelayPlan(
        ImagePublicationRelayPlan plan,
        PlanImageRelayRequest request,
        VerifiedRegistryImage verified
    )
    {
        if (plan.ExpectedManifestDigest != verified.ManifestDigest
            || !plan.ManifestBytes.AsSpan().SequenceEqual(request.Manifest)
            || !plan.ConfigBytes.AsSpan().SequenceEqual(request.Config)
            || plan.ConfigDigest != verified.Config.Digest
            || plan.ConfigSizeBytes != verified.Config.Size
            || plan.ConfigMediaType != verified.Config.MediaType)
        {
            return false;
        }
        var expected = verified.Layers.DistinctBy(x => x.Digest).OrderBy(x => x.Digest, StringComparer.Ordinal).ToArray();
        var actual = plan.Blobs.OrderBy(x => x.Digest, StringComparer.Ordinal).ToArray();
        return expected.Length == actual.Length
            && expected.Zip(actual).All(pair => pair.First.Digest == pair.Second.Digest
                && pair.First.Size == pair.Second.SizeBytes
                && pair.First.MediaType == pair.Second.MediaType);
    }

    private async Task EnsureRelayMultipartUploadsAsync(string publicationId, ResolvedImageRelay relay, CancellationToken ct)
    {
        var storage = relay.Storage;
        var relayOptions = relay.Settings;
        while (true)
        {
            var started = await LockedAsync(async () =>
            {
                var plan = await db.ImagePublicationRelayPlans
                    .Include(x => x.Blobs)
                    .SingleAsync(x => x.PublicationId == publicationId, ct);
                if (plan.State != ImagePublicationRelayPlanState.Planned)
                {
                    throw Error(ImagePublicationErrors.Incomplete, "Image relay plan is no longer available.");
                }
                var blob = plan.Blobs.FirstOrDefault(x =>
                    x.ImportState != ImagePublicationRelayBlobState.AlreadyPresent
                    && x.SizeBytes > relayOptions.PartSizeBytes
                    && x.UploadId is null);
                if (blob is null)
                {
                    return false;
                }

                blob.UploadId = await storage.BeginMultipartUploadAsync(
                    blob.ObjectKey!,
                    blob.MediaType,
                    ct
                );
                Touch(plan, clock.GetUtcNow());
                return true;
            }, ct);
            if (!started)
            {
                return;
            }
        }
    }

    private async Task<ImageRelayPlanResponse> CreateRelayPlanResponseAsync(
        string publicationId,
        ResolvedImageRelay relay,
        CancellationToken ct
    )
    {
        var relayOptions = relay.Settings;
        var plan = await db.ImagePublicationRelayPlans
            .AsNoTracking()
            .Include(x => x.Blobs)
            .SingleAsync(x => x.PublicationId == publicationId, ct);
        if (plan.State != ImagePublicationRelayPlanState.Planned)
        {
            throw Error(ImagePublicationErrors.Incomplete, "Image relay plan is no longer available.");
        }

        var storage = relay.Storage;
        var blobs = new List<ImageRelayBlobPlan>();
        foreach (var blob in plan.Blobs.OrderBy(x => x.Digest, StringComparer.Ordinal))
        {
            if (blob.ImportState == ImagePublicationRelayBlobState.AlreadyPresent)
            {
                blobs.Add(new ImageRelayBlobPlan(blob.Digest, blob.SizeBytes, true, null, null, []));
            }
            else if (blob.SizeBytes <= relayOptions.PartSizeBytes)
            {
                blobs.Add(new ImageRelayBlobPlan(
                    blob.Digest,
                    blob.SizeBytes,
                    false,
                    storage.CreatePresignedPutUrl(
                        blob.ObjectKey!,
                        blob.MediaType,
                        blob.SizeBytes,
                        relayOptions.UrlLifetime
                    ),
                    null,
                    []
                ));
            }
            else
            {
                if (blob.MultipartCompleted)
                {
                    throw Error(ImagePublicationErrors.Incomplete, "Multipart upload is already complete; retry the seal request.");
                }
                if (blob.UploadId is null)
                {
                    throw Error(ImagePublicationErrors.RegistryUnavailable, "Image relay multipart upload is unavailable.");
                }
                var parts = Enumerable.Range(1, PartCount(blob.SizeBytes, relayOptions.PartSizeBytes))
                    .Select(part => new ImageRelayPartUrl(
                        part,
                        PartSize(blob.SizeBytes, relayOptions.PartSizeBytes, part),
                        storage.CreatePresignedPartUrl(
                            blob.ObjectKey!,
                            blob.UploadId,
                            part,
                            PartSize(blob.SizeBytes, relayOptions.PartSizeBytes, part),
                            relayOptions.UrlLifetime
                        )
                    ))
                    .ToArray();
                blobs.Add(new ImageRelayBlobPlan(
                    blob.Digest,
                    blob.SizeBytes,
                    false,
                    null,
                    blob.UploadId,
                    parts
                ));
            }
        }
        return new ImageRelayPlanResponse(
            plan.ExpectedManifestDigest,
            plan.TotalSizeBytes,
            relayOptions.PartSizeBytes,
            clock.GetUtcNow().Add(relayOptions.UrlLifetime),
            blobs
        );
    }

    private async Task<bool> RelayObjectHasSizeAsync(
        IImageRelayStorage storage,
        string key,
        long expectedSize,
        CancellationToken ct
    )
    {
        try
        {
            var contentLength = await storage.GetObjectContentLengthAsync(key, ct);
            return contentLength == expectedSize;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (
            S3ImageRelayStorage.IsExpectedRelayNetworkFailure(exception)
        )
        {
            return false;
        }
    }

    private static bool ValidCompletedParts(
        ImagePublicationRelayBlob blob,
        IReadOnlyList<ImageRelayCompletedPart> parts,
        long partSize
    )
    {
        var count = PartCount(blob.SizeBytes, partSize);
        if (parts is null || parts.Count != count
            || parts.Select(x => x.PartNumber).Distinct().Count() != count
            || parts.Any(x => x.PartNumber < 1 || x.PartNumber > count
                || string.IsNullOrWhiteSpace(x.ETag) || x.ETag.Length > 256
                || x.ETag.Any(char.IsControl)))
        {
            return false;
        }
        return parts.Select(x => x.PartNumber).Order().SequenceEqual(Enumerable.Range(1, count));
    }

    private static int PartCount(long sizeBytes, long partSizeBytes)
    {
        if (sizeBytes <= 0 || partSizeBytes <= 0)
        {
            return 0;
        }
        var count = sizeBytes / partSizeBytes + (sizeBytes % partSizeBytes == 0 ? 0 : 1);
        return count > int.MaxValue ? int.MaxValue : (int)count;
    }

    private static long PartSize(long blobSize, long partSize, int partNumber)
    {
        var start = (long)(partNumber - 1) * partSize;
        return Math.Min(partSize, blobSize - start);
    }

    private async Task AuditRelayFailureAsync(
        ImagePublication publication,
        ActorIdentity actor,
        Exception exception,
        CancellationToken ct
    )
    {
        var code = exception is RegistryImageValidationException validation
            ? validation.Code
            : ImagePublicationErrors.RegistryUnavailable;
        try
        {
            await LockedAsync(async () =>
            {
                await audit.AppendAsync(
                    publication.OrganizationId,
                    publication.AppId,
                    actor.Describe(),
                    "image_publication.relay_failed",
                    publication.Id + " " + code,
                    ct
                );
                return true;
            }, ct);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private static void Touch(ImagePublicationRelayPlan plan, DateTimeOffset now)
    {
        plan.UpdatedAt = now;
        plan.Revision++;
    }

    public async Task<ImagePublicationCredentialsResponse> PullCredentialsAsync(Deployment deployment, ImagePublication publication, string serverId, CancellationToken ct)
    {
        RequireEnabled();
        var secret = RegistryTokens.NewSecret();
        var session = new RegistrySession
        {
            Id = ids.NewId("rs"),
            AppId = deployment.AppId,
            OrganizationId = deployment.OrganizationId,
            ImagePublicationId = publication.Id,
            DeploymentId = deployment.Id,
            OwnershipToken = deployment.OwnershipToken,
            ServerId = serverId,
            SubjectId = deployment.WorkerId ?? "worker",
            SubjectKind = "worker",
            Kind = RegistrySessionKind.Pull,
            CredentialHash = RegistryTokens.Hash(secret),
            CreatedAt = clock.GetUtcNow(),
            ExpiresAt = clock.GetUtcNow().AddMinutes(30)
        };
        if (publication.AppId != deployment.AppId || publication.OrganizationId != deployment.OrganizationId || publication.Status != ImagePublicationStatus.Ready || publication.RetiredAt != null || deployment.OwnershipToken is null ||
            !await db.ServerInstances.AnyAsync(x => x.Id == serverId && x.AppId == deployment.AppId &&
                x.OrganizationId == deployment.OrganizationId && x.Status != ServerInstance.RetiredStatus, ct))
        { throw new UnauthorizedAccessException("Image pull scope is invalid."); }
        db.RegistrySessions.Add(session);
        await db.SaveChangesAsync(ct);
        return new ImagePublicationCredentialsResponse(new Uri(_options.PublicUrl).Authority, publication.Repository, publication.CandidateTag, session.Id, secret, session.ExpiresAt);
    }

    private async Task RequireActiveAppAsync(string appId, CancellationToken ct)
    {
        if (!await db.Apps.AsNoTracking().AnyAsync(x => x.Id == appId && x.DeletionStatus == null, ct))
        { throw Error(ImagePublicationErrors.Incomplete, "Application is unavailable or being deleted."); }
    }

    private static void RequireDirectTransport(ImagePublication publication)
    {
        if (publication.Transport != ImagePublicationTransports.Direct)
        { throw Error(ImagePublicationErrors.Unsupported, "Relay publications must use the relay upload flow."); }
    }

    public async Task FinalizeDeploymentAsync(SelfrunApp app, Deployment deployment, CancellationToken ct, SelfrunDbContext? bindingDb = null)
    {
        RequireEnabled();
        await CheckMaintenanceAsync(ct);
        await RequireActiveAppAsync(app.Id, ct);
        var store = bindingDb ?? db;
        var target = await targets.ResolveAsync(app, ct);
        var requested = deployment.RequestedServiceNamesJson is null ? null : JsonSerializer.Deserialize<HashSet<string>>(deployment.RequestedServiceNamesJson);
        foreach (var service in deployment.Services.Where(x => x.ImagePublicationId != null))
        {
            var publication = await store.ImagePublications.SingleOrDefaultAsync(x => x.Id == service.ImagePublicationId, ct);
            var previouslyBound = await store.DeploymentServices.AnyAsync(x => x.ImagePublicationId == service.ImagePublicationId, ct);
            if (previouslyBound && publication is { RetiredAt: not null, ManifestDigest: not null })
            {
                var original = publication;
                var equivalents = await store.ImagePublications.Where(x => x.AppId == app.Id &&
                    x.OrganizationId == app.OrganizationId && x.ServiceName == service.Name &&
                    x.Repository == original.Repository && x.ManifestDigest == original.ManifestDigest &&
                    x.Platform == original.Platform && x.TargetVersion == original.TargetVersion &&
                    x.Status == ImagePublicationStatus.Ready && x.RetiredAt == null &&
                    store.DeploymentServices.Any(s => s.ImagePublicationId == x.Id)).ToListAsync(ct);
                publication = equivalents.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id, StringComparer.Ordinal).FirstOrDefault();
            }
            var bindingTarget = publication is not null && requested is not null && !requested.Contains(service.Name) ? target with { Version = publication.TargetVersion } : target;
            if (publication is null || !lifecycle.ValidateBinding(publication, app, service.Name, bindingTarget, previouslyBound).IsValid)
            { throw Error(ImagePublicationErrors.Incomplete, "Image publication is unavailable or does not match the app/service/target."); }
            service.ImagePublicationId = publication.Id;
            service.ImagePublication = publication;
            service.ImageDigest = publication.ManifestDigest;
            service.ImagePlatform = publication.Platform;
            service.Image = new Uri(_options.PublicUrl).Authority + "/" + publication.Repository + "@" + publication.ManifestDigest;
        }
    }

    public static ImagePublicationResponse Response(ImagePublication x) => new(x.Id, x.AppId, x.ServiceName, x.Status.ToString().ToLowerInvariant(), x.Repository, x.CandidateTag,
        new ImageBuildTarget(x.TargetVersion, x.Platform), x.InputSha256, x.ManifestDigest, x.SizeBytes, x.CreatedAt, x.ExpiresAt, x.FailureCode, x.Transport, x.RetiredAt);

    private static RegistryImageValidationException Error(string code, string message) => new(code, message);
}
