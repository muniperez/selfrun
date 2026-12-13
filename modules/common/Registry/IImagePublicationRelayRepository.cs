using Selfrun.Common.Models;

namespace Selfrun.Common.Registry;

public sealed record ImagePublicationRelayClaim(
    string PublicationId,
    string LeaseToken,
    DateTimeOffset LeaseExpiresAt
);

public sealed record ImagePublicationRelayBlobSnapshot(
    string Digest,
    long SizeBytes,
    string MediaType,
    string? ObjectKey,
    string? UploadId,
    bool MultipartCompleted,
    ImagePublicationRelayBlobState ImportState
);

public sealed record ImagePublicationRelayPlanSnapshot(
    string PublicationId,
    string OrganizationId,
    string AppId,
    string Repository,
    string Platform,
    string ObjectPrefix,
    byte[] ManifestBytes,
    string ExpectedManifestDigest,
    long ManifestSizeBytes,
    ImagePublicationRelayBlobState ManifestImportState,
    byte[] ConfigBytes,
    string ConfigDigest,
    long ConfigSizeBytes,
    string ConfigMediaType,
    ImagePublicationRelayBlobState ConfigImportState,
    long TotalSizeBytes,
    ImagePublicationRelayPlanState State,
    IReadOnlyList<ImagePublicationRelayBlobSnapshot> Blobs
);

public enum ImagePublicationRelayLeaseResult
{
    Renewed,
    CancellationRequested,
    Lost
}

public enum ImagePublicationRelayChargeResult
{
    Charged,
    AlreadyCharged,
    CancellationRequested,
    LeaseLost,
    InvalidBlob,
    ReserveExceeded
}

public enum ImagePublicationRelayFinishResult
{
    Completed,
    CancellationRequested,
    LeaseLost,
    DigestMismatch,
    Incomplete
}

public enum ImagePublicationRelayCancelResult
{
    Requested,
    AlreadyRequested,
    Canceled,
    NotCancelable
}

public interface IImagePublicationRelayRepository
{
    Task<ImagePublicationRelayClaim?> ClaimNextAsync(
        string workerId,
        DateTimeOffset now,
        TimeSpan leaseDuration,
        CancellationToken ct
    );

    Task<ImagePublicationRelayPlanSnapshot?> LoadClaimedSnapshotAsync(
        string publicationId,
        string leaseToken,
        CancellationToken ct
    );

    Task<ImagePublicationRelayLeaseResult> RenewLeaseAsync(
        string publicationId,
        string leaseToken,
        DateTimeOffset now,
        TimeSpan leaseDuration,
        CancellationToken ct
    );

    Task<bool> RecordBlobImportedAsync(
        string publicationId,
        string digest,
        string leaseToken,
        CancellationToken ct
    );

    Task<ImagePublicationRelayChargeResult> ChargeImportBytesAsync(
        string publicationId,
        string leaseToken,
        string digest,
        long bytes,
        CancellationToken ct
    );

    Task<ImagePublicationRelayFinishResult> CompleteAsync(
        string publicationId,
        string leaseToken,
        string verifiedManifestDigest,
        CancellationToken ct
    );

    Task<bool> FailAsync(
        string publicationId,
        string leaseToken,
        string failureCode,
        CancellationToken ct
    );

    Task<ImagePublicationRelayCancelResult> RequestCancelAsync(
        string publicationId,
        CancellationToken ct
    );

    Task<bool> CompleteCancelAsync(
        string publicationId,
        string leaseToken,
        CancellationToken ct
    );
}
