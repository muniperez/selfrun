namespace Selfrun.Common.Models;

/// <summary>
/// Dashboard-managed Cloudflare R2 image relay settings. The row holds no secrets: the API token stays in
/// the secret store behind the shared Cloudflare credential, and S3 credentials are derived at use time.
/// A disabled row is kept so the sweeper can still clean leftover objects with the last known settings.
/// </summary>
public sealed class ImageRelaySetting
{
    public const string SingletonId = "image_relay";
    public const string CloudflareProvider = "cloudflare";

    public string Id { get; set; } = SingletonId;
    public string Provider { get; set; } = CloudflareProvider;
    public bool Enabled { get; set; }
    public string AccountId { get; set; } = default!;
    public string Bucket { get; set; } = default!;
    public string Prefix { get; set; } = default!;
    // The shared credential generation the token ID below was verified for.
    public string? CredentialGeneration { get; set; }
    // Cloudflare API token ID; R2 uses it as the S3 access key ID. It is an identifier, not a secret.
    public string? TokenId { get; set; }
    public string ValidationStatus { get; set; } = ManagedDnsValidationStatuses.Unchecked;
    public string? ValidationError { get; set; }
    public DateTimeOffset? LastValidatedAt { get; set; }
    public long Revision { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}
