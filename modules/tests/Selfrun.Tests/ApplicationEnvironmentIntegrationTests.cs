extern alias WorkerAssembly;

using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;
using Selfrun.Common.Providers.Dns;
using AppDeletionProcessor = WorkerAssembly::Selfrun.Worker.Deletion.AppDeletionProcessor;
using Selfrun.Api.Auth;
using Selfrun.Api.Services;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;

namespace Selfrun.Tests;

public sealed partial class ApplicationEnvironmentIntegrationTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    // A singleton (materialization) interceptor is part of EF's service-provider cache key, so share one
    // instance; tests in this class run sequentially and BeginRead resets its state.
    private static readonly SleepOperationReadProbe _sleepOperationReadProbe = new();
    private readonly ITestOutputHelper _output = output;
    private readonly PowerSummaryCommands _powerSummaryCommands = new();
    private ApiFactory? _factory;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _factory = new ApiFactory(_connection, SleepOperationProbe: _sleepOperationReadProbe, PowerSummary: _powerSummaryCommands);
        _factory.CreateClient().Dispose();

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        await db.Database.EnsureCreatedAsync();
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
    public async Task CanonicalApplicationRoutes_ReplaceBothVersionedApisAndIdentityAliases()
    {
        var org = await SeedOrgWithCatalogAsync("org_routes", DateTimeOffset.UtcNow);
        using var client = CreateAuthorizedClient(org.ApiKeyToken);
        foreach (var route in new[] { "/v1/apps", "/api/apps/resolve/missing" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(route)).StatusCode);
        var routes = _factory!.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>().Select(x => x.RoutePattern.RawText ?? string.Empty);
        Assert.DoesNotContain(routes, route => route.StartsWith("v1/apps", StringComparison.Ordinal) || route.StartsWith("v2/apps", StringComparison.Ordinal));
        var response = await client.GetAsync($"/api/apps?organizationId={org.OrganizationId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty((await response.Content.ReadFromJsonAsync<ApplicationResponse[]>())!);
    }

    [Fact]
    public async Task EnvironmentPowerSummary_ReadsTwentyVisibleEnvironmentsInOneQuery()
    {
        var org = await SeedOrgWithCatalogAsync("org_power", DateTimeOffset.UtcNow);
        var other = await SeedOrgWithCatalogAsync("org_other_power", DateTimeOffset.UtcNow);
        using var client = CreateAuthorizedClient(org.ApiKeyToken);
        using var otherClient = CreateAuthorizedClient(other.ApiKeyToken);
        const string url = "/api/apps/power/environment-power-summary";
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.Applications.AddRange(Application("power"), Application("empty"), Application("sibling"),
                Application("other", other.OrganizationId));
            db.Apps.AddRange(Enumerable.Range(0, 20).Select(i => Environment($"env-{i}", "power", org.OrganizationId,
                i == 1 ? EnvironmentKinds.Preview : EnvironmentKinds.Persistent)));
            db.Apps.AddRange(Environment("internal", "power", org.OrganizationId, EnvironmentKinds.Internal),
                Environment("unrelated", "sibling", org.OrganizationId),
                Environment("foreign", "other", other.OrganizationId));
            db.EnvironmentSleepSettings.AddRange(
                new EnvironmentSleepSettings { EnvironmentId = "env-0", PowerState = EnvironmentPowerStates.Asleep },
                new EnvironmentSleepSettings { EnvironmentId = "env-1", PowerState = EnvironmentPowerStates.Waking },
                new EnvironmentSleepSettings { EnvironmentId = "foreign", PowerState = EnvironmentPowerStates.Asleep });
            await db.SaveChangesAsync();
        }

        _powerSummaryCommands.Sql.Clear();
        using var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var reads = _powerSummaryCommands.Sql.Where(sql => sql.Contains("FROM \"apps\"", StringComparison.Ordinal));
        Assert.Contains("LEFT JOIN \"environment_sleep_settings\"", Assert.Single(reads));
        Assert.DoesNotContain(_powerSummaryCommands.Sql, sql => new[] { "domains", "deployments", "environment_power_operations",
            "environment_retained_addresses", "environment_snapshots" }.Any(table => sql.Contains($"\"{table}\"", StringComparison.Ordinal)));

        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var rows = payload.RootElement.EnumerateArray().ToArray();
        Assert.All(rows, row => Assert.Equal(2, row.EnumerateObject().Count()));
        var states = rows.ToDictionary(row => row.GetProperty("environmentId").GetString()!, row => row.GetProperty("state").GetString());
        Assert.Equal(20, states.Count);
        for (var i = 0; i < 20; i++)
            Assert.Equal(i switch { 0 => "asleep", 1 => "waking", _ => "awake" }, states[$"env-{i}"]);

        Assert.Equal(HttpStatusCode.Forbidden, (await otherClient.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/apps/missing/environment-power-summary")).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>("/api/apps/empty/environment-power-summary"))!);

        _powerSummaryCommands.FailSummaryRead = true;
        using var failed = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);

        SelfrunApplication Application(string id, string? orgId = null) => new()
        {
            Id = id, OrganizationId = orgId ?? org.OrganizationId, Name = id, Slug = id, NormalizedSlug = id
        };
        static SelfrunApp Environment(string id, string appId, string orgId, string kind = EnvironmentKinds.Persistent) => new()
        {
            Id = id, ApplicationId = appId, OrganizationId = orgId, Name = id, Slug = id,
            EnvironmentName = id, NormalizedEnvironmentName = id, EnvironmentKind = kind
        };
    }

    [Fact]
    public async Task ApplicationCreate_RejectsRemovedFlatEnvironmentFields()
    {
        var org = await SeedOrgWithCatalogAsync("org_flat_create", DateTimeOffset.UtcNow);
        using var client = CreateAuthorizedClient(org.ApiKeyToken);
        var response = await client.PostAsJsonAsync("/api/apps", new
        {
            organizationId = org.OrganizationId, name = "Flat", slug = "flat", plan = "p0", database = "sqlite"
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await using var scope = _factory!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.False(await db.Applications.AnyAsync(x => x.OrganizationId == org.OrganizationId));
        Assert.False(await db.Apps.AnyAsync(x => x.OrganizationId == org.OrganizationId));
    }

    [Fact]
    public async Task AppsLifecycle_AtomicCreate_ListOnce_ExcludeInternal_AndStaleRuntimeNeverHealthy()
    {
        var org = await SeedOrgWithCatalogAsync("org_application_lifecycle", DateTimeOffset.UtcNow);
        using var client = CreateAuthorizedClient(org.ApiKeyToken);

        // 1. Create application with initial environment atomically via POST /api/apps
        var createResp = await client.PostAsJsonAsync("/api/apps", new CreateApplicationRequest(
            org.OrganizationId,
            "MuniPages",
            "munipages",
            new CreateInitialEnvironmentRequest("production", "p0", "postgres")));
        Assert.True(createResp.StatusCode == HttpStatusCode.Created, await createResp.Content.ReadAsStringAsync());

        var createdApp = (await createResp.Content.ReadFromJsonAsync<ApplicationResponse>())!;
        Assert.StartsWith("appl_", createdApp.Id);
        Assert.Equal("MuniPages", createdApp.Name);
        Assert.Equal("munipages", createdApp.Slug);
        Assert.Equal(1, createdApp.EnvironmentCount);
        Assert.Equal(1, createdApp.PersistentEnvironmentCount);
        Assert.Equal(0, createdApp.PreviewEnvironmentCount);

        var prodEnv = Assert.Single(createdApp.Environments);
        Assert.Equal(createdApp.DefaultEnvironmentId, prodEnv.Id);
        Assert.Equal("production", prodEnv.Name);
        Assert.Equal("persistent", prodEnv.Kind);
        Assert.Equal("p0", prodEnv.Plan);
        Assert.Equal("postgres", prodEnv.Database);
        Assert.Equal("unprovisioned", prodEnv.RuntimeObservation.State);
        Assert.False(prodEnv.RuntimeObservation.Connected);

        // 2. Add a second persistent environment (staging) via POST /api/apps/{applicationId}/environments
        var createStagingResp = await client.PostAsJsonAsync(
            $"/api/apps/{createdApp.Id}/environments",
            new CreateEnvironmentRequest("staging", "p0-v-0", "sqlite"));
        Assert.Equal(HttpStatusCode.Created, createStagingResp.StatusCode);
        var stagingEnv = (await createStagingResp.Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>())!;
        Assert.Equal("staging", stagingEnv.Name);
        Assert.Equal("persistent", stagingEnv.Kind);
        Assert.Equal("munipages-staging", stagingEnv.RuntimeSlug);

        // Case-insensitive duplicate environment name is rejected
        var dupResp = await client.PostAsJsonAsync(
            $"/api/apps/{createdApp.Id}/environments",
            new CreateEnvironmentRequest("STAGING", "p0", "sqlite"));
        Assert.Equal(HttpStatusCode.BadRequest, dupResp.StatusCode);
        Assert.Contains("environment_name_taken", await dupResp.Content.ReadAsStringAsync());

        // 3. Seed an internal database record (db-*) and stale runtime heartbeat on production
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var now = DateTimeOffset.UtcNow;
            db.Apps.Add(new SelfrunApp
            {
                Id = "app_internal_db_1",
                OrganizationId = org.OrganizationId,
                Name = "db-analytics",
                Slug = "db-analytics",
                EnvironmentName = "production",
                NormalizedEnvironmentName = "production",
                EnvironmentKind = EnvironmentKinds.Internal,
                Plan = AppPlan.P0,
                Database = DatabaseMode.Postgres,
                CreatedAt = now,
                UpdatedAt = now
            });

            var staleTime = now.AddMinutes(-10); // stale (> 120s)
            var runtimeServer = new RuntimeServer
            {
                Id = "rserver_prod_1",
                OrganizationId = org.OrganizationId,
                AppId = prodEnv.Id,
                Provider = "hetzner",
                LastSeenAt = staleTime,
                CreatedAt = staleTime,
                UpdatedAt = staleTime
            };
            db.RuntimeServers.Add(runtimeServer);
            db.RuntimeStatusSnapshots.Add(new RuntimeStatusSnapshot
            {
                Id = "rsnap_prod_1",
                OrganizationId = org.OrganizationId,
                AppId = prodEnv.Id,
                RuntimeServerId = runtimeServer.Id,
                StatusJson = JsonSerializer.Serialize(new
                {
                    observedAt = staleTime,
                    services = new[] { new { name = "web", state = "running", health = "healthy" } }
                }),
                ObservedAt = staleTime,
                ReceivedAt = staleTime
            });
            await db.SaveChangesAsync();
        }

        // 4. GET /api/apps returns MuniPages once with 2 environments, excludes internal db-analytics,
        // and reports stale runtime observation as stale (never "healthy")
        var list = (await client.GetFromJsonAsync<List<ApplicationResponse>>($"/api/apps?organizationId={org.OrganizationId}"))!;
        var singleApp = Assert.Single(list);
        Assert.Equal(createdApp.Id, singleApp.Id);
        Assert.Equal(2, singleApp.EnvironmentCount);
        Assert.DoesNotContain(list, a => a.Slug == "db-analytics");

        var listedProd = singleApp.Environments.Single(e => e.Id == prodEnv.Id);
        Assert.True(listedProd.RuntimeObservation.Stale);
        Assert.Equal("stale", listedProd.RuntimeObservation.State);
        Assert.NotEqual("healthy", listedProd.RuntimeObservation.State);
    }

    [Theory]
    [InlineData("healthy")]
    [InlineData("unhealthy")]
    [InlineData(null)]
    public async Task RuntimeObservation_AsleepIsUnavailable_AndAwakeKeepsCachedHealth(string? health)
    {
        var now = DateTimeOffset.UtcNow;
        var org = await SeedOrgWithCatalogAsync("org_sleep_observation", now);
        using var client = CreateAuthorizedClient(org.ApiKeyToken);
        var create = await client.PostAsJsonAsync("/api/apps", new CreateApplicationRequest(
            org.OrganizationId, "Sleep observation", "sleep-observation",
            new CreateInitialEnvironmentRequest("production", "p0", "sqlite")));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var application = (await create.Content.ReadFromJsonAsync<ApplicationResponse>())!;
        var environment = Assert.Single(application.Environments);
        var statusJson = JsonSerializer.Serialize(new
        {
            observedAt = now,
            services = new[]
            {
                new { name = "web", state = "running", health },
                new { name = "worker", state = "running", health }
            }
        });

        if (health is not null)
        {
            await using var scope = _factory!.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.RuntimeServers.Add(new RuntimeServer
            {
                Id = "runtime_sleep",
                OrganizationId = org.OrganizationId,
                AppId = environment.Id,
                Provider = "fixture",
                CreatedAt = now,
                UpdatedAt = now,
                LastSeenAt = now
            });
            db.RuntimeStatusSnapshots.Add(new RuntimeStatusSnapshot
            {
                Id = "snapshot_sleep",
                OrganizationId = org.OrganizationId,
                AppId = environment.Id,
                RuntimeServerId = "runtime_sleep",
                StatusJson = statusJson,
                ObservedAt = now,
                ReceivedAt = now
            });
            await db.SaveChangesAsync();
        }

        var awake = await ReadObservationAsync();
        Assert.Equal(health is null ? "unprovisioned" : health == "healthy" ? "healthy" : "degraded", awake.State);
        Assert.Equal(health is not null, awake.Connected);
        Assert.False(awake.Stale);
        Assert.Equal(health is null ? 0 : 2, awake.TotalServices);
        Assert.Equal(health == "healthy" ? 2 : 0, awake.HealthyServices);
        Assert.Equal(health is null ? (DateTimeOffset?)null : now, awake.ObservedAt);
        Assert.Equal(awake.ObservedAt, awake.LastSeenAt);

        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
            {
                EnvironmentId = environment.Id,
                PowerState = EnvironmentPowerStates.Asleep,
                StateChangedAt = now
            });
            await db.SaveChangesAsync();
        }

        var asleep = await ReadObservationAsync();
        Assert.Equal("unavailable", asleep.State);
        Assert.False(asleep.Connected);
        Assert.False(asleep.Stale);
        Assert.Equal(0, asleep.TotalServices);
        Assert.Equal(0, asleep.HealthyServices);
        Assert.Equal(awake.ObservedAt, asleep.ObservedAt);
        Assert.Equal(awake.LastSeenAt, asleep.LastSeenAt);

        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var settings = await db.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == environment.Id);
            settings.PowerState = EnvironmentPowerStates.Awake;
            await db.SaveChangesAsync();
            if (health is not null)
                Assert.Equal(statusJson, (await db.RuntimeStatusSnapshots.SingleAsync()).StatusJson);
        }

        Assert.Equal(awake, await ReadObservationAsync());

        async Task<EnvironmentRuntimeObservationResponse> ReadObservationAsync()
        {
            var detail = (await client.GetFromJsonAsync<ApplicationEnvironmentResponse>(
                $"/api/apps/{application.Id}/environments/{environment.Id}"))!;
            var listed = Assert.Single((await client.GetFromJsonAsync<List<ApplicationResponse>>(
                $"/api/apps?organizationId={org.OrganizationId}"))!);
            Assert.Equal(detail.RuntimeObservation, Assert.Single(listed.Environments).RuntimeObservation);
            return detail.RuntimeObservation;
        }
    }

    [Fact]
    public async Task ApplicationMetadataMutation_PreservesEnvironmentIdentityAndRejectsInvalidFields()
    {
        var org = await SeedOrgWithCatalogAsync("org_application_resolve", DateTimeOffset.UtcNow);
        using var client = CreateAuthorizedClient(org.ApiKeyToken);

        var createdApp = await (await client.PostAsJsonAsync("/api/apps", new CreateApplicationRequest(
            org.OrganizationId,
            "Billing Portal",
            "billing-portal",
            new CreateInitialEnvironmentRequest("production", "p0", "sqlite"))))
            .Content.ReadFromJsonAsync<ApplicationResponse>();
        Assert.NotNull(createdApp);
        var prodId = createdApp!.Environments[0].Id;

        var stagingEnv = await (await client.PostAsJsonAsync(
            $"/api/apps/{createdApp.Id}/environments",
            new CreateEnvironmentRequest("staging", "p0", "sqlite")))
            .Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>();
        Assert.NotNull(stagingEnv);

        // Set staging as dashboard default via PATCH /api/apps/{applicationId}
        var patchAppResp = await client.PatchAsJsonAsync(
            $"/api/apps/{createdApp.Id}",
            new UpdateApplicationRequest("Billing Portal Renamed", stagingEnv!.Id));
        Assert.Equal(HttpStatusCode.OK, patchAppResp.StatusCode);
        var updatedApp = (await patchAppResp.Content.ReadFromJsonAsync<ApplicationResponse>())!;
        Assert.Equal("Billing Portal Renamed", updatedApp.Name);
        Assert.Equal("billing-portal", updatedApp.Slug);
        Assert.Equal(stagingEnv.Id, updatedApp.DefaultEnvironmentId);

        // Reject plan/database fields on application PATCH
        var invalidPatch = await client.PatchAsJsonAsync(
            $"/api/apps/{createdApp.Id}",
            new UpdateApplicationRequest(Plan: "p0-v-0"));
        Assert.Equal(HttpStatusCode.BadRequest, invalidPatch.StatusCode);
        Assert.Contains("validation_failed", await invalidPatch.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/apps/{prodId}")).StatusCode);
        var canonical = (await client.GetFromJsonAsync<ApplicationResponse>($"/api/apps/{createdApp.Id}"))!;
        Assert.Equal(stagingEnv.Id, canonical.DefaultEnvironmentId);

        // Rename environment via PATCH /api/apps/{applicationId}/environments/{environmentId} preserves runtime ID & slug
        var renameEnvResp = await client.PatchAsJsonAsync(
            $"/api/apps/{createdApp.Id}/environments/{stagingEnv.Id}",
            new UpdateEnvironmentRequest(Name: "qa-preprod", Plan: "p0-v-0"));
        Assert.Equal(HttpStatusCode.OK, renameEnvResp.StatusCode);
        var renamedEnv = (await renameEnvResp.Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>())!;
        Assert.Equal(stagingEnv.Id, renamedEnv.Id);
        Assert.Equal("qa-preprod", renamedEnv.Name);
        Assert.Equal(stagingEnv.RuntimeSlug, renamedEnv.RuntimeSlug);
        Assert.Equal("p0-v-0", renamedEnv.Plan);
    }

    [Fact]
    public async Task DeletionLifecycle_RootEnvironmentDelete_ZeroEnvironmentApp_AndFullAppDelete()
    {
        var org = await SeedOrgWithCatalogAsync("org_application_deletion", DateTimeOffset.UtcNow);
        using var client = CreateAuthorizedClient(org.ApiKeyToken);

        var app = await (await client.PostAsJsonAsync("/api/apps", new CreateApplicationRequest(
            org.OrganizationId,
            "DeleteTest",
            "delete-test",
            new CreateInitialEnvironmentRequest("production", "p0", "sqlite"))))
            .Content.ReadFromJsonAsync<ApplicationResponse>();
        var prodId = app!.Environments[0].Id;

        var staging = await (await client.PostAsJsonAsync(
            $"/api/apps/{app.Id}/environments",
            new CreateEnvironmentRequest("staging", "p0", "sqlite")))
            .Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>();
        var stagingId = staging!.Id;

        // Revoked shared-database bindings still reference their environment.
        // Cleanup must remove only the deleted environment's bindings and keep
        // the independent source database and sibling environment intact.
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.ManagedDatabases.Add(new ManagedDatabase
            {
                Id = "database_shared_source", OrganizationId = org.OrganizationId,
                Name = "shared-source", Placement = "shared", Status = "ready"
            });
            db.ManagedDatabaseBindings.AddRange(
                new ManagedDatabaseBinding { Id = "binding_prod_revoked", OrganizationId = org.OrganizationId,
                    DatabaseId = "database_shared_source", AppId = prodId, ServiceName = "web", Status = "revoked" },
                new ManagedDatabaseBinding { Id = "binding_staging_revoked", OrganizationId = org.OrganizationId,
                    DatabaseId = "database_shared_source", AppId = stagingId, ServiceName = "web", Status = "revoked" });
            await db.SaveChangesAsync();
        }

        // 1. Wrong confirmation on environment delete is rejected
        var badDelete = await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/apps/{app.Id}/environments/{prodId}")
        {
            Content = JsonContent.Create(new DeleteEnvironmentRequest("wrong-name"))
        });
        Assert.Equal(HttpStatusCode.BadRequest, badDelete.StatusCode);

        // 2. Delete the initial/root environment (production) via DELETE /api/apps/{applicationId}/environments/{prodId}
        var deleteProdResp = await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/apps/{app.Id}/environments/{prodId}")
        {
            Content = JsonContent.Create(new DeleteEnvironmentRequest("production"))
        });
        Assert.Equal(HttpStatusCode.Accepted, deleteProdResp.StatusCode);

        // Exercise actual worker cleanup, including audit detachment and sibling preservation.
        await RunDeletionWorkerAsync();

        var afterProdDelete = (await client.GetFromJsonAsync<ApplicationResponse>($"/api/apps/{app.Id}"))!;
        Assert.Single(afterProdDelete.Environments);
        Assert.Equal(stagingId, afterProdDelete.Environments[0].Id);
        Assert.Equal(stagingId, afterProdDelete.DefaultEnvironmentId);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var retainedBinding = Assert.Single(await db.ManagedDatabaseBindings.ToListAsync());
            Assert.Equal("binding_staging_revoked", retainedBinding.Id);
            Assert.Equal(stagingId, retainedBinding.AppId);
            Assert.Equal("ready", (await db.ManagedDatabases.SingleAsync()).Status);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/apps/{prodId}")).StatusCode);

        // 3. Delete the last remaining environment (staging) -> leaves a valid zero-environment application
        var deleteStagingResp = await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/apps/{app.Id}/environments/{stagingId}")
        {
            Content = JsonContent.Create(new DeleteEnvironmentRequest("staging"))
        });
        Assert.Equal(HttpStatusCode.Accepted, deleteStagingResp.StatusCode);

        await RunDeletionWorkerAsync();

        var zeroEnvApp = (await client.GetFromJsonAsync<ApplicationResponse>($"/api/apps/{app.Id}"))!;
        Assert.Equal(0, zeroEnvApp.EnvironmentCount);
        Assert.Empty(zeroEnvApp.Environments);
        Assert.Null(zeroEnvApp.DefaultEnvironmentId);

        // Re-add an environment to the zero-environment application
        var recreatedEnvResp = await client.PostAsJsonAsync(
            $"/api/apps/{app.Id}/environments",
            new CreateEnvironmentRequest("production", "p0", "sqlite"));
        Assert.Equal(HttpStatusCode.Created, recreatedEnvResp.StatusCode);

        // 4. Delete the entire application via DELETE /api/apps/{applicationId}
        var deleteAppResp = await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/apps/{app.Id}")
        {
            Content = JsonContent.Create(new DeleteApplicationRequest("delete-test"))
        });
        Assert.Equal(HttpStatusCode.Accepted, deleteAppResp.StatusCode);

        var deletingApp = (await client.GetFromJsonAsync<ApplicationResponse>($"/api/apps/{app.Id}"))!;
        Assert.Equal("queued", deletingApp.DeletionStatus);
        Assert.All(deletingApp.Environments, e => Assert.Equal("queued", e.DeletionStatus));

        // Adding a new environment while application is deleting is rejected with 409 Conflict
        var blockedCreate = await client.PostAsJsonAsync(
            $"/api/apps/{app.Id}/environments",
            new CreateEnvironmentRequest("another", "p0", "sqlite"));
        Assert.Equal(HttpStatusCode.Conflict, blockedCreate.StatusCode);
        await RunDeletionWorkerAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/apps/{app.Id}")).StatusCode);
    }

    [Fact]
    public async Task ChildDeletionStaysScopedAfterInitialEnvironmentDeletion()
    {
        var org = await SeedOrgWithCatalogAsync("org_application_detached_legacy", DateTimeOffset.UtcNow);
        using var client = CreateAuthorizedClient(org.ApiKeyToken);
        var app = (await (await client.PostAsJsonAsync("/api/apps", new CreateApplicationRequest(
            org.OrganizationId, "Detached", "detached", new CreateInitialEnvironmentRequest("production", "p0", "sqlite"))))
            .Content.ReadFromJsonAsync<ApplicationResponse>())!;
        var prod = Assert.Single(app.Environments);
        var stage = (await (await client.PostAsJsonAsync($"/api/apps/{app.Id}/environments", new CreateEnvironmentRequest("staging", "p0", "sqlite")))
            .Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>())!;
        var qa = (await (await client.PostAsJsonAsync($"/api/apps/{app.Id}/environments", new CreateEnvironmentRequest("qa", "p0", "sqlite")))
            .Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>())!;
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/apps/{app.Id}/environments/{prod.Id}")
            { Content = JsonContent.Create(new DeleteEnvironmentRequest("production")) })).StatusCode);
        await RunDeletionWorkerAsync();
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/apps/{app.Id}/environments/{stage.Id}")
            { Content = JsonContent.Create(new DeleteEnvironmentRequest("staging")) })).StatusCode);
        await RunDeletionWorkerAsync();
        var remaining = (await client.GetFromJsonAsync<ApplicationResponse>($"/api/apps/{app.Id}"))!;
        Assert.Null(remaining.DeletionStatus);
        Assert.Equal(qa.Id, Assert.Single(remaining.Environments).Id);
    }

    [Fact]
    public async Task OperationalEndpoints_RejectMismatchedApplicationOrEnvironmentOwnershipBeforeSideEffects()
    {
        var org = await SeedOrgWithCatalogAsync("org_application_ownership", DateTimeOffset.UtcNow);
        using var client = CreateAuthorizedClient(org.ApiKeyToken);

        var appA = (await (await client.PostAsJsonAsync("/api/apps", new CreateApplicationRequest(
            org.OrganizationId,
            "AppA",
            "app-a",
            new CreateInitialEnvironmentRequest("production", "p0", "sqlite"))))
            .Content.ReadFromJsonAsync<ApplicationResponse>())!;
        var envAProd = appA.Environments[0].Id;

        var envAStaging = (await (await client.PostAsJsonAsync(
            $"/api/apps/{appA.Id}/environments",
            new CreateEnvironmentRequest("staging", "p0", "sqlite")))
            .Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>())!.Id;

        var appB = (await (await client.PostAsJsonAsync("/api/apps", new CreateApplicationRequest(
            org.OrganizationId,
            "AppB",
            "app-b",
            new CreateInitialEnvironmentRequest("production", "p0", "sqlite"))))
            .Content.ReadFromJsonAsync<ApplicationResponse>())!;

        var service = new DeploymentServiceRequest("web", "example/web:1", 8080, true, "/", "/health");

        // 1. Deployment creation with mismatched ApplicationId returns 409 target_mismatch
        var badDeployApp = await client.PostAsJsonAsync("/api/deployments", new CreateDeploymentRequest(
            envAProd,
            "sqlite",
            null,
            [service],
            ApplicationId: appB.Id,
            EnvironmentId: envAProd));
        Assert.Equal(HttpStatusCode.Conflict, badDeployApp.StatusCode);
        Assert.Contains("target_mismatch", await badDeployApp.Content.ReadAsStringAsync());

        // 2. Deployment creation with mismatched EnvironmentId returns 409 target_mismatch
        var badDeployEnv = await client.PostAsJsonAsync("/api/deployments", new CreateDeploymentRequest(
            envAProd,
            "sqlite",
            null,
            [service],
            ApplicationId: appA.Id,
            EnvironmentId: envAStaging));
        Assert.Equal(HttpStatusCode.Conflict, badDeployEnv.StatusCode);
        Assert.Contains("target_mismatch", await badDeployEnv.Content.ReadAsStringAsync());

        // 3. Deployment preparation with mismatched EnvironmentId returns 409 target_mismatch
        var badPrep = await client.PostAsJsonAsync("/api/deployments/preparations", new StartDeploymentPreparationRequest(
            envAProd,
            "idem-key-1",
            ["web"],
            ApplicationId: appA.Id,
            EnvironmentId: envAStaging));
        Assert.Equal(HttpStatusCode.Conflict, badPrep.StatusCode);
        Assert.Contains("target_mismatch", await badPrep.Content.ReadAsStringAsync());

        // 4. Secret validation with mismatched EnvironmentId returns 409 target_mismatch
        var badSecrets = await client.PostAsJsonAsync("/api/deployments/validate-secrets", new ValidateDeploymentSecretsRequest(
            envAProd,
            [new DeploymentSecretServiceRequest("web", new Dictionary<string, string> { ["API_KEY"] = "API_KEY" })],
            ApplicationId: appA.Id,
            EnvironmentId: envAStaging));
        Assert.Equal(HttpStatusCode.Conflict, badSecrets.StatusCode);
        Assert.Contains("target_mismatch", await badSecrets.Content.ReadAsStringAsync());

        // 5. Query-string target mismatch on domains/runtime returns 409 target_mismatch
        var badDomains = await client.GetAsync($"/api/domains?appId={envAProd}&applicationId={appA.Id}&environmentId={envAStaging}");
        Assert.Equal(HttpStatusCode.Conflict, badDomains.StatusCode);
        Assert.Contains("target_mismatch", await badDomains.Content.ReadAsStringAsync());

        // 6. Matching ApplicationId + EnvironmentId succeeds
        var goodDeploy = await client.PostAsJsonAsync("/api/deployments", new CreateDeploymentRequest(
            envAProd,
            "sqlite",
            null,
            [service],
            ApplicationId: appA.Id,
            EnvironmentId: envAProd));
        Assert.Equal(HttpStatusCode.Created, goodDeploy.StatusCode);
        var createdDeployment = (await goodDeploy.Content.ReadFromJsonAsync<DeploymentResponse>())!;
        Assert.Equal(appA.Id, createdDeployment.ApplicationId);
        Assert.Equal(envAProd, createdDeployment.EnvironmentId);
    }

    private HttpClient CreateAuthorizedClient(string token)
    {
        var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<(string OrganizationId, string ApiKeyToken)> SeedOrgWithCatalogAsync(
        string organizationId, DateTimeOffset now, ApiFactory? factory = null)
    {
        await using var scope = (factory ?? _factory!).Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var apiKeyTokenService = scope.ServiceProvider.GetRequiredService<IApiKeyTokenService>();
        var apiKeyToken = apiKeyTokenService.Generate();

        db.Organizations.Add(new Organization
        {
            Id = organizationId,
            Name = organizationId,
            Slug = organizationId.Replace('_', '-'),
            CreatedAt = now,
            UpdatedAt = now
        });
        db.ApiKeys.Add(new ApiKey
        {
            Id = $"key_{Guid.NewGuid():N}",
            OrganizationId = organizationId,
            Name = "v2-api",
            KeyPrefix = apiKeyToken.Prefix,
            KeyHash = apiKeyTokenService.Hash(apiKeyToken.Token),
            ScopesJson = JsonSerializer.Serialize(new[]
            {
                ApiKeyScopes.AppsRead,
                ApiKeyScopes.AppsWrite,
                ApiKeyScopes.DeploymentsCreate,
                ApiKeyScopes.DeploymentsRead
            }),
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();

        var catalog = scope.ServiceProvider.GetRequiredService<ProviderCatalogService>();
        foreach (var type in Enum.GetValues<Selfrun.Common.Providers.CloudProvider>())
        {
            var account = new ProviderAccount
            {
                Id = $"provider_{organizationId}_{type}",
                OrganizationId = organizationId,
                Name = type.ToString(),
                ProviderType = type,
                CredentialPath = $"fixtures/{organizationId}/{type}",
                CredentialGeneration = "1"
            };
            db.ProviderAccounts.Add(account);
            await db.SaveChangesAsync();
            foreach (var plan in Enum.GetValues<AppPlan>())
            {
                var mapping = ProviderPlanMapping.FromAppPlan(plan, new ProviderPlanOptions());
                if (mapping.Provider != type) continue;
                await catalog.CreateAsync(new(
                    organizationId,
                    account.Id,
                    mapping.Region,
                    mapping.Sku,
                    Selfrun.Common.Validation.ControlPlaneValidation.ToWireValue(plan)), default);
            }
            await db.SaveChangesAsync();
        }

        return (organizationId, apiKeyToken.Token);
    }

    private async Task RunDeletionWorkerAsync()
    {
        await using var scope = _factory!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var worker = new AppDeletionProcessor(db, _ => throw new InvalidOperationException("Unprovisioned fixture must not call a provider."),
            new FixtureDns(), NullLogger<AppDeletionProcessor>.Instance);
        Assert.True(await worker.ProcessNextAsync(default));
        Assert.DoesNotContain(await db.Apps.ToListAsync(), x => x.DeletionStatus == "failed");
    }

    private sealed class FixtureDns : ICloudflareDnsClient
    {
        public Task DeleteDnsRecordsAsync(string hostname, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpsertDnsRecordAsync(string hostname, string ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task WaitForPropagationAsync(string hostname, string ipAddress, TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class PowerSummaryCommands : DbCommandInterceptor
    {
        public List<string> Sql { get; } = [];
        public bool FailSummaryRead { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Sql.Add(command.CommandText);
            if (FailSummaryRead && command.CommandText.Contains("LEFT JOIN \"environment_sleep_settings\"", StringComparison.Ordinal))
                throw new InvalidOperationException("Synthetic power summary read failure.");
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ApiFactory(
        SqliteConnection? connection,
        string? PostgresConnectionString = null,
        SleepOperationReadProbe? SleepOperationProbe = null,
        PowerSummaryCommands? PowerSummary = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:Provider"] = PostgresConnectionString is null ? "Sqlite" : "Postgres",
                    ["Secrets:EncryptionKey"] = "synthetic-application-environment-test-key",
                    ["Providers:AllowLegacyConfiguration"] = "true",
                    ["ManagedDomains:Suffix"] = "app.muni.dev",
                    ["Firebase:ProjectId"] = "selfrun-test",
                    ["Database:RunMigrationsOnStartup"] = "false",
                    ["ConnectionStrings:Selfrun"] = PostgresConnectionString ?? "Data Source=:memory:"
                });
            });

            builder.ConfigureTestServices(services =>
            {
                if (connection is not null)
                    services.UseSharedSqliteConnection(connection);
                else
                    services.RemoveSelfrunHostedServices();
                if (SleepOperationProbe is not null)
                    services.ConfigureDbContext<SelfrunDbContext>(options => options.AddInterceptors(SleepOperationProbe));
                if (PowerSummary is not null)
                    services.ConfigureDbContext<SelfrunDbContext>(options => options.AddInterceptors(PowerSummary));
                services.RemoveAll<ISecretStore>();
                services.AddSingleton<ISecretStore, FixtureSecretStore>();
            });
        }
    }

    private sealed class FixtureSecretStore : ISecretStore
    {
        public Task<StoredSecretReference> PutAsync(SecretStoreWriteRequest request, CancellationToken ct) =>
            Task.FromResult(new StoredSecretReference("fixture", "fixture/secret", "1"));
        public Task<string> GetAsync(StoredSecretReference reference, CancellationToken ct) => Task.FromResult("synthetic-provider-token");
        public Task DeleteAsync(StoredSecretReference reference, CancellationToken ct) => Task.CompletedTask;
    }
}
