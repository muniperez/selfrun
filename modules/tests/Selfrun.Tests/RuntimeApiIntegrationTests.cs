using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers.Dns;
using Selfrun.Api.Services;
using Selfrun.Common.Services;

namespace Selfrun.Tests;

[Collection("Runtime ingestion diagnostics")]
public sealed class RuntimeApiIntegrationTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private RuntimeApiFactory? _factory;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _factory = new RuntimeApiFactory(_connection);
        _factory.CreateClient().Dispose();

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        await db.Database.EnsureCreatedAsync();
    }

    [Fact]
    public async Task TokenUsageIsCoalescedWhileHeartbeatLivenessKeepsAdvancing()
    {
        var clock = _factory!.Clock;
        var now = clock.GetUtcNow();
        var seed = await SeedAsync("org_usage", "app_usage", now);
        using var api = _factory.CreateClient();
        using var runtime = _factory.CreateClient();
        api.DefaultRequestHeaders.Authorization = new("Bearer", seed.ApiKeyToken);
        runtime.DefaultRequestHeaders.Authorization = new("Bearer", seed.RuntimeToken);

        async Task ContactAt(int elapsedSeconds)
        {
            clock.UtcNow = now.AddSeconds(elapsedSeconds);
            using var apiResponse = await api.GetAsync($"/api/runtime/logs?appId={seed.AppId}");
            using var heartbeat = await runtime.PostAsJsonAsync("/api/runtime/heartbeat", new RuntimeHeartbeatRequest("test", null));
            Assert.Equal(HttpStatusCode.OK, apiResponse.StatusCode);
            Assert.Equal(HttpStatusCode.OK, heartbeat.StatusCode);
        }

        async Task AssertTimestamps(int apiSeconds, int runtimeSeconds, int heartbeatSeconds)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var key = await db.ApiKeys.SingleAsync();
            var token = await db.RuntimeTokens.Include(t => t.RuntimeServer).SingleAsync();
            Assert.Equal(now.AddSeconds(apiSeconds), key.LastUsedAt);
            Assert.Equal(key.LastUsedAt, key.UpdatedAt);
            Assert.Equal(now.AddSeconds(runtimeSeconds), token.LastUsedAt);
            Assert.Equal(token.LastUsedAt, token.UpdatedAt);
            Assert.Equal(now.AddSeconds(heartbeatSeconds), token.RuntimeServer.LastSeenAt);
        }

        await ContactAt(0);
        await AssertTimestamps(0, 0, 0);
        await ContactAt(9);
        await AssertTimestamps(0, 0, 9);
        await ContactAt(10);
        await AssertTimestamps(0, 10, 10);
        await ContactAt(59);
        await AssertTimestamps(0, 59, 59);
        await ContactAt(60);
        await AssertTimestamps(60, 59, 60);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            (await db.ApiKeys.SingleAsync()).RevokedAt = clock.GetUtcNow();
            (await db.RuntimeTokens.SingleAsync()).RevokedAt = clock.GetUtcNow();
            await db.SaveChangesAsync();
        }

        using var apiDenied = await api.GetAsync($"/api/runtime/logs?appId={seed.AppId}");
        using var runtimeDenied = await runtime.PostAsJsonAsync("/api/runtime/heartbeat", new RuntimeHeartbeatRequest("test", null));
        Assert.Equal(HttpStatusCode.Unauthorized, apiDenied.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, runtimeDenied.StatusCode);
    }

    [Fact]
    public async Task RuntimeToken_CanIngestAndAppApiCanReadRedactedLogs()
    {
        var now = new DateTimeOffset(2026, 5, 4, 10, 0, 0, TimeSpan.Zero);
        var seed = await SeedAsync("org_runtime_a", "app_runtime_a", now);
        using var client = _factory!.CreateClient();

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.RuntimeToken);
        var ingest = await client.PostAsJsonAsync("/api/runtime/ingest/logs", new
        {
            records = new[]
            {
                new
                {
                    source = "service:api",
                    service = (string?)"api",
                    stream = "stderr",
                    observedAt = now,
                    cursor = "service:api:000000000001",
                    message = "failed password=hunter2"
                },
                new
                {
                    source = "caddy",
                    service = (string?)null,
                    stream = "stdout",
                    observedAt = now.AddSeconds(1),
                    cursor = "caddy:000000000001",
                    message = "reverse_proxy 502"
                }
            }
        });

        Assert.Equal(HttpStatusCode.OK, ingest.StatusCode);
        using var ingestDocument = JsonDocument.Parse(await ingest.Content.ReadAsStringAsync());
        Assert.Equal(2, ingestDocument.RootElement.GetProperty("accepted").GetInt32());

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var logs = await client.GetFromJsonAsync<RuntimeLogDto[]>($"/api/runtime/logs?appId={seed.AppId}&tail=10");

        Assert.NotNull(logs);
        Assert.Equal(2, logs!.Length);
        Assert.Contains(logs, log => log.Source == "service:api" && log.Content.Contains("[REDACTED]", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, log => log.Content.Contains("hunter2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RuntimeStatusIngestionStoresAllowlistedFreshRequestsAndRespectsActivityPolicy()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_runtime_http", "app_runtime_http", now);
        var previousActivity = now.AddHours(-3);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
            {
                EnvironmentId = seed.AppId,
                SleepAfterMinutes = 120,
                HttpTrafficIsActivity = false,
                PowerState = EnvironmentPowerStates.Awake,
                StateChangedAt = now,
                LastActivityAt = previousActivity,
                LastActivityKind = "deployment"
            });
            db.Domains.Add(new Domain
            {
                Id = "dom_runtime_http",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                ServiceName = "api",
                Hostname = "http-activity.example.com",
                Kind = DomainBindingService.KindSelfrunSubdomain,
                PathPrefix = "/",
                DnsStatus = DomainBindingService.DnsVerified,
                ApplyStatus = DomainBindingService.ApplyPending,
                SslStatus = DomainBindingService.SslPending,
                Status = DomainBindingService.StatusActive,
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.RuntimeToken);
        var firstRequestAt = now.AddSeconds(-10);
        var disabledPolicyResponse = await client.PostAsJsonAsync("/api/runtime/ingest/status",
            new RuntimeStatusIngestRequest("agent", now, "selfrun-app-runtime-http", [], new(true),
            [
                new("http-activity.example.com", firstRequestAt),
                new("unknown.example.com", now.AddSeconds(-2)),
                new("http-activity.example.com", now.AddMinutes(-2))
            ]));
        Assert.Equal(HttpStatusCode.OK, disabledPolicyResponse.StatusCode);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var settings = await db.EnvironmentSleepSettings.SingleAsync(row => row.EnvironmentId == seed.AppId);
            Assert.Equal(firstRequestAt, settings.LastHttpRequestAt);
            Assert.Equal(previousActivity, settings.LastActivityAt);
            Assert.Equal("deployment", settings.LastActivityKind);
        }

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var settings = await db.EnvironmentSleepSettings.SingleAsync(row => row.EnvironmentId == seed.AppId);
            settings.HttpTrafficIsActivity = true;
            await db.SaveChangesAsync();
        }

        var staleResponse = await client.PostAsJsonAsync("/api/runtime/ingest/status",
            new RuntimeStatusIngestRequest("agent", now, "selfrun-app-runtime-http", [], new(true),
                [new("http-activity.example.com", now.AddMinutes(-2))]));
        Assert.Equal(HttpStatusCode.OK, staleResponse.StatusCode);
        var missingResponse = await client.PostAsJsonAsync("/api/runtime/ingest/status",
            new RuntimeStatusIngestRequest("agent", now, "selfrun-app-runtime-http", [], new(true), []));
        Assert.Equal(HttpStatusCode.OK, missingResponse.StatusCode);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var settings = await db.EnvironmentSleepSettings.SingleAsync(row => row.EnvironmentId == seed.AppId);
            Assert.Equal(firstRequestAt, settings.LastHttpRequestAt);
            Assert.Equal(previousActivity, settings.LastActivityAt);
            Assert.Equal("deployment", settings.LastActivityKind);
        }

        var enabledRequestAt = now.AddSeconds(-5);
        var enabledPolicyResponse = await client.PostAsJsonAsync("/api/runtime/ingest/status",
            new RuntimeStatusIngestRequest("agent", now, "selfrun-app-runtime-http", [], new(true),
                [new("http-activity.example.com", enabledRequestAt)]));
        Assert.Equal(HttpStatusCode.OK, enabledPolicyResponse.StatusCode);

        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var verifiedSettings = await verifyDb.EnvironmentSleepSettings.SingleAsync(row => row.EnvironmentId == seed.AppId);
        Assert.Equal(enabledRequestAt, verifiedSettings.LastHttpRequestAt);
        Assert.Equal(enabledRequestAt, verifiedSettings.LastActivityAt);
        Assert.Equal("http_request", verifiedSettings.LastActivityKind);
    }

    [Fact]
    public async Task RuntimeLogIngestion_DeduplicatesWithoutChangingPruneOrder()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_runtime_replay", "app_runtime_replay", now);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.RuntimeToken);
        var expired = new RuntimeLogIngestRecord("caddy", null, "stdout", now.AddDays(-3), "old", "expired");
        var fresh = expired with { ObservedAt = now, Cursor = "new", Message = "first", Stream = "STDERR" };
        var later = fresh with { ObservedAt = now.AddTicks(1), Message = "distinct timestamp" };

        var first = await Ingest(expired, fresh, later, fresh with { Message = "duplicate" });
        Assert.Equal(3, first.Accepted);
        Assert.Equal(0, first.Rejected);
        Assert.Equal("new", first.LastAcceptedCursorBySource["caddy"]);
        var retry = await Ingest(later, fresh, expired);
        Assert.Equal(0, retry.Accepted);
        Assert.Equal("old", retry.LastAcceptedCursorBySource["caddy"]);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var logs = await db.RuntimeLogRecords.AsNoTracking().ToListAsync();
        Assert.Equal(2, logs.Count);
        Assert.All(logs, log => Assert.Equal("stderr", log.Stream));
        Assert.Contains(logs, log => log.Content == fresh.Message);
        Assert.Contains(logs, log => log.Content == later.Message);

        async Task<RuntimeLogIngestResponse> Ingest(params RuntimeLogIngestRecord[] records)
        {
            using var response = await client.PostAsJsonAsync("/api/runtime/ingest/logs", new RuntimeLogIngestRequest(records));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<RuntimeLogIngestResponse>())!;
        }
    }

    [Fact]
    public async Task RuntimeLogIngestion_RecordsOneBoundedMeasurementPerBatch()
    {
        var now = new DateTimeOffset(2026, 5, 4, 10, 0, 0, TimeSpan.Zero);
        var seed = await SeedAsync("org_runtime_metrics", "app_runtime_metrics", now);
        var points = new ConcurrentBag<MetricPoint>();
        var activities = new ConcurrentBag<Activity>();
        using var listener = CreateListener(points, "Selfrun.RuntimeIngestion");
        using var activityListener = CreateActivityListener(activities, "Selfrun.RuntimeIngestion");
        using var client = _factory!.CreateClient();

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.RuntimeToken);
        var accepted = await client.PostAsJsonAsync("/api/runtime/ingest/logs", new
        {
            records = new[]
            {
                new
                {
                    source = "service:api",
                    service = "api",
                    stream = "stdout",
                    observedAt = now,
                    cursor = "service:api:000000000001",
                    message = "synthetic runtime event"
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

        client.DefaultRequestHeaders.Authorization = null;
        var rejected = await client.PostAsJsonAsync("/api/runtime/ingest/logs", new { records = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);

        var calls = points.Where(point => point.Name == "selfrun.runtime.ingestion.calls" && point.Operation == "ingest.logs").ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Contains(calls, point => point.Outcome == "success");
        Assert.Contains(calls, point => point.Outcome == "failure");
        Assert.Equal(2, points.Count(point => point.Name == "selfrun.runtime.ingestion.duration" && point.Operation == "ingest.logs"));
        Assert.Single(points, point => point.Name == "selfrun.runtime.ingestion.logs.prune.duration");
        Assert.Equal(2, points.Count(point => point.Name == "selfrun.runtime.ingestion.bytes" && point.Operation == "ingest.logs"));
        Assert.Contains(points, point => point.Name == "selfrun.runtime.ingestion.bytes" && point.Operation == "ingest.logs" && (long)point.Value > 0);
        Assert.Equal(2, points.Count(point => point.Name == "selfrun.runtime.ingestion.records" && point.Operation == "ingest.logs"));
        Assert.Contains(points, point => point.Name == "selfrun.runtime.ingestion.records" && point.Operation == "ingest.logs" && (long)point.Value == 1);
        Assert.Contains(points, point => point.Name == "selfrun.runtime.ingestion.records" && point.Operation == "ingest.logs" && (long)point.Value == 0);
        Assert.Contains(activities, activity => activity.OperationName == "ingest.logs" && activity.GetTagItem("outcome")?.ToString() == "success");
        Assert.Contains(activities, activity => activity.OperationName == "ingest.logs" && activity.GetTagItem("outcome")?.ToString() == "failure");
        Assert.All(points.Where(point => point.Operation is not null), point =>
            Assert.Contains(point.Operation, new[] { "ingest.logs", "ingest.status", "routing.results" }));
    }

    [Fact]
    public async Task RuntimeToken_CannotSpoofAnotherAppThroughPayload()
    {
        var now = new DateTimeOffset(2026, 5, 4, 10, 0, 0, TimeSpan.Zero);
        var seedA = await SeedAsync("org_runtime_scope_a", "app_runtime_scope_a", now);
        var seedB = await SeedAsync("org_runtime_scope_b", "app_runtime_scope_b", now);
        using var client = _factory!.CreateClient();

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seedA.RuntimeToken);
        var ingest = await client.PostAsJsonAsync("/api/runtime/ingest/logs", new
        {
            organizationId = seedB.OrganizationId,
            appId = seedB.AppId,
            records = new[]
            {
                new
                {
                    source = "service:api",
                    service = "api",
                    stream = "stdout",
                    observedAt = now,
                    cursor = "service:api:000000000002",
                    message = "hello from scoped token"
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, ingest.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seedB.ApiKeyToken);
        var logsForB = await client.GetFromJsonAsync<RuntimeLogDto[]>($"/api/runtime/logs?appId={seedB.AppId}&tail=10");
        Assert.Empty(logsForB!);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seedA.ApiKeyToken);
        var logsForA = await client.GetFromJsonAsync<RuntimeLogDto[]>($"/api/runtime/logs?appId={seedA.AppId}&tail=10");
        Assert.Single(logsForA!);
    }

    [Fact]
    public async Task RevokedRuntimeToken_IsRejected()
    {
        var now = new DateTimeOffset(2026, 5, 4, 10, 0, 0, TimeSpan.Zero);
        var seed = await SeedAsync("org_runtime_revoked", "app_runtime_revoked", now, revoked: true);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.RuntimeToken);

        var response = await client.PostAsJsonAsync("/api/runtime/heartbeat", new { agentVersion = "0.1.0", observedAt = now });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task RuntimeRouting_ReturnsOnlyTokenScopedAppRoutesAndAcceptsApplyResults()
    {
        var now = new DateTimeOffset(2026, 5, 17, 10, 0, 0, TimeSpan.Zero);
        var seedA = await SeedAsync("org_runtime_route_a", "app_runtime_route_a", now);
        var seedB = await SeedAsync("org_runtime_route_b", "app_runtime_route_b", now);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.Domains.Add(new Domain
            {
                Id = "dom_route_a",
                OrganizationId = seedA.OrganizationId,
                AppId = seedA.AppId,
                ServiceName = "api",
                Hostname = "org-a-app-a-api.app.muni.dev",
                Kind = DomainBindingService.KindSelfrunSubdomain,
                PathPrefix = "/",
                DnsStatus = DomainBindingService.DnsVerified,
                ApplyStatus = DomainBindingService.ApplyPending,
                SslStatus = DomainBindingService.SslPending,
                Status = DomainBindingService.StatusPendingApply,
                CreatedAt = now,
                UpdatedAt = now
            });
            db.Domains.Add(new Domain
            {
                Id = "dom_route_b",
                OrganizationId = seedB.OrganizationId,
                AppId = seedB.AppId,
                ServiceName = "api",
                Hostname = "org-b-app-b-api.app.muni.dev",
                Kind = DomainBindingService.KindSelfrunSubdomain,
                PathPrefix = "/",
                DnsStatus = DomainBindingService.DnsVerified,
                ApplyStatus = DomainBindingService.ApplyPending,
                SslStatus = DomainBindingService.SslPending,
                Status = DomainBindingService.StatusPendingApply,
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seedA.RuntimeToken);
        var routing = await client.GetFromJsonAsync<RuntimeRoutingDto>("/api/runtime/routing");

        Assert.NotNull(routing);
        var route = Assert.Single(routing!.Routes);
        Assert.Equal("dom_route_a", route.BindingId);
        Assert.Equal("api", route.ServiceName);
        Assert.Equal(8080, route.ServicePort);

        var apply = await client.PostAsJsonAsync("/api/runtime/routing/apply-results", new
        {
            version = routing.Version,
            results = new[]
            {
                new
                {
                    bindingId = "dom_route_a",
                    applyStatus = "applied",
                    sslStatus = "ready",
                    failureCode = (string?)null,
                    failureMessage = (string?)null,
                    observedAt = now.AddSeconds(5)
                },
                new
                {
                    bindingId = "dom_route_b",
                    applyStatus = "applied",
                    sslStatus = "ready",
                    failureCode = (string?)null,
                    failureMessage = (string?)null,
                    observedAt = now.AddSeconds(5)
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, apply.StatusCode);

        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var bindingA = await verifyDb.Domains.SingleAsync(x => x.Id == "dom_route_a");
        var bindingB = await verifyDb.Domains.SingleAsync(x => x.Id == "dom_route_b");
        Assert.Equal(DomainBindingService.StatusActive, bindingA.Status);
        Assert.Equal(DomainBindingService.StatusPendingApply, bindingB.Status);

        bindingA.Status = DomainBindingService.StatusDisabled;
        bindingA.UpdatedAt = DateTimeOffset.UtcNow;
        await verifyDb.SaveChangesAsync();
        var staleApply = await client.PostAsJsonAsync("/api/runtime/routing/apply-results", new
        {
            version = routing.Version,
            results = new[] { new { bindingId = bindingA.Id, applyStatus = "applied", sslStatus = "ready", observedAt = now.AddMinutes(1) } }
        });
        Assert.Equal(HttpStatusCode.OK, staleApply.StatusCode);
        await verifyDb.Entry(bindingA).ReloadAsync();
        Assert.Equal(DomainBindingService.StatusDisabled, bindingA.Status);
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task RuntimeRoutingDoesNotActivateBindingBeforeDnsVerification()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_runtime_dns", "app_runtime_dns", now);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.Domains.Add(new Domain
            {
                Id = "dom_runtime_dns", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                ServiceName = "api", Hostname = "runtime-dns.app.muni.dev", Kind = DomainBindingService.KindSelfrunSubdomain,
                PathPrefix = "/", DnsStatus = DomainBindingService.DnsPending, ApplyStatus = DomainBindingService.ApplyPending,
                SslStatus = DomainBindingService.SslPending, Status = DomainBindingService.StatusPendingApply,
                CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.RuntimeToken);
        var routing = await client.GetFromJsonAsync<RuntimeRoutingDto>("/api/runtime/routing");
        var response = await client.PostAsJsonAsync("/api/runtime/routing/apply-results", new
        {
            version = routing!.Version,
            results = new[] { new { bindingId = "dom_runtime_dns", applyStatus = "applied", sslStatus = "ready", observedAt = now } }
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var resultScope = _factory.Services.CreateAsyncScope();
        var resultDb = resultScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.Equal(DomainBindingService.StatusPendingApply, (await resultDb.Domains.FindAsync("dom_runtime_dns"))!.Status);
    }

    [Fact]
    public async Task RuntimeRoutingCannotReplaceRegionalIngressEvenWithoutAPublishedRoute()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_runtime_regional", "app_runtime_regional", now);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.EnvironmentPlacementConfigurations.Add(new EnvironmentPlacementConfiguration
            {
                AppId = seed.AppId, OrganizationId = seed.OrganizationId, Revision = 1
            });
            db.EnvironmentPlacements.Add(new EnvironmentPlacement
            {
                Id = "placement_regional", AppId = seed.AppId, OrganizationId = seed.OrganizationId,
                Name = "Europe", NormalizedName = "EUROPE", Active = true, DesiredCount = 1,
                PlanId = "plan_regional", PlanRevision = 1, ProviderAccountId = "account_regional",
                ProviderType = "hetzner", Region = "fsn1", Sku = "ccx13", BuildPlatform = "linux/amd64"
            });
            db.EnvironmentTargets.Add(new EnvironmentTarget
            {
                Id = "target_regional", AppId = seed.AppId, OrganizationId = seed.OrganizationId,
                PlacementId = "placement_regional", Ordinal = 1, Desired = true, UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.RuntimeToken);
        var routing = await client.GetAsync("/api/runtime/routing");
        Assert.Equal(HttpStatusCode.Conflict, routing.StatusCode);
        Assert.Contains("regional_routing_managed", await routing.Content.ReadAsStringAsync());
        var apply = await client.PostAsJsonAsync("/api/runtime/routing/apply-results", new
        {
            version = now.ToString("O"), results = Array.Empty<object>()
        });
        Assert.Equal(HttpStatusCode.Conflict, apply.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/runtime/heartbeat",
            new { agentVersion = "0.2.0", observedAt = now })).StatusCode);
    }

    [Fact]
    public async Task RuntimeRoutingWaitsForDeploymentOwnershipToBeReleased()
    {
        var seed = await SeedAsync("org_runtime_busy", "app_runtime_busy", DateTimeOffset.UtcNow);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var deployment = await db.Deployments.SingleAsync(d => d.AppId == seed.AppId);
            deployment.Status = DeploymentStatus.Deploying;
            deployment.OwnershipToken = "active-owner";
            await db.SaveChangesAsync();
        }
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.RuntimeToken);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync("/api/runtime/routing")).StatusCode);
        var heartbeat = await client.PostAsJsonAsync("/api/runtime/heartbeat", new { agentVersion = "0.2.0", observedAt = DateTimeOffset.UtcNow });
        Assert.Equal(HttpStatusCode.OK, heartbeat.StatusCode);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var deployment = await db.Deployments.SingleAsync(d => d.AppId == seed.AppId);
            deployment.Status = DeploymentStatus.Succeeded;
            deployment.OwnershipToken = null;
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/runtime/routing")).StatusCode);
    }

    [Fact]
    public async Task AppDomainRemovalRequiresWritePermissionAndIsAppScoped()
    {
        var a = await SeedAsync("org_remove_a", "app_remove_a", DateTimeOffset.UtcNow);
        var b = await SeedAsync("org_remove_b", "app_remove_b", DateTimeOffset.UtcNow);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            foreach (var key in await db.ApiKeys.ToListAsync())
            {
                key.ScopesJson = JsonSerializer.Serialize(new[] { ApiKeyScopes.AppsRead, ApiKeyScopes.AppsWrite });
            }
            await db.SaveChangesAsync();
        }
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", a.ApiKeyToken);
        var registered = await client.PostAsJsonAsync($"/api/custom-domains?appId={a.AppId}", new { hostname = "remove.example.com" });
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
        var row = (await registered.Content.ReadFromJsonAsync<Selfrun.Common.Contracts.CustomDomainRegistrationResponse>())!;
        var path = $"/api/custom-domains/{row.Id}?appId={a.AppId}";
        client.DefaultRequestHeaders.Authorization = new("Bearer", b.ApiKeyToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/custom-domains/{row.Id}?appId={b.AppId}")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", a.ApiKeyToken);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(path)).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<Selfrun.Common.Contracts.CustomDomainRegistrationResponse[]>($"/api/custom-domains?appId={a.AppId}"))!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedDnsMustBeRemovedBeforeBindingIsDisabledOrDeletedAndCanBeRetried(bool delete)
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_managed_dns_lifecycle", "app_managed_dns_lifecycle", now);
        const string bindingId = "dom_managed_dns_lifecycle";
        const string hostname = "managed-dns-lifecycle.app.muni.dev";
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var key = await db.ApiKeys.SingleAsync(x => x.OrganizationId == seed.OrganizationId);
            key.ScopesJson = JsonSerializer.Serialize(new[] { ApiKeyScopes.AppsRead, ApiKeyScopes.AppsWrite });
            db.Domains.Add(new Domain
            {
                Id = bindingId,
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                ServiceName = "api",
                Hostname = hostname,
                Kind = DomainBindingService.KindSelfrunSubdomain,
                PathPrefix = "/",
                DnsStatus = DomainBindingService.DnsVerified,
                ApplyStatus = DomainBindingService.ApplyApplied,
                SslStatus = DomainBindingService.SslReady,
                Status = DomainBindingService.StatusActive,
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        _factory.ManagedDns.Records.Add(hostname);
        _factory.ManagedDns.FailDeletes = true;
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", seed.ApiKeyToken);
        var path = $"/api/domains/{bindingId}?appId={seed.AppId}";

        using var failed = delete
            ? await client.DeleteAsync(path)
            : await client.PatchAsJsonAsync(path, new { disabled = true });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Contains(hostname, _factory.ManagedDns.Records);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            Assert.Equal(DomainBindingService.StatusActive, (await db.Domains.SingleAsync(x => x.Id == bindingId)).Status);
        }

        _factory.ManagedDns.FailDeletes = false;
        using var retried = delete
            ? await client.DeleteAsync(path)
            : await client.PatchAsJsonAsync(path, new { disabled = true });
        Assert.Equal(delete ? HttpStatusCode.NoContent : HttpStatusCode.OK, retried.StatusCode);
        Assert.DoesNotContain(hostname, _factory.ManagedDns.Records);
        Assert.Equal(2, _factory.ManagedDns.DeleteAttempts);
        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        if (delete)
        {
            Assert.False(await verifyDb.Domains.AnyAsync(x => x.Id == bindingId));
        }
        else
        {
            var disabled = await verifyDb.Domains.SingleAsync(x => x.Id == bindingId);
            Assert.Equal(DomainBindingService.StatusDisabled, disabled.Status);
            Assert.Equal(DomainBindingService.DnsPending, disabled.DnsStatus);
            Assert.Null(disabled.TargetIp);

            using var reenabled = await client.PatchAsJsonAsync(path, new { disabled = false });
            Assert.Equal(HttpStatusCode.OK, reenabled.StatusCode);
            await verifyDb.Entry(disabled).ReloadAsync();
            Assert.Equal(DomainBindingService.StatusPendingApply, disabled.Status);
            Assert.Equal(DomainBindingService.DnsPending, disabled.DnsStatus);
            Assert.Null(disabled.TargetIp);
        }
    }

    [Fact]
    public async Task StaleDeleteResumesAfterHostnameReassignmentWithoutDeletingNewOwnersDns()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_managed_dns_reassigned", "app_managed_dns_reassigned", now);
        var newOwner = await SeedAsync("org_managed_dns_new_owner", "app_managed_dns_new_owner", now);
        const string hostname = "reassigned.app.muni.dev";
        await using var staleScope = _factory!.Services.CreateAsyncScope();
        var staleDb = staleScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var stale = new Domain
        {
            Id = "dom_managed_dns_old",
            OrganizationId = seed.OrganizationId,
            AppId = seed.AppId,
            ServiceName = "api",
            Hostname = hostname,
            Kind = DomainBindingService.KindSelfrunSubdomain,
            PathPrefix = "/",
            DnsStatus = DomainBindingService.DnsVerified,
            ApplyStatus = DomainBindingService.ApplyPending,
            SslStatus = DomainBindingService.SslPending,
            Status = DomainBindingService.StatusActive,
            CreatedAt = now,
            UpdatedAt = now
        };
        staleDb.Domains.Add(stale);
        await staleDb.SaveChangesAsync();

        var allowStaleDeleteToResume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = staleScope.ServiceProvider.GetRequiredService<ManagedDomainDnsCleanupService>();
        var preparations = staleScope.ServiceProvider.GetRequiredService<DeploymentPreparationService>();
        var staleDelete = WaitForLockAndDeleteAsync();

        await using (var reassignmentScope = _factory.Services.CreateAsyncScope())
        {
            var db = reassignmentScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var oldBinding = await db.Domains.SingleAsync(x => x.Id == stale.Id);
            db.Domains.Remove(oldBinding);
            await db.SaveChangesAsync();
            db.Domains.Add(new Domain
            {
                Id = "dom_managed_dns_new",
                OrganizationId = newOwner.OrganizationId,
                AppId = newOwner.AppId,
                ServiceName = "api",
                Hostname = hostname,
                Kind = DomainBindingService.KindSelfrunSubdomain,
                PathPrefix = "/",
                DnsStatus = DomainBindingService.DnsVerified,
                ApplyStatus = DomainBindingService.ApplyPending,
                SslStatus = DomainBindingService.SslPending,
                Status = DomainBindingService.StatusActive,
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        _factory.ManagedDns.Records.Add(hostname);
        var attemptsBefore = _factory.ManagedDns.DeleteAttempts;
        allowStaleDeleteToResume.SetResult();
        var removed = await staleDelete;
        Assert.False(removed);
        Assert.Equal(attemptsBefore, _factory.ManagedDns.DeleteAttempts);
        Assert.Contains(hostname, _factory.ManagedDns.Records);

        async Task<bool> WaitForLockAndDeleteAsync()
        {
            await allowStaleDeleteToResume.Task;
            return await preparations.LockedAsync(seed.AppId,
                () => cleanup.RemoveIfOwnedAsync(stale, default), default);
        }
    }

    [Fact]
    public async Task CustomDomainRequiresProofAndIsScopedToAppAndRuntime()
    {
        var now = DateTimeOffset.UtcNow;
        var a = await SeedAsync("org_custom_a", "app_custom_a", now);
        var b = await SeedAsync("org_custom_b", "app_custom_b", now);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var runtime = await db.RuntimeServers.SingleAsync(x => x.AppId == a.AppId);
            db.ServerInstances.Add(new ServerInstance { Id = "custom-server", AppId = a.AppId, OrganizationId = a.OrganizationId,
                Provider = runtime.Provider, ProviderServerId = runtime.ProviderServerId, IpAddress = "192.0.2.10", Region = "test", Status = "ready", BootstrapStatus = "ready" });
            foreach (var key in await db.ApiKeys.Where(x => x.OrganizationId == a.OrganizationId || x.OrganizationId == b.OrganizationId).ToListAsync())
            {
                key.ScopesJson = JsonSerializer.Serialize(new[] { ApiKeyScopes.AppsRead, ApiKeyScopes.AppsWrite });
            }
            await db.SaveChangesAsync();
        }
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", a.ApiKeyToken);
        var rejected = await client.PostAsJsonAsync($"/api/domains?appId={a.AppId}", new { serviceName = "api", hostname = "EXAMPLE.COM" });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var registrationResponse = await client.PostAsJsonAsync($"/api/custom-domains?appId={a.AppId}", new { hostname = "EXAMPLE.COM" });
        Assert.Equal(HttpStatusCode.OK, registrationResponse.StatusCode);
        var registration = (await registrationResponse.Content.ReadFromJsonAsync<Selfrun.Common.Contracts.CustomDomainRegistrationResponse>())!;
        Assert.Equal(a.AppId, registration.AppId);
        const string siblingId = "app_custom_sibling";
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.Apps.Add(new SelfrunApp { Id = siblingId, OrganizationId = a.OrganizationId, Name = "Sibling", Slug = "sibling" });
            await db.SaveChangesAsync();
        }
        var siblingDomains = await client.GetFromJsonAsync<Selfrun.Common.Contracts.CustomDomainRegistrationResponse[]>($"/api/custom-domains?appId={siblingId}");
        Assert.Empty(siblingDomains!);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/custom-domains/{registration.Id}/verify?appId={siblingId}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/custom-domains?appId={siblingId}", new { hostname = "example.com" })).StatusCode);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<SelfrunDbContext>().Domains.ToListAsync());
        }
        client.DefaultRequestHeaders.Authorization = new("Bearer", b.ApiKeyToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync($"/api/custom-domains/{registration.Id}/verify?appId={a.AppId}", null)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", a.ApiKeyToken);
        var notVerified = await client.PostAsync($"/api/custom-domains/{registration.Id}/verify?appId={a.AppId}", null);
        Assert.Equal("pending", (await notVerified.Content.ReadFromJsonAsync<Selfrun.Common.Contracts.CustomDomainRegistrationResponse>())!.Status);
        _factory.Dns.Token = registration.VerificationToken;
        var stillUnverified = await client.PostAsJsonAsync($"/api/domains?appId={a.AppId}", new { serviceName = "api", hostname = "example.com" });
        Assert.Equal(HttpStatusCode.BadRequest, stillUnverified.StatusCode);
        var proof = await client.PostAsync($"/api/custom-domains/{registration.Id}/verify?appId={a.AppId}", null);
        Assert.Equal("verified", (await proof.Content.ReadFromJsonAsync<Selfrun.Common.Contracts.CustomDomainRegistrationResponse>())!.Status);
        var created = await client.PostAsJsonAsync($"/api/domains?appId={a.AppId}", new { serviceName = "api", hostname = "EXAMPLE.COM" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var binding = (await created.Content.ReadFromJsonAsync<Selfrun.Common.Contracts.DomainBindingResponse>())!;
        Assert.Equal("example.com", binding.Hostname);
        Assert.Equal("192.0.2.10", binding.TargetIp);
        Assert.Equal("pending_dns", binding.Status);
        Assert.NotNull(binding.VerificationToken);
        var verifyUrl = $"/api/domains/{binding.Id}/verify?appId={a.AppId}";
        client.DefaultRequestHeaders.Authorization = new("Bearer", b.ApiKeyToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(verifyUrl, null)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", a.RuntimeToken);
        var pending = await client.GetFromJsonAsync<Selfrun.Common.Contracts.RuntimeDesiredRoutingResponse>("/api/runtime/routing");
        Assert.Empty(pending!.Routes);
        client.DefaultRequestHeaders.Authorization = new("Bearer", a.ApiKeyToken);
        _factory.Dns.Token = "wrong";
        var mismatch = await client.PostAsync(verifyUrl, null);
        Assert.Equal("pending", (await mismatch.Content.ReadFromJsonAsync<Selfrun.Common.Contracts.DomainBindingResponse>())!.DnsStatus);
        _factory.Dns.Token = binding.VerificationToken;
        var verified = await client.PostAsync(verifyUrl, null);
        Assert.Equal("verified", (await verified.Content.ReadFromJsonAsync<Selfrun.Common.Contracts.DomainBindingResponse>())!.DnsStatus);
        client.DefaultRequestHeaders.Authorization = new("Bearer", a.RuntimeToken);
        var active = await client.GetFromJsonAsync<Selfrun.Common.Contracts.RuntimeDesiredRoutingResponse>("/api/runtime/routing");
        Assert.Equal("example.com", Assert.Single(active!.Routes).Hostname);
        client.DefaultRequestHeaders.Authorization = new("Bearer", b.RuntimeToken);
        Assert.Empty((await client.GetFromJsonAsync<Selfrun.Common.Contracts.RuntimeDesiredRoutingResponse>("/api/runtime/routing"))!.Routes);
        client.DefaultRequestHeaders.Authorization = new("Bearer", a.ApiKeyToken);
        await client.PatchAsJsonAsync($"/api/domains/{binding.Id}?appId={a.AppId}", new { disabled = true });
        await client.PostAsync(verifyUrl, null);
        client.DefaultRequestHeaders.Authorization = new("Bearer", a.RuntimeToken);
        Assert.Empty((await client.GetFromJsonAsync<Selfrun.Common.Contracts.RuntimeDesiredRoutingResponse>("/api/runtime/routing"))!.Routes);
    }

    [Fact]
    public async Task CatalogRuntimeRegistrationRequiresTheSavedManagedServerIdentity()
    {
        var seed = await SeedAsync("org_runtime_catalog", "app_runtime_catalog", DateTimeOffset.UtcNow);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var account = new ProviderAccount { Id = "runtime-catalog-account", OrganizationId = seed.OrganizationId,
                Name = "Original", ProviderType = Selfrun.Common.Providers.CloudProvider.Hetzner,
                CredentialPath = "synthetic/path", CredentialGeneration = "test" };
            var plan = new ProviderPlan { Id = "runtime-catalog-plan", OrganizationId = seed.OrganizationId,
                ProviderAccountId = account.Id, ProviderAccount = account, Name = "Runtime small", NormalizedName = "RUNTIME SMALL",
                Region = "nbg1", Sku = "cx23" };
            db.ProviderPlans.Add(plan);
            (await db.Apps.SingleAsync(x => x.Id == seed.AppId)).PlanId = plan.Id;
            db.ServerInstances.Add(new ServerInstance { Id = "runtime-saved-server", OrganizationId = seed.OrganizationId,
                AppId = seed.AppId, ProviderAccountId = account.Id, PlanId = plan.Id, Provider = "hetzner",
                ProviderServerId = "owned-resource", Region = "nbg1", Status = "ready", BootstrapStatus = "ready" });
            var key = await db.ApiKeys.SingleAsync(x => x.OrganizationId == seed.OrganizationId);
            key.ScopesJson = JsonSerializer.Serialize(new[] { ApiKeyScopes.DeploymentsRead, ApiKeyScopes.DeploymentsCreate });
            await db.SaveChangesAsync();
        }
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var forged = await client.PostAsJsonAsync($"/api/runtime/servers?appId={seed.AppId}",
            new { provider = "hetzner", providerAccountId = "runtime-catalog-account", providerServerId = "another-account-resource" });
        Assert.Equal(HttpStatusCode.Conflict, forged.StatusCode);
        Assert.Contains("runtime_server_conflict", await forged.Content.ReadAsStringAsync());
        var valid = await client.PostAsJsonAsync($"/api/runtime/servers?appId={seed.AppId}",
            new { provider = "hetzner", providerAccountId = "runtime-catalog-account", providerServerId = "owned-resource" });
        Assert.Equal(HttpStatusCode.Created, valid.StatusCode);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            (await db.Apps.SingleAsync(x => x.Id == seed.AppId)).PlanId = null;
            await db.SaveChangesAsync();
        }
        var legacyAccountInjection = await client.PostAsJsonAsync($"/api/runtime/servers?appId={seed.AppId}",
            new { provider = "hetzner", providerAccountId = "runtime-catalog-account", providerServerId = "owned-resource" });
        Assert.Equal(HttpStatusCode.Conflict, legacyAccountInjection.StatusCode);
        Assert.Contains("runtime_account_conflict", await legacyAccountInjection.Content.ReadAsStringAsync());
    }

    private async Task<SeedResult> SeedAsync(string organizationId, string appId, DateTimeOffset now, bool revoked = false)
    {
        await using var scope = _factory!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var apiKeyTokenService = scope.ServiceProvider.GetRequiredService<IApiKeyTokenService>();
        var runtimeTokenService = scope.ServiceProvider.GetRequiredService<IRuntimeTokenService>();

        var apiKeyToken = apiKeyTokenService.Generate();
        var runtimeToken = runtimeTokenService.Generate();
        var organization = new Organization
        {
            Id = organizationId,
            Name = organizationId,
            Slug = organizationId.Replace('_', '-'),
            CreatedAt = now,
            UpdatedAt = now
        };
        var app = new SelfrunApp
        {
            Id = appId,
            OrganizationId = organization.Id,
            Name = appId,
            Slug = appId.Replace('_', '-'),
            Plan = AppPlan.P0,
            Database = DatabaseMode.Sqlite,
            CreatedAt = now,
            UpdatedAt = now
        };
        var deployment = new Deployment
        {
            Id = $"dep_{Guid.NewGuid():N}",
            OrganizationId = organization.Id,
            AppId = app.Id,
            Database = DatabaseMode.Sqlite,
            Status = DeploymentStatus.Succeeded,
            CreatedAt = now,
            UpdatedAt = now
        };
        deployment.Services.Add(new DeploymentService
        {
            Id = $"svc_{Guid.NewGuid():N}",
            DeploymentId = deployment.Id,
            Name = "api",
            Image = "ghcr.io/example/api:latest",
            Port = 8080,
            Public = true,
            Path = "/",
            HealthPath = "/health"
        });
        var server = new RuntimeServer
        {
            Id = $"rtsrv_{Guid.NewGuid():N}",
            OrganizationId = organization.Id,
            AppId = app.Id,
            Provider = "hetzner",
            ProviderServerId = Guid.NewGuid().ToString("N"),
            CreatedAt = now,
            UpdatedAt = now
        };

        db.Organizations.Add(organization);
        db.Apps.Add(app);
        db.Deployments.Add(deployment);
        db.RuntimeServers.Add(server);
        db.ApiKeys.Add(new ApiKey
        {
            Id = $"key_{Guid.NewGuid():N}",
            OrganizationId = organization.Id,
            Name = "runtime-read",
            KeyPrefix = apiKeyToken.Prefix,
            KeyHash = apiKeyTokenService.Hash(apiKeyToken.Token),
            ScopesJson = JsonSerializer.Serialize(new[] { ApiKeyScopes.DeploymentsRead }),
            CreatedAt = now,
            UpdatedAt = now
        });
        db.RuntimeTokens.Add(new RuntimeToken
        {
            Id = $"rttok_{Guid.NewGuid():N}",
            RuntimeServerId = server.Id,
            TokenPrefix = runtimeToken.Prefix,
            TokenHash = runtimeTokenService.Hash(runtimeToken.Token),
            RevokedAt = revoked ? now : null,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();

        return new SeedResult(organization.Id, app.Id, apiKeyToken.Token, runtimeToken.Token);
    }

    private sealed record SeedResult(string OrganizationId, string AppId, string ApiKeyToken, string RuntimeToken);
    private sealed record RuntimeLogDto(string Source, string Content);
    private sealed record RuntimeRoutingDto(string Version, RuntimeRouteDto[] Routes);
    private sealed record RuntimeRouteDto(string BindingId, string ServiceName, int ServicePort);

    public sealed class TestCustomDns : ICustomDomainDnsResolver
    {
        public string? Token { get; set; }
        public Task<IReadOnlyList<string>> QueryAsync(string hostname, int type, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>(type == 16 ? ["\"" + Token + "\""] : type == 1 ? ["192.0.2.10"] : []);
    }

    private sealed class RuntimeApiFactory(SqliteConnection connection) : WebApplicationFactory<Program>
    {
        public TestCustomDns Dns { get; } = new();
        public TestClock Clock { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:Provider"] = "Sqlite",
                    ["Firebase:ProjectId"] = "selfrun-test",
                    ["Database:RunMigrationsOnStartup"] = "false",
                    ["ConnectionStrings:Selfrun"] = "Data Source=:memory:",
                    ["ManagedDomains:ManageDnsRecords"] = "true",
                    ["ManagedDomains:Suffix"] = "app.muni.dev"
                });
            });

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ICustomDomainDnsResolver>();
                services.AddSingleton<ICustomDomainDnsResolver>(Dns);
                services.RemoveAll<ICloudflareDnsClient>();
                services.AddSingleton<ICloudflareDnsClient>(ManagedDns);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(Clock);
                services.UseSharedSqliteConnection(connection);
            });
        }

        public TestManagedDns ManagedDns { get; } = new();
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset? UtcNow { get; set; }
        public override DateTimeOffset GetUtcNow() => UtcNow ?? DateTimeOffset.UtcNow;
    }

    public sealed class TestManagedDns : ICloudflareDnsClient
    {
        public HashSet<string> Records { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool FailDeletes { get; set; }
        public int DeleteAttempts { get; private set; }

        public Task DeleteDnsRecordsAsync(string hostname, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeleteAttempts++;
            if (FailDeletes)
                throw new InvalidOperationException("Synthetic DNS failure.");
            Records.Remove(hostname);
            return Task.CompletedTask;
        }

        public Task UpsertDnsRecordAsync(string hostname, string ipAddress, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task WaitForPropagationAsync(string hostname, string expectedIp, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private static MeterListener CreateListener(ConcurrentBag<MetricPoint> points, string meterName)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, currentListener) =>
            {
                if (instrument.Meter.Name == meterName)
                {
                    currentListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            points.Add(new MetricPoint(instrument.Name, measurement, GetTag(tags, "operation"), GetTag(tags, "outcome"))));
        listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
            points.Add(new MetricPoint(instrument.Name, measurement, GetTag(tags, "operation"), GetTag(tags, "outcome"))));
        listener.Start();
        return listener;
    }

    private static string? GetTag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
    {
        foreach (var tag in tags)
        {
            if (tag.Key == name)
            {
                return tag.Value?.ToString();
            }
        }

        return null;
    }

    private static ActivityListener CreateActivityListener(ConcurrentBag<Activity> activities, string sourceName)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == sourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => { activities.Add(activity); }
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private sealed record MetricPoint(string Name, object Value, string? Operation, string? Outcome);
}
