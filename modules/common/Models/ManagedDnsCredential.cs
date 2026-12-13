namespace Selfrun.Common.Models;

public sealed class ManagedDnsCredential
{
    public const string SingletonId = "managed_dns";
    public const string CloudflareProvider = "cloudflare";
    public const string IntegrationId = "managed-dns-cloudflare";

    public string Id { get; set; } = SingletonId;
    public string Provider { get; set; } = CloudflareProvider;
    public string ZoneId { get; set; } = default!;
    public string? ZoneName { get; set; }
    public string CredentialStoreProvider { get; set; } = "openbao";
    public string CredentialPath { get; set; } = default!;
    public string? CredentialVersion { get; set; }
    public string CredentialGeneration { get; set; } = default!;
    public string ValidationStatus { get; set; } = ManagedDnsValidationStatuses.Unchecked;
    public DateTimeOffset? LastValidatedAt { get; set; }
    public long Revision { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

public static class ManagedDnsValidationStatuses
{
    public const string Valid = "valid";
    public const string Invalid = "invalid";
    public const string Unchecked = "unchecked";
}
