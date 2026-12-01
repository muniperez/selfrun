using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Data;
using Selfrun.Common.Models;

namespace Selfrun.Common.Services;

public interface IRuntimeTokenService
{
    RuntimeTokenValue Generate();
    string Hash(string token);
    bool Verify(string token, string storedHash);
    string? ExtractPrefix(string token);
    Task<RuntimeTokenAuthenticationResult?> AuthenticateAsync(string? authorizationHeader, CancellationToken cancellationToken);
}

public sealed record RuntimeTokenValue(string Prefix, string Token);

public sealed record RuntimeTokenAuthenticationResult(RuntimeServer Server, RuntimeToken Token);

public sealed class RuntimeTokenService(SelfrunDbContext db, TimeProvider timeProvider) : IRuntimeTokenService
{
    private const string PrefixRoot = "mrt";

    public RuntimeTokenValue Generate()
    {
        var visible = TokenSegment(RandomNumberGenerator.GetBytes(6));
        var secret = TokenSegment(RandomNumberGenerator.GetBytes(32));
        var prefix = $"{PrefixRoot}_{visible}";
        return new RuntimeTokenValue(prefix, $"{prefix}_{secret}");
    }

    public string Hash(string token) => RandomTokenHash.Hash(token);

    public bool Verify(string token, string storedHash) => RandomTokenHash.Verify(token, storedHash);

    public string? ExtractPrefix(string token)
    {
        var parts = token.Split('_', 3, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 3 && parts[0] == PrefixRoot ? $"{parts[0]}_{parts[1]}" : null;
    }

    public async Task<RuntimeTokenAuthenticationResult?> AuthenticateAsync(string? authorizationHeader, CancellationToken cancellationToken)
    {
        const string bearer = "Bearer ";
        if (string.IsNullOrWhiteSpace(authorizationHeader) || !authorizationHeader.StartsWith(bearer, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rawToken = authorizationHeader[bearer.Length..].Trim();
        var prefix = ExtractPrefix(rawToken);
        if (prefix is null)
        {
            return null;
        }

        var now = timeProvider.GetUtcNow();
        var candidates = await db.RuntimeTokens
            .Include(x => x.RuntimeServer)
            .ThenInclude(x => x.App)
            .Where(x => x.TokenPrefix == prefix && x.RevokedAt == null)
            .Select(x => new { Token = x, x.LastUsedAt })
            .ToListAsync(cancellationToken);

        foreach (var match in candidates)
        {
            var candidate = match.Token;
            if (candidate.ExpiresAt is not null && candidate.ExpiresAt <= now)
            {
                continue;
            }

            if (!Verify(rawToken, candidate.TokenHash))
            {
                continue;
            }

            if (match.LastUsedAt is null || match.LastUsedAt <= now.AddSeconds(-10))
            {
                // Claim the window once across requests without a SQLite DateTimeOffset range comparison.
                await db.RuntimeTokens
                    .Where(x => x.Id == candidate.Id && x.RevokedAt == null && x.LastUsedAt == match.LastUsedAt)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.LastUsedAt, now)
                        .SetProperty(x => x.UpdatedAt, now), cancellationToken);
            }

            candidate.RuntimeServer.LastSeenAt = now;
            candidate.RuntimeServer.UpdatedAt = now;
            return new RuntimeTokenAuthenticationResult(candidate.RuntimeServer, candidate);
        }

        return null;
    }

    private static string TokenSegment(byte[] bytes) =>
        Convert.ToHexString(bytes).ToLowerInvariant();
}
