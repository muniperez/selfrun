using System.Security.Cryptography;

namespace Selfrun.Common.Services;

public interface ITelemetryTokenService
{
    TelemetryToken Generate();
    string Hash(string token);
    bool Verify(string token, string storedHash);
    string? ExtractPrefix(string? authorizationHeader);
}

public sealed record TelemetryToken(string Prefix, string Token);

public sealed class TelemetryTokenService : ITelemetryTokenService
{
    public const string PrefixRoot = "mcl_ingest";
    private const int VisibleBytes = 8;
    private const int SecretBytes = 32;

    public TelemetryToken Generate()
    {
        var visible = TokenSegment(RandomNumberGenerator.GetBytes(VisibleBytes));
        var secret = TokenSegment(RandomNumberGenerator.GetBytes(SecretBytes));
        var prefix = $"{PrefixRoot}_{visible}";
        return new TelemetryToken(prefix, $"{prefix}_{secret}");
    }

    public string Hash(string token) => RandomTokenHash.Hash(token);

    public bool Verify(string token, string storedHash) => RandomTokenHash.Verify(token, storedHash);

    public string? ExtractPrefix(string? authorizationHeader)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader))
        {
            return null;
        }

        const string bearer = "Bearer ";
        if (!authorizationHeader.StartsWith(bearer, StringComparison.Ordinal))
        {
            return null;
        }

        var token = authorizationHeader[bearer.Length..].Trim();
        var parts = token.Split('_');
        if (parts.Length != 4 || $"{parts[0]}_{parts[1]}" != PrefixRoot)
        {
            return null;
        }

        return $"{parts[0]}_{parts[1]}_{parts[2]}";
    }

    private static string TokenSegment(byte[] bytes) =>
        Convert.ToHexString(bytes).ToLowerInvariant();
}
