extern alias WorkerAssembly;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Selfrun.Api.Auth;
using Selfrun.Common.Data;
using Selfrun.Common.Contracts;
using Selfrun.Common.Models;
using Selfrun.Common.Providers;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Providers.DigitalOcean;
using Selfrun.Common.Providers.Extensibility;
using Selfrun.Common.Providers.Models;
using Selfrun.Api.Services;
using Selfrun.Common.Services;
using AppDeletionProcessor = WorkerAssembly::Selfrun.Worker.Deletion.AppDeletionProcessor;

namespace Selfrun.Tests;

public sealed class AppApiIntegrationTests : IAsyncLifetime
{
    private const string DashboardCorsOrigin = "https://dashboard.example.test";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private AppApiFactory? _factory;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _factory = new AppApiFactory(_connection);
        _factory.CreateClient().Dispose();

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        await db.Database.EnsureCreatedAsync();
    }

    [Fact]
    public async Task DashboardCorsPreflightReturnsTenMinuteMaxAge()
    {
        using var client = _factory!.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/api/me");
        request.Headers.Add("Origin", DashboardCorsOrigin);
        request.Headers.Add("Access-Control-Request-Method", "GET");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("600", Assert.Single(response.Headers.GetValues("Access-Control-Max-Age")));
    }

    [Fact]
    public async Task NamedEnvironmentsHaveIndependentPlansDomainsAndTenantAuthorization()
    {
        var seed = await SeedAsync("org_environments", "app_environments", DateTimeOffset.UtcNow);
        var foreign = await SeedAsync("org_env_foreign", "app_env_foreign", DateTimeOffset.UtcNow);
        using var client = _factory!.CreateClient();
        var url = $"/api/apps/{seed.ApplicationId}/environments";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(url, new CreateEnvironmentRequest("staging", "p0-v-0"))).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", foreign.ApiKeyToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(url, new CreateEnvironmentRequest("staging", "p0-v-0"))).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var response = await client.PostAsJsonAsync(url, new CreateEnvironmentRequest("staging", "p0-v-0"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var createdEnvironment = (await response.Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>())!;
        var staging = (await client.GetFromJsonAsync<EnvironmentDetailResponse>($"/api/environments/{createdEnvironment.Id}"))!;
        Assert.Equal("p0-v-0", staging.Plan);
        Assert.Equal("staging", staging.EnvironmentName);
        var main = (await client.GetFromJsonAsync<EnvironmentDetailResponse>($"/api/environments/{seed.AppId}"))!;
        Assert.Equal(2, main.Environments!.Count);
        Assert.Empty(main.Branches);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(url, new CreateEnvironmentRequest("STAGING", "p0-h-0"))).StatusCode);
        var service = new DeploymentServiceRequest("web", "example/web:1", 8080, true, "/", "/health");
        foreach (var id in new[] { main.Id, staging.Id })
            Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/deployments", new CreateDeploymentRequest(id, "sqlite", null, [service]))).StatusCode);
        main = (await client.GetFromJsonAsync<EnvironmentDetailResponse>($"/api/environments/{main.Id}"))!;
        staging = (await client.GetFromJsonAsync<EnvironmentDetailResponse>($"/api/environments/{staging.Id}"))!;
        Assert.NotEqual(Assert.Single(main.Domains).Hostname, Assert.Single(staging.Domains).Hostname);
        var renamed = await client.PatchAsJsonAsync($"/api/apps/{seed.ApplicationId}/environments/{staging.Id}", new UpdateEnvironmentRequest("qa"));
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var afterRename = (await client.GetFromJsonAsync<EnvironmentDetailResponse>($"/api/environments/{staging.Id}"))!;
        Assert.Equal("qa", afterRename.EnvironmentName);
        Assert.Equal(staging.Domains[0].Hostname, afterRename.Domains[0].Hostname);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/environments/{main.Id}/branches/{staging.Id}")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", foreign.ApiKeyToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsJsonAsync($"/api/apps/{seed.ApplicationId}/environments/{staging.Id}", new UpdateEnvironmentRequest("other"))).StatusCode);
    }

    [Fact]
    public async Task SleepPolicyPatchDefaultsPreservesOmittedValuesAndChecksRevision()
    {
        var seed = await SeedAsync("org_sleep_policy", "app_sleep_policy", DateTimeOffset.UtcNow);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>()
                .BindAsync(app, "p0", default);
            await db.SaveChangesAsync();
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var url = $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}";
        var initialResponse = await client.GetAsync(url);
        Assert.True(initialResponse.IsSuccessStatusCode, await initialResponse.Content.ReadAsStringAsync());
        var initial = (await initialResponse.Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>())!;
        Assert.Null(initial.Sleep!.Policy.SleepAfterMinutes);
        Assert.True(initial.Sleep.Policy.HttpTrafficIsActivity);
        Assert.Equal(0, initial.Sleep.Policy.Revision);
        Assert.Equal("dynamic", initial.Sleep.AddressMode);

        var enabled = await client.PatchAsync(url, JsonContent.Create(new
        {
            sleep = new { policy = new { enabled = true, httpTrafficIsActivity = false, revision = 0 } }
        }));
        Assert.True(enabled.StatusCode == HttpStatusCode.OK, await enabled.Content.ReadAsStringAsync());
        var enabledEnvironment = (await enabled.Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>())!;
        Assert.Equal(120, enabledEnvironment.Sleep!.Policy.SleepAfterMinutes);
        Assert.False(enabledEnvironment.Sleep.Policy.HttpTrafficIsActivity);
        Assert.Equal(1, enabledEnvironment.Sleep.Policy.Revision);
        Assert.Null(enabledEnvironment.Sleep.RetainedAddress);

        var preserved = await client.PatchAsync(url, JsonContent.Create(new
        {
            sleep = new { policy = new { httpTrafficIsActivity = true, revision = 1 } }
        }));
        Assert.Equal(HttpStatusCode.OK, preserved.StatusCode);
        var preservedEnvironment = (await preserved.Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>())!;
        Assert.Equal(120, preservedEnvironment.Sleep!.Policy.SleepAfterMinutes);
        Assert.True(preservedEnvironment.Sleep.Policy.HttpTrafficIsActivity);
        Assert.Equal(2, preservedEnvironment.Sleep.Policy.Revision);

        var invalid = await client.PatchAsync(url, JsonContent.Create(new
        {
            sleep = new { policy = new { sleepAfterMinutes = 29, revision = 2 } }
        }));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("sleep_policy_invalid", await invalid.Content.ReadAsStringAsync());

        var stale = await client.PatchAsync(url, JsonContent.Create(new
        {
            sleep = new { policy = new { enabled = false, revision = 1 } }
        }));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("sleep_policy_revision_conflict", await stale.Content.ReadAsStringAsync());

        var disabled = await client.PatchAsync(url, JsonContent.Create(new
        {
            sleep = new { policy = new { enabled = false, revision = 2 } }
        }));
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        var disabledEnvironment = (await disabled.Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>())!;
        Assert.Null(disabledEnvironment.Sleep!.Policy.SleepAfterMinutes);
        Assert.Equal(3, disabledEnvironment.Sleep.Policy.Revision);
    }

    [Theory]
    [InlineData("mismatch", "does not match")]
    [InlineData("adoption_unsupported", "cannot rename and relabel")]
    public async Task SleepEligibilityReportsServerThatCannotPassOwnershipChecks(string status, string reason)
    {
        var seed = await SeedAsync($"org_sleep_identity_{status}", $"app_sleep_identity_{status}", DateTimeOffset.UtcNow);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>()
                .BindAsync(app, "p0", default);
            db.ServerInstances.Add(new ServerInstance
            {
                Id = $"sleep_identity_server_{status}",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                Provider = "hetzner",
                ProviderServerId = "server-identity",
                IpAddress = "192.0.2.11",
                Region = "nbg1",
                Status = "active",
                BootstrapStatus = "ready",
                ProviderIdentityStatus = status,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var url = $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}";
        var blocked = (await client.GetFromJsonAsync<ApplicationEnvironmentResponse>(url))!;
        Assert.False(blocked.Sleep!.PolicyEligible);
        Assert.Contains(reason, blocked.Sleep.PolicyIneligibleReason ?? string.Empty);
        Assert.False(blocked.Sleep.ManualSleepReady);
        Assert.Contains(reason, blocked.Sleep.ManualSleepIneligibleReason ?? string.Empty);

        // Changing the policy clears the recorded result so the worker checks the server again.
        var enable = await client.PatchAsync(url, JsonContent.Create(new
        {
            sleep = new { policy = new { enabled = true, revision = 0 } }
        }));
        Assert.True(enable.StatusCode == HttpStatusCode.OK, await enable.Content.ReadAsStringAsync());
        var enabled = (await enable.Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>())!;
        Assert.True(enabled.Sleep!.PolicyEligible);
        await using var verify = _factory.Services.CreateAsyncScope();
        Assert.Null((await verify.ServiceProvider.GetRequiredService<SelfrunDbContext>().ServerInstances
            .SingleAsync(x => x.AppId == seed.AppId)).ProviderIdentityStatus);
    }

    [Fact]
    public async Task SleepEligibilityRefusesMinicloudRuntimeServerUntilReprovisioned()
    {
        var seed = await SeedAsync("org_sleep_minicloud", "app_sleep_minicloud", DateTimeOffset.UtcNow);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>()
                .BindAsync(app, "p0", default);
            db.ServerInstances.Add(new ServerInstance
            {
                Id = "sleep_minicloud_server",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                Provider = "hetzner",
                ProviderServerId = "server-minicloud",
                IpAddress = "192.0.2.12",
                Region = "nbg1",
                Status = "active",
                BootstrapStatus = "ready",
                ProviderIdentityStatus = ServerProviderIdentityStatuses.MinicloudRuntime,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var url = $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}";
        var blocked = (await client.GetFromJsonAsync<ApplicationEnvironmentResponse>(url))!;
        Assert.False(blocked.Sleep!.PolicyEligible);
        Assert.Contains("Reprovision", blocked.Sleep.PolicyIneligibleReason ?? string.Empty);
        Assert.False(blocked.Sleep.ManualSleepReady);
        Assert.Contains("Reprovision", blocked.Sleep.ManualSleepIneligibleReason ?? string.Empty);

        // Unlike an ownership mismatch, a policy change cannot make the Minicloud layout sleepable.
        var enable = await client.PatchAsync(url, JsonContent.Create(new
        {
            sleep = new { policy = new { enabled = true, revision = 0 } }
        }));
        Assert.False(enable.IsSuccessStatusCode);
        Assert.Contains("Reprovision", await enable.Content.ReadAsStringAsync());
        await using var verify = _factory.Services.CreateAsyncScope();
        Assert.Equal(ServerProviderIdentityStatuses.MinicloudRuntime,
            (await verify.ServiceProvider.GetRequiredService<SelfrunDbContext>().ServerInstances
                .SingleAsync(x => x.AppId == seed.AppId)).ProviderIdentityStatus);
    }

    [Fact]
    public async Task SleepAddressModeIsRetainedForCustomDomainsAndDynamicEnableDoesNotReserve()
    {
        var seed = await SeedAsync("org_sleep_address", "app_sleep_address", DateTimeOffset.UtcNow);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>()
                .BindAsync(app, "p0", default);
            db.Domains.Add(new Domain
            {
                Id = "sleep_custom_domain",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                ServiceName = "web",
                Hostname = "custom.example.test",
                Kind = DomainBindingService.KindCustomDomain,
                DnsStatus = DomainBindingService.DnsVerified,
                ApplyStatus = DomainBindingService.ApplyApplied,
                SslStatus = DomainBindingService.SslReady,
                Status = DomainBindingService.StatusActive,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            db.ServerInstances.Add(new ServerInstance
            {
                Id = "sleep_address_server",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                Provider = "hetzner",
                ProviderServerId = "server-address",
                IpAddress = "192.0.2.10",
                Region = "nbg1",
                Status = "active",
                BootstrapStatus = "ready",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var url = $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}";
        var retainedResponse = await client.GetAsync(url);
        Assert.True(retainedResponse.IsSuccessStatusCode, await retainedResponse.Content.ReadAsStringAsync());
        var retained = (await retainedResponse.Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>())!;
        Assert.Equal("retained", retained.Sleep!.AddressMode);
        Assert.Null(retained.Sleep.RetainedAddress);
        Assert.Null(retained.Sleep.Policy.SleepAfterMinutes);
        Assert.True(retained.Sleep.PolicyEligible);
        Assert.Null(retained.Sleep.PolicyIneligibleReason);
        Assert.False(retained.Sleep.ManualSleepReady);
        Assert.Contains("retained address", retained.Sleep.ManualSleepIneligibleReason ?? string.Empty);

        await using (var capabilityScope = _factory.Services.CreateAsyncScope())
        {
            Assert.IsType<SnapshotTestProviderRegistry>(
                capabilityScope.ServiceProvider.GetRequiredService<IVpsProviderRegistry>()).SupportsSnapshots = false;
        }
        var unsupported = (await client.GetFromJsonAsync<ApplicationEnvironmentResponse>(url))!;
        Assert.False(unsupported.Sleep!.PolicyEligible);
        Assert.Contains("snapshots", unsupported.Sleep.PolicyIneligibleReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False(unsupported.Sleep.ManualSleepReady);
        var unsupportedEnable = await client.PatchAsync(url, JsonContent.Create(new
        {
            sleep = new { policy = new { enabled = true, revision = 0 } }
        }));
        Assert.Equal(HttpStatusCode.Conflict, unsupportedEnable.StatusCode);

        await using (var capabilityScope = _factory.Services.CreateAsyncScope())
        {
            Assert.IsType<SnapshotTestProviderRegistry>(
                capabilityScope.ServiceProvider.GetRequiredService<IVpsProviderRegistry>()).SupportsSnapshots = true;
            var db = capabilityScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var key = await db.ApiKeys.SingleAsync(x => x.OrganizationId == seed.OrganizationId);
            key.ScopesJson = JsonSerializer.Serialize(new[] { ApiKeyScopes.AppsRead, ApiKeyScopes.DeploymentsCreate });
            await db.SaveChangesAsync();
        }
        var unauthorizedEnable = await client.PatchAsync(url, JsonContent.Create(new
        {
            sleep = new { policy = new { enabled = true, revision = 0 } }
        }));
        Assert.Equal(HttpStatusCode.Forbidden, unauthorizedEnable.StatusCode);
        await using (var authorizationScope = _factory.Services.CreateAsyncScope())
        {
            var db = authorizationScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var key = await db.ApiKeys.SingleAsync(x => x.OrganizationId == seed.OrganizationId);
            key.ScopesJson = JsonSerializer.Serialize(new[]
            {
                ApiKeyScopes.AppsRead, ApiKeyScopes.AppsWrite, ApiKeyScopes.DeploymentsCreate, ApiKeyScopes.DeploymentsRead
            });
            await db.SaveChangesAsync();
        }

        var customEnable = await client.PatchAsync(url, JsonContent.Create(new
        {
            name = "bad name",
            sleep = new { policy = new { enabled = true, revision = 0 } }
        }));
        Assert.Equal(HttpStatusCode.BadRequest, customEnable.StatusCode);
        foreach (var (invalid, errorCode) in new (object Request, string ErrorCode)[]
        {
            (new { database = "unsupported", sleep = new { policy = new { enabled = true, revision = 0 } } }, "database_invalid"),
            (new { plan = "missing-plan", sleep = new { policy = new { enabled = true, revision = 0 } } }, "plan_not_found"),
            (new { sshAccess = new { mode = "invalid", expectedRevision = 0 }, sleep = new { policy = new { enabled = true, revision = 0 } } }, "ssh_selection_locked")
        })
        {
            using var invalidResponse = await client.PatchAsync(url, JsonContent.Create(invalid));
            Assert.False(invalidResponse.IsSuccessStatusCode);
            Assert.Equal(errorCode, (await invalidResponse.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        }
        await using (var rejectedEnableScope = _factory.Services.CreateAsyncScope())
        {
            var db = rejectedEnableScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            Assert.Empty(await db.EnvironmentRetainedAddresses.Where(x => x.EnvironmentId == seed.AppId).ToListAsync());
            Assert.Empty(await db.EnvironmentSleepSettings.Where(x => x.EnvironmentId == seed.AppId).ToListAsync());
            Assert.Equal(0, rejectedEnableScope.ServiceProvider.GetRequiredService<FakeAddressProvider>().AllocationCount);
        }
        customEnable = await client.PatchAsync(url, JsonContent.Create(new
        {
            sleep = new { policy = new { enabled = true, revision = 0 } }
        }));
        Assert.True(customEnable.StatusCode == HttpStatusCode.OK, await customEnable.Content.ReadAsStringAsync());
        var enabledRetained = (await customEnable.Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>())!;
        Assert.Equal(120, enabledRetained.Sleep!.Policy.SleepAfterMinutes);
        Assert.Equal("retained", enabledRetained.Sleep.AddressMode);
        Assert.NotNull(enabledRetained.Sleep.RetainedAddress);
        Assert.Equal("203.0.113.60", enabledRetained.Sleep.RetainedAddress!.Ipv4);
        Assert.Equal("assigned", enabledRetained.Sleep.RetainedAddress.State);
        Assert.True(enabledRetained.Sleep.ManualSleepReady);
        Assert.Null(enabledRetained.Sleep.ManualSleepIneligibleReason);

        await using (var reservationVerifyScope = _factory.Services.CreateAsyncScope())
        {
            var db = reservationVerifyScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var settings = await db.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == seed.AppId);
            Assert.Equal(120, settings.SleepAfterMinutes);
            Assert.Equal(1, settings.Revision);
            Assert.Equal(EnvironmentAddressModes.Retained, settings.AddressMode);
            var address = await db.EnvironmentRetainedAddresses.SingleAsync(x => x.EnvironmentId == seed.AppId);
            Assert.Equal("203.0.113.60", address.Ipv4);
            Assert.Equal(EnvironmentRetainedAddressStates.Assigned, address.State);
            var server = await db.ServerInstances.SingleAsync(x => x.AppId == seed.AppId && x.Status == "active");
            Assert.Equal("203.0.113.60", server.IpAddress);
        }

        string? allocationIntentBeforePolicyEdit;
        await using (var sleepingScope = _factory.Services.CreateAsyncScope())
        {
            var db = sleepingScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var settings = await db.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == seed.AppId);
            settings.PowerState = EnvironmentPowerStates.Asleep;
            var server = await db.ServerInstances.SingleAsync(x => x.AppId == seed.AppId && x.Status == "active");
            server.Status = "retired";
            var address = await db.EnvironmentRetainedAddresses.SingleAsync(x => x.EnvironmentId == seed.AppId);
            address.State = EnvironmentRetainedAddressStates.Unassigned;
            allocationIntentBeforePolicyEdit = address.AllocationIntentId;
            await db.SaveChangesAsync();
        }
        int retainCallsBeforePolicyEdit;
        int assignmentCallsBeforePolicyEdit;
        int allocationsBeforePolicyEdit;
        await using (var providerScope = _factory.Services.CreateAsyncScope())
        {
            var provider = providerScope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
            retainCallsBeforePolicyEdit = provider.RetainCalls;
            assignmentCallsBeforePolicyEdit = provider.AssignmentCalls;
            allocationsBeforePolicyEdit = provider.AllocationCount;
        }
        using var policyOnlyEdit = await client.PatchAsync(url, JsonContent.Create(new
        {
            sleep = new { policy = new { httpTrafficIsActivity = false, revision = 1 } }
        }));
        Assert.True(policyOnlyEdit.StatusCode == HttpStatusCode.OK, await policyOnlyEdit.Content.ReadAsStringAsync());
        var asleepAfterPolicyEdit = (await policyOnlyEdit.Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>())!;
        Assert.Equal(EnvironmentPowerStates.Asleep, asleepAfterPolicyEdit.Sleep!.State);
        Assert.Equal(120, asleepAfterPolicyEdit.Sleep.Policy.SleepAfterMinutes);
        Assert.False(asleepAfterPolicyEdit.Sleep.Policy.HttpTrafficIsActivity);
        Assert.Equal(2, asleepAfterPolicyEdit.Sleep.Policy.Revision);
        await using (var policyEditVerifyScope = _factory.Services.CreateAsyncScope())
        {
            var db = policyEditVerifyScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var address = await db.EnvironmentRetainedAddresses.SingleAsync(x => x.EnvironmentId == seed.AppId);
            Assert.Equal(EnvironmentRetainedAddressStates.Unassigned, address.State);
            Assert.Equal($"provider_{seed.OrganizationId}_Hetzner", address.ProviderAccountId);
            Assert.Equal("provider-address-1", address.ProviderAddressId);
            Assert.Equal("203.0.113.60", address.Ipv4);
            Assert.Equal("nbg1", address.Region);
            Assert.Equal("nbg1-dc3", address.Datacenter);
            Assert.False(string.IsNullOrWhiteSpace(allocationIntentBeforePolicyEdit));
            Assert.Equal(allocationIntentBeforePolicyEdit, address.AllocationIntentId);
            var provider = policyEditVerifyScope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
            Assert.Equal(retainCallsBeforePolicyEdit, provider.RetainCalls);
            Assert.Equal(assignmentCallsBeforePolicyEdit, provider.AssignmentCalls);
            Assert.Equal(allocationsBeforePolicyEdit, provider.AllocationCount);
            Assert.Equal("retired",
                (await db.ServerInstances.SingleAsync(x => x.Id == "sleep_address_server")).Status);
            Assert.DoesNotContain(await db.ServerInstances.Where(x => x.AppId == seed.AppId).ToListAsync(),
                server => server.Status == "active");
        }

    }

    [Fact]
    public async Task SleepEnableWithNewPlanUsesProposedPlan()
    {
        var seed = await SeedAsync("org_sleep_new_plan", "app_sleep_new_plan", DateTimeOffset.UtcNow);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        using var response = await client.PatchAsync(
            $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}",
            JsonContent.Create(new { plan = "p0", sleep = new { policy = new { enabled = true, revision = 0 } } }));
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.NotNull((await db.Apps.SingleAsync(x => x.Id == seed.AppId)).PlanId);
        Assert.Equal(120, (await db.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == seed.AppId)).SleepAfterMinutes);
    }

    [Fact]
    public async Task SleepEnableRepairsDnsAfterInterruptedAssignedCheckpoint()
    {
        await _factory!.DisposeAsync();
        await using var sharedDatabase = new SqliteConnection(
            $"Data Source=dns-fence-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        await sharedDatabase.OpenAsync();
        _factory = new AppApiFactory(sharedDatabase, independentConnections: true);
        _factory.CreateClient().Dispose();
        await using (var setup = _factory.Services.CreateAsyncScope())
            await setup.ServiceProvider.GetRequiredService<SelfrunDbContext>().Database.EnsureCreatedAsync();

        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_sleep_interrupted", "app_sleep_interrupted", now);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>().BindAsync(app, "p0", default);
            db.ServerInstances.Add(new ServerInstance
            {
                Id = "sleep_interrupted_server", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                Provider = "hetzner", ProviderServerId = "server-interrupted", IpAddress = "203.0.113.60",
                Region = "nbg1", Status = "active", BootstrapStatus = "ready", CreatedAt = now, UpdatedAt = now
            });
            db.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
            {
                Id = "sleep_interrupted_address", EnvironmentId = seed.AppId, OrganizationId = seed.OrganizationId,
                Provider = "hetzner", ProviderAccountId = $"provider_{seed.OrganizationId}_Hetzner",
                ProviderAddressId = "provider-address-1", Ipv4 = "203.0.113.60",
                PreviousIpv4 = "192.0.2.11", Region = "nbg1",
                State = EnvironmentRetainedAddressStates.Assigned, AllocationIntentId = "interrupted-intent", CreatedAt = now
            });
            foreach (var (id, host) in new[] { ("custom", "interrupt.example.test"), ("managed", "interrupt.app.muni.dev") })
                db.Domains.Add(new Domain
                {
                    Id = $"sleep_interrupted_{id}", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                    ServiceName = "web", Hostname = host,
                    Kind = id == "managed" ? DomainBindingService.KindSelfrunSubdomain : DomainBindingService.KindCustomDomain,
                    DnsStatus = DomainBindingService.DnsVerified, ApplyStatus = DomainBindingService.ApplyApplied,
                    SslStatus = DomainBindingService.SslReady, Status = DomainBindingService.StatusActive,
                    TargetIp = "192.0.2.11", CreatedAt = now, UpdatedAt = now
                });
            await db.SaveChangesAsync();
            var dns = scope.ServiceProvider.GetRequiredService<FakeSleepDns>();
            dns.Records["interrupt.app.muni.dev"] = "192.0.2.11";
            dns.UpsertStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            dns.UpsertRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var patch = client.PatchAsync(
            $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}",
            JsonContent.Create(new { sleep = new { policy = new { enabled = true, revision = 0 } } }));
        await using var pending = _factory.Services.CreateAsyncScope();
        Task<bool>? disabling = null;
        {
            var dns = pending.ServiceProvider.GetRequiredService<FakeSleepDns>();
            try
            {
                await dns.UpsertStarted!.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var db = pending.ServiceProvider.GetRequiredService<SelfrunDbContext>();
                var address = await db.EnvironmentRetainedAddresses.AsNoTracking().SingleAsync(x => x.EnvironmentId == seed.AppId);
                Assert.Equal(EnvironmentRetainedAddressStates.Unassigned, address.State);
                Assert.Equal("provider-address-1", address.ProviderAddressId);
                Assert.Empty(await db.EnvironmentSleepSettings.Where(x => x.EnvironmentId == seed.AppId).ToListAsync());
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                disabling = Task.Run(() =>
                {
                    started.SetResult();
                    return pending.ServiceProvider.GetRequiredService<DeploymentPreparationService>().LockedAsync(
                        seed.AppId, async () =>
                    {
                        (await db.Domains.SingleAsync(x => x.Id == "sleep_interrupted_managed")).Status =
                            DomainBindingService.StatusDisabled;
                        return true;
                    }, CancellationToken.None);
                });
                await started.Task;
                await Task.WhenAny(disabling, Task.Delay(150));
                Assert.False(disabling.IsCompleted);
            }
            finally
            {
                dns.UpsertRelease!.TrySetResult(true);
            }
        }
        using var response = await patch;
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        Assert.True(await disabling!.WaitAsync(TimeSpan.FromSeconds(10)));
        await using var verify = _factory.Services.CreateAsyncScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.Equal("203.0.113.60", verify.ServiceProvider.GetRequiredService<FakeSleepDns>().Records["interrupt.app.muni.dev"]);
        Assert.Equal("203.0.113.60", (await verifyDb.Domains.SingleAsync(x => x.Id == "sleep_interrupted_managed")).TargetIp);
        Assert.Equal(DomainBindingService.StatusDisabled, (await verifyDb.Domains.SingleAsync(x => x.Id == "sleep_interrupted_managed")).Status);
        Assert.Equal(120, (await verifyDb.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == seed.AppId)).SleepAfterMinutes);
        Assert.Equal(0, verify.ServiceProvider.GetRequiredService<FakeAddressProvider>().AllocationCount);
    }

    [Fact]
    public async Task SleepEnableDoesNotRepointManagedDnsDisabledDuringAllocation()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_sleep_dns_race", "app_sleep_dns_race", now);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>().BindAsync(app, "p0", default);
            db.ServerInstances.Add(new ServerInstance
            {
                Id = "dns_race_server", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                Provider = "hetzner", ProviderServerId = "dns-race-server", IpAddress = "192.0.2.11",
                Region = "nbg1", Status = "active", BootstrapStatus = "ready", CreatedAt = now, UpdatedAt = now
            });
            foreach (var (id, host, kind) in new[]
            {
                ("dns_race_custom", "dns-race.example.test", DomainBindingService.KindCustomDomain),
                ("dns_race_managed", "dns-race.app.muni.dev", DomainBindingService.KindSelfrunSubdomain)
            })
                db.Domains.Add(new Domain
                {
                    Id = id, OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                    ServiceName = "web", Hostname = host, Kind = kind,
                    DnsStatus = DomainBindingService.DnsVerified, ApplyStatus = DomainBindingService.ApplyApplied,
                    SslStatus = DomainBindingService.SslReady, Status = DomainBindingService.StatusActive,
                    TargetIp = "192.0.2.11", CreatedAt = now, UpdatedAt = now
                });
            await db.SaveChangesAsync();
            var provider = scope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
            provider.AllocationStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.AllocationRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var patch = client.PatchAsync(
            $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}",
            JsonContent.Create(new { sleep = new { policy = new { enabled = true, revision = 0 } } }));
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var provider = scope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
            try
            {
                await provider.AllocationStarted!.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
                (await db.Domains.SingleAsync(x => x.Id == "dns_race_managed")).Status = DomainBindingService.StatusDisabled;
                await db.SaveChangesAsync();
            }
            finally
            {
                provider.AllocationRelease!.TrySetResult(true);
            }
        }

        using var response = await patch;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await using var verify = _factory.Services.CreateAsyncScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.Equal(0, verify.ServiceProvider.GetRequiredService<FakeSleepDns>().UpsertCalls);
        Assert.Equal(DomainBindingService.StatusDisabled, (await verifyDb.Domains.SingleAsync(x => x.Id == "dns_race_managed")).Status);
        var retained = await verifyDb.EnvironmentRetainedAddresses.SingleAsync(x => x.EnvironmentId == seed.AppId);
        Assert.Equal("provider-address-1", retained.ProviderAddressId);
        Assert.Equal(EnvironmentRetainedAddressStates.Failed, retained.State);
        Assert.Empty(await verifyDb.EnvironmentSleepSettings.Where(x => x.EnvironmentId == seed.AppId).ToListAsync());
    }

    [Fact]
    public async Task SleepEnableReusesAnUnassignedRetainedAddressWithARealProviderId()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_sleep_existing_address", "app_sleep_existing_address", now);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>()
                .BindAsync(app, "p0", default);
            var server = new ServerInstance
            {
                Id = "sleep_existing_address_server",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                Provider = "hetzner",
                ProviderServerId = "server-existing-address",
                IpAddress = "192.0.2.13",
                Region = "nbg1",
                Status = "active",
                BootstrapStatus = "ready",
                CreatedAt = now,
                UpdatedAt = now
            };
            db.ServerInstances.Add(server);
            db.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
            {
                Id = "sleep_existing_address",
                EnvironmentId = seed.AppId,
                OrganizationId = seed.OrganizationId,
                Provider = "hetzner",
                ProviderAccountId = (await db.ProviderAccounts.SingleAsync(x =>
                    x.OrganizationId == seed.OrganizationId && x.ProviderType == CloudProvider.Hetzner)).Id,
                ProviderAddressId = "provider-address-existing",
                Ipv4 = "203.0.113.62",
                Region = "nbg1",
                State = EnvironmentRetainedAddressStates.Unassigned,
                CreatedAt = now
            });
            db.Domains.Add(new Domain
            {
                Id = "sleep_existing_address_domain",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                ServiceName = "web",
                Hostname = "existing-address.example.test",
                Kind = DomainBindingService.KindCustomDomain,
                DnsStatus = DomainBindingService.DnsVerified,
                ApplyStatus = DomainBindingService.ApplyApplied,
                SslStatus = DomainBindingService.SslReady,
                Status = DomainBindingService.StatusActive,
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var url = $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}";
        using var response = await client.PatchAsync(url, JsonContent.Create(new
        {
            sleep = new { policy = new { enabled = true, revision = 0 } }
        }));
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var address = await verifyDb.EnvironmentRetainedAddresses.SingleAsync(x => x.EnvironmentId == seed.AppId);
        Assert.Equal(EnvironmentRetainedAddressStates.Assigned, address.State);
        Assert.Equal("provider-address-existing", address.ProviderAddressId);
        Assert.Equal("203.0.113.62", address.Ipv4);
        var assignedServer = await verifyDb.ServerInstances.SingleAsync(x => x.AppId == seed.AppId);
        Assert.Equal("203.0.113.62", assignedServer.IpAddress);
        var provider = verifyScope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
        Assert.Equal(0, provider.AllocationCount);
        Assert.Equal(0, provider.RetainCalls);
        Assert.Equal(1, provider.AssignmentCalls);
    }

    [Fact]
    public async Task ConcurrentFirstSleepEnablesShareOneRetainedAddressAllocationIntent()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_sleep_concurrent_address", "app_sleep_concurrent_address", now);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>()
                .BindAsync(app, "p0", default);
            db.ServerInstances.Add(new ServerInstance
            {
                Id = "sleep_concurrent_address_server",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                Provider = "hetzner",
                ProviderServerId = "server-concurrent-address",
                IpAddress = "192.0.2.14",
                Region = "nbg1",
                Status = "active",
                BootstrapStatus = "ready",
                CreatedAt = now,
                UpdatedAt = now
            });
            db.Domains.Add(new Domain
            {
                Id = "sleep_concurrent_address_domain",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                ServiceName = "web",
                Hostname = "concurrent-address.example.test",
                Kind = DomainBindingService.KindCustomDomain,
                DnsStatus = DomainBindingService.DnsVerified,
                ApplyStatus = DomainBindingService.ApplyApplied,
                SslStatus = DomainBindingService.SslReady,
                Status = DomainBindingService.StatusActive,
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();

            var provider = scope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
            provider.AllocationStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.AllocationRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        await using var firstScope = _factory!.Services.CreateAsyncScope();
        await using var secondScope = _factory.Services.CreateAsyncScope();
        var firstDb = firstScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var secondDb = secondScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var firstEnvironment = await firstDb.Apps.Include(x => x.SelectedPlan).ThenInclude(x => x!.ProviderAccount)
            .Include(x => x.Application).SingleAsync(x => x.Id == seed.AppId);
        var secondEnvironment = await secondDb.Apps.Include(x => x.SelectedPlan).ThenInclude(x => x!.ProviderAccount)
            .Include(x => x.Application).SingleAsync(x => x.Id == seed.AppId);
        var firstPolicy = new EnvironmentSleepPatchRequest(new EnvironmentSleepPolicyPatch(Enabled: true, Revision: 0));
        var secondPolicy = new EnvironmentSleepPatchRequest(new EnvironmentSleepPolicyPatch(Enabled: true, Revision: 0));
        var firstRequest = firstScope.ServiceProvider.GetRequiredService<EnvironmentSleepPolicyService>()
            .PreparePolicyPatchAsync(firstEnvironment, firstPolicy, CancellationToken.None);
        var allocationProvider = firstScope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
        await allocationProvider.AllocationStarted!.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondRequest = secondScope.ServiceProvider.GetRequiredService<EnvironmentSleepPolicyService>()
            .PreparePolicyPatchAsync(secondEnvironment, secondPolicy, CancellationToken.None);
        await Task.Delay(150);
        Assert.Equal(1, allocationProvider.RetainCalls);
        allocationProvider.AllocationRelease!.TrySetResult(true);
        await Task.WhenAll(firstRequest, secondRequest);

        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var address = await verifyDb.EnvironmentRetainedAddresses.SingleAsync(x => x.EnvironmentId == seed.AppId);
        Assert.Equal(EnvironmentRetainedAddressStates.Assigned, address.State);
        Assert.Equal("provider-address-1", address.ProviderAddressId);
        Assert.Equal(1, verifyScope.ServiceProvider.GetRequiredService<FakeAddressProvider>().AllocationCount);
        Assert.Equal(1, verifyScope.ServiceProvider.GetRequiredService<FakeAddressProvider>().RetainCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task StaleReservationAdmissionCannotAllocateAfterDeletion(bool parentDeletion, bool customDomain)
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_stale_reservation", "app_stale_reservation", now);
        await using var scope = _factory!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var app = await db.Apps.Include(x => x.Application).SingleAsync(x => x.Id == seed.AppId);
        await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>().BindAsync(app, "p0", default);
        db.ServerInstances.Add(new ServerInstance
        {
            Id = "stale_reservation_server", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
            Provider = "hetzner", ProviderServerId = "server-stale", IpAddress = "192.0.2.14", Region = "nbg1",
            Status = "active", BootstrapStatus = "ready", CreatedAt = now, UpdatedAt = now
        });
        db.Domains.Add(new Domain
        {
            Id = "stale_reservation_domain", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
            ServiceName = "web", Hostname = "stale.example.test", Kind = DomainBindingService.KindCustomDomain,
            DnsStatus = DomainBindingService.DnsVerified, ApplyStatus = DomainBindingService.ApplyApplied,
            SslStatus = DomainBindingService.SslReady, Status = DomainBindingService.StatusActive,
            CreatedAt = now, UpdatedAt = now
        });
        if (customDomain)
            db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
            {
                EnvironmentId = seed.AppId, SleepAfterMinutes = 120, PowerState = EnvironmentPowerStates.Awake,
                StateChangedAt = now, AddressMode = EnvironmentAddressModes.Dynamic
            });
        await db.SaveChangesAsync();
        await using var otherScope = _factory.Services.CreateAsyncScope();
        var otherDb = otherScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var held = await RetainedAddressAdmissionLock.AcquireAsync(otherDb, app.Id, default);
        var service = scope.ServiceProvider.GetRequiredService<EnvironmentSleepPolicyService>();
        var request = customDomain
            ? service.PrepareRetainedAddressForCustomDomainAsync(app, default)
            : service.PreparePolicyPatchAsync(app, new EnvironmentSleepPatchRequest(new EnvironmentSleepPolicyPatch(Enabled: true, Revision: 0)), default);
        if (parentDeletion)
            (await otherDb.Applications.SingleAsync(x => x.Id == seed.ApplicationId)).DeletionStatus = "queued";
        else
            (await otherDb.Apps.SingleAsync(x => x.Id == seed.AppId)).DeletionStatus = "queued";
        await otherDb.SaveChangesAsync();
        await held.DisposeAsync();
        await Assert.ThrowsAsync<EnvironmentSleepException>(() => request);
        await using var fresh = _factory.Services.CreateAsyncScope();
        Assert.Empty(await fresh.ServiceProvider.GetRequiredService<SelfrunDbContext>().EnvironmentRetainedAddresses
            .Where(x => x.EnvironmentId == seed.AppId).ToListAsync());
        Assert.Equal(0, fresh.ServiceProvider.GetRequiredService<FakeAddressProvider>().RetainCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DeletionCompletesBeforeWaitingReservationCanDispatch(bool customDomain, bool parentDeletion)
    {
        await _factory!.DisposeAsync();
        await using var sharedDatabase = new SqliteConnection($"Data Source=deletion-admission-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        await sharedDatabase.OpenAsync();
        _factory = new AppApiFactory(sharedDatabase, independentConnections: true);
        _factory.CreateClient().Dispose();
        await using (var setup = _factory.Services.CreateAsyncScope())
            await setup.ServiceProvider.GetRequiredService<SelfrunDbContext>().Database.EnsureCreatedAsync();
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_deletion_admission", "app_deletion_admission", now);
        await using var admissionScope = _factory.Services.CreateAsyncScope();
        var admissionDb = admissionScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var app = await admissionDb.Apps.Include(x => x.Application).SingleAsync(x => x.Id == seed.AppId);
        await admissionScope.ServiceProvider.GetRequiredService<ProviderCatalogService>().BindAsync(app, "p0", default);
        var plan = await admissionDb.ProviderPlans.SingleAsync(x => x.Id == app.PlanId);
        (await admissionDb.ProviderAccounts.SingleAsync(x => x.Id == plan.ProviderAccountId)).ProviderType = CloudProvider.DigitalOcean;
        admissionDb.ServerInstances.Add(new ServerInstance
        {
            Id = "deletion_admission_server", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
            ProviderAccountId = plan.ProviderAccountId, Provider = "digitalocean", ProviderServerId = "600",
            IpAddress = "192.0.2.14", Region = "nbg1", Status = "active", BootstrapStatus = "ready",
            CreatedAt = now, UpdatedAt = now
        });
        admissionDb.Domains.Add(new Domain
        {
            Id = "deletion_admission_domain", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
            ServiceName = "web", Hostname = "deletion-admission.example.test", Kind = DomainBindingService.KindCustomDomain,
            DnsStatus = DomainBindingService.DnsVerified, ApplyStatus = DomainBindingService.ApplyApplied,
            SslStatus = DomainBindingService.SslReady, Status = DomainBindingService.StatusActive,
            CreatedAt = now, UpdatedAt = now
        });
        if (customDomain)
            admissionDb.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
            {
                EnvironmentId = seed.AppId, SleepAfterMinutes = 120, PowerState = EnvironmentPowerStates.Awake,
                StateChangedAt = now, AddressMode = EnvironmentAddressModes.Dynamic
            });
        await admissionDb.SaveChangesAsync();
        var handler = new BlockingDigitalOceanDeletionHandler();
        var provider = new DigitalOceanClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.digitalocean.com/v2/") },
            new DigitalOceanOptions { ApiToken = "fixture" });
        ((FakeAddressProviderAccountFactory)admissionScope.ServiceProvider.GetRequiredService<ProviderAccountClientFactory>()).ProviderOverride = provider;
        await using var workerScope = _factory.Services.CreateAsyncScope();
        var workerDb = workerScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        (await workerDb.Apps.SingleAsync(x => x.Id == seed.AppId)).DeletionStatus = "queued";
        if (parentDeletion)
            (await workerDb.Applications.SingleAsync(x => x.Id == seed.ApplicationId)).DeletionStatus = "queued";
        await workerDb.SaveChangesAsync();
        var processor = new AppDeletionProcessor(workerDb, _ => provider,
            workerScope.ServiceProvider.GetRequiredService<ICloudflareDnsClient>(), NullLogger<AppDeletionProcessor>.Instance,
            accountClients: workerScope.ServiceProvider.GetRequiredService<ProviderAccountClientFactory>());
        var deletion = processor.ProcessNextAsync(default);
        await handler.DeletionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var service = admissionScope.ServiceProvider.GetRequiredService<EnvironmentSleepPolicyService>();
        var request = customDomain
            ? service.PrepareRetainedAddressForCustomDomainAsync(app, default)
            : service.PreparePolicyPatchAsync(app, new EnvironmentSleepPatchRequest(new EnvironmentSleepPolicyPatch(Enabled: true, Revision: 0)), default);
        try
        {
            await Task.Delay(150);
            Assert.False(request.IsCompleted);
        }
        finally { handler.DeletionRelease.TrySetResult(true); }
        Assert.True(await deletion.WaitAsync(TimeSpan.FromSeconds(10)));
        await Assert.ThrowsAsync<EnvironmentSleepException>(() => request);
        await using var verify = _factory.Services.CreateAsyncScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.False(await verifyDb.Apps.AnyAsync(x => x.Id == seed.AppId));
        if (parentDeletion) Assert.False(await verifyDb.Applications.AnyAsync(x => x.Id == seed.ApplicationId));
        Assert.Empty(await verifyDb.EnvironmentRetainedAddresses.Where(x => x.EnvironmentId == seed.AppId).ToListAsync());
        Assert.DoesNotContain(handler.Requests, path => path.Contains("reserved_ips", StringComparison.Ordinal));
    }

    private sealed class BlockingDigitalOceanDeletionHandler : HttpMessageHandler
    {
        private bool _deleted;
        public TaskCompletionSource<bool> DeletionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> DeletionRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.Method == HttpMethod.Delete)
            {
                DeletionStarted.TrySetResult(true);
                await DeletionRelease.Task.WaitAsync(ct);
                _deleted = true;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (_deleted) return new HttpResponseMessage(HttpStatusCode.NotFound);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"droplet":{"id":600,"status":"active"}}""", System.Text.Encoding.UTF8, "application/json")
            };
        }
    }

    [Fact]
    public async Task ConcurrentCustomDomainAndPolicyAdmissionsShareRetainedAddressOwnership()
    {
        await _factory!.DisposeAsync();
        await using var sharedDatabase = new SqliteConnection(
            $"Data Source=cross-admission-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        await sharedDatabase.OpenAsync();
        _factory = new AppApiFactory(sharedDatabase, independentConnections: true);
        _factory.CreateClient().Dispose();
        await using (var setup = _factory.Services.CreateAsyncScope())
            await setup.ServiceProvider.GetRequiredService<SelfrunDbContext>().Database.EnsureCreatedAsync();

        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_cross_admission", "app_cross_admission", now);
        const string token = "mc-domain-verification=cross-admission";
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>().BindAsync(app, "p0", default);
            db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
            {
                EnvironmentId = seed.AppId, SleepAfterMinutes = 120, AddressMode = EnvironmentAddressModes.Dynamic,
                Revision = 0, PowerState = EnvironmentPowerStates.Awake, StateChangedAt = now
            });
            db.ServerInstances.Add(new ServerInstance
            {
                Id = "cross_admission_server", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                Provider = "hetzner", ProviderAccountId = $"provider_{seed.OrganizationId}_Hetzner",
                ProviderServerId = "cross-admission-server", IpAddress = "192.0.2.21", Region = "nbg1",
                Status = "active", BootstrapStatus = "ready", CreatedAt = now, UpdatedAt = now
            });
            db.CustomDomainRegistrations.Add(new CustomDomainRegistration
            {
                Id = "cross_admission_registration", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                Hostname = "cross-admission.example.test", VerificationToken = token,
                Status = DomainBindingService.DnsVerified, LastCheckedAt = now, CreatedAt = now, UpdatedAt = now
            });
            db.Deployments.Add(new Deployment
            {
                Id = "cross_admission_deployment", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                Database = DatabaseMode.Sqlite, Status = DeploymentStatus.Succeeded, CreatedAt = now, UpdatedAt = now,
                Services = [new DeploymentService
                {
                    Id = "cross_admission_service", Name = "web", Image = "example/web:1", Port = 8080,
                    Public = true, Path = "/", HealthPath = "/health"
                }]
            });
            await db.SaveChangesAsync();
            scope.ServiceProvider.GetRequiredService<FakeCustomDomainDnsResolver>().Token = token;
            var provider = scope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
            provider.AllocationStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.AllocationRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var domainUrl = $"/api/domains?appId={seed.AppId}";
        var environmentUrl = $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}";
        var domainRequest = new { serviceName = "web", hostname = "cross-admission.example.test" };
        var domainTask = client.PostAsJsonAsync(domainUrl, domainRequest);
        await using var waiting = _factory.Services.CreateAsyncScope();
        var providerWhileWaiting = waiting.ServiceProvider.GetRequiredService<FakeAddressProvider>();
        Task<HttpResponseMessage>? policyTask = null;
        try
        {
            await providerWhileWaiting.AllocationStarted!.Task.WaitAsync(TimeSpan.FromSeconds(5));
            policyTask = client.PatchAsync(environmentUrl, JsonContent.Create(new
            {
                sleep = new { policy = new { sleepAfterMinutes = 60, revision = 0 } }
            }));
            await Task.WhenAny(policyTask, Task.Delay(150));
            Assert.False(policyTask.IsCompleted);
            Assert.Equal(1, providerWhileWaiting.AllocationCount);
        }
        finally
        {
            providerWhileWaiting.AllocationRelease!.TrySetResult(true);
        }

        using var domainResponse = await domainTask;
        using var policyResponse = await policyTask!;
        Assert.True(domainResponse.StatusCode is HttpStatusCode.Created or HttpStatusCode.Conflict,
            await domainResponse.Content.ReadAsStringAsync());
        Assert.True(policyResponse.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict,
            await policyResponse.Content.ReadAsStringAsync());
        if (domainResponse.StatusCode == HttpStatusCode.Conflict)
        {
            using var retry = await client.PostAsJsonAsync(domainUrl, domainRequest);
            Assert.True(retry.StatusCode == HttpStatusCode.Created, await retry.Content.ReadAsStringAsync());
        }
        if (policyResponse.StatusCode == HttpStatusCode.Conflict)
        {
            var environment = (await client.GetFromJsonAsync<ApplicationEnvironmentResponse>(environmentUrl))!;
            using var retry = await client.PatchAsync(environmentUrl, JsonContent.Create(new
            {
                sleep = new { policy = new { sleepAfterMinutes = 60, revision = environment.Sleep!.Policy.Revision } }
            }));
            Assert.True(retry.StatusCode == HttpStatusCode.OK, await retry.Content.ReadAsStringAsync());
        }

        await using var verify = _factory.Services.CreateAsyncScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var address = await verifyDb.EnvironmentRetainedAddresses.SingleAsync(x => x.EnvironmentId == seed.AppId);
        Assert.Equal("provider-address-1", address.ProviderAddressId);
        Assert.Equal(EnvironmentRetainedAddressStates.Assigned, address.State);
        Assert.Equal(1, verify.ServiceProvider.GetRequiredService<FakeAddressProvider>().AllocationCount);
        Assert.Equal(1, verify.ServiceProvider.GetRequiredService<FakeAddressProvider>().RetainCalls);
        Assert.Equal(60, (await verifyDb.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == seed.AppId)).SleepAfterMinutes);
        Assert.True(await verifyDb.Domains.AnyAsync(x => x.AppId == seed.AppId && x.Hostname == "cross-admission.example.test"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealProviderHttpDistinguishesUnsentCredentialsFromAmbiguousDispatch(bool lostResponse)
    {
        await _factory!.DisposeAsync();
        _factory = new AppApiFactory(_connection, realCredentialFactory: true);
        _factory.CreateClient().Dispose();
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_http_dispatch", "app_http_dispatch", now);
        var handler = new SyntheticDigitalOceanAllocationHandler { LoseCreateResponse = lostResponse };
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var openBao = scope.ServiceProvider.GetRequiredService<SyntheticOpenBaoHandler>();
            openBao.Malformed = false;
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>().BindAsync(app, "p0", default);
            var plan = await db.ProviderPlans.SingleAsync(x => x.Id == app.PlanId);
            (await db.ProviderAccounts.SingleAsync(x => x.Id == plan.ProviderAccountId)).ProviderType = CloudProvider.DigitalOcean;
            db.ServerInstances.Add(new ServerInstance
            {
                Id = "http_dispatch_server", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                Provider = "digitalocean", ProviderAccountId = plan.ProviderAccountId, ProviderServerId = "600",
                IpAddress = "192.0.2.11", Region = "nyc1", Status = "active", BootstrapStatus = "ready",
                CreatedAt = now, UpdatedAt = now
            });
            db.Domains.Add(new Domain
            {
                Id = "http_dispatch_domain", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                ServiceName = "web", Hostname = "http-dispatch.example.test", Kind = DomainBindingService.KindCustomDomain,
                DnsStatus = DomainBindingService.DnsVerified, ApplyStatus = DomainBindingService.ApplyApplied,
                SslStatus = DomainBindingService.SslReady, Status = DomainBindingService.StatusActive,
                CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync();
            var registry = (SnapshotTestProviderRegistry)scope.ServiceProvider.GetRequiredService<IVpsProviderRegistry>();
            registry.ProviderOverride = new DigitalOceanClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.digitalocean.com/v2/") },
                new DigitalOceanOptions { ApiToken = "synthetic" });
            openBao.Malformed = !lostResponse;
        }

        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var url = $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}";
        using var first = await client.PatchAsync(url, JsonContent.Create(new { sleep = new { policy = new { enabled = true, revision = 0 } } }));
        Assert.Equal(lostResponse ? HttpStatusCode.Conflict : HttpStatusCode.ServiceUnavailable, first.StatusCode);
        var firstProviderRequests = handler.Requests.Count;
        string? firstErrorCode;
        await using (var fresh = _factory.Services.CreateAsyncScope())
        {
            var db = fresh.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var address = await db.EnvironmentRetainedAddresses.AsNoTracking().SingleAsync(x => x.EnvironmentId == seed.AppId);
            Assert.StartsWith("pending:", address.ProviderAddressId);
            firstErrorCode = address.LastErrorCode;
            if (!lostResponse) Assert.Empty(handler.Requests);
            fresh.ServiceProvider.GetRequiredService<SyntheticOpenBaoHandler>().Malformed = false;
        }

        using var retry = await client.PatchAsync(url, JsonContent.Create(new { sleep = new { policy = new { enabled = true, revision = 0 } } }));
        Assert.Equal(lostResponse ? HttpStatusCode.Conflict : HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(lostResponse ? "provider_http_error" : "allocation_not_dispatched", firstErrorCode);
        await using var verify = _factory.Services.CreateAsyncScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var persisted = await verifyDb.EnvironmentRetainedAddresses.AsNoTracking().SingleAsync(x => x.EnvironmentId == seed.AppId);
        Assert.Equal(1, handler.Requests.Count(x => x == "POST /v2/reserved_ips"));
        if (lostResponse)
        {
            Assert.Equal(firstProviderRequests, handler.Requests.Count);
            Assert.StartsWith("pending:", persisted.ProviderAddressId);
            Assert.Equal("allocation_outcome_unknown", persisted.LastErrorCode);
            Assert.Empty(await verifyDb.EnvironmentSleepSettings.Where(x => x.EnvironmentId == seed.AppId).ToListAsync());
        }
        else
        {
            Assert.Equal("203.0.113.60", persisted.ProviderAddressId);
            Assert.Equal(EnvironmentRetainedAddressStates.Assigned, persisted.State);
            Assert.Equal(120, (await verifyDb.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == seed.AppId)).SleepAfterMinutes);
        }
    }

    [Fact]
    public async Task MalformedOpenBaoCredentialsBeforeDispatchRemainRetryable()
    {
        await _factory!.DisposeAsync();
        _factory = new AppApiFactory(_connection, realCredentialFactory: true);
        _factory.CreateClient().Dispose();
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_openbao_retry", "app_openbao_retry", now);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var openBao = scope.ServiceProvider.GetRequiredService<SyntheticOpenBaoHandler>();
            openBao.Malformed = false;
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>().BindAsync(app, "p0", default);
            db.ServerInstances.Add(new ServerInstance
            {
                Id = "openbao_retry_server", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                Provider = "hetzner", ProviderServerId = "openbao-retry-server", IpAddress = "192.0.2.11",
                Region = "nbg1", Status = "active", BootstrapStatus = "ready", CreatedAt = now, UpdatedAt = now
            });
            db.Domains.Add(new Domain
            {
                Id = "openbao_retry_domain", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                ServiceName = "web", Hostname = "openbao-retry.example.test",
                Kind = DomainBindingService.KindCustomDomain, DnsStatus = DomainBindingService.DnsVerified,
                ApplyStatus = DomainBindingService.ApplyApplied, SslStatus = DomainBindingService.SslReady,
                Status = DomainBindingService.StatusActive, CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync();
            openBao.Malformed = true;
        }

        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var url = $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}";
        using var failed = await client.PatchAsync(url, JsonContent.Create(new
        {
            sleep = new { policy = new { enabled = true, revision = 0 } }
        }));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var address = await db.EnvironmentRetainedAddresses.AsNoTracking().SingleAsync(x => x.EnvironmentId == seed.AppId);
            Assert.Equal("allocation_not_dispatched", address.LastErrorCode);
            Assert.Equal(0, scope.ServiceProvider.GetRequiredService<FakeAddressProvider>().AllocationCount);
            scope.ServiceProvider.GetRequiredService<SyntheticOpenBaoHandler>().Malformed = false;
        }

        using var retry = await client.PatchAsync(url, JsonContent.Create(new
        {
            sleep = new { policy = new { enabled = true, revision = 0 } }
        }));
        Assert.True(retry.StatusCode == HttpStatusCode.OK, await retry.Content.ReadAsStringAsync());
        await using var verify = _factory.Services.CreateAsyncScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var retained = await verifyDb.EnvironmentRetainedAddresses.AsNoTracking().SingleAsync(x => x.EnvironmentId == seed.AppId);
        Assert.Equal("provider-address-1", retained.ProviderAddressId);
        Assert.Equal(EnvironmentRetainedAddressStates.Assigned, retained.State);
        Assert.Equal(1, verify.ServiceProvider.GetRequiredService<FakeAddressProvider>().AllocationCount);
        Assert.Equal(120, (await verifyDb.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == seed.AppId)).SleepAfterMinutes);
    }

    [Fact]
    public async Task UnexpectedProviderFactoryFailureBeforeDispatchLeavesRetryableIntent()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_factory_retry", "app_factory_retry", now);
        await using (var setup = _factory!.Services.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await setup.ServiceProvider.GetRequiredService<ProviderCatalogService>().BindAsync(app, "p0", default);
            db.ServerInstances.Add(new ServerInstance
            {
                Id = "factory_retry_server", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                Provider = "hetzner", ProviderServerId = "factory-retry-server", IpAddress = "192.0.2.11",
                Region = "nbg1", Status = "active", BootstrapStatus = "ready", CreatedAt = now, UpdatedAt = now
            });
            db.Domains.Add(new Domain
            {
                Id = "factory_retry_domain", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                ServiceName = "web", Hostname = "factory-retry.example.test",
                Kind = DomainBindingService.KindCustomDomain, DnsStatus = DomainBindingService.DnsVerified,
                ApplyStatus = DomainBindingService.ApplyApplied, SslStatus = DomainBindingService.SslReady,
                Status = DomainBindingService.StatusActive, CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        await using var first = _factory!.Services.CreateAsyncScope();
        var factory = (FakeAddressProviderAccountFactory)first.ServiceProvider.GetRequiredService<ProviderAccountClientFactory>();
        factory.CreateStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.CreateRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.FailureBeforeDispatch = new FormatException("Synthetic credential format failure.");
        var db1 = first.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var app1 = await db1.Apps.Include(x => x.SelectedPlan).ThenInclude(x => x!.ProviderAccount)
            .Include(x => x.Application).SingleAsync(x => x.Id == seed.AppId);
        var policy = new EnvironmentSleepPatchRequest(new EnvironmentSleepPolicyPatch(Enabled: true, Revision: 0));
        var attempt = first.ServiceProvider.GetRequiredService<EnvironmentSleepPolicyService>()
            .PreparePolicyPatchAsync(app1, policy, CancellationToken.None);
        try
        {
            await factory.CreateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using var pending = _factory.Services.CreateAsyncScope();
            var pendingDb = pending.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var pendingAddress = await pendingDb.EnvironmentRetainedAddresses.AsNoTracking().SingleAsync(x => x.EnvironmentId == seed.AppId);
            Assert.Equal("allocation_not_dispatched", pendingAddress.LastErrorCode);
            Assert.Equal(EnvironmentRetainedAddressStates.Unassigned, pendingAddress.State);
        }
        finally
        {
            factory.CreateRelease.TrySetResult(true);
        }
        await Assert.ThrowsAsync<FormatException>(() => attempt);
        factory.FailureBeforeDispatch = null;
        factory.CreateRelease = null;

        await using var retry = _factory.Services.CreateAsyncScope();
        var retryDb = retry.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var app2 = await retryDb.Apps.Include(x => x.SelectedPlan).ThenInclude(x => x!.ProviderAccount)
            .Include(x => x.Application).SingleAsync(x => x.Id == seed.AppId);
        await retry.ServiceProvider.GetRequiredService<EnvironmentSleepPolicyService>()
            .PreparePolicyPatchAsync(app2, policy, CancellationToken.None);
        await using var verify = _factory.Services.CreateAsyncScope();
        var persisted = await verify.ServiceProvider.GetRequiredService<SelfrunDbContext>()
            .EnvironmentRetainedAddresses.AsNoTracking().SingleAsync(x => x.EnvironmentId == seed.AppId);
        Assert.Equal("provider-address-1", persisted.ProviderAddressId);
        Assert.Equal(EnvironmentRetainedAddressStates.Assigned, persisted.State);
        Assert.Equal(1, verify.ServiceProvider.GetRequiredService<FakeAddressProvider>().AllocationCount);
    }

    [Theory]
    [InlineData("allocation")]
    [InlineData("assignment")]
    [InlineData("dns")]
    [InlineData("credentials")]
    [InlineData("credentials_after_dispatch")]
    public async Task RetainedAddressEnableRecoversProviderFailuresOnRetry(string failureStage)
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_sleep_address_retry", "app_sleep_address_retry", now);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>()
                .BindAsync(app, "p0", default);
            db.Domains.Add(new Domain
            {
                Id = "sleep_retry_custom_domain",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                ServiceName = "web",
                Hostname = "retry.example.test",
                Kind = DomainBindingService.KindCustomDomain,
                DnsStatus = DomainBindingService.DnsVerified,
                ApplyStatus = DomainBindingService.ApplyApplied,
                SslStatus = DomainBindingService.SslReady,
                Status = DomainBindingService.StatusActive,
                CreatedAt = now,
                UpdatedAt = now
            });
            db.Domains.Add(new Domain
            {
                Id = "sleep_retry_managed_domain",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                ServiceName = "web",
                Hostname = "retry.app.muni.dev",
                Kind = DomainBindingService.KindSelfrunSubdomain,
                DnsStatus = DomainBindingService.DnsVerified,
                ApplyStatus = DomainBindingService.ApplyApplied,
                SslStatus = DomainBindingService.SslReady,
                Status = DomainBindingService.StatusActive,
                CreatedAt = now,
                UpdatedAt = now
            });
            db.ServerInstances.Add(new ServerInstance
            {
                Id = "sleep_retry_server",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                Provider = "hetzner",
                ProviderServerId = "server-retry",
                IpAddress = "192.0.2.11",
                Region = "nbg1",
                Status = "active",
                BootstrapStatus = "ready",
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
            var fakeProvider = scope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
            fakeProvider.FailAfterFirstAllocation = failureStage == "allocation";
            fakeProvider.FailCredentialsAfterFirstAllocation = failureStage == "credentials_after_dispatch";
            fakeProvider.FailAfterFirstAssignment = failureStage == "assignment";
            scope.ServiceProvider.GetRequiredService<FakeSleepDns>().FailAfterFirstUpsert = failureStage == "dns";
            ((FakeAddressProviderAccountFactory)scope.ServiceProvider.GetRequiredService<ProviderAccountClientFactory>())
                .CredentialsAvailable = failureStage != "credentials";
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var url = $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}";
        var policy = JsonContent.Create(new
        {
            sleep = new { policy = new { enabled = true, revision = 0 } }
        });

        using var failed = await client.PatchAsync(url, policy);
        Assert.Equal(failureStage is "credentials" or "credentials_after_dispatch"
            ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Conflict, failed.StatusCode);
        var failedBody = await failed.Content.ReadAsStringAsync();
        await using (var failureScope = _factory.Services.CreateAsyncScope())
        {
            var db = failureScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var address = await db.EnvironmentRetainedAddresses.SingleOrDefaultAsync(x => x.EnvironmentId == seed.AppId);
            Assert.True(address is not null, failedBody);
            Assert.Equal(EnvironmentRetainedAddressStates.Failed, address.State);
            Assert.False(string.IsNullOrWhiteSpace(address.AllocationIntentId));
            Assert.Equal(failureStage switch
            {
                "credentials" => "allocation_not_dispatched",
                "credentials_after_dispatch" => "provider_credentials_unavailable",
                "dns" => "address_reservation_failed",
                _ => "provider_http_error"
            }, address.LastErrorCode);
            Assert.Equal(failureStage is "allocation" or "credentials" or "credentials_after_dispatch",
                address.ProviderAddressId.StartsWith("pending:", StringComparison.Ordinal));
            Assert.Empty(await db.EnvironmentSleepSettings.Where(x => x.EnvironmentId == seed.AppId).ToListAsync());
            if (failureStage == "credentials")
            {
                var fake = failureScope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
                Assert.Equal(0, fake.AllocationCount);
                fake.AllocationStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                fake.AllocationRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
                ((FakeAddressProviderAccountFactory)failureScope.ServiceProvider.GetRequiredService<ProviderAccountClientFactory>())
                    .CredentialsAvailable = true;
            }
        }

        if (failureStage is "allocation" or "credentials_after_dispatch")
        {
            using var ambiguousRetry = await client.PatchAsync(url, JsonContent.Create(new
            {
                sleep = new { policy = new { enabled = true, revision = 0 } }
            }));
            Assert.Equal(HttpStatusCode.Conflict, ambiguousRetry.StatusCode);
            await ReconcileSyntheticAllocationAsync(seed);
        }

        var retryTask = client.PatchAsync(url, JsonContent.Create(new
        {
            sleep = new { policy = new { enabled = true, revision = 0 } }
        }));
        if (failureStage == "credentials")
        {
            await using var pendingScope = _factory.Services.CreateAsyncScope();
            var fake = pendingScope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
            try
            {
                await fake.AllocationStarted!.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var pendingDb = pendingScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
                var pending = await pendingDb.EnvironmentRetainedAddresses.AsNoTracking()
                    .SingleAsync(x => x.EnvironmentId == seed.AppId);
                Assert.Equal(EnvironmentRetainedAddressStates.Unassigned, pending.State);
                Assert.Null(pending.LastErrorCode);
                Assert.StartsWith("pending:", pending.ProviderAddressId);
            }
            finally
            {
                fake.AllocationRelease!.TrySetResult(true);
            }
        }
        using var retried = await retryTask;
        Assert.True(retried.StatusCode == HttpStatusCode.OK, await retried.Content.ReadAsStringAsync());
        var enabled = (await retried.Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>())!;
        Assert.Equal(120, enabled.Sleep!.Policy.SleepAfterMinutes);
        Assert.Equal(1, enabled.Sleep.Policy.Revision);
        Assert.Equal("assigned", enabled.Sleep.RetainedAddress!.State);
        Assert.Equal("203.0.113.60", enabled.Sleep.RetainedAddress.Ipv4);

        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var provider = verifyScope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
        Assert.Equal(1, provider.RetainCalls);
        Assert.Equal(1, provider.AllocationCount);
        Assert.Equal("server-retry", provider.AssignedServerId);
        Assert.Equal(failureStage == "dns" ? 2 : 1,
            verifyScope.ServiceProvider.GetRequiredService<FakeSleepDns>().UpsertCalls);
        Assert.Equal("203.0.113.60",
            verifyScope.ServiceProvider.GetRequiredService<FakeSleepDns>().Records["retry.app.muni.dev"]);
        var addressAfterRetry = await verifyDb.EnvironmentRetainedAddresses.SingleAsync(x => x.EnvironmentId == seed.AppId);
        Assert.Equal(EnvironmentRetainedAddressStates.Assigned, addressAfterRetry.State);
        Assert.Equal("provider-address-1", addressAfterRetry.ProviderAddressId);
        Assert.Null(addressAfterRetry.LastErrorCode);
        Assert.Equal(120, (await verifyDb.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == seed.AppId)).SleepAfterMinutes);
        Assert.Equal("203.0.113.60", (await verifyDb.ServerInstances.SingleAsync(x => x.AppId == seed.AppId)).IpAddress);
    }

    [Theory]
    [InlineData("verification_lost")]
    [InlineData("more_specific_owner")]
    public async Task CustomDomainReservationRejectsOwnershipLostDuringProviderAllocation(string change)
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_custom_ownership_race", "app_custom_ownership_race", now);
        var foreign = await SeedAsync("org_custom_ownership_foreign", "app_custom_ownership_foreign", now);
        const string token = "mc-domain-verification=ownership-race";
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>().BindAsync(app, "p0", default);
            db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
            {
                EnvironmentId = seed.AppId, SleepAfterMinutes = 120, AddressMode = EnvironmentAddressModes.Dynamic,
                Revision = 0, PowerState = EnvironmentPowerStates.Awake, StateChangedAt = now
            });
            db.ServerInstances.Add(new ServerInstance
            {
                Id = "ownership_race_server", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                Provider = "hetzner", ProviderAccountId = $"provider_{seed.OrganizationId}_Hetzner",
                ProviderServerId = "server-ownership-race", IpAddress = "192.0.2.21", Region = "nbg1",
                Status = "active", BootstrapStatus = "ready", CreatedAt = now, UpdatedAt = now
            });
            db.CustomDomainRegistrations.Add(new CustomDomainRegistration
            {
                Id = "ownership_race_registration", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                Hostname = "example.test", VerificationToken = token,
                Status = DomainBindingService.DnsVerified, LastCheckedAt = now, CreatedAt = now, UpdatedAt = now
            });
            db.Deployments.Add(new Deployment
            {
                Id = "ownership_race_deployment", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                Database = DatabaseMode.Sqlite, Status = DeploymentStatus.Succeeded, CreatedAt = now, UpdatedAt = now,
                Services = [new DeploymentService
                {
                    Id = "ownership_race_service", Name = "web", Image = "example/web:1", Port = 8080,
                    Public = true, Path = "/", HealthPath = "/health"
                }]
            });
            await db.SaveChangesAsync();
            scope.ServiceProvider.GetRequiredService<FakeCustomDomainDnsResolver>().Token = token;
            var provider = scope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
            provider.AllocationStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.AllocationRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var pending = client.PostAsJsonAsync($"/api/domains?appId={seed.AppId}",
            new { serviceName = "web", hostname = "ownership-race.example.test" });
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var provider = scope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
            try
            {
                await provider.AllocationStarted!.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
                if (change == "verification_lost")
                {
                    var registration = await db.CustomDomainRegistrations.SingleAsync(x => x.Id == "ownership_race_registration");
                    registration.Status = "pending";
                    registration.LastCheckedAt = null;
                }
                else
                {
                    db.CustomDomainRegistrations.Add(new CustomDomainRegistration
                    {
                        Id = "ownership_race_foreign_registration", OrganizationId = foreign.OrganizationId,
                        AppId = foreign.AppId, Hostname = "ownership-race.example.test",
                        VerificationToken = "mc-domain-verification=foreign", Status = DomainBindingService.DnsVerified,
                        LastCheckedAt = now, CreatedAt = now, UpdatedAt = now
                    });
                }
                await db.SaveChangesAsync();
            }
            finally
            {
                provider.AllocationRelease!.TrySetResult(true);
            }
        }
        using var response = await pending;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await using var verify = _factory.Services.CreateAsyncScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.False(await verifyDb.Domains.AnyAsync(x => x.Hostname == "ownership-race.example.test"));
        var settings = await verifyDb.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == seed.AppId);
        Assert.Equal(EnvironmentAddressModes.Dynamic, settings.AddressMode);
        Assert.Equal(0, settings.Revision);
        var address = await verifyDb.EnvironmentRetainedAddresses.SingleAsync(x => x.EnvironmentId == seed.AppId);
        Assert.Equal(EnvironmentRetainedAddressStates.Assigned, address.State);
        Assert.Equal("provider-address-1", address.ProviderAddressId);
        Assert.False(string.IsNullOrWhiteSpace(address.AllocationIntentId));
        Assert.Equal(1, verify.ServiceProvider.GetRequiredService<FakeAddressProvider>().AllocationCount);

        if (change == "verification_lost")
        {
            var registration = await verifyDb.CustomDomainRegistrations.SingleAsync(x => x.Id == "ownership_race_registration");
            registration.Status = DomainBindingService.DnsVerified;
            registration.LastCheckedAt = now;
        }
        else
        {
            verifyDb.CustomDomainRegistrations.Remove(
                await verifyDb.CustomDomainRegistrations.SingleAsync(x => x.Id == "ownership_race_foreign_registration"));
        }
        await verifyDb.SaveChangesAsync();
        using var retry = await client.PostAsJsonAsync($"/api/domains?appId={seed.AppId}",
            new { serviceName = "web", hostname = "ownership-race.example.test" });
        Assert.True(retry.StatusCode == HttpStatusCode.Created, await retry.Content.ReadAsStringAsync());
        await using var retryScope = _factory.Services.CreateAsyncScope();
        var retryDb = retryScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.Equal("provider-address-1",
            (await retryDb.EnvironmentRetainedAddresses.SingleAsync(x => x.EnvironmentId == seed.AppId)).ProviderAddressId);
        Assert.Equal(1, retryScope.ServiceProvider.GetRequiredService<FakeAddressProvider>().AllocationCount);
    }

    [Theory]
    [InlineData("lost_response")]
    [InlineData("malformed_response")]
    [InlineData("assignment")]
    [InlineData("dns")]
    public async Task CustomDomainReservationRecoverySurvivesPreparationFailureAndUsesFreshContext(string failureStage)
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync($"org_custom_reservation_{failureStage}", $"app_custom_reservation_{failureStage}", now);
        const string verificationToken = "mc-domain-verification=test-token";
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>()
                .BindAsync(app, "p0", default);
            db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
            {
                EnvironmentId = seed.AppId,
                SleepAfterMinutes = 120,
                AddressMode = EnvironmentAddressModes.Dynamic,
                Revision = 0,
                PowerState = EnvironmentPowerStates.Awake,
                StateChangedAt = now
            });
            db.ServerInstances.Add(new ServerInstance
            {
                Id = $"custom_reservation_server_{failureStage}",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                Provider = "hetzner",
                ProviderAccountId = $"provider_{seed.OrganizationId}_Hetzner",
                ProviderServerId = "server-custom-reservation",
                IpAddress = "192.0.2.21",
                Region = "nbg1",
                Status = "active",
                BootstrapStatus = "ready",
                CreatedAt = now,
                UpdatedAt = now
            });
            db.Domains.Add(new Domain
            {
                Id = $"custom_reservation_managed_domain_{failureStage}",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                ServiceName = "web",
                Hostname = "custom-reservation.app.muni.dev",
                Kind = DomainBindingService.KindSelfrunSubdomain,
                DnsStatus = DomainBindingService.DnsVerified,
                ApplyStatus = DomainBindingService.ApplyApplied,
                SslStatus = DomainBindingService.SslReady,
                Status = DomainBindingService.StatusActive,
                CreatedAt = now,
                UpdatedAt = now
            });
            db.CustomDomainRegistrations.Add(new CustomDomainRegistration
            {
                Id = $"custom_reservation_registration_{failureStage}",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                Hostname = "recovery.example.test",
                VerificationToken = verificationToken,
                Status = DomainBindingService.DnsVerified,
                LastCheckedAt = now,
                CreatedAt = now,
                UpdatedAt = now
            });
            db.Deployments.Add(new Deployment
            {
                Id = $"custom_reservation_deployment_{failureStage}",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                Database = DatabaseMode.Sqlite,
                Status = DeploymentStatus.Succeeded,
                CreatedAt = now,
                UpdatedAt = now,
                Services =
                [
                    new DeploymentService
                    {
                        Id = $"custom_reservation_service_{failureStage}",
                        Name = "web",
                        Image = "example/web:1",
                        Port = 8080,
                        Public = true,
                        Path = "/",
                        HealthPath = "/health"
                    }
                ]
            });
            await db.SaveChangesAsync();

            var provider = scope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
            provider.FailAfterFirstAllocation = failureStage == "lost_response";
            provider.FailAfterFirstAllocationWithMalformedResponse = failureStage == "malformed_response";
            provider.FailAfterFirstAssignment = failureStage == "assignment";
            scope.ServiceProvider.GetRequiredService<FakeSleepDns>().FailAfterFirstUpsert = failureStage == "dns";
            scope.ServiceProvider.GetRequiredService<FakeCustomDomainDnsResolver>().Token = verificationToken;
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var url = $"/api/domains?appId={seed.AppId}";
        var request = new { serviceName = "web", hostname = "recovery.example.test" };

        using var failed = await client.PostAsJsonAsync(url, request);
        Assert.True(failed.StatusCode == HttpStatusCode.Conflict, await failed.Content.ReadAsStringAsync());

        await using (var rollbackScope = _factory.Services.CreateAsyncScope())
        {
            var db = rollbackScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var preparations = rollbackScope.ServiceProvider.GetRequiredService<DeploymentPreparationService>();
            await Assert.ThrowsAsync<InvalidOperationException>(() => preparations.LockedAsync<bool>(
                seed.AppId,
                async () =>
                {
                    var settings = await db.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == seed.AppId);
                    settings.Revision = 99;
                    await db.SaveChangesAsync();
                    throw new InvalidOperationException("Force the outer preparation transaction to roll back.");
                },
                CancellationToken.None));
        }

        await using (var failureScope = _factory.Services.CreateAsyncScope())
        {
            var db = failureScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var address = await db.EnvironmentRetainedAddresses.SingleOrDefaultAsync(x => x.EnvironmentId == seed.AppId);
            Assert.True(address is not null, await failed.Content.ReadAsStringAsync());
            Assert.Equal(EnvironmentRetainedAddressStates.Failed, address.State);
            Assert.False(string.IsNullOrWhiteSpace(address.AllocationIntentId));
            Assert.Equal(failureStage is "lost_response" or "malformed_response",
                address.ProviderAddressId.StartsWith("pending:", StringComparison.Ordinal));
            Assert.Equal(
                failureStage switch
                {
                    "lost_response" or "assignment" => "provider_http_error",
                    "malformed_response" => "provider_invalid_response",
                    _ => "address_reservation_failed"
                },
                address.LastErrorCode);
            Assert.False(await db.Domains.AnyAsync(x => x.AppId == seed.AppId && x.Hostname == "recovery.example.test"));
            Assert.Equal(0, (await db.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == seed.AppId)).Revision);
        }

        if (failureStage is "lost_response" or "malformed_response")
        {
            using var ambiguousRetry = await client.PostAsJsonAsync(url, request);
            Assert.Equal(HttpStatusCode.Conflict, ambiguousRetry.StatusCode);
            await ReconcileSyntheticAllocationAsync(seed);
        }

        using var retried = await client.PostAsJsonAsync(url, request);
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
        var binding = (await retried.Content.ReadFromJsonAsync<DomainBindingResponse>())!;
        Assert.Equal("203.0.113.60", binding.TargetIp);

        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var finalAddress = await verifyDb.EnvironmentRetainedAddresses.SingleAsync(x => x.EnvironmentId == seed.AppId);
        Assert.Equal(EnvironmentRetainedAddressStates.Assigned, finalAddress.State);
        Assert.Equal("provider-address-1", finalAddress.ProviderAddressId);
        Assert.Null(finalAddress.LastErrorCode);
        Assert.Equal(1, (await verifyDb.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == seed.AppId)).Revision);
        Assert.Equal("203.0.113.60",
            (await verifyDb.ServerInstances.SingleAsync(x => x.AppId == seed.AppId)).IpAddress);
        Assert.Equal("203.0.113.60",
            (await verifyDb.Domains.SingleAsync(x => x.Hostname == "recovery.example.test")).TargetIp);

        var providerAfterRetry = verifyScope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
        Assert.Equal(1, providerAfterRetry.RetainCalls);
        Assert.Equal(1, providerAfterRetry.AllocationCount);
        Assert.Equal(failureStage is "assignment" or "dns" ? 2 : 1, providerAfterRetry.AssignmentCalls);
        var dnsAfterRetry = verifyScope.ServiceProvider.GetRequiredService<FakeSleepDns>();
        Assert.Equal(failureStage == "dns" ? 2 : 1, dnsAfterRetry.UpsertCalls);
        Assert.Equal("203.0.113.60", dnsAfterRetry.Records["custom-reservation.app.muni.dev"]);
    }

    [Theory]
    [InlineData("deployment", "environment_power_busy", "Finish or cancel active environment work")]
    [InlineData("database", "environment_power_busy", "Finish or cancel active environment work")]
    [InlineData("digitalocean_dns", "custom_domain_not_repointed", "Point do.example.test to the retained address")]
    [InlineData("digitalocean_dns_ipv6", "custom_domain_not_repointed", "Point do.example.test to the retained address")]
    public async Task ManualSleepReadinessMatchesAdmissionBlockers(
        string blocker,
        string expectedErrorCode,
        string expectedReason)
    {
        var now = DateTimeOffset.UtcNow;
        var digitalOcean = blocker.StartsWith("digitalocean_dns", StringComparison.Ordinal);
        var seed = await SeedAsync($"org_sleep_readiness_{blocker}", $"app_sleep_readiness_{blocker}", now);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>()
                .BindAsync(app, digitalOcean ? "p0-d-0" : "p0", default);
            var doAccount = await db.ProviderAccounts.SingleAsync(x =>
                x.OrganizationId == seed.OrganizationId && x.ProviderType == CloudProvider.DigitalOcean);
            db.ServerInstances.Add(new ServerInstance
            {
                Id = $"sleep_readiness_server_{blocker}",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                ProviderAccountId = digitalOcean ? doAccount.Id : null,
                Provider = digitalOcean ? "DigitalOcean" : "Hetzner",
                ProviderServerId = "600",
                IpAddress = "192.0.2.12",
                Region = digitalOcean ? "nyc3" : "nbg1",
                Status = "active",
                BootstrapStatus = "ready",
                CreatedAt = now,
                UpdatedAt = now
            });

            if (blocker == "deployment")
            {
                db.Deployments.Add(new Deployment
                {
                    Id = "sleep_readiness_queued_deployment",
                    OrganizationId = seed.OrganizationId,
                    AppId = seed.AppId,
                    Status = DeploymentStatus.Queued,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            else if (blocker == "database")
            {
                db.ManagedDatabases.Add(new ManagedDatabase
                {
                    Id = "sleep_readiness_database",
                    OrganizationId = seed.OrganizationId,
                    Name = "sleep-readiness",
                    AppId = seed.AppId,
                    Status = "ready",
                    CreatedAt = now,
                    UpdatedAt = now
                });
                db.DatabaseOperations.Add(new DatabaseOperation
                {
                    Id = "sleep_readiness_database_operation",
                    OrganizationId = seed.OrganizationId,
                    DatabaseId = "sleep_readiness_database",
                    Kind = "backup",
                    Status = "queued",
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            else
            {
                db.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
                {
                    Id = "sleep_readiness_retained_address",
                    EnvironmentId = seed.AppId,
                    OrganizationId = seed.OrganizationId,
                    Provider = "DigitalOcean",
                    ProviderAccountId = doAccount.Id,
                    ProviderAddressId = "do-reserved-ip",
                    Ipv4 = "203.0.113.61",
                    Region = "nyc3",
                    State = EnvironmentRetainedAddressStates.Assigned,
                    CreatedAt = now
                });
                db.Domains.Add(new Domain
                {
                    Id = "sleep_readiness_do_domain",
                    OrganizationId = seed.OrganizationId,
                    AppId = seed.AppId,
                    ServiceName = "web",
                    Hostname = "do.example.test",
                    Kind = DomainBindingService.KindCustomDomain,
                    DnsStatus = DomainBindingService.DnsVerified,
                    ApplyStatus = DomainBindingService.ApplyApplied,
                    SslStatus = DomainBindingService.SslReady,
                    Status = DomainBindingService.StatusActive,
                    CreatedAt = now,
                    UpdatedAt = now
                });
                if (blocker == "digitalocean_dns_ipv6")
                {
                    var resolver = scope.ServiceProvider.GetRequiredService<FakeCustomDomainDnsResolver>();
                    resolver.ARecords = ["203.0.113.61"];
                    resolver.AaaaRecords = ["2001:db8::1"];
                }
            }

            await db.SaveChangesAsync();
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var url = $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}";
        var environment = (await client.GetFromJsonAsync<ApplicationEnvironmentResponse>(url))!;
        Assert.True(environment.Sleep!.PolicyEligible);
        Assert.Null(environment.Sleep.PolicyIneligibleReason);
        Assert.False(environment.Sleep.ManualSleepReady);
        Assert.Contains(expectedReason, environment.Sleep.ManualSleepIneligibleReason ?? string.Empty);

        using var rejected = await client.PostAsync(url + "/sleep", content: null);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        var error = (await rejected.Content.ReadFromJsonAsync<ErrorResponse>())!.Error;
        Assert.Equal(expectedErrorCode, error.Code);
        Assert.Equal(environment.Sleep.ManualSleepIneligibleReason, error.Message);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            if (blocker == "deployment")
                (await db.Deployments.SingleAsync(x => x.AppId == seed.AppId)).Status = DeploymentStatus.Succeeded;
            else if (blocker == "database")
                (await db.DatabaseOperations.SingleAsync(x => x.Id == "sleep_readiness_database_operation")).Status = "completed";
            else
            {
                var resolver = scope.ServiceProvider.GetRequiredService<FakeCustomDomainDnsResolver>();
                resolver.ARecords = ["203.0.113.61"];
                resolver.AaaaRecords = [];
            }
            await db.SaveChangesAsync();
        }

        var ready = (await client.GetFromJsonAsync<ApplicationEnvironmentResponse>(url))!;
        Assert.True(ready.Sleep!.PolicyEligible);
        Assert.True(ready.Sleep.ManualSleepReady);
        Assert.Null(ready.Sleep.ManualSleepIneligibleReason);
        using var accepted = await client.PostAsync(url + "/sleep", content: null);
        Assert.True(accepted.StatusCode == HttpStatusCode.Accepted, await accepted.Content.ReadAsStringAsync());
        var queued = (await client.GetFromJsonAsync<ApplicationEnvironmentResponse>(url))!;
        Assert.False(queued.Sleep!.ManualSleepReady);
        Assert.Contains("Finish or cancel active environment work", queued.Sleep.ManualSleepIneligibleReason);
    }

    [Fact]
    public async Task ManualSleepReadinessUsesStoredManagedDnsCredential()
    {
        await _factory!.DisposeAsync();
        _factory = new AppApiFactory(_connection, legacyCloudflare: false);
        _factory.CreateClient().Dispose();
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_sleep_stored_dns", "app_sleep_stored_dns", now);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>().BindAsync(app, "p0", default);
            db.ServerInstances.Add(new ServerInstance
            {
                Id = "sleep_stored_dns_server", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                Provider = "Hetzner", ProviderServerId = "601", IpAddress = "192.0.2.61", Region = "nbg1",
                Status = "active", BootstrapStatus = "ready", CreatedAt = now, UpdatedAt = now
            });
            db.Domains.Add(new Domain
            {
                Id = "sleep_stored_dns_domain", OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                ServiceName = "web", Hostname = "stored-dns.app.muni.dev", Kind = DomainBindingService.KindSelfrunSubdomain,
                DnsStatus = DomainBindingService.DnsVerified, ApplyStatus = DomainBindingService.ApplyApplied,
                SslStatus = DomainBindingService.SslReady, Status = DomainBindingService.StatusActive,
                CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var url = $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}";
        var unconfigured = (await client.GetFromJsonAsync<ApplicationEnvironmentResponse>(url))!;
        Assert.False(unconfigured.Sleep!.ManualSleepReady);
        Assert.Contains("Managed DNS is unavailable", unconfigured.Sleep.ManualSleepIneligibleReason);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.ManagedDnsCredentials.Add(new ManagedDnsCredential
            {
                ZoneId = "0123456789abcdef0123456789abcdef", CredentialStoreProvider = "fixture",
                CredentialPath = "fixture/secret", CredentialVersion = "1", CredentialGeneration = "g1",
                ValidationStatus = ManagedDnsValidationStatuses.Valid, CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        var configured = (await client.GetFromJsonAsync<ApplicationEnvironmentResponse>(url))!;
        Assert.True(configured.Sleep!.ManualSleepReady, configured.Sleep.ManualSleepIneligibleReason);
    }

    [Fact]
    public async Task ManualWakeKeepsAwakeEnvironmentAndSleepRequiresDeploymentPermission()
    {
        var seed = await SeedAsync("org_sleep_actions", "app_sleep_actions", DateTimeOffset.UtcNow);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var url = $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}";

        var awake = await client.PostAsJsonAsync(url + "/wake", new WakeEnvironmentRequest(KeepAwakeMinutes: 45));
        Assert.True(awake.StatusCode == HttpStatusCode.OK, await awake.Content.ReadAsStringAsync());
        var awakeEnvironment = (await awake.Content.ReadFromJsonAsync<EnvironmentSleepResponse>())!;
        Assert.Equal("awake", awakeEnvironment.State);
        Assert.NotNull(awakeEnvironment.KeepAwakeUntil);
        Assert.Null(awakeEnvironment.Operation);
        var invalidWake = await client.PostAsJsonAsync(url + "/wake", new WakeEnvironmentRequest(KeepAwakeMinutes: 29));
        Assert.Equal(HttpStatusCode.BadRequest, invalidWake.StatusCode);
        Assert.Contains("sleep_policy_invalid", await invalidWake.Content.ReadAsStringAsync());

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var key = await db.ApiKeys.SingleAsync(x => x.OrganizationId == seed.OrganizationId);
            key.ScopesJson = JsonSerializer.Serialize(new[] { ApiKeyScopes.AppsRead, ApiKeyScopes.AppsWrite });
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(url + "/sleep", content: null)).StatusCode);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var key = await db.ApiKeys.SingleAsync(x => x.OrganizationId == seed.OrganizationId);
            key.ScopesJson = JsonSerializer.Serialize(new[]
            {
                ApiKeyScopes.AppsRead, ApiKeyScopes.AppsWrite, ApiKeyScopes.DeploymentsCreate
            });
            await db.SaveChangesAsync();
        }
        var ineligibleSleep = await client.PostAsync(url + "/sleep", content: null);
        Assert.Equal(HttpStatusCode.Conflict, ineligibleSleep.StatusCode);
        Assert.Contains("environment_sleep_ineligible", await ineligibleSleep.Content.ReadAsStringAsync());

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var settings = await db.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == seed.AppId);
            settings.PowerState = EnvironmentPowerStates.Asleep;
            await db.SaveChangesAsync();
        }
        var missingSnapshotWake = await client.PostAsJsonAsync(url + "/wake", new WakeEnvironmentRequest());
        Assert.Equal(HttpStatusCode.Conflict, missingSnapshotWake.StatusCode);
        Assert.Contains("snapshot_failed", await missingSnapshotWake.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task DeploymentOfAsleepEnvironmentQueuesWakeBeforeDeploymentClaim()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_deploy_asleep", "app_deploy_asleep", now);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>()
                .BindAsync(app, "p0", default);
            db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
            {
                EnvironmentId = seed.AppId,
                AddressMode = EnvironmentAddressModes.Dynamic,
                PowerState = EnvironmentPowerStates.Asleep,
                StateChangedAt = now
            });
            db.EnvironmentSnapshots.Add(new EnvironmentSnapshot
            {
                Id = "snapshot-sleep-deploy",
                EnvironmentId = seed.AppId,
                OrganizationId = seed.OrganizationId,
                Provider = "hetzner",
                ProviderAccountId = $"provider_{seed.OrganizationId}_Hetzner",
                ProviderImageId = "synthetic-image",
                Region = "nbg1",
                Sku = "cx22",
                ServerName = "selfrun-test-server",
                AddressMode = EnvironmentAddressModes.Dynamic,
                Status = EnvironmentSnapshotStatuses.Current,
                CreatedAt = now
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var service = new DeploymentServiceRequest("web", "nginx:latest", 80, true, "/", "/");
        var response = await client.PostAsJsonAsync("/api/deployments",
            new CreateDeploymentRequest(seed.AppId, "sqlite", null, [service]));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var deploymentId = payload.RootElement.GetProperty("id").GetString();
        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var deployment = await verifyDb.Deployments.SingleAsync(x => x.Id == deploymentId);
        var wake = await verifyDb.EnvironmentPowerOperations.SingleAsync(x => x.EnvironmentId == seed.AppId);
        Assert.Equal(DeploymentStatus.Queued, deployment.Status);
        Assert.Equal("wake", wake.Kind);
        Assert.Equal("deployment", wake.Trigger);
        Assert.Equal(deployment.Id, wake.DeploymentId);
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued, wake.Status);
    }

    [Fact]
    public async Task WakeDuringSleepQueuesWakeBehindTheActiveSleepOperation()
    {
        var seed = await SeedAsync("org_wake_during_sleep", "app_wake_during_sleep", DateTimeOffset.UtcNow);
        var now = DateTimeOffset.UtcNow;
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
            {
                EnvironmentId = seed.AppId,
                PowerState = EnvironmentPowerStates.Sleeping,
                StateChangedAt = now
            });
            db.EnvironmentPowerOperations.Add(new EnvironmentPowerOperation
            {
                Id = "sleep_operation_during_wake",
                OrganizationId = seed.OrganizationId,
                EnvironmentId = seed.AppId,
                Kind = "sleep",
                Trigger = "idle",
                Status = EnvironmentPowerOperationStatuses.Running,
                Step = "snapshot",
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var response = await client.PostAsJsonAsync(
            $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}/wake",
            new WakeEnvironmentRequest(KeepAwakeMinutes: 45));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var accepted = (await response.Content.ReadFromJsonAsync<EnvironmentPowerOperationAcceptedResponse>())!;
        Assert.Equal("wake", accepted.Operation.Kind);
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued, accepted.Operation.Status);

        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var activeOperations = await verifyDb.EnvironmentPowerOperations
            .Where(x => x.EnvironmentId == seed.AppId &&
                x.Status != EnvironmentPowerOperationStatuses.Completed &&
                x.Status != EnvironmentPowerOperationStatuses.Failed &&
                x.Status != EnvironmentPowerOperationStatuses.Cancelled)
            .OrderBy(x => x.Kind)
            .ToListAsync();
        Assert.Equal(["sleep", "wake"], activeOperations.Select(x => x.Kind));
    }

    [Fact]
    public async Task WakeDuringQueuedSleepKeepsAwakeAndDefersSleepCancellationToWorker()
    {
        var seed = await SeedAsync("org_wake_before_sleep_claim", "app_wake_before_sleep_claim", DateTimeOffset.UtcNow);
        var now = DateTimeOffset.UtcNow;
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
            {
                EnvironmentId = seed.AppId,
                PowerState = EnvironmentPowerStates.Awake,
                StateChangedAt = now
            });
            db.EnvironmentPowerOperations.Add(new EnvironmentPowerOperation
            {
                Id = "queued_sleep_before_wake",
                OrganizationId = seed.OrganizationId,
                EnvironmentId = seed.AppId,
                Kind = "sleep",
                Trigger = "idle",
                Status = EnvironmentPowerOperationStatuses.Queued,
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var response = await client.PostAsJsonAsync(
            $"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}/wake",
            new WakeEnvironmentRequest(KeepAwakeMinutes: 45));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var environment = (await response.Content.ReadFromJsonAsync<EnvironmentSleepResponse>())!;
        Assert.Equal(EnvironmentPowerStates.Awake, environment.State);
        Assert.True(environment.KeepAwakeUntil > now);
        Assert.Null(environment.Operation);
        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued,
            (await verifyDb.EnvironmentPowerOperations.SingleAsync()).Status);
    }

    [Fact]
    public async Task AsleepCustomDomainVerificationReturnsWakeHintConflict()
    {
        var seed = await SeedAsync("org_sleep_guard", "app_sleep_guard", DateTimeOffset.UtcNow);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
            {
                EnvironmentId = seed.AppId,
                PowerState = EnvironmentPowerStates.Asleep,
                StateChangedAt = DateTimeOffset.UtcNow
            });
            db.Domains.Add(new Domain
            {
                Id = "sleep_guard_domain",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                ServiceName = "web",
                Hostname = "custom.example.test",
                Kind = DomainBindingService.KindCustomDomain,
                VerificationToken = "synthetic-token",
                DnsStatus = DomainBindingService.DnsPending,
                ApplyStatus = DomainBindingService.ApplyPending,
                SslStatus = DomainBindingService.SslPending,
                Status = DomainBindingService.StatusPendingDns,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            db.CustomDomainRegistrations.Add(new CustomDomainRegistration
            {
                Id = "sleep_guard_registration",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                Hostname = "custom.example.test",
                VerificationToken = "synthetic-registration-token",
                Status = "pending",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var response = await client.PostAsync($"/api/domains/sleep_guard_domain/verify?appId={seed.AppId}", content: null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("environment_asleep", await response.Content.ReadAsStringAsync());
        var registrationResponse = await client.PostAsync($"/api/custom-domains/sleep_guard_registration/verify?appId={seed.AppId}", content: null);
        Assert.Equal(HttpStatusCode.Conflict, registrationResponse.StatusCode);
        Assert.Contains("environment_asleep", await registrationResponse.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Instance_discovery_is_anonymous_and_reports_configured_domain()
    {
        using var factory = new AppApiFactory(_connection, "apps.discovery.example");
        using var client = factory.CreateClient();
        var response = await client.GetAsync("/api/instance");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var info = await response.Content.ReadFromJsonAsync<InstanceInfoResponse>();
        Assert.NotNull(info);
        Assert.Equal("selfrun", info.Product);
        Assert.Equal(1, info.ProtocolVersion);
        Assert.Equal("apps.discovery.example", info.AppDomain);
    }

    [Fact]
    public async Task Instance_discovery_reports_packaged_release_metadata_anonymously()
    {
        using var metadata = new ReleaseMetadataFixture();
        using var factory = new AppApiFactory(_connection, "apps.discovery.example", metadata.Path);
        using var client = factory.CreateClient();
        var response = await client.GetAsync("/api/instance");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var info = (await response.Content.ReadFromJsonAsync<InstanceInfoResponse>())!;
        Assert.Equal("selfrun", info.Product);
        Assert.Equal(1, info.ProtocolVersion);
        Assert.Equal("apps.discovery.example", info.AppDomain);
        Assert.Equal("1.2.3-rc.1", info.ServerVersion);
        Assert.Equal(new string('a', 40), info.SourceRevision);
        Assert.Equal(new string('b', 40), Assert.Single(info.CliCompatibility!.SourceRevisions));
    }

    [Fact]
    public void Instance_discovery_metadata_missing_from_a_packaged_server_fails_startup()
    {
        using var metadata = new ReleaseMetadataFixture();
        File.Delete(metadata.Path);
        using var factory = new AppApiFactory(_connection, releaseMetadataPath: metadata.Path);
        Assert.Throws<FileNotFoundException>(() => factory.CreateClient());
    }

    [Fact]
    public async Task NamedPlanSelectionUsesDeploymentPermissionAndFreezesPlacementAtAdmission()
    {
        var seed = await SeedAsync("org_plan_selection", "app_plan_selection", DateTimeOffset.UtcNow);
        string planId;
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var key = await db.ApiKeys.SingleAsync(x => x.OrganizationId == seed.OrganizationId);
            key.ScopesJson = JsonSerializer.Serialize(new[] { ApiKeyScopes.AppsRead, ApiKeyScopes.DeploymentsCreate });
            var catalog = scope.ServiceProvider.GetRequiredService<ProviderCatalogService>();
            planId = (await catalog.CreateAsync(new(seed.OrganizationId, $"provider_{seed.OrganizationId}_Hetzner", "nbg1", "cx23", "Produção econômica"), default)).Id;
            await db.SaveChangesAsync();
        }
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var route = $"/api/environments/{seed.AppId}/plan";
        var selected = await client.PostAsJsonAsync(route, new SelectAppPlanRequest("Produção econômica"));
        Assert.Equal(HttpStatusCode.OK, selected.StatusCode);
        var app = (await selected.Content.ReadFromJsonAsync<EnvironmentDetailResponse>())!;
        Assert.Equal(planId, app.PlanId);
        Assert.Equal("Produção econômica", app.Plan);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsJsonAsync($"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}", new UpdateEnvironmentRequest(Name: "unauthorized-rename"))).StatusCode);
        var invalid = await client.PostAsJsonAsync(route, new SelectAppPlanRequest("missing"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("plan_not_found", await invalid.Content.ReadAsStringAsync());
        var deployment = await client.PostAsJsonAsync("/api/deployments", new CreateDeploymentRequest(seed.AppId, "none", null,
            [new("web", "example/web:1", 8080, true, "/", "/health")], Plan: "Produção econômica"));
        Assert.Equal(HttpStatusCode.Created, deployment.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(route, new SelectAppPlanRequest("p0"))).StatusCode);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var saved = await db.Deployments.SingleAsync(x => x.AppId == seed.AppId);
            Assert.Equal(planId, saved.PlanId);
            Assert.Equal($"provider_{seed.OrganizationId}_Hetzner", saved.ProviderAccountId);
            Assert.Equal("cx23", saved.ProviderSku);
            Assert.NotNull((await db.ProviderPlans.SingleAsync(x => x.Id == planId)).ProvisioningLockedAt);
        }
    }

    [Fact]
    public async Task StorageAdmissionRejectsOtherProvidersAndPersistsHetznerMounts()
    {
        var seed = await SeedAsync("org_storage", "app_storage", DateTimeOffset.UtcNow);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var request = new CreateDeploymentRequest(seed.AppId, "none", null,
            [new DeploymentServiceRequest("api", "example/api:1", 8080, true, "/", "/health",
                Storage: new Dictionary<string, StorageMountRequest> { ["uploads"] = new(20, "/app/uploads", 1000, 1000) })]);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            (await db.Apps.SingleAsync(x => x.Id == seed.AppId)).Plan = AppPlan.P0V0;
            await db.SaveChangesAsync();
        }
        var unsupported = await client.PostAsJsonAsync("/api/deployments", request);
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Contains("storage_provider_unsupported", await unsupported.Content.ReadAsStringAsync());
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            Assert.False(await db.Deployments.AnyAsync(x => x.AppId == seed.AppId));
            (await db.Apps.SingleAsync(x => x.Id == seed.AppId)).Plan = AppPlan.P0H0;
            await db.SaveChangesAsync();
        }
        var accepted = await client.PostAsJsonAsync("/api/deployments", request);
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        var created = (await accepted.Content.ReadFromJsonAsync<DeploymentCreateResponse>())!;
        var saved = await client.GetFromJsonAsync<DeploymentResponse>(created.StatusUrl);
        Assert.Equal(new StorageMountRequest(20, "/app/uploads", 1000, 1000), Assert.Single(saved!.Services).Storage!["uploads"]);
    }

    [Fact]
    public async Task StorageInventoryRequiresAppAccessAndIncludesRetainedDisks()
    {
        var seed = await SeedAsync("org_storage_list", "app_storage_list", DateTimeOffset.UtcNow);
        var other = await SeedAsync("org_storage_other", "app_storage_other", DateTimeOffset.UtcNow);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.AppStorageVolumes.Add(new AppStorageVolume { Id = "storage_list", AppId = seed.AppId, Name = "uploads", Region = "nbg1", SizeGb = 20, ProviderVolumeId = "901" });
            await db.SaveChangesAsync();
        }
        using var client = _factory!.CreateClient();
        var url = $"/api/environments/{seed.AppId}/storage";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(url)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", other.ApiKeyToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(url)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var volumes = await client.GetFromJsonAsync<AppStorageVolumeResponse[]>(url);
        Assert.Equal("901", Assert.Single(volumes!).ProviderVolumeId);
        Assert.Equal("registered", volumes![0].Status);
    }

    [Fact]
    public async Task StorageAdmissionRejectsShrinkAndOwnershipChange()
    {
        var seed = await SeedAsync("org_storage_resize", "app_storage_resize", DateTimeOffset.UtcNow);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            (await db.Apps.SingleAsync(x => x.Id == seed.AppId)).Plan = AppPlan.P0H0;
            db.AppStorageVolumes.Add(new AppStorageVolume { Id = "storage_resize", AppId = seed.AppId, Name = "uploads", Region = "nbg1", SizeGb = 30, Uid = 1000, Gid = 1000 });
            await db.SaveChangesAsync();
        }
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        foreach (var mount in new[] { new StorageMountRequest(20, "/app/data", 1000, 1000), new(30, "/app/data", 0, 0) })
        {
            var request = new CreateDeploymentRequest(seed.AppId, "none", null,
                [new DeploymentServiceRequest("api", "example/api:1", 8080, true, "/", "/health", Storage: new Dictionary<string, StorageMountRequest> { ["uploads"] = mount })]);
            var response = await client.PostAsJsonAsync("/api/deployments", request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("invalid_storage_change", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task CancelEndpointAuthenticatesAndReturnsDurableAcknowledgement()
    {
        var seed = await SeedAsync("org_cancel_api", "app_cancel_api", DateTimeOffset.UtcNow);
        var other = await SeedAsync("org_cancel_other", "app_cancel_other", DateTimeOffset.UtcNow);
        var number = await SeedDeploymentAsync("dep_cancel_api", seed, DeploymentStatus.Queued);
        var cancel = DeploymentPath(seed.OrganizationId, number, "/cancel");
        using var client = _factory!.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(cancel, null)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", other.ApiKeyToken);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(cancel, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(DeploymentPath(other.OrganizationId, number, "/cancel"), null)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/deployments/dep_cancel_api/cancel?organizationId=" + seed.OrganizationId, null)).StatusCode);
        var result = await client.PostAsync(cancel, null);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var acknowledgement = (await result.Content.ReadFromJsonAsync<DeploymentCancellationResponse>())!;
        Assert.True(acknowledgement.CancellationRequested);
        Assert.Equal(("dep_cancel_api", number), (acknowledgement.Id, acknowledgement.Number));
        var deployment = await client.GetFromJsonAsync<DeploymentResponse>(DeploymentPath(seed.OrganizationId, number));
        Assert.Equal("canceled", deployment!.Status);
        Assert.Equal(number, deployment.Number);
        Assert.NotNull(deployment.CancellationRequestedAt);
        Assert.NotNull(deployment.CompletedAt);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(cancel, null)).StatusCode);
    }

    [Fact]
    public async Task CancelingLocalBuildClosesPreparationAndPreventsAdmission()
    {
        var seed = await SeedAsync("org_cancel_build", "app_cancel_build", DateTimeOffset.UtcNow);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var start = new StartDeploymentPreparationRequest(seed.AppId, Guid.NewGuid().ToString("D"), ["api"]);
        using var response = await client.PostAsJsonAsync("/api/deployments/preparations", start);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var pending = (await response.Content.ReadFromJsonAsync<DeploymentCreateResponse>())!;
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(DeploymentPath(seed.OrganizationId, pending.Number, "/cancel"), null)).StatusCode);

        var deployment = await client.GetFromJsonAsync<DeploymentResponse>(pending.StatusUrl);
        Assert.Equal("canceled", deployment!.Status);
        Assert.Equal(pending.Number, deployment.Number);
        Assert.NotNull(deployment.CancellationRequestedAt);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/deployments/preparations/{pending.Id}",
            new UpdateDeploymentPreparationRequest(seed.AppId, "heartbeat"))).StatusCode);
        var submit = new CreateDeploymentRequest(seed.AppId, "none", null,
            [new DeploymentServiceRequest("api", "example/api:latest", 8080, true, "/", "/health")], PreparationId: pending.Id);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/deployments", submit)).StatusCode);
        var redispatch = await client.PostAsync(DeploymentPath(seed.OrganizationId, pending.Number, "/dispatch"), null);
        Assert.Equal(HttpStatusCode.Conflict, redispatch.StatusCode);
        using var redispatchError = JsonDocument.Parse(await redispatch.Content.ReadAsStringAsync());
        Assert.Equal("preparation_not_submitted",
            redispatchError.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/deployments/preparations",
            start with { IdempotencyKey = Guid.NewGuid().ToString("D") })).StatusCode);
    }

    [Fact]
    public async Task DispatchRejectsActiveDeploymentWithStructuredCodeAndPreservesOwnership()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_active_redispatch", "app_active_redispatch", now);
        const string deploymentId = "dep_active_redispatch";
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.Deployments.Add(new Deployment
            {
                Id = deploymentId,
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                Status = DeploymentStatus.Deploying,
                OwnershipToken = "synthetic-active-owner",
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var number = await NumberOfAsync(deploymentId);
        var response = await client.PostAsync(DeploymentPath(seed.OrganizationId, number, "/dispatch"), null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("deployment_active", error.RootElement.GetProperty("error").GetProperty("code").GetString());
        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var deployment = await verifyDb.Deployments.SingleAsync(x => x.Id == deploymentId);
        Assert.Equal(DeploymentStatus.Deploying, deployment.Status);
        Assert.Equal("synthetic-active-owner", deployment.OwnershipToken);
    }

    [Fact]
    public async Task DeploymentNumbers_AreOrganizationScopedStableAndResolveEveryNumberRoute()
    {
        var first = await SeedAsync("org_numbers_a", "app_numbers_a", DateTimeOffset.UtcNow);
        var second = await SeedAsync("org_numbers_b", "app_numbers_b", DateTimeOffset.UtcNow);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", first.ApiKeyToken);
        var start = new StartDeploymentPreparationRequest(first.AppId, Guid.NewGuid().ToString("D"), ["api"]);
        var prepared = await client.PostAsJsonAsync("/api/deployments/preparations", start);
        Assert.Equal(HttpStatusCode.Created, prepared.StatusCode);
        var pending = (await prepared.Content.ReadFromJsonAsync<DeploymentCreateResponse>())!;
        var today = DateTime.UtcNow.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(today + ".1", pending.Number);
        Assert.Equal(DeploymentPath(first.OrganizationId, pending.Number), pending.StatusUrl);
        Assert.Equal(pending.StatusUrl, prepared.Headers.Location!.OriginalString);
        var replay = await client.PostAsJsonAsync("/api/deployments/preparations", start);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayed = (await replay.Content.ReadFromJsonAsync<DeploymentCreateResponse>())!;
        Assert.Equal((pending.Id, pending.Number), (replayed.Id, replayed.Number));

        var submitted = await client.PostAsJsonAsync("/api/deployments", new CreateDeploymentRequest(first.AppId, "none", null,
            [new DeploymentServiceRequest("api", "example/api:latest", 8080, true, "/", "/health")], PreparationId: pending.Id));
        Assert.Equal(HttpStatusCode.Created, submitted.StatusCode);
        Assert.Equal(pending.Number, (await submitted.Content.ReadFromJsonAsync<DeploymentCreateResponse>())!.Number);
        var direct = await client.PostAsJsonAsync("/api/deployments", new CreateDeploymentRequest(first.AppId, "none", null,
            [new DeploymentServiceRequest("api", "example/api:latest", 8080, true, "/", "/health")]));
        Assert.Equal(HttpStatusCode.Created, direct.StatusCode);
        Assert.Equal(today + ".2", (await direct.Content.ReadFromJsonAsync<DeploymentCreateResponse>())!.Number);

        var listed = await client.GetFromJsonAsync<DeploymentResponse[]>($"/api/deployments?organizationId={first.OrganizationId}&all=true");
        Assert.Equal([today + ".1", today + ".2"], listed!.Select(x => x.Number).Order(StringComparer.Ordinal));
        var detail = (await client.GetFromJsonAsync<DeploymentResponse>(pending.StatusUrl))!;
        Assert.Equal((pending.Id, pending.Number), (detail.Id, detail.Number));
        foreach (var action in new[] { "/events", "/activities", "/logs" })
        {
            using var routed = await client.GetAsync(DeploymentPath(first.OrganizationId, pending.Number, action));
            Assert.Equal(HttpStatusCode.OK, routed.StatusCode);
        }
        Assert.Empty((await client.GetFromJsonAsync<DeploymentActivityResponse[]>(
            DeploymentPath(first.OrganizationId, pending.Number, "/activities")))!);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/deployments/{pending.Number}")).StatusCode);
        foreach (var malformed in new[] { pending.Id, today + ".01", today + ".0", "+" + today + ".1", today + ".1 ", "99999999.1" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(DeploymentPath(first.OrganizationId, malformed))).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(DeploymentPath(second.OrganizationId, pending.Number))).StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", second.ApiKeyToken);
        var otherNumber = await SeedDeploymentAsync("dep_numbers_b", second, DeploymentStatus.Queued);
        Assert.Equal(today + ".1", otherNumber);
        var other = (await client.GetFromJsonAsync<DeploymentResponse>(DeploymentPath(second.OrganizationId, otherNumber)))!;
        Assert.Equal("dep_numbers_b", other.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(DeploymentPath(first.OrganizationId, pending.Number))).StatusCode);
    }

    [Fact]
    public async Task LocalBuildPreparation_IsVisibleIdempotentAndCompletesSameRecord()
    {
        var seed = await SeedAsync("org_local_prepare", "app_local_prepare", DateTimeOffset.UtcNow);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var start = new StartDeploymentPreparationRequest(seed.AppId, Guid.NewGuid().ToString("D"), ["api"]);
        var response = await client.PostAsJsonAsync("/api/deployments/preparations", start);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var pending = (await response.Content.ReadFromJsonAsync<DeploymentCreateResponse>())!;
        Assert.Equal("waiting_for_build", pending.Status);
        var replay = await client.PostAsJsonAsync("/api/deployments/preparations", start);
        Assert.Equal(pending.Id, (await replay.Content.ReadFromJsonAsync<DeploymentCreateResponse>())!.Id);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/deployments/preparations", start with { IdempotencyKey = Guid.NewGuid().ToString("D") })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync($"/api/deployments/preparations/{pending.Id}", new UpdateDeploymentPreparationRequest(seed.AppId, "heartbeat"))).StatusCode);
        var request = new CreateDeploymentRequest(seed.AppId, "none", null,
            [new DeploymentServiceRequest("api", "example/api:latest", 8080, true, "/", "/health")], PreparationId: pending.Id);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/deployments", request with { PreparationId = null })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/deployments", request with { Services = [request.Services[0] with { Name = "other" }] })).StatusCode);
        var queued = await client.PostAsJsonAsync("/api/deployments", request);
        Assert.Equal(HttpStatusCode.Created, queued.StatusCode);
        var created = (await queued.Content.ReadFromJsonAsync<DeploymentCreateResponse>())!;
        Assert.Equal(pending.Id, created.Id);
        Assert.Equal("queued", created.Status);
        // A lost admission response must never let failure/cancellation overwrite queued work.
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/deployments/preparations/{pending.Id}", new UpdateDeploymentPreparationRequest(seed.AppId, "failed"))).StatusCode);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var stored = await db.Deployments.Include(x => x.Services).Include(x => x.Events).SingleAsync(x => x.AppId == seed.AppId);
        Assert.Equal(DeploymentStatus.Queued, stored.Status);
        Assert.Equal(pending.CreatedAt, stored.CreatedAt);
        Assert.Null(stored.StartedAt);
        Assert.Single(stored.Services);
        Assert.Contains(stored.Events, x => x.Message.Contains("Waiting for the CLI"));
        Assert.Contains(stored.Events, x => x.Message == "Deployment queued.");
    }

    [Fact]
    public async Task LocalBuildPreparation_StartsAndJoinsWakeForAsleepEnvironment()
    {
        var seed = await SeedAsync("org_local_prepare_asleep", "app_local_prepare_asleep", DateTimeOffset.UtcNow);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var account = await db.ProviderAccounts.SingleAsync(x =>
                x.OrganizationId == seed.OrganizationId &&
                x.ProviderType == Selfrun.Common.Providers.CloudProvider.Hetzner);
            db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
            {
                EnvironmentId = seed.AppId,
                PowerState = EnvironmentPowerStates.Asleep,
                StateChangedAt = DateTimeOffset.UtcNow
            });
            db.EnvironmentSnapshots.Add(new EnvironmentSnapshot
            {
                Id = "snapshot_local_prepare_asleep",
                EnvironmentId = seed.AppId,
                OrganizationId = seed.OrganizationId,
                Provider = "hetzner",
                ProviderAccountId = account.Id,
                ProviderImageId = "synthetic-snapshot",
                Region = "nbg1",
                Sku = "cx23",
                ServerName = seed.AppId,
                AddressMode = EnvironmentAddressModes.Dynamic,
                Status = EnvironmentSnapshotStatuses.Current,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var start = new StartDeploymentPreparationRequest(seed.AppId, Guid.NewGuid().ToString("D"), ["api"]);
        var response = await client.PostAsJsonAsync("/api/deployments/preparations", start);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var preparation = (await response.Content.ReadFromJsonAsync<DeploymentCreateResponse>())!;

        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var operation = await verifyDb.EnvironmentPowerOperations.SingleAsync(x => x.EnvironmentId == seed.AppId);
        Assert.Equal("wake", operation.Kind);
        Assert.Equal("deployment", operation.Trigger);
        Assert.Equal(preparation.Id, operation.DeploymentId);
        Assert.Equal(EnvironmentPowerOperationStatuses.Queued, operation.Status);

        var replay = await client.PostAsJsonAsync("/api/deployments/preparations", start);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(preparation.Id, (await replay.Content.ReadFromJsonAsync<DeploymentCreateResponse>())!.Id);
        var deploymentRequest = new CreateDeploymentRequest(seed.AppId, "sqlite", null,
            [new DeploymentServiceRequest("api", "example/api:latest", 8080, true, "/", "/health")],
            PreparationId: preparation.Id);
        var deploymentResponse = await client.PostAsJsonAsync("/api/deployments", deploymentRequest);
        Assert.Equal(HttpStatusCode.Created, deploymentResponse.StatusCode);
        Assert.Equal(preparation.Id, (await deploymentResponse.Content.ReadFromJsonAsync<DeploymentCreateResponse>())!.Id);
        var operations = await verifyDb.EnvironmentPowerOperations.Where(x => x.EnvironmentId == seed.AppId).ToListAsync();
        Assert.Single(operations);
        Assert.Equal(preparation.Id, operations[0].DeploymentId);
    }

    [Theory]
    [InlineData("failed", "failed", "local_build_failed")]
    [InlineData("canceled", "canceled", null)]
    [InlineData("expired", "failed", "local_build_abandoned")]
    public async Task LocalBuildPreparation_ClosesFailuresCancellationAndExpiredClients(string action, string expected, string? failure)
    {
        var seed = await SeedAsync("org_prepare_close", "app_prepare_close", DateTimeOffset.UtcNow);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var start = new StartDeploymentPreparationRequest(seed.AppId, Guid.NewGuid().ToString("D"), ["1_api"]);
        var pending = (await (await client.PostAsJsonAsync("/api/deployments/preparations", start)).Content.ReadFromJsonAsync<DeploymentCreateResponse>())!;
        if (action == "expired")
        {
            await using var editScope = _factory.Services.CreateAsyncScope();
            var edit = editScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            (await edit.Deployments.SingleAsync(x => x.Id == pending.Id)).UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-6);
            await edit.SaveChangesAsync();
        }
        var closed = await client.PostAsJsonAsync($"/api/deployments/preparations/{pending.Id}", new UpdateDeploymentPreparationRequest(seed.AppId, action == "expired" ? "heartbeat" : action));
        Assert.Equal(action == "expired" ? HttpStatusCode.Conflict : HttpStatusCode.NoContent, closed.StatusCode);
        var detail = (await client.GetFromJsonAsync<DeploymentResponse>(pending.StatusUrl))!;
        Assert.Equal(expected, detail.Status);
        Assert.Equal(failure, detail.FailureCode);
        Assert.NotNull(detail.CompletedAt);
        Assert.Null(detail.StartedAt);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/deployments/preparations", start with { IdempotencyKey = Guid.NewGuid().ToString("D") })).StatusCode);
    }

    [Fact]
    public async Task LocalBuildPreparation_RequiresAppPermissionAndRejectsForeignCompletion()
    {
        var first = await SeedAsync("org_prepare_owner", "app_prepare_owner", DateTimeOffset.UtcNow);
        var other = await SeedAsync("org_prepare_other", "app_prepare_other", DateTimeOffset.UtcNow);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", first.ApiKeyToken);
        var start = new StartDeploymentPreparationRequest(first.AppId, Guid.NewGuid().ToString("D"), ["api"]);
        var pending = (await (await client.PostAsJsonAsync("/api/deployments/preparations", start)).Content.ReadFromJsonAsync<DeploymentCreateResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", other.ApiKeyToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/deployments/preparations", start)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"/api/deployments/preparations/{pending.Id}", new UpdateDeploymentPreparationRequest(first.AppId, "failed"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/deployments/preparations/{pending.Id}", new UpdateDeploymentPreparationRequest(other.AppId, "failed"))).StatusCode);
        var foreignRequest = new CreateDeploymentRequest(other.AppId, "none", null,
            [new DeploymentServiceRequest("api", "example/api:latest", 8080, true, "/", "/health")], PreparationId: pending.Id);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/deployments", foreignRequest)).StatusCode);
    }

    [Fact]
    public async Task ManagedImageAdmission_FailsClosedBeforeCreatingDeploymentOrDomains()
    {
        var seed = await SeedAsync("org_image_gate", "app_image_gate", DateTimeOffset.UtcNow);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var request = new CreateDeploymentRequest(seed.AppId, "none", null,
            [new DeploymentServiceRequest("api", null, 8080, true, "/", "/health", ImagePublicationId: "img_unavailable")]);
        var response = await client.PostAsJsonAsync("/api/deployments", request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains(ImagePublicationErrors.Unavailable, await response.Content.ReadAsStringAsync());
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.False(await db.Deployments.AnyAsync(x => x.AppId == seed.AppId));
        Assert.False(await db.Domains.AnyAsync(x => x.AppId == seed.AppId));
        var foreign = await SeedAsync("org_image_foreign", "app_image_foreign", DateTimeOffset.UtcNow);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", foreign.ApiKeyToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/deployments", request)).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingSecretAdmission_ReturnsNamedErrorBeforeCreatingDeploymentOrDomains(bool retained)
    {
        var seed = await SeedAsync("org_missing_secret", "app_missing_secret", DateTimeOffset.UtcNow);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var request = new CreateDeploymentRequest(seed.AppId, "none", null,
            [new DeploymentServiceRequest("api", "example/api:latest", 8080, true, "/", "/health",
                SecretEnv: new Dictionary<string, string> { ["Instagram__AppSecret"] = "INSTAGRAM_APP_SECRET" })]);
        if (retained)
        {
            await using var seedScope = _factory.Services.CreateAsyncScope();
            var seedDb = seedScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var prior = new Deployment
            {
                Id = "dep_retained_secret", AppId = seed.AppId, OrganizationId = seed.OrganizationId,
                Status = DeploymentStatus.Succeeded, Database = DatabaseMode.None, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            };
            prior.Services.Add(new DeploymentService
            {
                Id = "svc_retained_secret", Name = "api", Image = "example/api:latest", Port = 8080, Public = true,
                Path = "/", HealthPath = "/health", SecretEnvJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["Instagram__AppSecret"] = "INSTAGRAM_APP_SECRET" })
            });
            seedDb.Deployments.Add(prior);
            await seedDb.SaveChangesAsync();
            request = request with { Services = [new DeploymentServiceRequest("portal", "example/portal:latest", 8080, true, "/", "/health")] };
        }
        var response = await client.PostAsJsonAsync("/api/deployments", request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorResponse>();
        Assert.Equal("missing_service_secret", error!.Error.Code);
        Assert.Contains("INSTAGRAM_APP_SECRET", error.Error.Message);
        Assert.Contains("api", error.Error.Message);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.Equal(retained ? 1 : 0, await db.Deployments.CountAsync(x => x.AppId == seed.AppId));
        Assert.False(await db.Domains.AnyAsync(x => x.AppId == seed.AppId));
    }

    [Fact]
    public async Task SecretPreflight_UsesDeploymentPermissionAndReturnsNoValues()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_secret_preflight", "app_secret_preflight", now);
        var foreign = await SeedAsync("org_secret_preflight_foreign", "app_secret_preflight_foreign", now);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var request = new ValidateDeploymentSecretsRequest(seed.AppId,
            [new DeploymentSecretServiceRequest("api", new Dictionary<string, string> { ["TOKEN"] = "API_TOKEN" })]);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/secrets?appId={seed.AppId}")).StatusCode);
        var missing = await client.PostAsJsonAsync("/api/deployments/validate-secrets", request);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Contains("missing_service_secret", await missing.Content.ReadAsStringAsync());
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.AppServiceSecrets.Add(new AppServiceSecret
            {
                Id = "secret_preflight", AppId = seed.AppId, OrganizationId = seed.OrganizationId,
                ServiceName = "__app", Name = "API_TOKEN", Status = "active", StoreProvider = "unavailable-test-store",
                StorePath = "must-not-be-read", CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }
        var valid = await client.PostAsJsonAsync("/api/deployments/validate-secrets", request);
        Assert.Equal(HttpStatusCode.NoContent, valid.StatusCode);
        Assert.Empty(await valid.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", foreign.ApiKeyToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/deployments/validate-secrets", request)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var invalid = request with { Services = [new DeploymentSecretServiceRequest("api", new Dictionary<string, string> { ["TOKEN"] = "invalid secret" })] };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/deployments/validate-secrets", invalid)).StatusCode);
    }

    [Fact]
    public async Task EnvironmentEndpoints_LoadRequiredNavigationData()
    {
        var now = new DateTimeOffset(2026, 5, 12, 12, 0, 0, TimeSpan.Zero);
        var seed = await SeedAsync("org_app_api_mapping", "app_api_mapping", now);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);

        var getResponse = await client.GetAsync($"/api/environments/{seed.AppId}");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var app = await getResponse.Content.ReadFromJsonAsync<EnvironmentDetailResponse>();
        Assert.NotNull(app);
        Assert.Empty(app!.Domains);
        Assert.Empty(app.Branches);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.PatchAsJsonAsync($"/api/environments/{seed.AppId}", new { name = "removed-adapter" })).StatusCode);
        var updateResponse = await client.PatchAsJsonAsync($"/api/apps/{seed.ApplicationId}/environments/{seed.AppId}",
            new UpdateEnvironmentRequest(Name: "updated-env"));
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var updated = await updateResponse.Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>();
        Assert.NotNull(updated);
        Assert.Equal("updated-env", updated!.Name);
        Assert.Empty(updated.Domains);

        var createResponse = await client.PostAsJsonAsync("/api/apps", new
        {
            organizationId = seed.OrganizationId,
            name = "Created App API Mapping",
            slug = "created-app-api-mapping",
            initialEnvironment = new { name = "production", plan = "p0", database = "sqlite" }
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<ApplicationResponse>();
        Assert.NotNull(created);
        Assert.Empty(Assert.Single(created!.Environments).Domains);
    }

    [Fact]
    public async Task AssetPublicationIsQueuedScopedAndDoesNotChangeActiveServices()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_assets", "app_assets", now);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var app = await db.Apps.SingleAsync(x => x.Id == seed.AppId);
            await scope.ServiceProvider.GetRequiredService<ProviderCatalogService>().BindAsync(app, "p0", default);
            db.DeploymentArtifacts.Add(new DeploymentArtifact
            {
                Id = "art_asset",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                ServiceName = "cli",
                FileName = "cli.zip",
                ContentType = "application/zip",
                Sha256 = new string('a', 64),
                SizeBytes = 12,
                StoragePath = "fixture.zip",
                ManifestJson = "{}",
                Status = DeploymentArtifactStatus.Ready,
                CreatedAt = now,
                UpdatedAt = now,
                ExpiresAt = now.AddDays(1)
            });
            await db.SaveChangesAsync();
        }
        var response = await client.PostAsJsonAsync("/api/assets", new PublishAssetRequest(seed.AppId, "cli", "art_asset", new string('b', 64), "/cli-releases"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var release = (await response.Content.ReadFromJsonAsync<AssetReleaseResponse>())!;
        Assert.Equal("queued", release.Status);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var deployment = await db.Deployments.Include(d => d.Services).SingleAsync(d => d.Id == release.DeploymentId);
            Assert.Empty(deployment.Services);
            Assert.Equal(release.Id, deployment.AssetReleaseId);
            Assert.NotNull(deployment.PlanId);
            Assert.Equal($"provider_{seed.OrganizationId}_Hetzner", deployment.ProviderAccountId);
            Assert.Equal("Hetzner", deployment.ProviderType);
            Assert.Null(deployment.Domain);
            Assert.Empty(await new DeploymentServiceSetService().BuildActiveServicesAsync(db, seed.AppId, default));
            var activity = await db.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == seed.AppId);
            Assert.True(activity.LastActivityAt >= deployment.CreatedAt);
            Assert.Equal("deployment", activity.LastActivityKind);
        }
        var read = await client.GetFromJsonAsync<AssetReleaseResponse>("/api/assets/" + release.Id);
        Assert.Equal(release.Id, read!.Id);
        var bind = await client.PostAsJsonAsync("/api/deployments", new CreateDeploymentRequest(seed.AppId, "sqlite", null,
            [new("backend", "example:1", 8080, true, "/", "/health", AssetMounts: new Dictionary<string, AssetMountRequest> { ["cli"] = new(release.Id, "/app/cli-releases") })]));
        Assert.Equal(HttpStatusCode.BadRequest, bind.StatusCode);
        var foreign = await SeedAsync("org_asset_foreign", "app_asset_foreign", now);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", foreign.ApiKeyToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/assets/" + release.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/assets", new PublishAssetRequest(foreign.AppId, "cli", "art_asset", new string('b', 64), "/cli-releases"))).StatusCode);
        await using var deletionScope = _factory.Services.CreateAsyncScope();
        var deletionDb = deletionScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        deletionDb.Apps.Remove(await deletionDb.Apps.SingleAsync(x => x.Id == seed.AppId));
        await deletionDb.SaveChangesAsync();
        Assert.False(await deletionDb.AssetReleases.AnyAsync(x => x.AppId == seed.AppId));
    }

    [Fact]
    public async Task BranchEndpoints_Create_reuse_and_nest_child_apps()
    {
        var now = new DateTimeOffset(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);
        var seed = await SeedAsync("org_app_branch_api", "app_branch_api", now);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);

        var firstResponse = await client.PostAsJsonAsync($"/api/environments/{seed.AppId}/branches", new { branchName = "feature/checkout" });
        var secondResponse = await client.PostAsJsonAsync($"/api/environments/{seed.AppId}/branches", new { branchName = "feature/checkout" });

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        var first = await firstResponse.Content.ReadFromJsonAsync<EnvironmentDetailResponse>();
        var second = await secondResponse.Content.ReadFromJsonAsync<EnvironmentDetailResponse>();
        Assert.NotNull(first);
        Assert.Equal(first!.Id, second!.Id);
        Assert.Equal(seed.AppId, first.ParentAppId);
        Assert.Equal("feature-checkout", first.BranchName);
        Assert.Equal("p0", first.Plan);

        var main = await client.GetFromJsonAsync<EnvironmentDetailResponse>($"/api/environments/{seed.AppId}");
        var branch = Assert.Single(main!.Branches);
        Assert.Equal(first.Id, branch.Id);

        var applications = await client.GetFromJsonAsync<ApplicationResponse[]>($"/api/apps?organizationId={seed.OrganizationId}");
        var application = Assert.Single(applications!);
        Assert.Equal(seed.ApplicationId, application.Id);
        Assert.Equal(2, application.EnvironmentCount);
        Assert.Contains(application.Environments, environment => environment.Id == first.Id && environment.Kind == EnvironmentKinds.Preview);
    }

    [Fact]
    public async Task PreviewBranchFromNamedEnvironment_CreatesAndDeletesOnlyItsTarget()
    {
        var seed = await SeedAsync("org_named_preview", "app_named_preview", DateTimeOffset.UtcNow);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var create = await client.PostAsJsonAsync($"/api/apps/{seed.ApplicationId}/environments", new CreateEnvironmentRequest("staging", "p0", "sqlite"));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var staging = (await create.Content.ReadFromJsonAsync<ApplicationEnvironmentResponse>())!;
        var branchResponse = await client.PostAsJsonAsync($"/api/environments/{staging.Id}/branches", new EnsureAppBranchRequest("feature/from-staging"));
        Assert.True(branchResponse.StatusCode == HttpStatusCode.OK, await branchResponse.Content.ReadAsStringAsync());
        var branch = (await branchResponse.Content.ReadFromJsonAsync<EnvironmentDetailResponse>())!;
        Assert.Equal(staging.Id, branch.ParentAppId);
        Assert.Equal(seed.ApplicationId, branch.ApplicationId);
        var conflictingSource = await client.PostAsJsonAsync($"/api/environments/{seed.AppId}/branches", new EnsureAppBranchRequest("feature/from-staging"));
        Assert.Equal(HttpStatusCode.BadRequest, conflictingSource.StatusCode);
        Assert.Contains("branch_source_conflict", await conflictingSource.Content.ReadAsStringAsync());
        var nestedPreview = await client.PostAsJsonAsync($"/api/environments/{branch.Id}/branches", new EnsureAppBranchRequest("feature/nested"));
        Assert.Equal(HttpStatusCode.BadRequest, nestedPreview.StatusCode);
        Assert.Contains("branch_parent_invalid", await nestedPreview.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/environments/{staging.Id}/branches/{branch.Id}")).StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.Equal("queued", (await db.Apps.SingleAsync(x => x.Id == branch.Id)).DeletionStatus);
        Assert.Null((await db.Apps.SingleAsync(x => x.Id == staging.Id)).DeletionStatus);
        Assert.Null((await db.Apps.SingleAsync(x => x.Id == seed.AppId)).DeletionStatus);
        Assert.Null((await db.Applications.SingleAsync(x => x.Id == seed.ApplicationId)).DeletionStatus);
    }

    [Fact]
    public async Task CompleteDeploymentCollection_ExceedsLegacyLimitAndRetainsTenantBoundary()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_complete", "app_complete", now);
        var other = await SeedAsync("org_other", "app_other", now);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            for (var i = 0; i < 105; i++)
            {
                db.Deployments.Add(new Deployment { Id = $"dep_complete_{i}", OrganizationId = seed.OrganizationId, AppId = seed.AppId, Database = DatabaseMode.Sqlite, Status = DeploymentStatus.Succeeded, CreatedAt = now.AddMinutes(-i), UpdatedAt = now });
            }
            db.Deployments.Add(new Deployment { Id = "dep_other", OrganizationId = other.OrganizationId, AppId = other.AppId, Database = DatabaseMode.Sqlite, Status = DeploymentStatus.Failed, CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var legacy = await client.GetFromJsonAsync<DeploymentResponse[]>($"/api/deployments?organizationId={seed.OrganizationId}");
        var complete = await client.GetFromJsonAsync<DeploymentResponse[]>($"/api/deployments?organizationId={seed.OrganizationId}&all=true");
        Assert.Equal(100, legacy!.Length);
        Assert.Equal(105, complete!.Length);
        Assert.All(complete, deployment => Assert.Equal(seed.OrganizationId, deployment.OrganizationId));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/deployments?organizationId={other.OrganizationId}&all=true")).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeploymentTiming_IncludesPreparationAndQueueButExcludesPreviousAttempts(bool retried)
    {
        var createdAt = DateTimeOffset.UtcNow.AddHours(-3);
        var requeuedAt = retried ? createdAt.AddHours(2) : (DateTimeOffset?)null;
        var attemptStart = requeuedAt ?? createdAt;
        var seed = await SeedAsync("org_timing", "app_timing", createdAt);
        const string id = "dep_timing";
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var deployment = new Deployment
            {
                Id = id, OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                Database = DatabaseMode.Sqlite, Status = DeploymentStatus.Succeeded,
                CreatedAt = createdAt, UpdatedAt = attemptStart.AddSeconds(377),
                StartedAt = attemptStart.AddMinutes(5), CompletedAt = attemptStart.AddSeconds(377),
                Services = [new DeploymentService
                {
                    Id = "svc_timing", Name = "api", Image = "example/api:latest", Port = 8080,
                    Public = false, Path = "/", HealthPath = "/health"
                }],
                Events =
                [
                    new() { Id = "evt_build", Level = EventLevel.Info, CreatedAt = createdAt,
                        Message = "Waiting for the CLI to build and publish local images." },
                    new() { Id = "evt_queue", Level = EventLevel.Info, CreatedAt = createdAt.AddSeconds(279),
                        Message = "Deployment queued." }
                ]
            };
            if (retried)
            {
                // Deliberately insert retries out of chronological order.
                deployment.Events.Add(new() { Id = "evt_retry_latest", Level = EventLevel.Info,
                    CreatedAt = requeuedAt!.Value, Message = "Deployment manually queued." });
                deployment.Events.Add(new() { Id = "evt_retry_old", Level = EventLevel.Info,
                    CreatedAt = createdAt.AddHours(1), Message = "Deployment manually queued." });
            }
            db.Deployments.Add(deployment);
            await db.SaveChangesAsync();
        }
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var number = await NumberOfAsync(id);

        async Task<DeploymentResponse[]> ReadResponses()
        {
            var list = await client.GetFromJsonAsync<DeploymentResponse[]>($"/api/deployments?organizationId={seed.OrganizationId}&all=true");
            var detail = await client.GetFromJsonAsync<DeploymentResponse>(DeploymentPath(seed.OrganizationId, number));
            using var refresh = await client.PostAsync(DeploymentPath(seed.OrganizationId, number, "/refresh"), null);
            refresh.EnsureSuccessStatusCode();
            return [Assert.Single(list!), detail!, (await refresh.Content.ReadFromJsonAsync<DeploymentResponse>())!];
        }

        foreach (var response in await ReadResponses())
        {
            Assert.Equal(createdAt, response.CreatedAt);
            Assert.Equal(requeuedAt, response.RequeuedAt);
            Assert.Equal(attemptStart.AddMinutes(5), response.StartedAt);
            Assert.Equal(TimeSpan.FromSeconds(377), response.CompletedAt!.Value - (response.RequeuedAt ?? response.CreatedAt));
        }

        var beforeDispatch = DateTimeOffset.UtcNow;
        using var dispatched = await client.PostAsync(DeploymentPath(seed.OrganizationId, number, "/dispatch"), null);
        dispatched.EnsureSuccessStatusCode();
        var queued = (await dispatched.Content.ReadFromJsonAsync<DeploymentResponse>())!;
        Assert.InRange(queued.RequeuedAt!.Value, beforeDispatch, DateTimeOffset.UtcNow);
        foreach (var response in (await ReadResponses()).Append(queued))
        {
            Assert.Equal(createdAt, response.CreatedAt);
            Assert.Equal(queued.RequeuedAt, response.RequeuedAt);
            Assert.Equal(number, response.Number);
            Assert.Equal("queued", response.Status);
            Assert.Null(response.StartedAt);
            Assert.Null(response.CompletedAt);
        }
    }

    [Fact]
    public async Task ApiModelBindingErrors_UseControlPlaneErrorEnvelope()
    {
        var now = new DateTimeOffset(2026, 5, 20, 12, 0, 0, TimeSpan.Zero);
        var seed = await SeedAsync("org_api_model_binding", "app_api_model_binding", now);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);

        var response = await client.PostAsJsonAsync("/api/deployments", new
        {
            appId = seed.AppId,
            database = "sqlite",
            services = new[]
            {
                new
                {
                    name = "web",
                    image = "ghcr.io/customer/app/web:abc123",
                    port = "not-a-number",
                    @public = true,
                    path = "/",
                    healthPath = "/health"
                }
            }
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("validation_failed", error!.Error.Code);
        Assert.Equal("Request body is invalid.", error.Error.Message);
        Assert.NotEmpty(error.Error.Details);
    }

    [Fact]
    public async Task ArtifactDeployment_StoresLocalRuntimeImageTag()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("org_api_local_image", "app_api_local_image", now);
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.DeploymentArtifacts.Add(new DeploymentArtifact
            {
                Id = "art_local_image",
                OrganizationId = seed.OrganizationId,
                AppId = seed.AppId,
                ServiceName = "web",
                FileName = "web.zip",
                ContentType = "application/zip",
                SizeBytes = 3,
                Sha256 = "abc123",
                ManifestJson = "{}",
                StoragePath = "artifacts/art_local_image.zip",
                Status = DeploymentArtifactStatus.Ready,
                CreatedAt = now,
                UpdatedAt = now,
                ExpiresAt = now.AddHours(1),
                UploadedAt = now
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ApiKeyToken);
        var createResponse = await client.PostAsJsonAsync("/api/deployments", new CreateDeploymentRequest(
            seed.AppId,
            "sqlite",
            "abcdef1234567890",
            [new DeploymentServiceRequest("web", null, 3000, true, "/", "/health", ArtifactId: "art_local_image")]));

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<DeploymentCreateResponse>();
        Assert.NotNull(created);
        var deployment = await client.GetFromJsonAsync<DeploymentResponse>(created!.StatusUrl);
        var service = Assert.Single(deployment!.Services);
        Assert.Equal($"selfrun/app-api-local-image-web:{created.Id}", service.Image);
        Assert.DoesNotContain("ghcr.io", service.Image);
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        await _connection.DisposeAsync();
    }

    private async Task ReconcileSyntheticAllocationAsync(SeedResult seed)
    {
        await using var scope = _factory!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var provider = scope.ServiceProvider.GetRequiredService<FakeAddressProvider>();
        var address = await db.EnvironmentRetainedAddresses.SingleAsync(x => x.EnvironmentId == seed.AppId);
        Assert.Equal(EnvironmentRetainedAddressStates.Failed, address.State);
        Assert.Equal("allocation_outcome_unknown", address.LastErrorCode);
        Assert.Contains("reconcile", address.LastErrorMessage);
        Assert.StartsWith("pending:", address.ProviderAddressId);
        Assert.Equal(1, provider.AllocationCount);
        Assert.Equal(1, provider.RetainCalls);

        // Simulates an operator verifying the provider-side identity before reconciliation.
        address.ProviderAddressId = "provider-address-1";
        address.Ipv4 = "203.0.113.60";
        await db.SaveChangesAsync();
    }

    private async Task<SeedResult> SeedAsync(string organizationId, string appId, DateTimeOffset now)
    {
        await using var scope = _factory!.Services.CreateAsyncScope();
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
        var applicationId = $"application_{appId}";
        db.Applications.Add(new SelfrunApplication
        {
            Id = applicationId, OrganizationId = organizationId, Name = appId,
            Slug = appId.Replace('_', '-'), NormalizedSlug = appId.Replace('_', '-'),
            DefaultEnvironmentId = appId, LegacyRootAppId = appId, CreatedAt = now, UpdatedAt = now
        });
        db.Apps.Add(new SelfrunApp
        {
            Id = appId,
            ApplicationId = applicationId,
            EnvironmentName = "production",
            NormalizedEnvironmentName = "production",
            OrganizationId = organizationId,
            Name = appId,
            Slug = appId.Replace('_', '-'),
            Plan = AppPlan.P0,
            Database = DatabaseMode.Sqlite,
            CreatedAt = now,
            UpdatedAt = now
        });
        db.ApiKeys.Add(new ApiKey
        {
            Id = $"key_{Guid.NewGuid():N}",
            OrganizationId = organizationId,
            Name = "app-api",
            KeyPrefix = apiKeyToken.Prefix,
            KeyHash = apiKeyTokenService.Hash(apiKeyToken.Token),
            ScopesJson = JsonSerializer.Serialize(new[] { ApiKeyScopes.AppsRead, ApiKeyScopes.AppsWrite, ApiKeyScopes.DeploymentsCreate, ApiKeyScopes.DeploymentsRead }),
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();

        // A migrated installation has organization-owned rows for its legacy plan names.
        var catalog = scope.ServiceProvider.GetRequiredService<ProviderCatalogService>();
        foreach (var type in Enum.GetValues<Selfrun.Common.Providers.CloudProvider>())
        {
            var account = new ProviderAccount { Id = $"provider_{organizationId}_{type}", OrganizationId = organizationId,
                Name = type.ToString(), ProviderType = type, CredentialPath = $"fixtures/{organizationId}/{type}", CredentialGeneration = "1" };
            db.ProviderAccounts.Add(account);
            await db.SaveChangesAsync();
            foreach (var plan in Enum.GetValues<AppPlan>())
            {
                var mapping = ProviderPlanMapping.FromAppPlan(plan, new ProviderPlanOptions());
                if (mapping.Provider != type) continue;
                await catalog.CreateAsync(new(organizationId, account.Id, mapping.Region, mapping.Sku,
                    Selfrun.Common.Validation.ControlPlaneValidation.ToWireValue(plan)), default);
            }
            await db.SaveChangesAsync();
        }

        return new SeedResult(organizationId, appId, apiKeyToken.Token, applicationId);
    }

    private static string DeploymentPath(string organizationId, string number, string action = "") =>
        $"/api/deployments/{number}{action}?organizationId={Uri.EscapeDataString(organizationId)}";

    private async Task<string> NumberOfAsync(string deploymentId)
    {
        await using var scope = _factory!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        return await db.Deployments.Where(x => x.Id == deploymentId).Select(x => x.Number).SingleAsync();
    }

    private async Task<string> SeedDeploymentAsync(string id, SeedResult seed, DeploymentStatus status, DateTimeOffset? createdAt = null)
    {
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var now = createdAt ?? DateTimeOffset.UtcNow;
            db.Deployments.Add(new Deployment { Id = id, OrganizationId = seed.OrganizationId, AppId = seed.AppId,
                Status = status, CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }
        return await NumberOfAsync(id);
    }

    private sealed record SeedResult(string OrganizationId, string AppId, string ApiKeyToken, string ApplicationId);

    private sealed class AppApiFactory(
        SqliteConnection connection,
        string appDomain = "app.muni.dev",
        string? releaseMetadataPath = null,
        bool independentConnections = false,
        bool realCredentialFactory = false,
        bool legacyCloudflare = true) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:Provider"] = "Sqlite",
                    ["Secrets:EncryptionKey"] = "synthetic-app-api-test-key",
                    ["Providers:AllowLegacyConfiguration"] = "true",
                    ["ManagedDomains:ManageDnsRecords"] = "true",
                    ["ManagedDomains:Suffix"] = appDomain,
                    ["Cloudflare:ApiToken"] = legacyCloudflare ? "synthetic-cloudflare-token" : null,
                    ["Cloudflare:ZoneId"] = legacyCloudflare ? "synthetic-cloudflare-zone" : null,
                    ["ServerRelease:ManifestPath"] = releaseMetadataPath,
                    ["Firebase:ProjectId"] = "selfrun-test",
                    ["Database:RunMigrationsOnStartup"] = "false",
                    ["ConnectionStrings:Selfrun"] = "Data Source=:memory:",
                    ["Cors:AllowedOrigins:0"] = DashboardCorsOrigin
                });
            });

            builder.ConfigureTestServices(services =>
            {
                services.UseSharedSqliteConnection(connection);
                if (independentConnections)
                {
                    services.RemoveAll<DbContextOptions<SelfrunDbContext>>();
                    services.RemoveAll<IDbContextOptionsConfiguration<SelfrunDbContext>>();
                    services.AddDbContext<SelfrunDbContext>(options => options.UseSqlite(connection.ConnectionString));
                }
                services.RemoveAll<ISecretStore>();
                if (realCredentialFactory)
                {
                    services.AddSingleton<SyntheticOpenBaoHandler>();
                    services.AddSingleton<ISecretStore>(provider => new OpenBaoSecretStore(
                        new HttpClient(provider.GetRequiredService<SyntheticOpenBaoHandler>()),
                        Options.Create(new OpenBaoSecretStoreOptions { Address = "https://bao.fixture", Token = "synthetic" })));
                }
                else
                    services.AddSingleton<ISecretStore, FixtureSecretStore>();
                services.RemoveAll<IVpsProviderRegistry>();
                services.AddSingleton<FakeAddressProvider>();
                services.AddSingleton<IVpsProviderRegistry>(provider => new SnapshotTestProviderRegistry(
                    realCredentialFactory ? provider.GetRequiredService<FakeAddressProvider>() : null));
                if (!realCredentialFactory)
                {
                    services.RemoveAll<ProviderAccountClientFactory>();
                    services.AddSingleton<ProviderAccountClientFactory, FakeAddressProviderAccountFactory>();
                }
                services.RemoveAll<ICloudflareDnsClient>();
                services.AddSingleton<FakeSleepDns>();
                services.AddSingleton<ICloudflareDnsClient>(provider => provider.GetRequiredService<FakeSleepDns>());
                services.RemoveAll<ICustomDomainDnsResolver>();
                services.AddSingleton<FakeCustomDomainDnsResolver>();
                services.AddSingleton<ICustomDomainDnsResolver>(provider => provider.GetRequiredService<FakeCustomDomainDnsResolver>());
            });
        }
    }

    private sealed class FakeAddressProviderAccountFactory(FakeAddressProvider provider)
        : ProviderAccountClientFactory(null!, null!, null!, null!, null!, null!, null!)
    {
        public bool CredentialsAvailable { get; set; } = true;
        public Exception? FailureBeforeDispatch { get; set; }
        public TaskCompletionSource<bool>? CreateStarted { get; set; }
        public TaskCompletionSource<bool>? CreateRelease { get; set; }
        public IVpsProviderClient? ProviderOverride { get; set; }

        public override async Task<IVpsProviderClient> CreateAsync(
            string organizationId,
            string providerAccountId,
            CancellationToken ct,
            bool allowDisabled = true)
        {
            CreateStarted?.TrySetResult(true);
            if (CreateRelease is not null)
                await CreateRelease.Task.WaitAsync(ct);
            if (FailureBeforeDispatch is not null)
                throw FailureBeforeDispatch;
            if (!CredentialsAvailable)
                throw new SecretStoreUnavailableException("Synthetic credential outage.");
            return ProviderOverride ?? provider;
        }
    }

    private sealed class FakeAddressProvider : IVpsProviderClient, IVpsProviderAddressClient
    {
        private ProviderRetainedAddress? _retainedAddress;
        private bool _failedAfterAllocation;
        private bool _failedAfterAssignment;

        public CloudProvider Provider => CloudProvider.Hetzner;
        public bool FailAfterFirstAllocation { get; set; }
        public bool FailCredentialsAfterFirstAllocation { get; set; }
        public bool FailAfterFirstAllocationWithMalformedResponse { get; set; }
        public bool FailAfterFirstAssignment { get; set; }
        public int RetainCalls { get; private set; }
        public int AllocationCount { get; private set; }
        public int AssignmentCalls { get; private set; }
        public string? AssignedServerId { get; private set; }
        public TaskCompletionSource<bool>? DeletionStarted { get; set; }
        public TaskCompletionSource<bool>? DeletionRelease { get; set; }
        private bool _serverDeleted;

        public Task<ProviderServerInfo?> FindServerAsync(string serverName, CancellationToken cancellationToken = default) =>
            Task.FromResult<ProviderServerInfo?>(null);

        public Task<ProviderServerInfo> CreateServerAsync(CreateServerRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ProviderServerStatus> GetServerStatusAsync(string serverId, CancellationToken cancellationToken = default) =>
            DeletionStarted is null ? throw new NotSupportedException() :
            Task.FromResult(new ProviderServerStatus(serverId, _serverDeleted ? "not_found" : "running", RawStatus: _serverDeleted ? "404" : "running"));

        public async Task DeleteServerAsync(string serverId, CancellationToken cancellationToken = default)
        {
            if (DeletionStarted is null || DeletionRelease is null) throw new NotSupportedException();
            DeletionStarted.TrySetResult(true);
            await DeletionRelease.Task.WaitAsync(cancellationToken);
            _serverDeleted = true;
        }

        public async Task<ProviderRetainedAddress> RetainServerAddressAsync(string serverId, CancellationToken cancellationToken = default)
        {
            RetainCalls++;
            AllocationCount++;
            _retainedAddress = new ProviderRetainedAddress(
                $"provider-address-{AllocationCount}", "203.0.113.60", "nbg1", "nbg1-dc3");

            AllocationStarted?.TrySetResult(true);
            if (AllocationRelease is not null)
                await AllocationRelease.Task.WaitAsync(cancellationToken);

            if (FailAfterFirstAllocation && !_failedAfterAllocation)
            {
                _failedAfterAllocation = true;
                throw new HttpRequestException("Synthetic lost reservation response after allocation.");
            }
            if (FailCredentialsAfterFirstAllocation && !_failedAfterAllocation)
            {
                _failedAfterAllocation = true;
                throw new SecretStoreUnavailableException("Synthetic credential failure after provider dispatch.");
            }
            if (FailAfterFirstAllocationWithMalformedResponse && !_failedAfterAllocation)
            {
                _failedAfterAllocation = true;
                throw new InvalidOperationException("Synthetic malformed reservation response after allocation.");
            }

            return _retainedAddress;
        }

        public TaskCompletionSource<bool>? AllocationStarted { get; set; }
        public TaskCompletionSource<bool>? AllocationRelease { get; set; }

        public Task<ProviderRetainedAddress?> GetRetainedAddressAsync(string addressId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_retainedAddress?.Id == addressId ? _retainedAddress : null);

        public Task EnsureSurvivesServerDeletionAsync(string addressId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task AssignRetainedAddressAsync(string addressId, string serverId, CancellationToken cancellationToken = default)
        {
            AssignmentCalls++;
            AssignedServerId = serverId;
            if (FailAfterFirstAssignment && !_failedAfterAssignment)
            {
                _failedAfterAssignment = true;
                throw new HttpRequestException("Synthetic lost assignment response after assignment.");
            }

            return Task.CompletedTask;
        }

        public Task ReleaseRetainedAddressAsync(string addressId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeSleepDns : ICloudflareDnsClient
    {
        private bool _failedAfterUpsert;

        public bool FailAfterFirstUpsert { get; set; }
        public TaskCompletionSource<bool>? UpsertStarted { get; set; }
        public TaskCompletionSource<bool>? UpsertRelease { get; set; }
        public int UpsertCalls { get; private set; }
        public Dictionary<string, string> Records { get; } = new(StringComparer.Ordinal);

        public Task DeleteDnsRecordsAsync(string hostname, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public async Task UpsertDnsRecordAsync(string hostname, string ipAddress, CancellationToken cancellationToken = default)
        {
            UpsertCalls++;
            UpsertStarted?.TrySetResult(true);
            if (UpsertRelease is not null)
                await UpsertRelease.Task.WaitAsync(cancellationToken);
            Records[hostname] = ipAddress;
            if (FailAfterFirstUpsert && !_failedAfterUpsert)
            {
                _failedAfterUpsert = true;
                throw new HttpRequestException("Synthetic lost DNS response after record update.");
            }
        }

        public Task WaitForPropagationAsync(
            string hostname,
            string expectedIp,
            TimeSpan timeout,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeCustomDomainDnsResolver : ICustomDomainDnsResolver
    {
        public string? Token { get; set; }
        public IReadOnlyList<string>? ARecords { get; set; }
        public IReadOnlyList<string>? AaaaRecords { get; set; }

        public Task<IReadOnlyList<string>> QueryAsync(
            string hostname,
            int type,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>(type switch
            {
                1 when ARecords is not null => ARecords,
                28 when AaaaRecords is not null => AaaaRecords,
                _ => Token is null ? [] : [Token]
            });
    }

    private sealed class SnapshotTestProviderRegistry(FakeAddressProvider? addressProvider = null) : IVpsProviderRegistry
    {
        private readonly IVpsProviderRegistry _inner = VpsProviderRegistry.CreateDefault();
        public bool SupportsSnapshots { get; set; } = true;
        public FakeAddressProvider? AddressProvider { get; } = addressProvider;
        public IVpsProviderClient? ProviderOverride { get; set; }

        public IReadOnlyList<ProviderDescriptor> GetAll() => _inner.GetAll();
        public IReadOnlyList<ProviderDescriptor> GetSupported() => _inner.GetSupported();
        public bool TryGet(CloudProvider provider, out IVpsProviderRegistration registration)
        {
            if (_inner.TryGet(provider, out var inner))
            {
                registration = new SnapshotTestProviderRegistration(inner, this);
                return true;
            }
            registration = null!;
            return false;
        }
        public bool TryGetByWireType(string wireType, out IVpsProviderRegistration registration)
        {
            if (_inner.TryGetByWireType(wireType, out var inner))
            {
                registration = new SnapshotTestProviderRegistration(inner, this);
                return true;
            }
            registration = null!;
            return false;
        }
        public bool IsSupported(CloudProvider provider) => _inner.IsSupported(provider);
        public bool IsSupported(string wireType) => _inner.IsSupported(wireType);
        public IVpsProviderRegistration GetRequired(CloudProvider provider) =>
            new SnapshotTestProviderRegistration(_inner.GetRequired(provider), this);
        public IVpsProviderRegistration GetRequiredByWireType(string wireType) =>
            new SnapshotTestProviderRegistration(_inner.GetRequiredByWireType(wireType), this);
        public bool TryParseBuiltIn(string wireType, out CloudProvider provider) =>
            _inner.TryParseBuiltIn(wireType, out provider);
        public string GetWireType(CloudProvider provider) => _inner.GetWireType(provider);
    }

    private sealed class SnapshotTestProviderRegistration(
        IVpsProviderRegistration inner,
        SnapshotTestProviderRegistry owner) : IVpsProviderRegistration
    {
        public ProviderDescriptor Descriptor => inner.Descriptor with
        {
            Capabilities = inner.Descriptor.Capabilities with { SupportsSnapshots = owner.SupportsSnapshots }
        };
        public IProviderErrorClassifier ErrorClassifier => inner.ErrorClassifier;
        public bool IsEnabledByOptions => inner.IsEnabledByOptions;
        public IVpsProviderClient CreateClient(ProviderClientCreationContext context) =>
            owner.ProviderOverride ?? owner.AddressProvider ?? inner.CreateClient(context);
    }

    private sealed class SyntheticDigitalOceanAllocationHandler : HttpMessageHandler
    {
        public bool LoseCreateResponse { get; init; }
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add($"{request.Method} {path}");
            if (request.Method == HttpMethod.Post && LoseCreateResponse)
                throw new HttpRequestException("Synthetic lost create response.");
            var json = path.EndsWith("/droplets/600", StringComparison.Ordinal)
                ? """{"droplet":{"id":600,"region":{"slug":"nyc1"}}}"""
                : request.Method == HttpMethod.Get && path.EndsWith("/reserved_ips", StringComparison.Ordinal)
                    ? """{"reserved_ips":[]}"""
                    : """{"reserved_ip":{"ip":"203.0.113.60","region":{"slug":"nyc1"},"droplet":{"id":600}}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class SyntheticOpenBaoHandler : HttpMessageHandler
    {
        public bool Malformed { get; set; } = true;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Malformed ? """{"data":{"data":""" : """{"data":{"data":{"value":"synthetic-provider-token"}}}""")
            });
    }

    private sealed class FixtureSecretStore : ISecretStore
    {
        public Task<StoredSecretReference> PutAsync(SecretStoreWriteRequest request, CancellationToken ct) =>
            Task.FromResult(new StoredSecretReference("fixture", "fixture/secret", "1"));
        public Task<string> GetAsync(StoredSecretReference reference, CancellationToken ct) => Task.FromResult("synthetic-provider-token");
        public Task DeleteAsync(StoredSecretReference reference, CancellationToken ct) => Task.CompletedTask;
    }
}
