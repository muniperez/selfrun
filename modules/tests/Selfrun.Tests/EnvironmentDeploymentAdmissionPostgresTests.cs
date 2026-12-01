using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Selfrun.Common.Auth;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers;
using Selfrun.Common.Services;

namespace Selfrun.Tests;

public sealed partial class ApplicationEnvironmentMigrationPostgresTests
{
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "multiple")]
    [InlineData(true, "account")]
    [InlineData(true, "plan")]
    [InlineData(true, "legacy_multiple")]
    [InlineData(true, "legacy_owner")]
    public async Task DeploymentAdmissionWithRetiredServersPreservesPlacementSafety(bool artifactBacked, string? conflict)
    {
        if (Environment.GetEnvironmentVariable("SELFRUN_TEST_POSTGRES_CONNECTION_STRING") is { Length: > 0 } connection)
            await VerifyAdmission(new DbContextOptionsBuilder<SelfrunDbContext>().UseNpgsql(connection).Options);
        else
            await WithPostgres(VerifyAdmission);

        async Task VerifyAdmission(DbContextOptions<SelfrunDbContext> options)
        {
            await using var setup = new SelfrunDbContext(options);
            await using var factory = new DeploymentAdmissionFactory(setup.Database.GetConnectionString()!);
            using var client = factory.CreateClient();
            var suffix = Guid.NewGuid().ToString("N");
            var organizationId = "org_" + suffix;
            var environmentId = "env_" + suffix;
            var applicationId = "application_" + suffix;
            var accountId = "account_" + suffix;
            var planId = "plan_" + suffix;
            var artifactId = "artifact_" + suffix;
            var legacy = conflict?.StartsWith("legacy_", StringComparison.Ordinal) == true;
            var now = DateTimeOffset.UtcNow;
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
                await db.Database.MigrateAsync();
                var tokens = scope.ServiceProvider.GetRequiredService<IApiKeyTokenService>();
                var token = tokens.Generate();
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
                db.Organizations.Add(new Organization { Id = organizationId, Name = "Synthetic", Slug = "org-" + suffix });
                db.Applications.Add(new SelfrunApplication
                {
                    Id = applicationId, OrganizationId = organizationId, Name = "Synthetic",
                    Slug = "application-" + suffix, NormalizedSlug = "application-" + suffix,
                    DefaultEnvironmentId = environmentId, LegacyRootAppId = environmentId
                });
                db.Apps.Add(new SelfrunApp
                {
                    Id = environmentId, OrganizationId = organizationId, Name = "Synthetic",
                    Slug = "env-" + suffix, Database = DatabaseMode.Sqlite, PlanId = legacy ? null : planId,
                    ApplicationId = applicationId, EnvironmentName = "sqlite", NormalizedEnvironmentName = "sqlite"
                });
                db.ApiKeys.Add(new ApiKey
                {
                    Id = "key_" + suffix, OrganizationId = organizationId, Name = "Synthetic",
                    KeyPrefix = token.Prefix, KeyHash = tokens.Hash(token.Token),
                    ScopesJson = JsonSerializer.Serialize(new[] { ApiKeyScopes.DeploymentsCreate })
                });
                db.ProviderAccounts.Add(new ProviderAccount
                {
                    Id = accountId, OrganizationId = organizationId, Name = "Synthetic",
                    ProviderType = CloudProvider.Hetzner, CredentialPath = "synthetic", CredentialGeneration = "test"
                });
                db.ProviderPlans.Add(new ProviderPlan
                {
                    Id = planId, OrganizationId = organizationId, ProviderAccountId = accountId,
                    Name = "synthetic", NormalizedName = "SYNTHETIC", Region = "nbg1", Sku = "cx22",
                    Image = "ubuntu-24.04", ProvisioningLockedAt = now.AddHours(-1)
                });
                db.ProviderPlanNames.Add(new ProviderPlanName
                {
                    OrganizationId = organizationId, PlanId = planId, NormalizedName = "SYNTHETIC"
                });
                db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
                {
                    EnvironmentId = environmentId, PowerState = EnvironmentPowerStates.Asleep,
                    AddressMode = EnvironmentAddressModes.Retained, StateChangedAt = now, Revision = 3
                });
                db.EnvironmentSnapshots.Add(new EnvironmentSnapshot
                {
                    Id = "snapshot_" + suffix, EnvironmentId = environmentId, OrganizationId = organizationId,
                    ProviderAccountId = accountId, Provider = "hetzner", ProviderImageId = "synthetic-image",
                    Region = "nbg1", Sku = "cx22", ServerName = "synthetic",
                    AddressMode = EnvironmentAddressModes.Retained, Status = EnvironmentSnapshotStatuses.Current,
                    CreatedAt = now
                });
                db.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
                {
                    Id = "address_" + suffix, EnvironmentId = environmentId, OrganizationId = organizationId,
                    Provider = "hetzner", ProviderAccountId = accountId, ProviderAddressId = "synthetic-ip",
                    Ipv4 = "192.0.2.1", Region = "nbg1", State = EnvironmentRetainedAddressStates.Unassigned
                });
                db.AppStorageVolumes.Add(new AppStorageVolume
                {
                    Id = "volume_" + suffix, AppId = environmentId, OrganizationId = organizationId,
                    ProviderAccountId = accountId, Name = "data", Region = "nbg1", ProviderVolumeId = "synthetic-volume",
                    CreationAttempted = true, SizeGb = 10, Uid = 1000, Gid = 1000
                });
                for (var index = 0; index < 2; index++)
                    db.ServerInstances.Add(new ServerInstance
                    {
                        Id = $"retired_{index}_{suffix}", OrganizationId = organizationId, AppId = environmentId,
                        ProviderAccountId = accountId, PlanId = planId, Provider = "hetzner",
                        ProviderServerId = $"synthetic-retired-{index}", Region = "nbg1", Sku = "cx22",
                        Status = ServerInstance.RetiredStatus, BootstrapStatus = "ready",
                        HostKeyFingerprint = "SHA256:synthetic", HostKeyVerifiedAt = now.AddHours(-1)
                    });
                if (conflict is not null)
                {
                    var owner = conflict == "legacy_owner" ? "other_org_" + suffix : organizationId;
                    var account = conflict is "account" or "legacy_owner" ? "other_account_" + suffix : accountId;
                    var plan = conflict == "plan" ? "other_plan_" + suffix : planId;
                    if (owner != organizationId)
                        db.Organizations.Add(new Organization { Id = owner, Name = "Other", Slug = "other-" + suffix });
                    if (account != accountId)
                        db.ProviderAccounts.Add(new ProviderAccount
                        {
                            Id = account, OrganizationId = owner, Name = "Other", ProviderType = CloudProvider.Hetzner,
                            CredentialPath = "synthetic", CredentialGeneration = "test"
                        });
                    if (plan != planId)
                        db.ProviderPlans.Add(new ProviderPlan
                        {
                            Id = plan, OrganizationId = organizationId, ProviderAccountId = accountId,
                            Name = "other", NormalizedName = "OTHER", Region = "nbg1", Sku = "cx22"
                        });
                    for (var index = 0; index < (conflict.EndsWith("multiple", StringComparison.Ordinal) ? 2 : 1); index++)
                        db.ServerInstances.Add(CurrentServer($"current_{index}_{suffix}", owner, account, plan));
                }
                db.DeploymentArtifacts.Add(new DeploymentArtifact
                {
                    Id = artifactId, OrganizationId = organizationId, AppId = environmentId, ServiceName = "web",
                    FileName = "synthetic.tar.gz", ContentType = "application/gzip", ManifestJson = "{}",
                    StoragePath = "synthetic", Status = DeploymentArtifactStatus.Ready,
                    CreatedAt = now, UpdatedAt = now, ExpiresAt = now.AddHours(1)
                });
                await db.SaveChangesAsync();
                var previous = new DeploymentLifecycleService(new IdGenerator(), TimeProvider.System).CreateQueued(
                    await db.Apps.SingleAsync(x => x.Id == environmentId),
                    new CreateDeploymentRequest(environmentId, "sqlite", null,
                        [new DeploymentServiceRequest("web", "nginx:latest", 80, true, "/", "/",
                            Storage: new Dictionary<string, StorageMountRequest> { ["data"] = new(10, "/state", 1000, 1000) })]));
                previous.Status = DeploymentStatus.Succeeded;
                previous.CreatedAt = now.AddHours(-1);
                previous.CompletedAt = now.AddMinutes(-30);
                db.Deployments.Add(previous);
                db.EnvironmentPowerOperations.Add(new EnvironmentPowerOperation
                {
                    Id = "sleep_" + suffix, OrganizationId = organizationId, EnvironmentId = environmentId,
                    Kind = "sleep", Trigger = "manual_cli", Status = EnvironmentPowerOperationStatuses.Completed,
                    Step = "finish", CreatedAt = now.AddMinutes(-5), UpdatedAt = now, CompletedAt = now
                });
                await scope.ServiceProvider.GetRequiredService<DomainBindingService>().EnsureDefaultBindingsAsync(
                    await db.Organizations.SingleAsync(x => x.Id == organizationId),
                    await db.Apps.SingleAsync(x => x.Id == environmentId),
                    [new DeploymentServiceRequest("web", "nginx:latest", 80, true, "/", "/")], default);
                await db.SaveChangesAsync();
            }

            var service = new DeploymentServiceRequest("web", artifactBacked ? null : "nginx:latest",
                80, true, "/", "/", ArtifactId: artifactBacked ? artifactId : null,
                Sha256: new string('a', 64),
                Storage: new Dictionary<string, StorageMountRequest> { ["data"] = new(10, "/state", 1000, 1000) });
            var request = new CreateDeploymentRequest(environmentId, "sqlite", null, [service], Plan: legacy ? null : "synthetic",
                ApplicationId: applicationId, EnvironmentId: environmentId);
            var response = await client.PostAsJsonAsync("/api/deployments", request);
            await using var verifyScope = factory.Services.CreateAsyncScope();
            var verify = verifyScope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            if (conflict is not null)
            {
                Assert.Equal(legacy ? HttpStatusCode.Conflict : HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Contains(legacy ? "storage_server_conflict" : "provider_binding_inconsistent",
                    await response.Content.ReadAsStringAsync());
                Assert.Single(await verify.Deployments.Where(x => x.AppId == environmentId).ToListAsync());
                Assert.Single(await verify.EnvironmentPowerOperations.Where(x => x.EnvironmentId == environmentId).ToListAsync());
                Assert.Equal(EnvironmentPowerStates.Asleep,
                    (await verify.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == environmentId)).PowerState);
                Assert.Equal(2, await verify.ServerInstances.CountAsync(x =>
                    x.AppId == environmentId && x.Status == ServerInstance.RetiredStatus));
                return;
            }
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var created = (await response.Content.ReadFromJsonAsync<DeploymentCreateResponse>())!;
            var deployment = await verify.Deployments.SingleAsync(x => x.AppId == environmentId && x.Status == DeploymentStatus.Queued);
            Assert.Equal(created.Id, deployment.Id);
            Assert.Equal(created.Number, deployment.Number);
            Assert.Equal(DeploymentStatus.Queued, deployment.Status);
            var operation = await verify.EnvironmentPowerOperations.SingleAsync(x => x.EnvironmentId == environmentId && x.Kind == "wake");
            Assert.Equal("wake", operation.Kind);
            Assert.Equal("deployment", operation.Trigger);
            Assert.Equal(deployment.Id, operation.DeploymentId);
            Assert.Equal(EnvironmentPowerOperationStatuses.Queued, operation.Status);

            var duplicate = await client.PostAsJsonAsync("/api/deployments", request);
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
            Assert.Equal(2, await verify.Deployments.CountAsync(x => x.AppId == environmentId));
            Assert.Equal(2, await verify.EnvironmentPowerOperations.CountAsync(x => x.EnvironmentId == environmentId));

            // Model the worker's committed wake before admitting the next awake deployment.
            deployment.Status = DeploymentStatus.Succeeded;
            operation.Status = EnvironmentPowerOperationStatuses.Completed;
            operation.CompletedAt = now;
            var settings = await verify.EnvironmentSleepSettings.SingleAsync(x => x.EnvironmentId == environmentId);
            settings.PowerState = EnvironmentPowerStates.Awake;
            (await verify.EnvironmentRetainedAddresses.SingleAsync(x => x.EnvironmentId == environmentId)).State =
                EnvironmentRetainedAddressStates.Assigned;
            verify.ServerInstances.Add(CurrentServer("restored_" + suffix, organizationId, accountId, planId));
            await verify.SaveChangesAsync();

            var awakeResponse = await client.PostAsJsonAsync("/api/deployments", request);
            Assert.Equal(HttpStatusCode.Created, awakeResponse.StatusCode);
            Assert.Equal(3, await verify.Deployments.CountAsync(x => x.AppId == environmentId));
            Assert.Equal(2, await verify.EnvironmentPowerOperations.CountAsync(x => x.EnvironmentId == environmentId));
            Assert.Equal(2, await verify.ServerInstances.CountAsync(x =>
                x.AppId == environmentId && x.Status == ServerInstance.RetiredStatus));
            Assert.Equal(3, await verify.ServerInstances.CountAsync(x => x.AppId == environmentId));
            Assert.Equal("synthetic-volume",
                (await verify.AppStorageVolumes.SingleAsync(x => x.AppId == environmentId)).ProviderVolumeId);

            ServerInstance CurrentServer(string id, string owner, string account, string plan) => new()
            {
                Id = id, OrganizationId = owner, AppId = environmentId, ProviderAccountId = account, PlanId = plan,
                Provider = "hetzner", ProviderServerId = "synthetic-" + id, Region = "nbg1", Sku = "cx22",
                IpAddress = "192.0.2.1",
                Status = "active", BootstrapStatus = "ready", HostKeyFingerprint = "SHA256:synthetic",
                HostKeyVerifiedAt = now
            };
        }
    }

    private sealed class DeploymentAdmissionFactory(string connection)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Database:Provider"] = "Postgres",
                    ["ConnectionStrings:Selfrun"] = connection,
                    ["Database:RunMigrationsOnStartup"] = "false",
                    ["Providers:AllowLegacyConfiguration"] = "true",
                    ["Secrets:EncryptionKey"] = "synthetic-postgres-admission-key",
                    ["Firebase:ProjectId"] = "selfrun-test",
                    ["Logging:LogLevel:Default"] = "Warning"
                }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISecretStore>();
                services.AddSingleton<ISecretStore, AdmissionSecretStore>();
            });
        }
    }

    private sealed class AdmissionSecretStore : ISecretStore
    {
        public Task<string> GetAsync(StoredSecretReference reference, CancellationToken cancellationToken) =>
            Task.FromResult("synthetic");
        public Task<StoredSecretReference> PutAsync(SecretStoreWriteRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task DeleteAsync(StoredSecretReference reference, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
