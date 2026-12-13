namespace Selfrun.Common.Contracts;

public sealed record ManagedDnsStatusResponse(
    bool Configured,
    string Provider,
    string? ZoneId,
    string? ZoneName,
    string Source,
    string? ValidationStatus,
    DateTimeOffset? LastValidatedAt,
    long? Revision,
    string? OwnerOrganizationId = null,
    bool CloudflareTokenStored = false);

/// <summary>An empty <paramref name="ApiToken"/> reuses the stored Cloudflare token, for example one stored for the image relay.</summary>
public sealed record SetManagedDnsRequest(string ZoneId, string ApiToken, long? Revision);

public static class ManagedDnsSources
{
    public const string Stored = "stored";
    public const string LegacyConfiguration = "legacy_configuration";
    public const string None = "none";
}

public static class ImageRelaySettingSources
{
    public const string Installer = "installer";
    public const string Cloudflare = "cloudflare";
    public const string None = "none";
}

/// <summary>Image relay status. Never includes the Cloudflare token or derived storage secrets.</summary>
public sealed record ImageRelayStatusResponse(
    string Source,
    bool Enabled,
    bool Effective,
    bool RegistryEnabled,
    bool CloudflareTokenStored,
    bool CloudflareZoneConfigured,
    string? AccountId,
    string? Bucket,
    string? Prefix,
    string? DefaultBucket,
    string? ValidationStatus,
    string? ValidationError,
    DateTimeOffset? LastValidatedAt,
    long? Revision,
    long? CredentialRevision,
    long ObjectMaxAgeSeconds,
    string? Endpoint = null,
    string? OwnerOrganizationId = null);

/// <summary>
/// Enables the Cloudflare R2 image relay. Without <paramref name="ApiToken"/>, the stored Cloudflare token is used.
/// With it, the shared token is replaced, guarded by <paramref name="CredentialRevision"/>.
/// </summary>
public sealed record SetImageRelayRequest(
    string? AccountId,
    string? Bucket,
    string? ApiToken,
    long? Revision,
    long? CredentialRevision);
