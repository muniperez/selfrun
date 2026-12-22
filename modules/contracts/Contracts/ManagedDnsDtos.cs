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

public static class CloudflareTokenStatuses
{
    public const string Connected = "connected";
    public const string Invalid = "invalid";
    // Cloudflare listed no account for the token and the user verify endpoint rejected it; an account API token
    // (cfat_) then needs its account ID to be verified.
    public const string AccountRequired = "account_required";
    public const string Unreachable = "unreachable";
}

/// <summary>
/// The shared Cloudflare connection used by managed DNS and the image relay. Never includes the token or
/// derived storage secrets.
/// </summary>
public sealed record CloudflareConnectionResponse(
    string? OwnerOrganizationId,
    CloudflareTokenState Token,
    IReadOnlyList<CloudflareAccountState> Accounts,
    IReadOnlyList<CloudflareZoneState> Zones,
    string ManagedDomainSuffix,
    CloudflareDnsState Dns,
    CloudflareRelayState Relay);

/// <summary><paramref name="Source"/> is a <see cref="ManagedDnsSources"/> value.</summary>
public sealed record CloudflareTokenState(
    bool Stored,
    string Source,
    string? Status,
    DateTimeOffset? CheckedAt,
    long? Revision);

/// <summary>
/// <paramref name="R2Reason"/> is <c>available</c>, <c>r2_not_enabled</c>, <c>permission_missing</c>,
/// <c>account_not_found</c>, <c>unavailable</c> or <c>refused</c>. The code and message are Cloudflare's, when it sent one.
/// </summary>
public sealed record CloudflareAccountState(
    string Id, string Name, bool R2Available, string R2Reason, int? R2ErrorCode = null, string? R2ErrorMessage = null);

public sealed record CloudflareZoneState(string Id, string Name, bool CoversManagedDomain, bool DnsAvailable);

public sealed record CloudflareDnsState(
    bool Enabled,
    string Source,
    string? ZoneId,
    string? ZoneName,
    string? ValidationStatus,
    DateTimeOffset? LastValidatedAt);

/// <summary><paramref name="Source"/> is an <see cref="ImageRelaySettingSources"/> value.</summary>
public sealed record CloudflareRelayState(
    string Source,
    bool Enabled,
    bool Effective,
    bool RegistryEnabled,
    string? AccountId,
    string? Bucket,
    string? ValidationStatus,
    string? ValidationError,
    DateTimeOffset? LastValidatedAt,
    long? Revision,
    string? Endpoint);

/// <summary>
/// Stores or replaces the shared token. <paramref name="AccountId"/> is needed only when Cloudflare cannot
/// discover the account of an account API token.
/// </summary>
public sealed record SetCloudflareTokenRequest(string ApiToken, string? AccountId, long? Revision);

/// <summary>Turns managed DNS on for a discovered zone, or off. <paramref name="Revision"/> is the token revision.</summary>
public sealed record SetCloudflareDnsRequest(bool Enabled, string? ZoneId, long? Revision);

/// <summary>
/// Turns the R2 image relay on or off. <paramref name="AccountId"/> is needed only when several discovered accounts
/// allow R2. <paramref name="Revision"/> is the relay revision.
/// </summary>
public sealed record SetCloudflareRelayRequest(bool Enabled, string? AccountId, long? Revision);
