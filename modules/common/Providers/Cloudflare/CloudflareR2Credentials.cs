using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Selfrun.Common.Providers.Cloudflare;

/// <summary>
/// R2 S3 credentials derived from a Cloudflare API token, as documented at
/// https://developers.cloudflare.com/r2/api/tokens/#get-s3-api-credentials-from-an-api-token:
/// the access key ID is the token ID and the secret access key is the SHA-256 hex digest of the token value.
/// </summary>
public sealed partial class CloudflareR2Credentials
{
    private CloudflareR2Credentials(string accessKeyId, string secretAccessKey)
    {
        AccessKeyId = accessKeyId;
        SecretAccessKey = secretAccessKey;
    }

    public string AccessKeyId { get; }
    public string SecretAccessKey { get; }

    public static CloudflareR2Credentials Derive(string tokenId, string token)
    {
        if (string.IsNullOrWhiteSpace(tokenId))
            throw new ArgumentException("A Cloudflare token ID is required.", nameof(tokenId));
        if (string.IsNullOrEmpty(token))
            throw new ArgumentException("A Cloudflare token is required.", nameof(token));
        var secret = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        return new(tokenId.Trim(), secret);
    }

    public static string Endpoint(string accountId) => $"https://{accountId}.r2.cloudflarestorage.com";

    public const string Region = "auto";

    public static bool IsAccountId(string? accountId) => accountId is not null && AccountIdPattern().IsMatch(accountId);

    /// <summary>S3-compatible bucket names accepted by R2: 3-63 lowercase letters, digits and hyphens.</summary>
    public static bool IsBucketName(string? bucket) => bucket is not null && BucketPattern().IsMatch(bucket);

    /// <summary>A deterministic, valid bucket name that does not reveal the installation ID.</summary>
    public static string DefaultBucketName(string installationId)
    {
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(installationId)));
        return "selfrun-relay-" + digest[..16];
    }

    public override string ToString() => "CloudflareR2Credentials { AccessKeyId = " + AccessKeyId + " }";

    [GeneratedRegex(@"\A[a-f0-9]{32}\z")]
    private static partial Regex AccountIdPattern();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\z")]
    private static partial Regex BucketPattern();
}
