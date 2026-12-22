using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Providers.Cloudflare;
using Selfrun.Common.Services;

namespace Selfrun.Api.Services;

/// <summary>
/// The dashboard's single Cloudflare connection: one stored token, discovery of the accounts and zones it can
/// reach, and on/off switches for managed DNS and the R2 image relay. Discovery results are cached per stored
/// token generation and hold only identifiers and names.
/// </summary>
public sealed class CloudflareConnectionService(
    SelfrunDbContext db,
    ManagedDnsCredentialService credentials,
    ImageRelaySettingsService relay,
    CloudflareTokenDiscovery discovery,
    IMemoryCache cache,
    IOptions<ManagedDomainOptions> managedDomains,
    TimeProvider clock)
{
    private static readonly TimeSpan ConnectedCacheLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FailureCacheLifetime = TimeSpan.FromMinutes(1);

    private sealed record CachedDiscovery(CloudflareDiscovery? Result, string Status, DateTimeOffset CheckedAt);

    public async Task<CloudflareConnectionResponse> GetAsync(string? owner, CancellationToken ct)
    {
        var dns = await credentials.GetStatusAsync(ct);
        var credential = await db.ManagedDnsCredentials.AsNoTracking().SingleOrDefaultAsync(ct);
        CachedDiscovery? found = null;
        if (credential is not null)
        {
            var key = CacheKey(credential.CredentialGeneration);
            if (!cache.TryGetValue(key, out found) || found is null)
            {
                var token = await credentials.ReadTokenAsync(credential, ct);
                found = await DiscoverAsync(token, await KnownAccountAsync(ct), ct);
                Remember(credential.CredentialGeneration, found);
            }
        }

        var result = found?.Result;
        var tokenState = new CloudflareTokenState(credential is not null, dns.Source, found?.Status, found?.CheckedAt, credential?.Revision);
        return new(
            owner,
            tokenState,
            result?.Accounts.Select(x => new CloudflareAccountState(x.Id, x.Name, x.R2Available, x.R2.Reason, x.R2.CloudflareCode, x.R2.CloudflareMessage)).ToList() ?? [],
            result?.Zones.Select(x => new CloudflareZoneState(x.Id, x.Name, x.CoversManagedDomain, x.DnsAvailable)).ToList() ?? [],
            managedDomains.Value.Suffix,
            new CloudflareDnsState(dns.Configured, dns.Source, dns.ZoneId, dns.ZoneName, dns.ValidationStatus, dns.LastValidatedAt),
            await relay.GetStatusAsync(ct));
    }

    public async Task SaveTokenAsync(SetCloudflareTokenRequest request, string actor, CancellationToken ct)
    {
        var token = request.ApiToken?.Trim() ?? string.Empty;
        var accountId = string.IsNullOrWhiteSpace(request.AccountId) ? null : request.AccountId.Trim().ToLowerInvariant();
        if (accountId is not null && !CloudflareR2Credentials.IsAccountId(accountId))
            throw new ManagedDnsException(CloudflareRelayErrors.AccountInvalid,
                "The Cloudflare account ID must be 32 hexadecimal characters.", StatusCodes.Status400BadRequest);
        var existing = await db.ManagedDnsCredentials.AsNoTracking().SingleOrDefaultAsync(ct);
        if (existing is not null && request.Revision != existing.Revision)
            throw ManagedDnsCredentialService.Stale();

        var found = await DiscoverAsync(token, accountId ?? await KnownAccountAsync(ct), ct);
        switch (found.Status)
        {
            case CloudflareTokenStatuses.AccountRequired:
                throw new ManagedDnsException(CloudflareRelayErrors.AccountRequired,
                    "Cloudflare did not list an account for this token. If it is an account API token (cfat_), enter its account ID.",
                    StatusCodes.Status400BadRequest);
            case CloudflareTokenStatuses.Invalid:
                throw new ManagedDnsException(CloudflareRelayErrors.TokenInvalid,
                    "Cloudflare rejected the API token, or it is not active.", StatusCodes.Status400BadRequest);
            case CloudflareTokenStatuses.Unreachable:
                throw ManagedDnsCredentialService.ValidationUnavailable();
        }

        if (accountId is not null)
            await relay.RememberAccountAsync(accountId, actor, ct);
        await credentials.ReplaceTokenAsync(token, request.Revision, actor, ct);
        var stored = await db.ManagedDnsCredentials.AsNoTracking().SingleAsync(ct);
        Remember(stored.CredentialGeneration, found);
    }

    public async Task RemoveTokenAsync(long? revision, string actor, CancellationToken ct) =>
        await credentials.RemoveTokenAsync(revision, actor, ct);

    public async Task SetDnsAsync(SetCloudflareDnsRequest request, string actor, CancellationToken ct)
    {
        if (!request.Enabled)
        {
            await credentials.ClearZoneAsync(request.Revision, actor, ct);
            return;
        }
        if (string.IsNullOrWhiteSpace(request.ZoneId))
            throw new ManagedDnsException("cloudflare_zone_required", "Choose the zone for managed DNS.", StatusCodes.Status400BadRequest);
        if (!await db.ManagedDnsCredentials.AnyAsync(ct))
            throw new ManagedDnsException("cloudflare_token_required",
                "Save a Cloudflare API token with Zone → Zone → Read and Zone → DNS → Edit first.", StatusCodes.Status409Conflict);
        // The validator proves the token can read the zone, that it covers the managed domain and can list records.
        await credentials.SetAsync(new SetManagedDnsRequest(request.ZoneId, string.Empty, request.Revision), actor, skipIfUnchanged: true, ct);
    }

    public async Task SetRelayAsync(SetCloudflareRelayRequest request, string actor, CancellationToken ct)
    {
        if (!request.Enabled)
        {
            await relay.DisableAsync(request.Revision, actor, ct);
            return;
        }
        var credential = await db.ManagedDnsCredentials.AsNoTracking().SingleOrDefaultAsync(ct);
        IReadOnlyList<string> r2Accounts = [];
        if (credential is not null)
        {
            var found = await CurrentDiscoveryAsync(credential.CredentialGeneration, credential, refresh: false, ct);
            if (found.Status == CloudflareTokenStatuses.Unreachable)
                throw ManagedDnsCredentialService.ValidationUnavailable();
            r2Accounts = found.Result?.R2AccountIds ?? [];
            if (r2Accounts.Count == 0 && string.IsNullOrWhiteSpace(request.AccountId) && found.Result?.Accounts is [var first, ..])
                throw R2Unavailable(first);
        }
        await relay.EnableAsync(request.AccountId, request.Revision, r2Accounts, actor, ct);
    }

    /// <summary>Explains why no discovered account can host the relay, using Cloudflare's reported reason.</summary>
    private static ManagedDnsException R2Unavailable(CloudflareDiscoveredAccount account) => account.R2.Reason switch
    {
        CloudflareR2AccessReasons.NotEnabled => new(CloudflareRelayErrors.R2NotEnabled,
            $"R2 is not enabled on Cloudflare account {account.Name}. Enable R2 Object Storage in the Cloudflare dashboard, then check again.",
            StatusCodes.Status400BadRequest),
        CloudflareR2AccessReasons.Unavailable => ManagedDnsCredentialService.ValidationUnavailable(),
        CloudflareR2AccessReasons.PermissionMissing => new(CloudflareRelayErrors.R2PermissionMissing,
            "The Cloudflare API token cannot use R2. Add the permission Account → Workers R2 Storage → Edit.", StatusCodes.Status400BadRequest),
        _ => new(CloudflareRelayErrors.BucketUnavailable,
            $"Cloudflare refused R2 access in account {account.Name} (code {account.R2.CloudflareCode?.ToString() ?? "none"}).",
            StatusCodes.Status400BadRequest),
    };

    /// <summary>Rediscovers the token's access and revalidates the features that are on, recording failures.</summary>
    public async Task CheckAsync(string actor, CancellationToken ct)
    {
        var credential = await db.ManagedDnsCredentials.AsNoTracking().SingleOrDefaultAsync(ct)
            ?? throw new ManagedDnsException("cloudflare_token_required", "No Cloudflare API token is stored.", StatusCodes.Status404NotFound);
        await CurrentDiscoveryAsync(credential.CredentialGeneration, credential, refresh: true, ct);
        try
        {
            if (credential.ZoneId.Length > 0)
                await credentials.ValidateAsync(actor, ct);
        }
        catch (ManagedDnsException error) when (error.StatusCode == StatusCodes.Status400BadRequest)
        {
            // The failure is recorded on the credential and shown in the status.
        }
        var relayRow = await db.ImageRelaySettings.AsNoTracking().SingleOrDefaultAsync(ct);
        try
        {
            if (relayRow is not null && credentials.IsDashboardRelayActive(relayRow))
                await relay.ValidateAsync(actor, ct);
        }
        catch (ManagedDnsException error) when (error.StatusCode == StatusCodes.Status400BadRequest)
        {
            // The failure code is recorded on the relay settings and shown in the status.
        }
    }

    private async Task<CachedDiscovery> CurrentDiscoveryAsync(
        string generation, Common.Models.ManagedDnsCredential credential, bool refresh, CancellationToken ct)
    {
        if (!refresh && cache.TryGetValue(CacheKey(generation), out CachedDiscovery? cached) && cached is not null)
            return cached;
        var found = await DiscoverAsync(await credentials.ReadTokenAsync(credential, ct), await KnownAccountAsync(ct), ct);
        Remember(generation, found);
        return found;
    }

    private async Task<CachedDiscovery> DiscoverAsync(string token, string? knownAccount, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (token.Length == 0 || !Common.Providers.Dns.CloudflareManagedDnsValidator.IsTokenShape(token))
            return new(null, CloudflareTokenStatuses.Invalid, now);
        try
        {
            var result = await discovery.DiscoverAsync(token, [knownAccount], managedDomains.Value.Suffix, ct);
            var status = result.Status switch
            {
                CloudflareDiscoveryStatuses.Connected => CloudflareTokenStatuses.Connected,
                CloudflareDiscoveryStatuses.AccountRequired => CloudflareTokenStatuses.AccountRequired,
                _ => CloudflareTokenStatuses.Invalid
            };
            return new(status == CloudflareTokenStatuses.Connected ? result : null, status, now);
        }
        catch (CloudflareRelayUnavailableException)
        {
            return new(null, CloudflareTokenStatuses.Unreachable, now);
        }
    }

    // An account the operator entered for an account API token that Cloudflare does not list.
    private async Task<string?> KnownAccountAsync(CancellationToken ct) =>
        await db.ImageRelaySettings.AsNoTracking()
            .Where(x => x.AccountId != "")
            .Select(x => x.AccountId)
            .SingleOrDefaultAsync(ct);

    private void Remember(string generation, CachedDiscovery found) =>
        cache.Set(CacheKey(generation), found,
            found.Status == CloudflareTokenStatuses.Connected ? ConnectedCacheLifetime : FailureCacheLifetime);

    private static string CacheKey(string generation) => "cloudflare-discovery:" + generation;
}
