using System.ComponentModel.DataAnnotations;

namespace Selfrun.Common.Models;

public sealed class ImagePublicationRelayPlan
{
    [Key] public string PublicationId { get; set; } = default!;
    public ImagePublication Publication { get; set; } = default!;
    public byte[] ManifestBytes { get; set; } = [];
    public string ExpectedManifestDigest { get; set; } = default!;
    public long ManifestSizeBytes { get; set; }
    public ImagePublicationRelayBlobState ManifestImportState { get; set; }
    public byte[] ConfigBytes { get; set; } = [];
    public string ConfigDigest { get; set; } = default!;
    public long ConfigSizeBytes { get; set; }
    public string ConfigMediaType { get; set; } = default!;
    public ImagePublicationRelayBlobState ConfigImportState { get; set; }
    public long TotalSizeBytes { get; set; }
    public long ReservedBytes { get; set; }
    public long ChargedBytes { get; set; }
    public string ObjectPrefix { get; set; } = default!;
    public ImagePublicationRelayPlanState State { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? SealedAt { get; set; }
    public string? LeaseToken { get; set; }
    public string? LeaseOwner { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public int AttemptCount { get; set; }
    public long Revision { get; set; }
    public ICollection<ImagePublicationRelayBlob> Blobs { get; set; } = [];
}

public sealed class ImagePublicationRelayBlob
{
    public string PublicationId { get; set; } = default!;
    public ImagePublicationRelayPlan Plan { get; set; } = default!;
    public string Digest { get; set; } = default!;
    public long SizeBytes { get; set; }
    public string MediaType { get; set; } = default!;
    public string? ObjectKey { get; set; }
    public string? UploadId { get; set; }
    public bool MultipartCompleted { get; set; }
    public ImagePublicationRelayBlobState ImportState { get; set; }
}

public enum ImagePublicationRelayPlanState
{
    Planned,
    Sealed,
    Importing,
    CancelRequested,
    Completed,
    Failed,
    Canceled
}

public enum ImagePublicationRelayBlobState
{
    Pending,
    Charged,
    Imported,
    AlreadyPresent
}
