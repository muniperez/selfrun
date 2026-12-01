using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Api.Services;
using Selfrun.Common.Services;

namespace Selfrun.Api.Auth;

public sealed record ControlPlanePrincipal(
    string Kind,
    string? UserId,
    string? ApiKeyId,
    string? OrganizationId,
    IReadOnlySet<string> Scopes,
    string? BrowserSessionId = null)
{
    public bool IsDashboardUser => Kind == "browser_session";
    public bool IsApiKey => Kind == "api_key";
}

public static class ControlPlanePrincipalExtensions
{
    public static Selfrun.Common.Auth.ActorIdentity ToActorIdentity(this ControlPlanePrincipal principal) =>
        new(principal.Kind, principal.UserId, principal.ApiKeyId, principal.OrganizationId, principal.Scopes);

    public static ControlPlanePrincipal? GetControlPlanePrincipal(this ClaimsPrincipal user)
    {
        var kind = user.FindFirstValue("auth_kind");
        if (kind is null)
        {
            return null;
        }

        var scopes = user.FindAll("scope").Select(x => x.Value).ToHashSet(StringComparer.Ordinal);
        return new ControlPlanePrincipal(
            kind,
            user.FindFirstValue(ClaimTypes.NameIdentifier),
            user.FindFirstValue("api_key_id"),
            user.FindFirstValue("organization_id"),
            scopes,
            user.FindFirstValue("browser_session_id"));
    }
}

public sealed class ControlPlanePrincipalResolver(
    SelfrunDbContext db,
    IApiKeyTokenService apiKeyTokenService,
    TimeProvider timeProvider,
    BrowserSessionService browserSessions,
    IKratosSessionValidator kratosSessions,
    BrowserSessionValidationCache browserSessionCache)
{
    public async Task<ControlPlanePrincipal?> ResolveAsync(string bearerToken, CancellationToken cancellationToken)
    {
        if (bearerToken.StartsWith("mc_live_", StringComparison.Ordinal))
        {
            return await ResolveApiKeyAsync(bearerToken, cancellationToken);
        }

        return null;
    }

    public async Task<ControlPlanePrincipal?> ResolveBrowserSessionAsync(
        string cookie,
        CancellationToken cancellationToken)
    {
        var validation = await browserSessions.ValidateAsync(cookie, cancellationToken);
        var session = validation.Session;
        if (session is null)
        {
            if (validation.EndedKratosSessionId is not null)
            {
                // The upstream lifespan covers the longest idle window; end it with the local session it served.
                try
                {
                    await kratosSessions.RevokeSessionAsync(validation.EndedKratosSessionId, cancellationToken);
                }
                catch (KratosUnavailableException)
                {
                }
            }
            return null;
        }

        if (!await IsKratosSessionActiveAsync(session, cancellationToken))
        {
            await browserSessions.RevokeAsync(cookie, cancellationToken);
            return null;
        }

        return new ControlPlanePrincipal(
            "browser_session",
            session.UserId,
            null,
            null,
            new HashSet<string>(StringComparer.Ordinal),
            session.Id);
    }

    private async Task<bool> IsKratosSessionActiveAsync(BrowserSession session, CancellationToken cancellationToken)
    {
        if (browserSessionCache.TryGet(session, out var revision))
            return true;

        var checkedAt = timeProvider.GetTimestamp();
        try
        {
            var upstream = await kratosSessions.GetActiveSessionAsync(
                session.KratosSessionId, session.KratosIdentityId, cancellationToken);
            if (upstream is null)
                return false;

            browserSessionCache.Store(session, revision, checkedAt, upstream.ExpiresAt);
            return true;
        }
        catch (KratosUnavailableException) when (browserSessionCache.TryGet(session, out _))
        {
            // A concurrent request may have validated the session while this request was waiting on Kratos.
            return true;
        }
    }

    private async Task<ControlPlanePrincipal?> ResolveApiKeyAsync(string token, CancellationToken cancellationToken)
    {
        var prefix = ExtractApiKeyPrefix(token);
        if (prefix is null)
        {
            return null;
        }

        var candidates = await db.ApiKeys
            .AsNoTracking()
            .Where(x => x.KeyPrefix == prefix && x.RevokedAt == null)
            .ToListAsync(cancellationToken);

        var now = timeProvider.GetUtcNow();
        foreach (var candidate in candidates)
        {
            if (candidate.ExpiresAt is not null && candidate.ExpiresAt <= now)
            {
                continue;
            }

            if (!apiKeyTokenService.Verify(token, candidate.KeyHash))
            {
                continue;
            }

            if (candidate.LastUsedAt is null || candidate.LastUsedAt <= now.AddSeconds(-60))
            {
                await db.ApiKeys
                    .Where(x => x.Id == candidate.Id && x.RevokedAt == null && x.LastUsedAt == candidate.LastUsedAt)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.LastUsedAt, now)
                        .SetProperty(x => x.UpdatedAt, now), cancellationToken);
            }

            var scopes = JsonSerializer.Deserialize<string[]>(candidate.ScopesJson) ?? [];
            return new ControlPlanePrincipal("api_key", null, candidate.Id, candidate.OrganizationId, scopes.ToHashSet(StringComparer.Ordinal));
        }

        return null;
    }

    private static string? ExtractApiKeyPrefix(string token)
    {
        var firstSecretSeparator = token.IndexOf('_', "mc_live_".Length);
        return firstSecretSeparator < 0 ? null : token[..firstSecretSeparator];
    }
}
