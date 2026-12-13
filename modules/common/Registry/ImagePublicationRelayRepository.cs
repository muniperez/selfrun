using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using Selfrun.Common.Validation;

namespace Selfrun.Common.Registry;

public sealed class ImagePublicationRelayRepository(
    SelfrunDbContext db,
    IOptions<RegistryOptions> options,
    ImagePublicationLifecycleService lifecycle,
    AuditEventService audit,
    TimeProvider clock
) : IImagePublicationRelayRepository
{
    private const long LockKey = ImagePublicationService.LockKey;
    private readonly RegistryOptions _options = options.Value;

    public Task<ImagePublicationRelayClaim?> ClaimNextAsync(
        string workerId,
        DateTimeOffset now,
        TimeSpan leaseDuration,
        CancellationToken ct
    )
    {
        if (string.IsNullOrWhiteSpace(workerId) || workerId.Length > 128)
        {
            throw new ArgumentException("Worker identity is invalid.", nameof(workerId));
        }
        if (leaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        }

        return LockedAsync(async () =>
        {
            var candidates = await db.ImagePublicationRelayPlans
                .Where(x =>
                    x.State == ImagePublicationRelayPlanState.Sealed
                    || x.State == ImagePublicationRelayPlanState.Importing
                    || x.State == ImagePublicationRelayPlanState.CancelRequested)
                .ToListAsync(ct);
            var plan = candidates
                .OrderBy(x => x.CreatedAt)
                .ThenBy(x => x.PublicationId, StringComparer.Ordinal)
                .FirstOrDefault(x =>
                x.State == ImagePublicationRelayPlanState.Sealed
                || ((x.State == ImagePublicationRelayPlanState.Importing
                        || x.State == ImagePublicationRelayPlanState.CancelRequested)
                    && (x.LeaseExpiresAt is null || x.LeaseExpiresAt <= now)));
            if (plan is null || plan.AttemptCount == int.MaxValue)
            {
                return null;
            }

            if (plan.State == ImagePublicationRelayPlanState.Sealed)
            {
                plan.State = ImagePublicationRelayPlanState.Importing;
            }
            plan.LeaseToken = RegistryTokens.NewSecret();
            plan.LeaseOwner = workerId;
            plan.LeaseExpiresAt = now.Add(leaseDuration);
            plan.AttemptCount++;
            Touch(plan, now);
            return new ImagePublicationRelayClaim(
                plan.PublicationId,
                plan.LeaseToken,
                plan.LeaseExpiresAt.Value
            );
        }, ct);
    }

    public Task<ImagePublicationRelayPlanSnapshot?> LoadClaimedSnapshotAsync(
        string publicationId,
        string leaseToken,
        CancellationToken ct
    ) => LockedAsync(async () =>
    {
        var now = clock.GetUtcNow();
        var plan = await db.ImagePublicationRelayPlans
            .AsNoTracking()
            .Include(x => x.Publication)
            .Include(x => x.Blobs)
            .SingleOrDefaultAsync(x => x.PublicationId == publicationId, ct);
        if (plan is null || plan.LeaseToken != leaseToken
            || plan.LeaseExpiresAt <= now
            || (plan.State != ImagePublicationRelayPlanState.Importing
                && plan.State != ImagePublicationRelayPlanState.CancelRequested))
        {
            return null;
        }

        return new ImagePublicationRelayPlanSnapshot(
            plan.PublicationId,
            plan.Publication.OrganizationId,
            plan.Publication.AppId,
            plan.Publication.Repository,
            plan.Publication.Platform,
            plan.ObjectPrefix,
            plan.ManifestBytes,
            plan.ExpectedManifestDigest,
            plan.ManifestSizeBytes,
            plan.ManifestImportState,
            plan.ConfigBytes,
            plan.ConfigDigest,
            plan.ConfigSizeBytes,
            plan.ConfigMediaType,
            plan.ConfigImportState,
            plan.TotalSizeBytes,
            plan.State,
            plan.Blobs
                .OrderBy(x => x.Digest, StringComparer.Ordinal)
                .Select(x => new ImagePublicationRelayBlobSnapshot(
                    x.Digest,
                    x.SizeBytes,
                    x.MediaType,
                    x.ObjectKey,
                    x.UploadId,
                    x.MultipartCompleted,
                    x.ImportState
                ))
                .ToArray()
        );
    }, ct);

    public Task<ImagePublicationRelayLeaseResult> RenewLeaseAsync(
        string publicationId,
        string leaseToken,
        DateTimeOffset now,
        TimeSpan leaseDuration,
        CancellationToken ct
    )
    {
        if (leaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        }

        return LockedAsync(async () =>
        {
            var plan = await db.ImagePublicationRelayPlans.SingleOrDefaultAsync(
                x => x.PublicationId == publicationId,
                ct
            );
            if (!HasLease(plan, leaseToken, now))
            {
                return ImagePublicationRelayLeaseResult.Lost;
            }

            if (plan!.State == ImagePublicationRelayPlanState.CancelRequested)
            {
                plan.LeaseExpiresAt = now.Add(leaseDuration);
                Touch(plan, now);
                return ImagePublicationRelayLeaseResult.CancellationRequested;
            }
            if (plan.State != ImagePublicationRelayPlanState.Importing)
            {
                return ImagePublicationRelayLeaseResult.Lost;
            }

            plan.LeaseExpiresAt = now.Add(leaseDuration);
            Touch(plan, now);
            return ImagePublicationRelayLeaseResult.Renewed;
        }, ct);
    }

    public Task<bool> RecordBlobImportedAsync(
        string publicationId,
        string digest,
        string leaseToken,
        CancellationToken ct
    ) => LockedAsync(async () =>
    {
        var now = clock.GetUtcNow();
        var plan = await db.ImagePublicationRelayPlans
            .Include(x => x.Blobs)
            .SingleOrDefaultAsync(x => x.PublicationId == publicationId, ct);
        if (!HasLease(plan, leaseToken, now)
            || plan!.State != ImagePublicationRelayPlanState.Importing)
        {
            return false;
        }

        var states = StatesForDigest(plan, digest);
        if (states.Count == 0 || states.Any(x => x.State == ImagePublicationRelayBlobState.Pending))
        {
            return false;
        }
        foreach (var state in states.Where(x => x.State == ImagePublicationRelayBlobState.Charged))
        {
            state.Set(ImagePublicationRelayBlobState.Imported);
        }
        Touch(plan, now);
        return true;
    }, ct);

    public Task<ImagePublicationRelayChargeResult> ChargeImportBytesAsync(
        string publicationId,
        string leaseToken,
        string digest,
        long bytes,
        CancellationToken ct
    ) => LockedAsync(async () =>
    {
        var now = clock.GetUtcNow();
        var plan = await db.ImagePublicationRelayPlans
            .Include(x => x.Blobs)
            .SingleOrDefaultAsync(x => x.PublicationId == publicationId, ct);
        if (plan?.State == ImagePublicationRelayPlanState.CancelRequested
            && plan.LeaseToken == leaseToken
            && plan.LeaseExpiresAt > now)
        {
            return ImagePublicationRelayChargeResult.CancellationRequested;
        }
        if (!HasLease(plan, leaseToken, now)
            || plan!.State != ImagePublicationRelayPlanState.Importing)
        {
            return ImagePublicationRelayChargeResult.LeaseLost;
        }

        var states = StatesForDigest(plan, digest);
        if (states.Count == 0 || states.Any(x => x.SizeBytes != bytes))
        {
            return ImagePublicationRelayChargeResult.InvalidBlob;
        }
        if (states.Any(x => x.State == ImagePublicationRelayBlobState.AlreadyPresent))
        {
            foreach (var state in states)
            {
                state.Set(ImagePublicationRelayBlobState.AlreadyPresent);
            }
            return ImagePublicationRelayChargeResult.AlreadyCharged;
        }
        if (states.Any(x => x.State is ImagePublicationRelayBlobState.Charged or ImagePublicationRelayBlobState.Imported))
        {
            return ImagePublicationRelayChargeResult.AlreadyCharged;
        }
        if (states.Any(x => x.State != ImagePublicationRelayBlobState.Pending)
            || plan.ReservedBytes < bytes
            || plan.ChargedBytes > long.MaxValue - bytes
            || !await HasStorageReserveAsync(ct))
        {
            return ImagePublicationRelayChargeResult.ReserveExceeded;
        }

        foreach (var state in states)
        {
            state.Set(ImagePublicationRelayBlobState.Charged);
        }
        plan.ReservedBytes -= bytes;
        plan.ChargedBytes += bytes;
        Touch(plan, now);
        return ImagePublicationRelayChargeResult.Charged;
    }, ct);

    public Task<ImagePublicationRelayFinishResult> CompleteAsync(
        string publicationId,
        string leaseToken,
        string verifiedManifestDigest,
        CancellationToken ct
    ) => LockedAsync(async () =>
    {
        var now = clock.GetUtcNow();
        var plan = await db.ImagePublicationRelayPlans
            .Include(x => x.Publication)
            .Include(x => x.Blobs)
            .SingleOrDefaultAsync(x => x.PublicationId == publicationId, ct);
        if (plan?.State == ImagePublicationRelayPlanState.CancelRequested)
        {
            return ImagePublicationRelayFinishResult.CancellationRequested;
        }
        if (!HasLease(plan, leaseToken, now)
            || plan!.State != ImagePublicationRelayPlanState.Importing)
        {
            return ImagePublicationRelayFinishResult.LeaseLost;
        }
        if (verifiedManifestDigest != plan.ExpectedManifestDigest)
        {
            return ImagePublicationRelayFinishResult.DigestMismatch;
        }
        if (!Imported(plan.ManifestImportState)
            || !Imported(plan.ConfigImportState)
            || plan.Blobs.Any(x => !Imported(x.ImportState)))
        {
            return ImagePublicationRelayFinishResult.Incomplete;
        }

        lifecycle.Complete(
            plan.Publication,
            plan.ManifestBytes,
            plan.ConfigBytes,
            verifiedManifestDigest
        );
        plan.State = ImagePublicationRelayPlanState.Completed;
        plan.ReservedBytes = 0;
        ClearLease(plan);
        Touch(plan, now);
        await audit.AppendAsync(
            plan.Publication.OrganizationId,
            plan.Publication.AppId,
            "registry-relay-worker",
            "image_publication.imported",
            plan.PublicationId + " " + verifiedManifestDigest,
            ct
        );
        return ImagePublicationRelayFinishResult.Completed;
    }, ct);

    public Task<bool> FailAsync(
        string publicationId,
        string leaseToken,
        string failureCode,
        CancellationToken ct
    ) => LockedAsync(async () =>
    {
        var now = clock.GetUtcNow();
        var plan = await db.ImagePublicationRelayPlans
            .Include(x => x.Publication)
            .SingleOrDefaultAsync(x => x.PublicationId == publicationId, ct);
        if (!HasLease(plan, leaseToken, now)
            || plan!.State != ImagePublicationRelayPlanState.Importing
            || string.IsNullOrWhiteSpace(failureCode)
            || failureCode.Length > 128
            || failureCode.Any(c => !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_')))
        {
            return false;
        }

        plan.State = ImagePublicationRelayPlanState.Failed;
        plan.ReservedBytes = 0;
        plan.Publication.Status = ImagePublicationStatus.Failed;
        plan.Publication.FailureCode = failureCode;
        plan.Publication.UpdatedAt = now;
        plan.Publication.Revision++;
        ClearLease(plan);
        Touch(plan, now);
        await audit.AppendAsync(
            plan.Publication.OrganizationId,
            plan.Publication.AppId,
            "registry-relay-worker",
            "image_publication.relay_failed",
            plan.PublicationId + " " + plan.ExpectedManifestDigest + " " + failureCode,
            ct
        );
        return true;
    }, ct);

    public Task<ImagePublicationRelayCancelResult> RequestCancelAsync(
        string publicationId,
        CancellationToken ct
    ) => LockedAsync(async () =>
    {
        var now = clock.GetUtcNow();
        var plan = await db.ImagePublicationRelayPlans
            .Include(x => x.Publication)
            .SingleOrDefaultAsync(x => x.PublicationId == publicationId, ct);
        if (plan is null)
        {
            var publication = await db.ImagePublications.SingleOrDefaultAsync(x => x.Id == publicationId, ct);
            if (publication is null || publication.Transport != ImagePublicationTransports.Relay
                || publication.Status != ImagePublicationStatus.Pending || publication.RetiredAt is not null)
            {
                return ImagePublicationRelayCancelResult.NotCancelable;
            }
            publication.Status = ImagePublicationStatus.Canceled;
            publication.UpdatedAt = now;
            publication.Revision++;
            return ImagePublicationRelayCancelResult.Canceled;
        }
        if (plan.Publication.Status is ImagePublicationStatus.Ready or ImagePublicationStatus.Failed
                or ImagePublicationStatus.Canceled or ImagePublicationStatus.Expired
            || plan.Publication.RetiredAt is not null)
        {
            return ImagePublicationRelayCancelResult.NotCancelable;
        }
        if (plan.State == ImagePublicationRelayPlanState.CancelRequested)
        {
            return ImagePublicationRelayCancelResult.AlreadyRequested;
        }
        if (plan.State is ImagePublicationRelayPlanState.Completed
            or ImagePublicationRelayPlanState.Failed
            or ImagePublicationRelayPlanState.Canceled)
        {
            return ImagePublicationRelayCancelResult.NotCancelable;
        }

        plan.State = ImagePublicationRelayPlanState.CancelRequested;
        Touch(plan, now);
        return ImagePublicationRelayCancelResult.Requested;
    }, ct);

    public Task<bool> CompleteCancelAsync(
        string publicationId,
        string leaseToken,
        CancellationToken ct
    ) => LockedAsync(async () =>
    {
        var now = clock.GetUtcNow();
        var plan = await db.ImagePublicationRelayPlans
            .Include(x => x.Publication)
            .SingleOrDefaultAsync(x => x.PublicationId == publicationId, ct);
        if (!HasLease(plan, leaseToken, now)
            || plan!.State != ImagePublicationRelayPlanState.CancelRequested)
        {
            return false;
        }

        plan.State = ImagePublicationRelayPlanState.Canceled;
        plan.ReservedBytes = 0;
        plan.Publication.Status = ImagePublicationStatus.Canceled;
        plan.Publication.UpdatedAt = now;
        plan.Publication.Revision++;
        ClearLease(plan);
        Touch(plan, now);
        return true;
    }, ct);

    private async Task<bool> HasStorageReserveAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_options.StoragePath))
        {
            return false;
        }

        var drive = new DriveInfo(_options.StoragePath);
        var floor = Math.Max(_options.MinFreeBytes, (long)(drive.TotalSize * 0.15));
        var now = clock.GetUtcNow();
        var relayPlans = await db.ImagePublicationRelayPlans
                .Include(x => x.Publication)
                .Where(x => x.State == ImagePublicationRelayPlanState.Planned
                    || x.State == ImagePublicationRelayPlanState.Sealed
                    || x.State == ImagePublicationRelayPlanState.Importing
                    || x.State == ImagePublicationRelayPlanState.CancelRequested)
                .ToListAsync(ct);
        var relayReserved = relayPlans
            .Where(x => x.State != ImagePublicationRelayPlanState.Planned
                || x.Publication.ExpiresAt > now)
            .Sum(x => x.ReservedBytes);
        var pushSessions = await db.RegistrySessions
                .Where(x => x.Kind == RegistrySessionKind.Push
                    && x.RevokedAt == null
                    && x.ReclaimedAt == null)
                .ToListAsync(ct);
        var pushReserved = pushSessions
            .Where(x => x.ExpiresAt > now)
            .Sum(x => x.ReservedBytes);
        if (relayReserved > long.MaxValue - pushReserved)
        {
            return false;
        }
        var reserved = relayReserved + pushReserved;
        return drive.AvailableFreeSpace >= floor
            && drive.AvailableFreeSpace - floor >= reserved;
    }

    private Task<T> LockedAsync<T>(Func<Task<T>> action, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            if (db.Database.IsNpgsql())
            {
                await db.Database.ExecuteSqlRawAsync($"SELECT pg_advisory_xact_lock({LockKey})", ct);
            }
            var result = await action();
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return result;
        });

    private static bool HasLease(
        ImagePublicationRelayPlan? plan,
        string leaseToken,
        DateTimeOffset now
    ) => plan is not null
        && plan.LeaseToken == leaseToken
        && plan.LeaseExpiresAt > now
        && plan.State is ImagePublicationRelayPlanState.Importing
            or ImagePublicationRelayPlanState.CancelRequested;

    private static bool Imported(ImagePublicationRelayBlobState state) =>
        state is ImagePublicationRelayBlobState.Imported
            or ImagePublicationRelayBlobState.AlreadyPresent;

    private static List<BlobStateReference> StatesForDigest(
        ImagePublicationRelayPlan plan,
        string digest
    )
    {
        var states = new List<BlobStateReference>();
        if (plan.ExpectedManifestDigest == digest)
        {
            states.Add(new BlobStateReference(
                plan.ManifestSizeBytes,
                () => plan.ManifestImportState,
                state => plan.ManifestImportState = state
            ));
        }
        if (plan.ConfigDigest == digest)
        {
            states.Add(new BlobStateReference(
                plan.ConfigSizeBytes,
                () => plan.ConfigImportState,
                state => plan.ConfigImportState = state
            ));
        }
        foreach (var blob in plan.Blobs.Where(x => x.Digest == digest))
        {
            states.Add(new BlobStateReference(
                blob.SizeBytes,
                () => blob.ImportState,
                state => blob.ImportState = state
            ));
        }
        return states;
    }

    private static void ClearLease(ImagePublicationRelayPlan plan)
    {
        plan.LeaseToken = null;
        plan.LeaseOwner = null;
        plan.LeaseExpiresAt = null;
    }

    private static void Touch(ImagePublicationRelayPlan plan, DateTimeOffset now)
    {
        plan.UpdatedAt = now;
        plan.Revision++;
    }

    private sealed class BlobStateReference(
        long sizeBytes,
        Func<ImagePublicationRelayBlobState> get,
        Action<ImagePublicationRelayBlobState> set
    )
    {
        public long SizeBytes { get; } = sizeBytes;
        public ImagePublicationRelayBlobState State => get();
        public void Set(ImagePublicationRelayBlobState state) => set(state);
    }
}
