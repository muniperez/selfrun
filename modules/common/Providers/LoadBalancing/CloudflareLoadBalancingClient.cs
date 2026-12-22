using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Selfrun.Common.Providers.Dns;

namespace Selfrun.Common.Providers.LoadBalancing;

public sealed partial class CloudflareLoadBalancingClient(
    HttpClient http, IManagedDnsCredentialProvider credentials) : ILoadBalancingProvider
{
    private static readonly Uri ApiBase = new("https://api.cloudflare.com/client/v4/");

    public async Task<LoadBalancingScope> ResolveScopeAsync(string hostname, Guid ownerId, CancellationToken ct)
    {
        ValidateIdentity(hostname, ownerId);
        var zone = await ReadZoneAsync(ct);
        CheckZoneHostname(zone, hostname);
        return new(zone.Id, zone.AccountId, hostname.ToLowerInvariant(), ownerId);
    }

    public async Task PreflightAsync(LoadBalancingScope scope, LoadBalancingPreflight request, CancellationToken ct)
    {
        var approval = request.Approval;
        if (!Equal(approval.ZoneId, scope.ZoneId) || !Equal(approval.AccountId, scope.AccountId) ||
            !approval.SubscriptionActive || !approval.BillableConfigurationApproved)
            throw Error(LoadBalancingError.CapabilityUnavailable,
                "Confirm the active Cloudflare Load Balancing subscription and billable configuration for this scope.");
        if (!approval.ZoneBalancerWriteGranted || !approval.AccountMonitorsAndPoolsWriteGranted)
            throw Error(LoadBalancingError.PermissionDenied,
                "Confirm zone Load Balancers Write and account Load Balancing: Monitors and Pools Write grants.");
        _ = Policy(request.Policy);
        if (request.Policy == LoadBalancingSteeringPolicy.Dynamic && !approval.DynamicSteeringAvailable)
            throw Error(LoadBalancingError.CapabilityUnavailable, "Cloudflare Dynamic steering was not confirmed for this account.");

        ValidateMonitor(request.Monitor);
        var checkRegions = CheckRegions(request.CheckRegions);
        var allRegions = IsAllRegions(checkRegions);
        if ((request.Policy == LoadBalancingSteeringPolicy.Dynamic && !allRegions) ||
            (allRegions && !approval.AllMonitorRegionsAvailable))
            throw Error(LoadBalancingError.CapabilityUnavailable,
                "Dynamic steering requires the explicitly selected, operator-confirmed All Regions monitor entitlement.");
        if (approval is not { MaxBalancers: > 0, MaxMonitors: > 0, MaxPools: > 0, MaxEndpoints: > 0,
                MaxEndpointsPerPool: > 0, MinimumMonitorIntervalSeconds: >= 10 and <= 3600, MaxMonitorRegions: > 0 } ||
            request is not { AdditionalBalancers: >= 0, AdditionalMonitors: >= 0, AdditionalPools: >= 0,
                AdditionalEndpoints: >= 0, LargestDesiredPool: > 0 })
            throw Error(LoadBalancingError.Configuration, "Confirm actual Cloudflare resource and monitor interval limits.");
        if (request.LargestDesiredPool > approval.MaxEndpointsPerPool ||
            request.Monitor.IntervalSeconds < approval.MinimumMonitorIntervalSeconds ||
            (!allRegions && checkRegions.Count > approval.MaxMonitorRegions))
            throw Error(LoadBalancingError.LimitExceeded, "The desired pool size or monitor interval is outside the confirmed limits.");

        var zone = await OpenAsync(scope, ct);
        var usage = (await SendAsync(zone.Token, HttpMethod.Get, $"{AccountPath(zone)}/usage", ct)).Result;
        CheckLimit("load_balancers", request.AdditionalBalancers, approval.MaxBalancers);
        CheckLimit("monitors", request.AdditionalMonitors, approval.MaxMonitors);
        CheckLimit("pools", request.AdditionalPools, approval.MaxPools);
        CheckLimit("origins", request.AdditionalEndpoints, approval.MaxEndpoints);
        await ReadInventoryAsync(zone, scope, ct); // Verify both resource APIs and detect colliding balancers.
        await RequireStrictTlsAsync(zone, ct);
        await CheckDnsAsync(zone, scope, request.KnownDnsRecordIds, ct);

        void CheckLimit(string name, int additional, int maximum)
        {
            var used = Number(usage, name) ?? -1;
            Require(used >= 0);
            if ((long)used + additional > maximum)
                throw Error(LoadBalancingError.LimitExceeded, "The desired configuration exceeds a confirmed Cloudflare resource limit.");
        }
    }

    public async Task<LoadBalancingResources> FindOwnedResourcesAsync(LoadBalancingScope scope, CancellationToken ct) =>
        await ReadInventoryAsync(await OpenAsync(scope, ct), scope, ct);

    private async Task<LoadBalancingResources> ReadInventoryAsync(Zone zone, LoadBalancingScope scope, CancellationToken ct)
    {
        var marker = Marker(scope);
        var monitors = await ListAsync(zone, $"{AccountPath(zone)}/monitors", ct);
        var monitorIds = monitors.Where(x => String(x, "description") == marker).Select(Id).ToArray();
        if (monitorIds.Length > 1)
            throw Conflict();

        var pools = await ListAsync(zone, $"{AccountPath(zone)}/pools", ct);
        var poolIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pool in pools)
        {
            Require(String(pool, "name") is not null);
            var placement = Placement(scope, pool);
            if (placement is not null && (!poolIds.TryAdd(placement, Id(pool)) ||
                String(pool, "name") != PoolName(scope, placement)))
                throw Conflict();
        }

        return new(monitorIds, poolIds, await FindBalancerIdAsync(zone, scope, ct));
    }

    private async Task<string?> FindBalancerIdAsync(Zone zone, LoadBalancingScope scope, CancellationToken ct)
    {
        var balancers = await ListAsync(zone, ZonePath(zone), ct);
        string? result = null;
        foreach (var balancer in balancers)
        {
            Require(IsHostname(String(balancer, "name")) || String(balancer, "name")?.StartsWith("*.") == true);
            if (!Equal(String(balancer, "name"), scope.Hostname))
                continue;
            if (result is not null || String(balancer, "description") != Marker(scope))
                throw Conflict();
            result = Id(balancer);
        }
        return result;
    }

    private async Task RequireStrictTlsAsync(Zone zone, CancellationToken ct)
    {
        var setting = (await SendAsync(zone.Token, HttpMethod.Get, $"zones/{zone.Id}/settings/ssl", ct)).Result;
        Require(String(setting, "id") == "ssl" && String(setting, "value") is not null);
        if (String(setting, "value") is not ("strict" or "origin_pull"))
            throw Error(LoadBalancingError.CapabilityUnavailable, "The managed Cloudflare zone must verify origin certificates.");
    }

    private async Task CheckDnsAsync(Zone zone, LoadBalancingScope scope, IReadOnlyList<string>? knownDnsIds, CancellationToken ct)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in knownDnsIds ?? [])
        {
            ValidateId(id);
            if (!known.Add(id))
                throw Error(LoadBalancingError.Configuration, "Known DNS record IDs must be unique.");
        }

        var name = scope.Hostname.ToLowerInvariant();
        var exact = await Records(name);
        var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in exact)
        {
            Require(Equal(String(record, "name"), name) && String(record, "type") is not null);
            if (String(record, "type") is "NS" or "HTTPS" or "SVCB" or "MX" or "SRV")
                throw Conflict();
            if (String(record, "type") is "A" or "AAAA" or "CNAME")
                actual.Add(Id(record));
        }
        if (!known.SetEquals(actual))
            throw Conflict();

        for (var parent = name; parent != zone.Name;)
        {
            parent = parent[(parent.IndexOf('.') + 1)..];
            if (parent != zone.Name)
            {
                var records = await Records(parent, "&type=NS");
                if (records.Count != 0)
                    throw Conflict();
            }
        }

        Task<IReadOnlyList<JsonElement>> Records(string hostname, string filter = "") => ListAsync(zone,
            $"zones/{zone.Id}/dns_records?name.exact={Uri.EscapeDataString(hostname)}{filter}", ct);
    }

    private static string Id(JsonElement result) => String(result, "id")!;
    private static string Marker(LoadBalancingScope scope) => $"selfrun-lb-v1:{ScopeHash(scope)}";
    private static string ScopeHash(LoadBalancingScope scope) =>
        Hash($"{scope.ZoneId}/{scope.AccountId}/{scope.Hostname}/{scope.OwnerId:N}".ToLowerInvariant());
    private static string Hash(string input) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..32];
    private static string PoolName(LoadBalancingScope scope, string placement) =>
        $"sr-{Hash($"{ScopeHash(scope)}/{placement}")}";
    private static string? Placement(LoadBalancingScope scope, JsonElement pool)
    {
        var prefix = Marker(scope) + ":";
        var description = String(pool, "description");
        if (description?.StartsWith(prefix, StringComparison.Ordinal) != true)
            return null;
        var placement = description[prefix.Length..];
        Require(IsTag(placement));
        return placement;
    }

    private static bool IsTag(string? value) => value is { Length: > 0 and <= 64 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static LoadBalancingException Conflict() => Error(LoadBalancingError.Conflict,
        "Cloudflare resource ownership or routing conflicts with the requested service scope.");

    private async Task<JsonElement> ReadOwnedAsync(Zone zone, LoadBalancingScope scope, string path, string id,
        Resource kind, CancellationToken ct)
    {
        ValidateId(id);
        var resource = (await SendAsync(zone.Token, HttpMethod.Get, $"{path}/{id}", ct)).Result;
        Require(Equal(Id(resource), id));
        if (!MatchesOwner(scope, resource, kind))
            throw Conflict();
        return resource;
    }

    private static bool MatchesOwner(LoadBalancingScope scope, JsonElement resource, Resource kind) => kind switch
    {
        Resource.Monitor => String(resource, "description") == Marker(scope),
        Resource.Pool => Placement(scope, resource) is { } key && String(resource, "name") == PoolName(scope, key),
        Resource.Balancer => String(resource, "description") == Marker(scope) && Equal(String(resource, "name"), scope.Hostname),
        _ => false
    };

    private enum Resource { Monitor, Pool, Balancer }

    private async Task<IReadOnlyList<JsonElement>> EnsureReferencesOwnedAsync(Zone zone, LoadBalancingScope scope, string path,
        Resource referrerKind, bool deleting, CancellationToken ct)
    {
        var result = (await SendAsync(zone.Token, HttpMethod.Get, $"{path}/references", ct, allowNullResult: true)).Result;
        JsonElement[] refs = result.ValueKind == JsonValueKind.Null ? [] : Array(result);
        var owned = new List<JsonElement>();
        foreach (var reference in refs)
        {
            var direction = String(reference, "reference_type");
            if (direction == "referral")
                continue;
            var id = String(reference, "resource_id");
            var expectedType = referrerKind == Resource.Balancer ? "load_balancer" : "pool";
            Require(direction == "referrer" && IsId(id));
            if (deleting || String(reference, "resource_type") != expectedType)
                throw Conflict();
            var referrerPath = referrerKind == Resource.Balancer ? ZonePath(zone) : $"{AccountPath(zone)}/pools";
            owned.Add(await ReadOwnedAsync(zone, scope, referrerPath, id!, referrerKind, ct));
            if (referrerKind == Resource.Pool)
                await EnsureReferencesOwnedAsync(zone, scope, $"{referrerPath}/{id}", Resource.Balancer, deleting: false, ct);
        }
        return owned;
    }

    private async Task DeleteAsync(Zone zone, string path, string id, CancellationToken ct)
    {
        var result = (await SendAsync(zone.Token, HttpMethod.Delete, $"{path}/{id}", ct)).Result;
        if (!Equal(Id(result), id))
            throw TransportFailure(write: true);
    }

    private async Task<T> WriteAsync<T>(Zone zone, LoadBalancingScope scope, string path, string? id,
        object payload, Resource kind, Func<JsonElement, T> confirm, CancellationToken ct)
    {
        var method = id is null ? HttpMethod.Post : HttpMethod.Patch;
        var result = (await SendAsync(zone.Token, method, id is null ? path : $"{path}/{id}", ct, payload)).Result;
        try
        {
            Require(IsId(Id(result)) && (id is null || Equal(Id(result), id)) && MatchesOwner(scope, result, kind));
            return confirm(result);
        }
        catch (LoadBalancingException)
        {
            throw TransportFailure(write: true);
        }
    }
}
