using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Selfrun.Api.Auth;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;

namespace Selfrun.Tests;

public sealed partial class ProviderCatalogApiTests
{
    private static readonly string PinnedRegionalImage = $"registry.example.test/project/web@sha256:{new string('a', 64)}";
    private static readonly DeploymentServiceRequest RegionalWeb = new("web", PinnedRegionalImage, 8080, true,
        "/", "/ready", Workload: RegionalPlacementService.StatelessHttp);
    private static readonly CreateDeploymentRequest RegionalRelease = new("app_regional", "none", null, [RegionalWeb], PlacementRevision: 1);

    [Fact]
    public async Task LoadBalancerRemovalIsEnvironmentScopedAndDoesNotInterruptAnActiveRelease()
    {
        var app = await SeedRegionalAsync();
        using var factory = RegionalAdmissionFactory();
        using var client = RegionalClient(factory.CreateClient(), _managementToken);
        using var foreign = RegionalClient(factory.CreateClient(), await AddOrganizationAsync("org_foreign"));
        var path = $"/api/environments/{app.Id}/load-balancers";

        Assert.Equal(HttpStatusCode.Forbidden, (await foreign.DeleteAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(path)).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<string[]>(path))!);
        var release = await SuccessAsync<DeploymentCreateResponse>(await client.PostAsJsonAsync("/api/deployments", RegionalRelease));
        await ErrorAsync(await client.DeleteAsync(path), "regional_routing_busy");

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.True(await db.Apps.AnyAsync(x => x.Id == app.Id));
        Assert.Equal(DeploymentStatus.Queued, (await db.Deployments.SingleAsync(x => x.Id == release.Id)).Status);
        Assert.Equal(2, await db.EnvironmentPlacements.CountAsync(x => x.AppId == app.Id));
        Assert.Equal(3, await db.EnvironmentTargets.CountAsync(x => x.AppId == app.Id));
    }

    [Fact]
    public async Task RegionalAdmissionDefaultOffAndExistingOperatorPolicyStillApplies()
    {
        await SeedRegionalAsync();
        using var defaultClient = Client();
        await ErrorAsync(await defaultClient.PostAsJsonAsync("/api/deployments", RegionalRelease), RegionalPlacementService.DeploymentUnavailable);
        using var enabled = RegionalAdmissionFactory();
        using var limited = RegionalClient(enabled.CreateClient(), await AddKeyAsync(OrganizationId, [ApiKeyScopes.DeploymentsCreate]));
        using var foreign = RegionalClient(enabled.CreateClient(), await AddOrganizationAsync("org_foreign"));
        Assert.Equal(HttpStatusCode.Forbidden, (await limited.PostAsJsonAsync("/api/deployments", RegionalRelease)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await foreign.PostAsJsonAsync("/api/deployments", RegionalRelease)).StatusCode);
        await AssertNoRegionalAdmissionAsync();
    }

    [Fact]
    public async Task RegionalAdmissionPersistsSnapshotRedispatchesInPlaceAndAdmitsTheNextRelease()
    {
        var app = await SeedRegionalAsync();
        using var factory = RegionalAdmissionFactory();
        using var client = RegionalClient(factory.CreateClient(), _managementToken);
        var release = await SuccessAsync<DeploymentCreateResponse>(await client.PostAsJsonAsync("/api/deployments", RegionalRelease));
        Assert.Equal("queued", release.Status);
        await ErrorAsync(await client.PostAsJsonAsync("/api/deployments", RegionalRelease), "deployment_active");

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var deployment = await db.Deployments.Include(x => x.Services).SingleAsync();
        Assert.Equal(release.Id, deployment.Id);
        Assert.Equal(DeploymentStatus.Queued, deployment.Status);
        Assert.Null(deployment.PlanId);
        Assert.Null(deployment.ProviderType);
        var service = Assert.Single(deployment.Services);
        Assert.Equal(PinnedRegionalImage, service.Image);
        Assert.Equal("stateless_http", service.Workload);
        var replay = Assert.Single(await new DeploymentServiceSetService().BuildMergedServicesAsync(db, app.Id, deployment.Services, default));
        Assert.Equal(service.Image, replay.Image);
        Assert.Equal(service.Workload, replay.Workload);
        var targets = await db.DeploymentTargets.OrderBy(x => x.PlacementPosition).ThenBy(x => x.TargetOrdinal).ToListAsync();
        Assert.Equal(new[] { ("eu", "fsn1", "linux/amd64", 1), ("eu", "fsn1", "linux/amd64", 2), ("us", "nyc3", "linux/arm64", 1) },
            targets.Select(x => (x.PlanId, x.Region, x.BuildPlatform, x.TargetOrdinal)));
        Assert.All(targets, target =>
        {
            Assert.Equal((deployment.Id, app.Id, app.OrganizationId, 1L), (target.DeploymentId, target.AppId, target.OrganizationId, target.PlacementRevision));
            Assert.Equal(RegionalTargetStatuses.Pending, target.Status);
        });
        Assert.Equal(3, await db.EnvironmentTargets.CountAsync());
        Assert.Equal("web", (await db.Domains.SingleAsync()).ServiceName);
        Assert.Empty(await db.EnvironmentPowerOperations.ToListAsync());
        Assert.Empty(await db.ServerInstances.ToListAsync());
        Assert.Empty(_factory.Cloud.Requests);

        deployment.Status = DeploymentStatus.Failed;
        deployment.FailureCode = "synthetic_worker_failure";
        await db.SaveChangesAsync();
        var retried = await SuccessAsync<DeploymentResponse>(
            await client.PostAsync($"/api/deployments/{release.Number}/dispatch?organizationId={OrganizationId}", null));
        Assert.Equal(release.Id, retried.Id);
        await db.Entry(deployment).ReloadAsync();
        Assert.Equal(DeploymentStatus.Queued, deployment.Status);
        Assert.Null(deployment.FailureCode);
        Assert.Equal(1, await db.Deployments.CountAsync());
        Assert.Equal(3, await db.DeploymentTargets.CountAsync(x => x.DeploymentId == release.Id));
        Assert.Equal(3, await db.EnvironmentTargets.CountAsync());

        // The next release reuses the environment's targets and restores a binding disabled by load-balancing removal.
        deployment.Status = DeploymentStatus.Succeeded;
        await db.SaveChangesAsync();
        await db.Domains.ExecuteUpdateAsync(x => x.SetProperty(d => d.Status, DomainBindingService.StatusDisabled));
        var nextImage = $"registry.example.test/project/web@sha256:{new string('b', 64)}";
        var next = await SuccessAsync<DeploymentCreateResponse>(await client.PostAsJsonAsync("/api/deployments",
            RegionalRelease with { Services = [RegionalWeb with { Image = nextImage }] }));
        Assert.NotEqual(release.Id, next.Id);
        Assert.Equal(3, await db.EnvironmentTargets.CountAsync());
        Assert.Equal(
            (await db.DeploymentTargets.Where(x => x.DeploymentId == release.Id).Select(x => x.TargetId).OrderBy(x => x).ToListAsync()),
            await db.DeploymentTargets.Where(x => x.DeploymentId == next.Id).Select(x => x.TargetId).OrderBy(x => x).ToListAsync());
        Assert.Equal(DomainBindingService.StatusPendingApply, (await db.Domains.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(nextImage, (await db.DeploymentServices.AsNoTracking().SingleAsync(x => x.DeploymentId == next.Id)).Image);
        await ErrorAsync(await client.PostAsync($"/api/deployments/{release.Number}/dispatch?organizationId={OrganizationId}", null),
            "deployment_active");
    }

    [Fact]
    public async Task RegionalAdmissionRejectsEnvironmentsWithSingleServerReleases()
    {
        var app = await SeedRegionalAsync();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.Deployments.Add(new Deployment { Id = "dep_legacy", AppId = app.Id, OrganizationId = app.OrganizationId,
                Status = DeploymentStatus.Succeeded, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        using var factory = RegionalAdmissionFactory();
        using var client = RegionalClient(factory.CreateClient(), _managementToken);
        await ErrorAsync(await client.PostAsJsonAsync("/api/deployments", RegionalRelease), "regional_legacy_cutover_required");
        await using var check = factory.Services.CreateAsyncScope();
        Assert.Empty(await check.ServiceProvider.GetRequiredService<SelfrunDbContext>().DeploymentTargets.ToListAsync());
    }

    [Theory]
    [InlineData("stale", "revision_conflict")]
    [InlineData("omitted", "revision_conflict")]
    [InlineData("scope", "plan_not_found")]
    [InlineData("tag", "regional_image_not_pinned")]
    [InlineData("worker", "invalid_regional_placement")]
    [InlineData("publication", "regional_workload_unsupported")]
    [InlineData("preparation", "regional_workload_unsupported")]
    [InlineData("single-host-plan", "regional_workload_unsupported")]
    public async Task InvalidRegionalRequestDoesNotMutateAdmissionState(string scenario, string code)
    {
        var app = await SeedRegionalAsync();
        using var factory = RegionalAdmissionFactory();
        using var client = RegionalClient(factory.CreateClient(), _managementToken);
        var request = scenario switch
        {
            "stale" => RegionalRelease with { PlacementRevision = 2 },
            "omitted" => RegionalRelease with { PlacementRevision = null },
            "tag" => RegionalRelease with { Services = [RegionalWeb with { Image = "registry.example.test/project/web:latest" }] },
            "worker" => RegionalRelease with { Services = [RegionalWeb with { Workload = null }] },
            "publication" => RegionalRelease with { Services = [RegionalWeb with { Image = null, ImagePublicationId = "synthetic" }] },
            "preparation" => RegionalRelease with { PreparationId = "dep_synthetic" },
            "single-host-plan" => RegionalRelease with { Plan = "eu" },
            _ => RegionalRelease
        };
        if (scenario == "scope")
        {
            await AddOrganizationAsync("org_foreign");
            await using var scope = _factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            var foreign = new ProviderAccount { Id = "account_foreign", OrganizationId = "org_foreign",
                Name = "Foreign", CredentialPath = "fixture/foreign", CredentialGeneration = "synthetic", ProviderType = Selfrun.Common.Providers.CloudProvider.Hetzner };
            db.ProviderPlans.Add(new ProviderPlan { Id = "foreign_plan", OrganizationId = "org_foreign", ProviderAccount = foreign,
                Name = "foreign", NormalizedName = "FOREIGN", Region = "fsn1", Sku = "synthetic-sku", BuildPlatform = "linux/amd64" });
            (await db.EnvironmentPlacements.SingleAsync(x => x.AppId == app.Id && x.Name == "Europe")).PlanId = "foreign_plan";
            await db.SaveChangesAsync();
        }
        await ErrorAsync(await client.PostAsJsonAsync("/api/deployments", request), code);
        await AssertNoRegionalAdmissionAsync();
    }

    [Fact]
    public async Task EnabledRegionalAdmissionDoesNotAllowBuildPreparation()
    {
        var app = await SeedRegionalAsync();
        using var factory = RegionalAdmissionFactory();
        using var client = RegionalClient(factory.CreateClient(), _managementToken);
        await ErrorAsync(await client.PostAsJsonAsync("/api/deployments/preparations",
            new StartDeploymentPreparationRequest(app.Id, Guid.NewGuid().ToString(), ["web"])),
            RegionalPlacementService.DeploymentUnavailable);
        await AssertNoRegionalAdmissionAsync();
    }

    [Fact]
    public async Task RegionalAdmissionRollsBackAlreadyMaterializedTargetsWhenHostnameConflicts()
    {
        var app = await SeedRegionalAsync();
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var organization = await db.Organizations.SingleAsync(x => x.Id == app.OrganizationId);
        db.Apps.Add(new SelfrunApp { Id = "app_other", OrganizationId = app.OrganizationId, Name = "Other", Slug = "other" });
        db.Domains.Add(new Domain { Id = "domain_other", AppId = "app_other", OrganizationId = app.OrganizationId, ServiceName = "web",
            Kind = DomainBindingService.KindSelfrunSubdomain, Status = DomainBindingService.StatusPendingApply,
            DnsStatus = DomainBindingService.DnsPending, ApplyStatus = DomainBindingService.ApplyPending, SslStatus = DomainBindingService.SslPending,
            Hostname = DomainBindingService.DefaultHostname(organization.Slug, app.Slug, "web", "apps.example.test") });
        await db.SaveChangesAsync();
        using var factory = RegionalAdmissionFactory();
        using var client = RegionalClient(factory.CreateClient(), _managementToken);
        await ErrorAsync(await client.PostAsJsonAsync("/api/deployments", RegionalRelease), "domain_hostname_taken");
        await AssertNoRegionalAdmissionAsync(expectedBinding: "domain_other");
    }

    [Fact]
    public async Task RegionalRevisionCannotFallBackToLegacyAndLegacyAdmissionStillReservesPlan()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        await RegionalPlacementTests.SeedAsync(db, OrganizationId);
        using var factory = RegionalAdmissionFactory();
        using var client = RegionalClient(factory.CreateClient(), _managementToken);
        await ErrorAsync(await client.PostAsJsonAsync("/api/deployments", RegionalRelease), "revision_conflict");
        await AssertNoRegionalAdmissionAsync();

        _factory.Secrets.Values["fixture/eu"] = "synthetic-legacy-reservation-token";
        var request = RegionalRelease with { PlacementRevision = null, Plan = "eu",
            Services = [RegionalWeb with { Image = "example/web:latest", Workload = null }] };
        await SuccessAsync<DeploymentCreateResponse>(await client.PostAsJsonAsync("/api/deployments", request));
        Assert.Equal("eu", (await db.Deployments.AsNoTracking().SingleAsync()).PlanId);
        Assert.False(await db.DeploymentTargets.AnyAsync());
    }

    private async Task<SelfrunApp> SeedRegionalAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var app = await RegionalPlacementTests.SeedAsync(db, OrganizationId);
        db.BootstrapRecords.Add(new BootstrapRecord { InstallationId = "synthetic", OperationId = "synthetic",
            State = "ready", OrganizationId = OrganizationId });
        db.ManagedDnsCredentials.Add(new ManagedDnsCredential { ZoneId = "synthetic", ZoneName = "example.test",
            ValidationStatus = ManagedDnsValidationStatuses.Valid, CredentialPath = "fixture/cloudflare", CredentialGeneration = "synthetic" });
        await db.SaveChangesAsync();
        var placements = scope.ServiceProvider.GetRequiredService<RegionalPlacementService>();
        await scope.ServiceProvider.GetRequiredService<DeploymentPreparationService>().LockedAsync(app.Id,
            () => placements.ReplaceAsync(app, new(0, [new("Europe", "eu", 1, 2), new("US", "us", 1, 1)]), "example.test", default), default);
        return app;
    }

    private WebApplicationFactory<Program> RegionalAdmissionFactory() =>
        _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
            new Dictionary<string, string?> { ["RegionalDeploymentAdmission:Enabled"] = "true",
                ["ManagedDomains:Suffix"] = "apps.example.test", ["ManagedDomains:ManageDnsRecords"] = "true" })));

    private static HttpClient RegionalClient(HttpClient client, string token)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task AssertNoRegionalAdmissionAsync(string? expectedBinding = null)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.False(await db.Deployments.AnyAsync());
        Assert.False(await db.DeploymentTargets.AnyAsync());
        Assert.False(await db.EnvironmentTargets.AnyAsync());
        Assert.Equal(expectedBinding is null ? [] : new[] { expectedBinding }, await db.Domains.Select(x => x.Id).ToArrayAsync());
        Assert.False(await db.EnvironmentPowerOperations.AnyAsync());
        Assert.False(await db.ProviderPlans.AnyAsync(x => x.ProvisioningLockedAt != null || x.Revision != 1));
        Assert.Empty(_factory.Cloud.Requests);
        Assert.Empty(_factory.Secrets.Values);
    }
}
