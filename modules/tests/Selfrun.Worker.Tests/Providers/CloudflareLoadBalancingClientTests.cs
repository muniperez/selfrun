using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Selfrun.Common.Contracts;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Providers.LoadBalancing;
using Xunit;

namespace Selfrun.Worker.Tests.Providers;

public sealed class CloudflareLoadBalancingClientTests : IDisposable
{
    private static readonly string Zone = new('1', 32), Account = new('2', 32), Monitor = new('3', 32),
        Pool = new('4', 32), Balancer = new('5', 32), DnsRecord = new('6', 32);
    private const string Host = "app.example.test";
    private const string Canary = "synthetic-credential-canary";
    private static readonly LoadBalancingScope Scope = new(Zone, Account, Host, Guid.Parse("a09b8621-dd75-46e9-87e9-db375dd2223a"));
    private static readonly LoadBalancingMonitorSpec MonitorSpec = new("/ready");
    private static readonly LoadBalancingApproval Approval = new(Zone, Account, true, true, true, true, true, 20, 30, 20, 20, 20, 15,
        AllMonitorRegionsAvailable: true);
    private static readonly LoadBalancingPreflight Request = new(Approval, LoadBalancingSteeringPolicy.Dynamic,
        MonitorSpec, 1, 1, 1, 2, 2, CheckRegions: ["ALL_REGIONS"]);
    private static CancellationToken Ct => CancellationToken.None;
    private readonly TestHttpMessageHandler _handler = new();
    private readonly Credentials _credentials = new();
    private readonly HttpClient _http;
    private readonly CloudflareLoadBalancingClient _client;
    private JsonObject? _monitor, _pool, _balancer;

    public CloudflareLoadBalancingClientTests()
    {
        _http = new(_handler);
        _client = new(_http, _credentials);
    }

    [Fact]
    public async Task Preflight_IsReadOnlyAndRequiresExplicitExistingDnsIds()
    {
        QueuePreflight(new { id = DnsRecord, name = Host, type = "A" });
        await AssertError(LoadBalancingError.Conflict, () => _client.PreflightAsync(Scope, Request, Ct));
        QueuePreflight(new { id = DnsRecord, name = Host, type = "A" });
        await _client.PreflightAsync(Scope, Request with { KnownDnsRecordIds = [DnsRecord] }, Ct);

        Assert.All(_handler.RecordedRequests, request => Assert.Equal(HttpMethod.Get, request.Method));
        Assert.Contains(_handler.RecordedRequests, r => r.Uri.EndsWith($"/accounts/{Account}/load_balancers/usage"));
        Assert.Contains(_handler.RecordedRequests, r => r.Uri.Contains($"zones/{Zone}/dns_records?name.exact={Host}"));
    }

    [Fact]
    public async Task Preflight_DoesNotProbeWritesOrFallBackToOrderedSteering()
    {
        foreach (var approval in new[]
                 {
                     Approval with { SubscriptionActive = false }, Approval with { BillableConfigurationApproved = false },
                     Approval with { DynamicSteeringAvailable = false }, Approval with { AllMonitorRegionsAvailable = false }
                 })
            await AssertError(LoadBalancingError.CapabilityUnavailable,
                () => _client.PreflightAsync(Scope, Request with { Approval = approval }, Ct));
        await AssertError(LoadBalancingError.PermissionDenied,
            () => _client.PreflightAsync(Scope, Request with { Approval = Approval with { ZoneBalancerWriteGranted = false } }, Ct));
        await AssertError(LoadBalancingError.LimitExceeded,
            () => _client.PreflightAsync(Scope, Request with { LargestDesiredPool = 21 }, Ct));
        await AssertError(LoadBalancingError.Configuration,
            () => _client.PreflightAsync(Scope, Request with { Monitor = new("https://different.example/") }, Ct));
        Assert.Empty(_handler.RecordedRequests);

        QueueZone();
        _handler.QueueJsonResponse($$"""{"success":false,"errors":[{"message":"{{Canary}}"}]}""", HttpStatusCode.Forbidden);
        await AssertError(LoadBalancingError.PermissionDenied, () => _client.PreflightAsync(Scope, Request, Ct));
        Assert.All(_handler.RecordedRequests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Fact]
    public async Task Preflight_UsesLiveUsageAndRejectsNonStrictOriginTls()
    {
        QueueZone();
        QueueResult(new { load_balancers = 20, monitors = 2, pools = 3, origins = 4 });
        await AssertError(LoadBalancingError.LimitExceeded, () => _client.PreflightAsync(Scope, Request, Ct));

        QueueZone();
        QueueResult(new { load_balancers = 19, monitors = 2, pools = 3, origins = 4 });
        QueueList(); QueueList(); QueueList();
        QueueResult(new { id = "ssl", value = "full" });
        await AssertError(LoadBalancingError.CapabilityUnavailable, () => _client.PreflightAsync(Scope, Request, Ct));
    }

    [Fact]
    public async Task Scope_RejectsLegacyCredentialsOtherZonesAndAccountsAndUsesRotatedToken()
    {
        _credentials.Source = ManagedDnsSources.LegacyConfiguration;
        await AssertError(LoadBalancingError.Configuration, () => _client.ResolveScopeAsync(Host, Scope.OwnerId, Ct));
        Assert.Empty(_handler.RecordedRequests);
        _credentials.Source = ManagedDnsSources.Stored;
        QueueZone();
        await AssertError(LoadBalancingError.Conflict, () => _client.ResolveScopeAsync("notexample.test", Scope.OwnerId, Ct));
        QueueZone();
        Assert.Equal(Scope, await _client.ResolveScopeAsync(Host.ToUpperInvariant(), Scope.OwnerId, Ct));

        _credentials.Token = "synthetic-rotated-token";
        QueueZone();
        await AssertError(LoadBalancingError.Conflict, () => _client.GetMonitorAsync(Scope with { AccountId = Monitor }, Monitor, Ct));
        Assert.Contains(_handler.RecordedRequests, r => r.AuthorizationHeader == $"Bearer {Canary}");
        Assert.Equal("Bearer synthetic-rotated-token", _handler.RecordedRequests.Last().AuthorizationHeader);
        var requests = _handler.RecordedRequests.Count;
        _credentials.ZoneId = Pool;
        await AssertError(LoadBalancingError.Conflict, () => _client.GetMonitorAsync(Scope, Monitor, Ct));
        Assert.Equal(requests, _handler.RecordedRequests.Count);
    }

    [Fact]
    public async Task ScopedWrites_StrictHttpsEqualWeightsAndExplicitSteeringThenCleanup()
    {
        await CreateMonitor();
        await CreatePool();
        await CreateBalancer();
        var writes = _handler.RecordedRequests.Where(r => r.Method == HttpMethod.Post).ToArray();
        Assert.Equal(3, writes.Length);
        Assert.EndsWith($"/accounts/{Account}/load_balancers/monitors", writes[0].Uri);
        Assert.Equal("https", _monitor!["type"]!.GetValue<string>());
        Assert.Equal(Host, _monitor["header"]!["Host"]![0]!.GetValue<string>());
        Assert.Equal("/ready", _monitor["path"]!.GetValue<string>());
        Assert.False(_monitor["allow_insecure"]!.GetValue<bool>());
        Assert.EndsWith($"/accounts/{Account}/load_balancers/pools", writes[1].Uri);
        Assert.All(_pool!["origins"]!.AsArray(), origin => Assert.Equal(1, origin!["weight"]!.GetValue<int>()));
        Assert.Equal("ALL_REGIONS", _pool["check_regions"]![0]!.GetValue<string>());
        Assert.EndsWith($"/zones/{Zone}/load_balancers", writes[2].Uri);
        Assert.True(_balancer!["proxied"]!.GetValue<bool>());
        Assert.Equal("dynamic_latency", _balancer["steering_policy"]!.GetValue<string>());
        Assert.Equal(Pool, _balancer["fallback_pool"]!.GetValue<string>());

        QueueZone(); QueueResult(_balancer); QueueStrict(); QueueResult(_pool); QueueResult(_monitor);
        QueueEcho(Balancer, value => _balancer = value);
        await _client.UpdateBalancerAsync(Scope, Balancer, new(LoadBalancingSteeringPolicy.OrderedFailover, [Pool], Pool), Ct);
        Assert.Equal("off", _balancer!["steering_policy"]!.GetValue<string>());

        QueueZone(); QueueResult(_balancer); QueueResult(new { id = Balancer });
        await _client.DeleteBalancerAsync(Scope, Balancer, Ct);
        QueueZone(); QueueResult(_pool); QueueResult(Array.Empty<object>()); QueueResult(new { id = Pool });
        await _client.DeletePoolAsync(Scope, Pool, Ct);
        QueueZone(); QueueResult(_monitor); QueueResult(null); QueueResult(new { id = Monitor });
        await _client.DeleteMonitorAsync(Scope, Monitor, Ct);
        Assert.Equal(3, _handler.RecordedRequests.Count(r => r.Method == HttpMethod.Delete));
    }

    [Fact]
    public async Task Ownership_RejectsForeignResourcesDnsAndReferences()
    {
        await CreateMonitor();
        await CreatePool();
        var start = _handler.RecordedRequests.Count;
        QueueZone(); QueueResult(new { id = Pool, description = "unrelated", name = "other-project" });
        await AssertError(LoadBalancingError.Conflict, () => _client.DeletePoolAsync(Scope, Pool, Ct));
        QueueZone(); QueueResult(_pool);
        QueueResult(new[] { new { resource_id = Balancer, resource_type = "load_balancer", reference_type = "referrer" } });
        await AssertError(LoadBalancingError.Conflict, () => _client.DeletePoolAsync(Scope, Pool, Ct));
        QueueZone(); QueueResult(_monitor);
        await AssertError(LoadBalancingError.Conflict, () => _client.DeleteMonitorAsync(Scope with { Hostname = "other.example.test" }, Monitor, Ct));
        QueueZone(); QueueList(new { id = Balancer, name = Host, description = "unrelated" });
        await AssertError(LoadBalancingError.Conflict,
            () => _client.CreateBalancerAsync(Scope, new(LoadBalancingSteeringPolicy.Dynamic, [Pool], Pool), Ct));
        Assert.All(_handler.RecordedRequests.Skip(start), request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, LoadBalancingError.AmbiguousWrite)]
    [InlineData(HttpStatusCode.OK, LoadBalancingError.AmbiguousWrite)]
    [InlineData(HttpStatusCode.TooManyRequests, LoadBalancingError.RateLimited)]
    public async Task UnconfirmedWrite_IsRedactedAndNotRetried(HttpStatusCode status, LoadBalancingError error)
    {
        QueueZone(); QueueList();
        _handler.QueueResponse(_ =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent($$"""{"success":true,"result":"{{Canary}}"}""") };
            response.Headers.Add("Retry-After", "90");
            return response;
        });

        var failure = await AssertError(error, () => _client.CreateMonitorAsync(Scope, MonitorSpec, Ct));
        if (status == HttpStatusCode.TooManyRequests)
            Assert.Equal(TimeSpan.FromSeconds(90), failure.RetryAfter);
        Assert.Single(_handler.RecordedRequests.Where(r => r.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task Recovery_UsesOwnershipAndDoesNotReplayADuplicateMonitorCreate()
    {
        await CreateMonitor();
        await CreatePool();
        await CreateBalancer();
        QueueZone(); QueueList(_monitor!); QueueList(_pool!); QueueList(_balancer!);
        var resources = await _client.FindOwnedResourcesAsync(Scope, Ct);
        Assert.Equal(Monitor, Assert.Single(resources.MonitorIds));
        Assert.Equal(Pool, resources.PoolIdsByPlacement["eu"]);
        Assert.Equal(Balancer, resources.BalancerId);

        QueueZone(); QueueList(_monitor!);
        await AssertError(LoadBalancingError.Conflict, () => _client.CreateMonitorAsync(Scope, MonitorSpec, Ct));
        Assert.Single(_handler.RecordedRequests.Where(x => x.Method == HttpMethod.Post && x.Uri.EndsWith("/monitors")));
    }

    [Fact]
    public async Task GetBalancer_AcceptsCloudflareDefaultNetwork()
    {
        await CreateMonitor();
        await CreatePool();
        await CreateBalancer();
        _balancer!["networks"] = new JsonArray("cloudflare");

        QueueZone();
        QueueResult(_balancer);
        Assert.Equal(Balancer, (await _client.GetBalancerAsync(Scope, Balancer, Ct)).Id);
    }

    [Fact]
    public async Task GetBalancer_RejectsNetworkSpecificSteering()
    {
        await CreateMonitor();
        await CreatePool();
        await CreateBalancer();
        _balancer!["networks"] = new JsonArray("private-network");

        QueueZone();
        QueueResult(_balancer);
        await AssertError(LoadBalancingError.InvalidResponse,
            () => _client.GetBalancerAsync(Scope, Balancer, Ct));
    }

    [Fact]
    public async Task TransportFailureAfterPost_IsAmbiguousAndDoesNotExposeUnderlyingException()
    {
        QueueZone(); QueueList();
        _handler.QueueResponse(_ => throw new HttpRequestException(Canary));
        await AssertError(LoadBalancingError.AmbiguousWrite, () => _client.CreateMonitorAsync(Scope, MonitorSpec, Ct));
        Assert.Single(_handler.RecordedRequests.Where(r => r.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task CreateBalancer_RejectsProviderSteeringDowngradeAsAmbiguous()
    {
        await CreateMonitor(); await CreatePool();
        QueueZone(); QueueList(); QueueStrict(); QueueList(); QueueResult(_pool); QueueResult(_monitor);
        _handler.QueueResponse(_ =>
        {
            var returned = JsonNode.Parse(_handler.RecordedRequests.Last().Body!)!.AsObject();
            returned["id"] = Balancer;
            returned["steering_policy"] = "off";
            return HttpResult(returned);
        });
        await AssertError(LoadBalancingError.AmbiguousWrite,
            () => _client.CreateBalancerAsync(Scope, new(LoadBalancingSteeringPolicy.Dynamic, [Pool], Pool), Ct));
        Assert.Single(_handler.RecordedRequests.Where(r => r.Method == HttpMethod.Post && r.Uri.EndsWith("/load_balancers")));
    }

    [Fact]
    public async Task EndpointWithdrawal_RequiresReadbackAndDoesNotCountUnknownHealthAsFailure()
    {
        await CreateMonitor();
        await CreatePool();
        QueueZone(); QueueResult(_pool); QueueResult(_monitor);
        QueueResult(Array.Empty<object>());
        QueueEcho(Pool, value => _pool = value);
        _handler.QueueResponse(_ => HttpResult(_pool));
        await _client.SetEndpointEnabledAsync(Scope, Pool, "vps1", false, Ct);
        Assert.False(_pool!["origins"]![0]!["enabled"]!.GetValue<bool>());
        Assert.True(_pool["origins"]![1]!["enabled"]!.GetValue<bool>());
        Assert.Equal(HttpMethod.Get, _handler.RecordedRequests.Last().Method);

        QueueZone(); QueueResult(_pool);
        _handler.QueueJsonResponse($$$$$"""
            {"success":true,"result":{"pool_id":"{{{{{Pool}}}}}","pop_health":{
            "POP A":{"healthy":true,"origins":[{"192.0.2.2":{"healthy":true}}]},
            "POP B":{"healthy":false,"origins":[{"192.0.2.2":{"healthy":false}}]}}}}
            """);
        var health = await _client.GetPoolHealthAsync(Scope, Pool, Ct);
        Assert.Equal(LoadBalancingHealth.Unknown, health.Health);
        Assert.Equal(LoadBalancingHealth.Disabled, health.Endpoints["vps1"]);
        Assert.Equal(LoadBalancingHealth.Unknown, health.Endpoints["vps2"]);
    }

    [Fact]
    public async Task EndpointWithdrawal_DoesNotConfirmStaleProviderReadback()
    {
        await CreateMonitor(); await CreatePool();
        var before = _pool!.DeepClone();
        QueueZone(); QueueResult(_pool); QueueResult(_monitor); QueueResult(Array.Empty<object>());
        QueueEcho(Pool, value => _pool = value);
        QueueResult(before);
        await AssertError(LoadBalancingError.AmbiguousWrite, () => _client.SetEndpointEnabledAsync(Scope, Pool, "vps1", false, Ct));
        Assert.Single(_handler.RecordedRequests.Where(r => r.Method == HttpMethod.Patch));
    }

    private async Task CreateMonitor()
    {
        QueueZone();
        QueueList();
        QueueEcho(Monitor, value => _monitor = value);
        Assert.Equal(Monitor, (await _client.CreateMonitorAsync(Scope, MonitorSpec, Ct)).Id);
    }

    private async Task CreatePool()
    {
        QueueZone(); QueueList(); QueueResult(_monitor);
        QueueEcho(Pool, value => _pool = value);
        var spec = new LoadBalancingPoolSpec("eu", Monitor, [new("vps1", "192.0.2.1"), new("vps2", "192.0.2.2")],
            CheckRegions: ["ALL_REGIONS"]);
        Assert.Equal(Pool, (await _client.CreatePoolAsync(Scope, spec, Ct)).Id);
    }

    private async Task CreateBalancer()
    {
        QueueZone(); QueueList(); QueueStrict(); QueueList(); QueueResult(_pool); QueueResult(_monitor);
        QueueEcho(Balancer, value => _balancer = value);
        Assert.Equal(Balancer, (await _client.CreateBalancerAsync(Scope, new(LoadBalancingSteeringPolicy.Dynamic, [Pool], Pool), Ct)).Id);
    }

    private void QueueZone() => QueueResult(new { id = Zone, name = "example.test", status = "active", account = new { id = Account } });
    private void QueueStrict() => QueueResult(new { id = "ssl", value = "strict" });
    private void QueuePreflight(params object[] dns)
    {
        QueueZone();
        QueueResult(new { load_balancers = 1, monitors = 2, pools = 3, origins = 4 });
        QueueList(); QueueList(); QueueList(); QueueStrict(); QueueList(dns);
    }

    private void QueueList(params object[] result) => _handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { success = true, result, result_info = new { page = 1, per_page = 100, count = result.Length, total_count = result.Length } })
    });
    private void QueueResult(object? result) => _handler.QueueResponse(HttpResult(result));
    private static HttpResponseMessage HttpResult(object? result) => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, result }) };
    private void QueueEcho(string id, Action<JsonObject> store) => _handler.QueueResponse(_ =>
    {
        var body = JsonNode.Parse(_handler.RecordedRequests.Last().Body!)!.AsObject();
        body["id"] = id;
        store(body);
        return HttpResult(body);
    });

    private static async Task<LoadBalancingException> AssertError(LoadBalancingError error, Func<Task> action)
    {
        var failure = await Assert.ThrowsAsync<LoadBalancingException>(action);
        Assert.Equal(error, failure.Error);
        Assert.DoesNotContain(Canary, failure.ToString());
        Assert.Null(failure.InnerException);
        return failure;
    }

    public void Dispose() => _http.Dispose();

    private sealed class Credentials : IManagedDnsCredentialProvider
    {
        public string Token { get; set; } = Canary;
        public string Source { get; set; } = ManagedDnsSources.Stored;
        public string ZoneId { get; set; } = Zone;
        public Task<ManagedDnsCredentialResolution?> ResolveAsync(CancellationToken ct) => Task.FromResult<ManagedDnsCredentialResolution?>(new(ZoneId, Token, Source));
        public Task<string> GetSourceAsync(CancellationToken ct) => Task.FromResult(Source);
    }
}
