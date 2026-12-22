// SPDX-License-Identifier: MPL-2.0

namespace Selfrun.Common.Contracts;

public static class ServiceBuildModes
{
    public const string Source = "source";
    public const string Local = "local";

    public static bool IsSupported(string? value) => value is Source or Local;
}

public static class ImagePublicationTransports
{
    public const string Direct = "direct";
    public const string Relay = "relay";

    public static bool IsSupported(string? value) => value is Direct or Relay;
}

public sealed record ImageBuildTarget(string Version, string Platform);

public sealed record ImageBuildTargetResponse(
    string Version,
    string Platform,
    IReadOnlyList<string> Transports);

public sealed record CreateImagePublicationRequest(
    string ServiceName,
    string InputSha256,
    ImageBuildTarget Target,
    string IdempotencyKey,
    string Transport = ImagePublicationTransports.Direct);

public sealed record CompleteImagePublicationRequest(string ManifestDigest);

public sealed record ImagePublicationResponse(
    string Id,
    string AppId,
    string ServiceName,
    string Status,
    string Repository,
    string CandidateTag,
    ImageBuildTarget Target,
    string InputSha256,
    string? ManifestDigest,
    long? SizeBytes,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    string? FailureCode,
    string Transport = ImagePublicationTransports.Direct,
    DateTimeOffset? RetiredAt = null);

public sealed record ImageRelayBlobDescriptor(string Digest, long SizeBytes, string MediaType);

public sealed record PlanImageRelayRequest(
    byte[] Manifest,
    byte[] Config,
    IReadOnlyList<ImageRelayBlobDescriptor> Layers);

public sealed record ImageRelayPartUrl(int PartNumber, long SizeBytes, string Url)
{
    public override string ToString() => $"ImageRelayPartUrl {{ PartNumber = {PartNumber}, SizeBytes = {SizeBytes}, Url = [redacted] }}";
}

public sealed record ImageRelayBlobPlan(
    string Digest,
    long SizeBytes,
    bool AlreadyPresent,
    string? PutUrl,
    string? UploadId,
    IReadOnlyList<ImageRelayPartUrl> Parts)
{
    public override string ToString() => $"ImageRelayBlobPlan {{ Digest = {Digest}, SizeBytes = {SizeBytes}, AlreadyPresent = {AlreadyPresent}, URLs redacted }}";
}

public sealed record ImageRelayPlanResponse(
    string ManifestDigest,
    long TotalSizeBytes,
    long PartSizeBytes,
    DateTimeOffset UrlsExpireAt,
    IReadOnlyList<ImageRelayBlobPlan> Blobs);

public sealed record RefreshImageRelayBlobUrlsRequest(string Digest, IReadOnlyList<int> PartNumbers);

public sealed record RefreshImageRelayUrlsRequest(IReadOnlyList<RefreshImageRelayBlobUrlsRequest> Blobs);

public sealed record ImageRelayBlobUrlsResponse(
    string Digest,
    string? PutUrl,
    IReadOnlyList<ImageRelayPartUrl> Parts)
{
    public override string ToString() => $"ImageRelayBlobUrlsResponse {{ Digest = {Digest}, URLs redacted }}";
}

public sealed record RefreshImageRelayUrlsResponse(
    DateTimeOffset UrlsExpireAt,
    IReadOnlyList<ImageRelayBlobUrlsResponse> Blobs);

public sealed record ImageRelayCompletedPart(int PartNumber, string ETag);

public sealed record CompleteImageRelayUploadRequest(
    string Digest,
    string UploadId,
    IReadOnlyList<ImageRelayCompletedPart> Parts);

public sealed record CompleteImageRelayRequest(IReadOnlyList<CompleteImageRelayUploadRequest> Uploads);

public sealed record CompleteImageRelayResponse(string ManifestDigest, string Status);

public sealed record ImagePublicationCredentialsResponse(
    string Registry,
    string Repository,
    string CandidateTag,
    string Username,
    string Password,
    DateTimeOffset ExpiresAt)
{
    public override string ToString() => "ImagePublicationCredentialsResponse { credentials redacted }";
}

public static class ImagePublicationErrors
{
    public const string Unavailable = "local_build_unavailable";
    public const string PlatformUnknown = "image_platform_unknown";
    public const string PlatformChanged = "image_platform_changed";
    public const string PlatformMismatch = "image_platform_mismatch";
    public const string Incomplete = "image_incomplete";
    public const string Unsupported = "image_unsupported";
    public const string QuotaExceeded = "image_quota_exceeded";
    public const string Maintenance = "registry_maintenance";
    public const string RegistryUnavailable = "registry_unavailable";
    public const string Expired = "image_publication_expired";
}
