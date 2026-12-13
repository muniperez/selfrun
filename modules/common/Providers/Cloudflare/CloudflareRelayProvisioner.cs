using Microsoft.Extensions.Options;
using Selfrun.Common.Registry;

namespace Selfrun.Common.Providers.Cloudflare;

public sealed record CloudflareRelayTarget(string TokenId, string AccountId, string Bucket, string Prefix, bool BucketCreated);

/// <summary>
/// Validates a Cloudflare token for the R2 image relay and prepares its bucket: verifies the token, resolves the
/// account, creates or adopts the bucket, applies the expiry lifecycle rule and probes S3 access with the derived keys.
/// </summary>
public sealed class CloudflareRelayProvisioner(
    CloudflareR2RelayClient cloudflare,
    IImageRelayStorageFactory storage,
    IOptions<RegistryOptions> registry)
{
    public async Task<CloudflareRelayTarget> ProvisionAsync(
        string token, string? zoneId, string? explicitAccountId, string bucket, string prefix, CancellationToken ct)
    {
        if (!CloudflareR2Credentials.IsBucketName(bucket))
            throw new CloudflareRelayValidationException(CloudflareRelayErrors.BucketInvalid,
                "The bucket name must be 3-63 lowercase letters, digits or hyphens, starting and ending with a letter or digit.");
        var accountId = await ResolveAccountIdAsync(token, zoneId, explicitAccountId, ct);
        var tokenId = await cloudflare.VerifyTokenAsync(token, accountId, ct);
        var created = await cloudflare.EnsureBucketAsync(token, accountId, bucket, ct);
        var options = registry.Value.Relay;
        await cloudflare.ApplyLifecycleAsync(token, accountId, bucket, prefix, options.ObjectMaxAge, ct);

        var credentials = CloudflareR2Credentials.Derive(tokenId, token);
        var settings = new ImageRelayStorageSettings(ImageRelaySources.Cloudflare, CloudflareR2Credentials.Endpoint(accountId),
            CloudflareR2Credentials.Region, bucket, prefix, options.PartSizeBytes, options.UrlLifetime, options.ObjectMaxAge);
        var probe = await storage.Create(settings, new ImageRelayStorageCredentials(credentials.AccessKeyId, credentials.SecretAccessKey))
            .ProbeAsync(ct);
        if (!probe.Available)
            throw new CloudflareRelayValidationException(CloudflareRelayErrors.StorageProbeFailed,
                "R2 rejected the S3 credentials derived from the token. Check that it has Workers R2 Storage Write permission for this account.");
        return new(tokenId, accountId, bucket, prefix, created);
    }

    private async Task<string> ResolveAccountIdAsync(string token, string? zoneId, string? explicitAccountId, CancellationToken ct)
    {
        var account = string.IsNullOrWhiteSpace(explicitAccountId) ? null : explicitAccountId.Trim().ToLowerInvariant();
        if (account is not null && !CloudflareR2Credentials.IsAccountId(account))
            throw new CloudflareRelayValidationException(CloudflareRelayErrors.AccountInvalid,
                "The Cloudflare account ID must be 32 hexadecimal characters.");
        if (string.IsNullOrEmpty(zoneId))
            return account ?? throw new CloudflareRelayValidationException(CloudflareRelayErrors.AccountRequired,
                "Enter the Cloudflare account ID, or configure a managed DNS zone to derive it.");

        string zoneAccount;
        try
        {
            zoneAccount = await cloudflare.GetZoneAccountIdAsync(token, zoneId, ct);
        }
        catch (CloudflareRelayValidationException error) when (error.Code == CloudflareRelayErrors.ZoneUnreadable)
        {
            // Report an invalid token rather than an unreadable zone when the token itself is rejected.
            await cloudflare.VerifyTokenAsync(token, account, ct);
            throw;
        }
        if (account is not null && account != zoneAccount)
            throw new CloudflareRelayValidationException(CloudflareRelayErrors.AccountMismatch,
                "The account ID does not own the managed DNS zone. Use the zone's account or leave the account ID empty.");
        return zoneAccount;
    }
}
