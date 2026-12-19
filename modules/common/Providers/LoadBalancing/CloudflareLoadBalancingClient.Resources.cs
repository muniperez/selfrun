using System.Net;
using System.Text.Json;

namespace Selfrun.Common.Providers.LoadBalancing;

public sealed partial class CloudflareLoadBalancingClient
{
    private static readonly HashSet<string> RegionalProbes =
        ["WNAM", "ENAM", "WEU", "EEU", "NSAM", "SSAM", "OC", "ME", "NAF", "SAF", "SAS", "SEAS", "NEAS"];

    public async Task<LoadBalancingMonitor> CreateMonitorAsync(LoadBalancingScope scope, LoadBalancingMonitorSpec spec, CancellationToken ct)
    {
        ValidateMonitor(spec);
        var zone = await OpenAsync(scope, ct);
        var path = $"{AccountPath(zone)}/monitors";
        if ((await ListAsync(zone, path, ct)).Any(x => String(x, "description") == Marker(scope)))
            throw Conflict();
        return await WriteMonitorAsync(zone, scope, null, spec, ct);
    }

    public async Task<LoadBalancingMonitor> GetMonitorAsync(LoadBalancingScope scope, string monitorId, CancellationToken ct)
    {
        var zone = await OpenAsync(scope, ct);
        return ReadMonitor(scope, zone, await ReadOwnedAsync(zone, scope, $"{AccountPath(zone)}/monitors",
            monitorId, Resource.Monitor, ct));
    }

    public async Task<LoadBalancingMonitor> UpdateMonitorAsync(LoadBalancingScope scope, string monitorId, LoadBalancingMonitorSpec spec, CancellationToken ct)
    {
        ValidateMonitor(spec);
        var zone = await OpenAsync(scope, ct);
        var path = $"{AccountPath(zone)}/monitors";
        await ReadOwnedAsync(zone, scope, path, monitorId, Resource.Monitor, ct);
        await EnsureReferencesOwnedAsync(zone, scope, $"{path}/{monitorId}", Resource.Pool, deleting: false, ct);
        return await WriteMonitorAsync(zone, scope, monitorId, spec, ct);
    }

    public async Task DeleteMonitorAsync(LoadBalancingScope scope, string monitorId, CancellationToken ct)
    {
        var zone = await OpenAsync(scope, ct);
        var path = $"{AccountPath(zone)}/monitors";
        await ReadOwnedAsync(zone, scope, path, monitorId, Resource.Monitor, ct);
        await EnsureReferencesOwnedAsync(zone, scope, $"{path}/{monitorId}", Resource.Pool, deleting: true, ct);
        await DeleteAsync(zone, path, monitorId, ct);
    }

    private Task<LoadBalancingMonitor> WriteMonitorAsync(Zone zone, LoadBalancingScope scope, string? id,
        LoadBalancingMonitorSpec spec, CancellationToken ct) =>
        WriteAsync(zone, scope, $"{AccountPath(zone)}/monitors", id, new
        {
            description = Marker(scope),
            type = "https",
            method = "GET",
            port = 443,
            path = spec.Path,
            header = new Dictionary<string, string[]> { ["Host"] = [scope.Hostname.ToLowerInvariant()] },
            probe_zone = zone.Name,
            expected_codes = "2xx",
            allow_insecure = false,
            follow_redirects = false,
            retries = 0,
            interval = spec.IntervalSeconds,
            timeout = spec.TimeoutSeconds,
            consecutive_up = spec.ConsecutiveUp,
            consecutive_down = spec.ConsecutiveDown
        }, Resource.Monitor, result =>
        {
            var monitor = ReadMonitor(scope, zone, result);
            Require(monitor.Spec == spec);
            return monitor;
        }, ct);

    private static LoadBalancingMonitor ReadMonitor(LoadBalancingScope scope, Zone zone, JsonElement result)
    {
        var header = Property(result, "header");
        Require(header.ValueKind == JsonValueKind.Object);
        var headers = header.EnumerateObject().ToArray();
        Require(headers.Length == 1 && Equal(headers[0].Name, "Host"));
        var host = Array(headers[0].Value);
        Require(host.Length == 1 && Equal(Text(host[0]), scope.Hostname) && Equal(String(result, "probe_zone"), zone.Name) &&
            Equal(String(result, "type"), "https") && Equal(String(result, "method"), "GET") && Number(result, "port") == 443 &&
            String(result, "expected_codes") == "2xx" && string.IsNullOrEmpty(String(result, "expected_body")) &&
            Boolean(result, "allow_insecure") == false && Boolean(result, "follow_redirects") == false && Number(result, "retries") == 0);
        var spec = new LoadBalancingMonitorSpec(String(result, "path") ?? "", Number(result, "interval") ?? 0,
            Number(result, "timeout") ?? 0, Number(result, "consecutive_up") ?? 0, Number(result, "consecutive_down") ?? 0);
        Require(IsValidMonitor(spec));
        return new(Id(result), spec);
    }

    private static void ValidateMonitor(LoadBalancingMonitorSpec spec)
    {
        if (!IsValidMonitor(spec))
            throw Error(LoadBalancingError.Configuration, "Configure a valid HTTPS readiness path and health monitor timing.");
    }

    private static bool IsValidMonitor(LoadBalancingMonitorSpec spec) =>
        spec.Path is { Length: > 0 and <= 2048 } && spec.Path[0] == '/' && !spec.Path.StartsWith("//", StringComparison.Ordinal) &&
        !spec.Path.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '#' or '\\') &&
        spec.IntervalSeconds is >= 10 and <= 3600 && spec.TimeoutSeconds is > 0 and <= 10 &&
        spec.TimeoutSeconds < spec.IntervalSeconds && spec.ConsecutiveUp is >= 1 and <= 10 && spec.ConsecutiveDown is >= 1 and <= 10;

    public async Task<LoadBalancingPool> CreatePoolAsync(LoadBalancingScope scope, LoadBalancingPoolSpec spec, CancellationToken ct)
    {
        ValidatePool(spec);
        var zone = await OpenAsync(scope, ct);
        var path = $"{AccountPath(zone)}/pools";
        if ((await ListAsync(zone, path, ct)).Any(x => Placement(scope, x) == spec.PlacementKey ||
            Equal(String(x, "name"), PoolName(scope, spec.PlacementKey))))
            throw Conflict();
        await RequireMonitorAsync(zone, scope, spec.MonitorId, ct);
        return await WritePoolAsync(zone, scope, null, spec, ct);
    }

    public async Task<LoadBalancingPool> GetPoolAsync(LoadBalancingScope scope, string poolId, CancellationToken ct)
    {
        var zone = await OpenAsync(scope, ct);
        return await ReadPoolAsync(zone, scope, poolId, ct);
    }

    public async Task<LoadBalancingPool> UpdatePoolAsync(LoadBalancingScope scope, string poolId, LoadBalancingPoolSpec spec, CancellationToken ct)
    {
        ValidatePool(spec);
        var zone = await OpenAsync(scope, ct);
        var pool = await ReadPoolAsync(zone, scope, poolId, ct);
        if (pool.Spec.PlacementKey != spec.PlacementKey)
            throw Conflict();
        await RequireMonitorAsync(zone, scope, spec.MonitorId, ct);
        return await UpdatePoolAsync(zone, scope, poolId, spec, ct);
    }

    public async Task DeletePoolAsync(LoadBalancingScope scope, string poolId, CancellationToken ct)
    {
        var zone = await OpenAsync(scope, ct);
        var path = $"{AccountPath(zone)}/pools";
        await ReadOwnedAsync(zone, scope, path, poolId, Resource.Pool, ct);
        await EnsureReferencesOwnedAsync(zone, scope, $"{path}/{poolId}", Resource.Balancer, deleting: true, ct);
        await DeleteAsync(zone, path, poolId, ct);
    }

    public async Task SetEndpointEnabledAsync(LoadBalancingScope scope, string poolId, string endpointName, bool enabled, CancellationToken ct)
    {
        var zone = await OpenAsync(scope, ct);
        var pool = await ReadPoolAsync(zone, scope, poolId, ct);
        var endpoint = pool.Spec.Endpoints.SingleOrDefault(x => x.Name == endpointName) ??
            throw Error(LoadBalancingError.NotFound, "The endpoint does not exist in the owned Cloudflare pool.");
        if (endpoint.Enabled == enabled)
            return;
        await RequireMonitorAsync(zone, scope, pool.Spec.MonitorId, ct);
        var desired = pool.Spec with
        {
            Endpoints = pool.Spec.Endpoints.Select(x => x.Name == endpointName ? x with { Enabled = enabled } : x).ToArray()
        };
        await UpdatePoolAsync(zone, scope, poolId, desired, ct);
        try
        {
            var readback = await ReadPoolAsync(zone, scope, poolId, ct);
            Require(SamePool(readback.Spec, desired));
        }
        catch (Exception ex) when (ex is LoadBalancingException or OperationCanceledException)
        {
            throw TransportFailure(write: true);
        }
    }

    private async Task RequireMonitorAsync(Zone zone, LoadBalancingScope scope, string monitorId, CancellationToken ct) =>
        _ = ReadMonitor(scope, zone, await ReadOwnedAsync(zone, scope, $"{AccountPath(zone)}/monitors", monitorId, Resource.Monitor, ct));

    private async Task<LoadBalancingPool> UpdatePoolAsync(Zone zone, LoadBalancingScope scope, string id,
        LoadBalancingPoolSpec spec, CancellationToken ct)
    {
        var balancers = await EnsureReferencesOwnedAsync(zone, scope, $"{AccountPath(zone)}/pools/{id}",
            Resource.Balancer, deleting: false, ct);
        if (!IsAllRegions(CheckRegions(spec.CheckRegions)) &&
            balancers.Any(x => ReadBalancer(x).Spec.Policy == LoadBalancingSteeringPolicy.Dynamic))
            throw Error(LoadBalancingError.CapabilityUnavailable, "Cloudflare Dynamic steering requires All Regions on every pool.");
        return await WritePoolAsync(zone, scope, id, spec, ct);
    }

    private Task<LoadBalancingPool> WritePoolAsync(Zone zone, LoadBalancingScope scope, string? id, LoadBalancingPoolSpec spec, CancellationToken ct) =>
        WriteAsync(zone, scope, $"{AccountPath(zone)}/pools", id, new
        {
            name = PoolName(scope, spec.PlacementKey),
            description = $"{Marker(scope)}:{spec.PlacementKey}",
            monitor = spec.MonitorId,
            enabled = spec.Enabled,
            minimum_origins = 1,
            check_regions = CheckRegions(spec.CheckRegions),
            origin_steering = new { policy = "random" },
            origins = spec.Endpoints.Select(x => new { name = x.Name, address = NormalizeIp(x.Address), enabled = x.Enabled, weight = 1, port = 443 }).ToArray()
        }, Resource.Pool, result =>
        {
            var pool = ReadPool(scope, result);
            Require(SamePool(pool.Spec, spec));
            return pool;
        }, ct);

    private async Task<LoadBalancingPool> ReadPoolAsync(Zone zone, LoadBalancingScope scope, string id, CancellationToken ct) =>
        ReadPool(scope, await ReadOwnedAsync(zone, scope, $"{AccountPath(zone)}/pools", id, Resource.Pool, ct));

    private static LoadBalancingPool ReadPool(LoadBalancingScope scope, JsonElement result)
    {
        var monitorId = String(result, "monitor");
        var enabled = Boolean(result, "enabled");
        Require(IsId(monitorId) && enabled is not null && Number(result, "minimum_origins") == 1 &&
            String(Property(result, "origin_steering"), "policy") == "random" && string.IsNullOrEmpty(String(result, "monitor_group")));
        var origins = Array(Property(result, "origins"));
        var endpoints = new List<LoadBalancingEndpoint>(origins.Length);
        foreach (var origin in origins)
        {
            var address = NormalizeIp(String(origin, "address"));
            var name = String(origin, "name");
            var active = Boolean(origin, "enabled");
            Require(address is not null && IsTag(name) && active is not null && Number(origin, "port") == 443 &&
                Number(origin, "weight") == 1 && IsEmpty(Property(origin, "header")) &&
                string.IsNullOrEmpty(String(origin, "virtual_network_id")));
            endpoints.Add(new(name!, address!, active!.Value));
        }
        Require(UniqueEndpoints(endpoints));
        var checkRegions = Array(Property(result, "check_regions")).Select(x => Text(x) ?? "").ToArray();
        Require(ValidRegions(checkRegions));
        return new(Id(result), new(Placement(scope, result)!, monitorId!, endpoints, enabled!.Value, checkRegions));
    }

    private static void ValidatePool(LoadBalancingPoolSpec spec)
    {
        ValidateId(spec.MonitorId);
        _ = CheckRegions(spec.CheckRegions);
        if (!IsTag(spec.PlacementKey) || !UniqueEndpoints(spec.Endpoints))
            throw Error(LoadBalancingError.Configuration, "A pool requires a stable placement key and uniquely named IP endpoints.");
    }

    private static bool UniqueEndpoints(IReadOnlyList<LoadBalancingEndpoint> endpoints) =>
        endpoints.Count > 0 && endpoints.All(x => IsTag(x.Name) && NormalizeIp(x.Address) is not null) &&
        endpoints.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == endpoints.Count &&
        endpoints.Select(x => NormalizeIp(x.Address)).Distinct().Count() == endpoints.Count;

    private static bool SamePool(LoadBalancingPoolSpec actual, LoadBalancingPoolSpec desired) =>
        actual.PlacementKey == desired.PlacementKey && Equal(actual.MonitorId, desired.MonitorId) && actual.Enabled == desired.Enabled &&
        CheckRegions(actual.CheckRegions).ToHashSet().SetEquals(CheckRegions(desired.CheckRegions)) &&
        actual.Endpoints.ToHashSet().SetEquals(desired.Endpoints.Select(e => e with { Address = NormalizeIp(e.Address)! }));

    private static bool IsAllRegions(IReadOnlyList<string> regions) => regions is ["ALL_REGIONS"];
    private static bool ValidRegions(IReadOnlyList<string> regions) => IsAllRegions(regions) ||
        (regions.Count > 0 && regions.All(RegionalProbes.Contains) && regions.Distinct().Count() == regions.Count);

    private static IReadOnlyList<string> CheckRegions(IReadOnlyList<string>? regions)
    {
        regions ??= ["WNAM"];
        if (!ValidRegions(regions))
            throw Error(LoadBalancingError.Configuration, "Select valid Cloudflare health monitor regions or All Regions.");
        return regions;
    }

    private static string? NormalizeIp(string? address) =>
        address is not null && !address.Contains('%') && IPAddress.TryParse(address, out var ip) &&
        !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any)
            ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString() : null;

    private static bool IsEmpty(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null => true,
        JsonValueKind.Array => element.GetArrayLength() == 0,
        JsonValueKind.Object => !element.EnumerateObject().Any(),
        _ => false
    };

    public async Task<LoadBalancingPoolHealth> GetPoolHealthAsync(LoadBalancingScope scope, string poolId, CancellationToken ct)
    {
        var zone = await OpenAsync(scope, ct);
        var pool = await ReadPoolAsync(zone, scope, poolId, ct);
        var result = (await SendAsync(zone.Token, HttpMethod.Get, $"{AccountPath(zone)}/pools/{poolId}/health", ct)).Result;
        var pops = Property(result, "pop_health");
        Require(Equal(String(result, "pool_id"), poolId) && pops.ValueKind is JsonValueKind.Object or JsonValueKind.Null);
        var samples = pool.Spec.Endpoints.ToDictionary(x => x.Address, _ => new List<bool?>());
        var poolSamples = new List<bool?>();
        if (pops.ValueKind == JsonValueKind.Object)
        {
            foreach (var pop in pops.EnumerateObject())
            {
                poolSamples.Add(Boolean(pop.Value, "healthy"));
                var seen = new Dictionary<string, bool?>();
                var origins = Property(pop.Value, "origins");
                if (origins.ValueKind == JsonValueKind.Array)
                {
                    foreach (var origin in origins.EnumerateArray())
                    {
                        Require(origin.ValueKind == JsonValueKind.Object);
                        foreach (var address in origin.EnumerateObject())
                            if (NormalizeIp(address.Name) is { } ip && !seen.TryAdd(ip, Boolean(address.Value, "healthy")))
                                throw Error(LoadBalancingError.InvalidResponse, "Cloudflare returned duplicate health observations.");
                    }
                }
                foreach (var (address, health) in samples)
                    health.Add(seen.GetValueOrDefault(address));
            }
        }
        return new(poolId, pool.Spec.Endpoints.ToDictionary(x => x.Name, x =>
        {
            return Summarize(pool.Spec.Enabled && x.Enabled, samples[x.Address]);
        }), Summarize(pool.Spec.Enabled, poolSamples));

        static LoadBalancingHealth Summarize(bool enabled, List<bool?> health) => !enabled ? LoadBalancingHealth.Disabled
            : health.Count > 0 && health.All(value => value == true) ? LoadBalancingHealth.Healthy
            : health.Count > 0 && health.All(value => value == false) ? LoadBalancingHealth.Unhealthy
            : LoadBalancingHealth.Unknown;
    }

    public async Task<LoadBalancingBalancer> CreateBalancerAsync(LoadBalancingScope scope, LoadBalancingBalancerSpec spec, CancellationToken ct)
    {
        ValidateBalancer(spec);
        var zone = await OpenAsync(scope, ct);
        if (await FindBalancerIdAsync(zone, scope, ct) is not null)
            throw Conflict();
        await RequireStrictTlsAsync(zone, ct);
        await CheckDnsAsync(zone, scope, spec.KnownDnsRecordIds, ct);
        await RequirePoolsAsync(zone, scope, spec, ct);
        return await WriteBalancerAsync(zone, scope, null, spec, ct);
    }

    public async Task<LoadBalancingBalancer> GetBalancerAsync(LoadBalancingScope scope, string balancerId, CancellationToken ct)
    {
        var zone = await OpenAsync(scope, ct);
        return ReadBalancer(await ReadOwnedAsync(zone, scope, ZonePath(zone), balancerId, Resource.Balancer, ct));
    }

    public async Task<LoadBalancingBalancer> UpdateBalancerAsync(LoadBalancingScope scope, string balancerId, LoadBalancingBalancerSpec spec, CancellationToken ct)
    {
        ValidateBalancer(spec);
        var zone = await OpenAsync(scope, ct);
        var current = ReadBalancer(await ReadOwnedAsync(zone, scope, ZonePath(zone), balancerId, Resource.Balancer, ct));
        if (spec.Enabled)
            await RequireStrictTlsAsync(zone, ct);
        if (spec.Enabled && !current.Spec.Enabled)
            await CheckDnsAsync(zone, scope, spec.KnownDnsRecordIds, ct);
        await RequirePoolsAsync(zone, scope, spec, ct);
        return await WriteBalancerAsync(zone, scope, balancerId, spec, ct);
    }

    public async Task DeleteBalancerAsync(LoadBalancingScope scope, string balancerId, CancellationToken ct)
    {
        var zone = await OpenAsync(scope, ct);
        await ReadOwnedAsync(zone, scope, ZonePath(zone), balancerId, Resource.Balancer, ct);
        await DeleteAsync(zone, ZonePath(zone), balancerId, ct);
    }

    private async Task RequirePoolsAsync(Zone zone, LoadBalancingScope scope, LoadBalancingBalancerSpec spec, CancellationToken ct)
    {
        var monitors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var poolId in spec.PoolIds)
        {
            var pool = await ReadPoolAsync(zone, scope, poolId, ct);
            if (spec.Policy == LoadBalancingSteeringPolicy.Dynamic && !IsAllRegions(CheckRegions(pool.Spec.CheckRegions)))
                throw Error(LoadBalancingError.CapabilityUnavailable, "Cloudflare Dynamic steering requires All Regions on every pool.");
            if (monitors.Add(pool.Spec.MonitorId))
                await RequireMonitorAsync(zone, scope, pool.Spec.MonitorId, ct);
        }
    }

    private Task<LoadBalancingBalancer> WriteBalancerAsync(Zone zone, LoadBalancingScope scope, string? id,
        LoadBalancingBalancerSpec spec, CancellationToken ct) =>
        WriteAsync(zone, scope, ZonePath(zone), id, new
        {
            name = scope.Hostname.ToLowerInvariant(),
            description = Marker(scope),
            proxied = true,
            enabled = spec.Enabled,
            steering_policy = Policy(spec.Policy),
            session_affinity = "none",
            default_pools = spec.PoolIds,
            fallback_pool = spec.FallbackPoolId
        }, Resource.Balancer, result =>
        {
            var balancer = ReadBalancer(result);
            Require(balancer.Spec.Policy == spec.Policy && balancer.Spec.Enabled == spec.Enabled &&
                balancer.Spec.PoolIds.SequenceEqual(spec.PoolIds, StringComparer.OrdinalIgnoreCase) &&
                Equal(balancer.Spec.FallbackPoolId, spec.FallbackPoolId));
            return balancer;
        }, ct);

    private static LoadBalancingBalancer ReadBalancer(JsonElement result)
    {
        var enabled = Boolean(result, "enabled");
        var policy = String(result, "steering_policy") switch
        {
            "dynamic_latency" => LoadBalancingSteeringPolicy.Dynamic,
            "off" => LoadBalancingSteeringPolicy.OrderedFailover,
            _ => throw Error(LoadBalancingError.InvalidResponse, "Cloudflare returned unsupported load balancing steering.")
        };
        var pools = Array(Property(result, "default_pools")).Select(Text).ToArray();
        var fallback = String(result, "fallback_pool");
        Require(Boolean(result, "proxied") == true && enabled is not null && String(result, "session_affinity") is "none" or null &&
            ValidPools(pools, fallback) && IsDefaultCloudflareNetwork(Property(result, "networks")) &&
            new[] { "rules", "region_pools", "country_pools", "pop_pools", "pool_sets" }
                .All(x => IsEmpty(Property(result, x))));
        return new(Id(result), new(policy, pools.Select(x => x!).ToArray(), fallback!, enabled!.Value));
    }

    private static bool IsDefaultCloudflareNetwork(JsonElement element) =>
        IsEmpty(element) || (element.ValueKind == JsonValueKind.Array && element.GetArrayLength() == 1 &&
            Equal(Text(element[0]), "cloudflare"));

    private static void ValidateBalancer(LoadBalancingBalancerSpec spec)
    {
        _ = Policy(spec.Policy);
        if (!ValidPools(spec.PoolIds, spec.FallbackPoolId))
            throw Error(LoadBalancingError.Configuration, "Configure a unique ordered list of pools and an explicit fallback from that list.");
    }

    private static bool ValidPools(IReadOnlyList<string?> pools, string? fallback) =>
        pools.Count > 0 && pools.All(IsId) && pools.Distinct(StringComparer.OrdinalIgnoreCase).Count() == pools.Count &&
        IsId(fallback) && pools.Contains(fallback, StringComparer.OrdinalIgnoreCase);

    private static string Policy(LoadBalancingSteeringPolicy policy) => policy switch
    {
        LoadBalancingSteeringPolicy.Dynamic => "dynamic_latency",
        LoadBalancingSteeringPolicy.OrderedFailover => "off",
        _ => throw Error(LoadBalancingError.Configuration, "Explicitly select Dynamic steering or ordered failover.")
    };
}
