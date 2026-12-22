namespace Selfrun.Common.Providers.Cloudflare;

public static class CloudflareDiscoveryStatuses
{
    public const string Connected = "connected";
    public const string Invalid = "invalid";
    public const string AccountRequired = "account_required";
}

public sealed record CloudflareDiscoveredAccount(string Id, string Name, CloudflareR2Access R2)
{
    public bool R2Available => R2.Available;
}

public sealed record CloudflareDiscoveredZone(string Id, string Name, string? AccountId, bool CoversManagedDomain, bool DnsAvailable);

public sealed record CloudflareDiscovery(
    string Status,
    string? TokenId,
    IReadOnlyList<CloudflareDiscoveredAccount> Accounts,
    IReadOnlyList<CloudflareDiscoveredZone> Zones)
{
    public IReadOnlyList<string> R2AccountIds => Accounts.Where(x => x.R2Available).Select(x => x.Id).ToList();
}

/// <summary>
/// Finds what a Cloudflare token can reach without asking the operator for IDs. User tokens (cfut_) verify at
/// <c>/user/tokens/verify</c>; account tokens (cfat_) only at <c>/accounts/{id}/tokens/verify</c>, so the
/// accounts are discovered first from <c>/accounts</c>, the zones' owners and any account the operator supplied.
/// Empty or forbidden account and zone lists are normal for narrowly scoped tokens.
/// </summary>
public sealed class CloudflareTokenDiscovery(CloudflareR2RelayClient cloudflare)
{
    private const int MaxProbes = 10;

    public async Task<CloudflareDiscovery> DiscoverAsync(
        string token, IEnumerable<string?> knownAccountIds, string managedSuffix, CancellationToken ct)
    {
        var accounts = await cloudflare.ListAccountsAsync(token, ct);
        var zones = await cloudflare.ListZonesAsync(token, ct);
        var candidates = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var account in accounts)
            candidates.TryAdd(account.Id, account.Name);
        foreach (var zone in zones.Where(x => CloudflareR2Credentials.IsAccountId(x.AccountId)))
            candidates.TryAdd(zone.AccountId!, string.IsNullOrEmpty(zone.AccountName) ? zone.AccountId! : zone.AccountName);
        foreach (var known in knownAccountIds.Select(x => x?.Trim().ToLowerInvariant()).Where(CloudflareR2Credentials.IsAccountId))
            candidates.TryAdd(known!, known!);

        string tokenId;
        try
        {
            tokenId = await cloudflare.VerifyTokenAsync(token, candidates.Keys, ct);
        }
        // Only account tokens need an account to verify; scannable user tokens (cfut_) are simply rejected.
        catch (CloudflareRelayValidationException error) when (
            error.Code == CloudflareRelayErrors.TokenInvalid && candidates.Count == 0 && !token.StartsWith("cfut_", StringComparison.Ordinal))
        {
            return new(CloudflareDiscoveryStatuses.AccountRequired, null, [], []);
        }
        catch (CloudflareRelayValidationException)
        {
            return new(CloudflareDiscoveryStatuses.Invalid, null, [], []);
        }

        var discoveredAccounts = new List<CloudflareDiscoveredAccount>();
        foreach (var (id, name) in candidates.Take(MaxProbes))
            discoveredAccounts.Add(new(id, name, await cloudflare.ProbeR2Async(token, id, ct)));

        var suffix = managedSuffix.Trim().TrimEnd('.').ToLowerInvariant();
        var discoveredZones = new List<CloudflareDiscoveredZone>();
        var probes = 0;
        foreach (var zone in zones)
        {
            var covers = suffix.Length > 0 && (suffix == zone.Name || suffix.EndsWith("." + zone.Name, StringComparison.Ordinal));
            var dns = covers && probes++ < MaxProbes && await cloudflare.CanReadDnsAsync(token, zone.Id, ct);
            discoveredZones.Add(new(zone.Id, zone.Name, zone.AccountId, covers, dns));
        }
        return new(CloudflareDiscoveryStatuses.Connected, tokenId, discoveredAccounts, discoveredZones);
    }
}
