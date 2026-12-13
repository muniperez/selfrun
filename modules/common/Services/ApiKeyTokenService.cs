using System.Security.Cryptography;

namespace Selfrun.Common.Services;

public interface IApiKeyTokenService
{
    ApiKeyToken Generate();
    string Hash(string token);
    bool Verify(string token, string storedHash);
}

public sealed record ApiKeyToken(string Prefix, string Token);

public sealed class ApiKeyTokenService : IApiKeyTokenService
{
    private const string PrefixRoot = "mc_live";

    public ApiKeyToken Generate()
    {
        var visible = TokenSegment(RandomNumberGenerator.GetBytes(6));
        var secret = TokenSegment(RandomNumberGenerator.GetBytes(32));
        var prefix = $"{PrefixRoot}_{visible}";
        return new ApiKeyToken(prefix, $"{prefix}_{secret}");
    }

    public string Hash(string token) => RandomTokenHash.Hash(token);

    public bool Verify(string token, string storedHash) => RandomTokenHash.Verify(token, storedHash);

    private static string TokenSegment(byte[] bytes) =>
        Convert.ToHexString(bytes).ToLowerInvariant();
}
