using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Selfrun.Common.Models;
using Selfrun.Worker.Deletion;
using Selfrun.Worker.Pipeline;
using Selfrun.Common.Providers;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Providers.Models;
using Selfrun.Common.Services;

namespace Selfrun.Worker.Tests;

public sealed class AppDeletionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PersistsOnlySafeOwnershipFailure(bool importRequired)
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        app = await db.Apps.SingleAsync();
        app.EnvironmentName = "production";
        app.DeletionStatus = "queued";
        var application = new SelfrunApplication { Id = "application", OrganizationId = org.Id, Name = "Demo", Slug = "demo", NormalizedSlug = "demo", DeletionStatus = "queued" };
        db.Applications.Add(application);
        app.ApplicationId = application.Id;
        db.ServerInstances.Add(new ServerInstance { Id = "server", AppId = app.Id, OrganizationId = org.Id,
            Provider = "hetzner", ProviderServerId = "owned", Region = "test", Status = "ready", BootstrapStatus = "ready" });
        await db.SaveChangesAsync();
        var provider = new FakeProvider();
        var processor = new AppDeletionProcessor(db, _ => throw new ProviderCatalogException(
            importRequired ? AppDeletionErrors.ImportRequired : "unexpected", "RAW EXCEPTION synthetic private detail"),
            new Dns(), NullLogger<AppDeletionProcessor>.Instance);
        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Empty(provider.Deleted);
        var failed = await db.Apps.SingleAsync();
        Assert.Equal("failed", failed.DeletionStatus);
        Assert.DoesNotContain("RAW EXCEPTION", failed.DeletionError);
        if (importRequired)
        {
            Assert.Contains(AppDeletionErrors.ImportRequired, failed.DeletionError);
            Assert.Contains("production", failed.DeletionError);
            Assert.Contains("import-legacy", failed.DeletionError);
        }
        else
        {
            Assert.Equal("Application cleanup failed. Retry deletion; contact support if it continues.", failed.DeletionError);
        }
        Assert.Equal(failed.DeletionError, (await db.Applications.SingleAsync()).DeletionError);
        Assert.Single(await db.ServerInstances.ToListAsync());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task CleansRegisteredInfrastructureAndPreservesAudit(bool failDns, bool manageDnsRecords)
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        app = await db.Apps.SingleAsync();
        app.DeletionStatus = "queued";
        db.ServerInstances.Add(new ServerInstance { Id = "server", AppId = app.Id, OrganizationId = org.Id,
            Provider = "hetzner", ProviderServerId = "owned", Region = "test", Status = "ready", BootstrapStatus = "ready" });
        db.Domains.Add(new Domain { Id = "domain", AppId = app.Id, OrganizationId = org.Id,
            ServiceName = "web", Status = "active", DnsStatus = "verified", ApplyStatus = "applied", Hostname = "test.app.muni.dev", Kind = "selfrun_subdomain", SslStatus = "ready" });
        db.AuditEvents.Add(new AuditEvent { Id = "audit", AppId = app.Id, OrganizationId = org.Id, Actor = "user", Action = "app.delete_requested" });
        await db.SaveChangesAsync();
        var provider = new FakeProvider();
        var dns = new Dns { Fail = failDns };
        var processor = new AppDeletionProcessor(db, _ => provider, dns, NullLogger<AppDeletionProcessor>.Instance,
            Options.Create(new Selfrun.Common.Services.ManagedDomainOptions { ManageDnsRecords = manageDnsRecords }));
        Assert.True(await processor.ProcessNextAsync(default));
        if (failDns && manageDnsRecords)
        {
            Assert.Empty(provider.Deleted);
            Assert.Equal("failed", (await db.Apps.SingleAsync()).DeletionStatus);
            Assert.Single(await db.ServerInstances.ToListAsync());
            dns.Fail = false;
            (await db.Apps.SingleAsync()).DeletionStatus = "queued";
            await db.SaveChangesAsync();
            await processor.ProcessNextAsync(default);
        }
        Assert.Equal(["owned"], provider.Deleted);
        Assert.Empty(await db.Apps.ToListAsync());
        Assert.Empty(await db.ServerInstances.ToListAsync());
        Assert.Empty(await db.Domains.ToListAsync());
        Assert.All(await db.AuditEvents.ToListAsync(), x => Assert.Null(x.AppId));
    }

    [Fact]
    public async Task CustomerDomainsAreDeletedWithoutCallingCloudflare()
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        (await db.Apps.SingleAsync()).DeletionStatus = "queued";
        db.Domains.Add(new Domain { Id = "custom-domain", AppId = app.Id, OrganizationId = org.Id,
            ServiceName = "web", Status = "pending_dns", DnsStatus = "pending", ApplyStatus = "pending",
            Hostname = "example.com", Kind = "custom_domain", SslStatus = "pending" });
        await db.SaveChangesAsync();
        var processor = new AppDeletionProcessor(db, _ => throw new Exception("No server"), new Dns { Fail = true }, NullLogger<AppDeletionProcessor>.Instance);
        await processor.ProcessNextAsync(default);
        Assert.Empty(await db.Apps.ToListAsync());
        Assert.Empty(await db.Domains.ToListAsync());
    }

    [Fact]
    public async Task RevokedDatabaseBindingDoesNotPreventApplicationCleanup()
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        (await db.Apps.SingleAsync()).DeletionStatus = "queued";
        db.ManagedDatabases.Add(new ManagedDatabase { Id = "database", OrganizationId = org.Id, Name = "source" });
        db.ManagedDatabaseBindings.Add(new ManagedDatabaseBinding { Id = "binding", OrganizationId = org.Id, DatabaseId = "database", AppId = app.Id, ServiceName = "web", Status = "revoked" });
        await db.SaveChangesAsync();
        var processor = new AppDeletionProcessor(db, _ => throw new Exception("Provider should not be used"), new Dns(), NullLogger<AppDeletionProcessor>.Instance);
        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Empty(await db.Apps.ToListAsync());
        Assert.Empty(await db.ManagedDatabaseBindings.ToListAsync());
        Assert.Single(await db.ManagedDatabases.ToListAsync());
    }

    [Fact]
    public async Task EmptyApplicationDoesNotNeedProviderConfiguration()
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        (await db.Apps.SingleAsync()).DeletionStatus = "queued";
        await db.SaveChangesAsync();
        var processor = new AppDeletionProcessor(db, _ => throw new Exception("Provider should not be used"), new Dns(), NullLogger<AppDeletionProcessor>.Instance);
        await processor.ProcessNextAsync(default);
        Assert.Empty(await db.Apps.ToListAsync());
    }

    [Fact]
    public async Task SharedServerFailsBeforeAnyExternalDeletion()
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync("first");
        var (otherOrg, other) = await harness.SeedOrgAndAppAsync("other");
        await using var db = harness.CreateDbContext();
        (await db.Apps.SingleAsync(x => x.Id == app.Id)).DeletionStatus = "queued";
        foreach (var pair in new[] { (org, app), (otherOrg, other) })
        {
            db.ServerInstances.Add(new ServerInstance { Id = pair.Item2.Id, AppId = pair.Item2.Id, OrganizationId = pair.Item1.Id,
                Provider = "hetzner", ProviderServerId = "shared", Region = "test", Status = "ready", BootstrapStatus = "ready" });
        }
        await db.SaveChangesAsync();
        var provider = new FakeProvider();
        var processor = new AppDeletionProcessor(db, _ => provider, new Dns(), NullLogger<AppDeletionProcessor>.Instance);
        await processor.ProcessNextAsync(default);
        Assert.Empty(provider.Deleted);
        Assert.Equal("failed", (await db.Apps.SingleAsync(x => x.Id == app.Id)).DeletionStatus);
    }

    [Fact]
    public async Task DeletesChildrenBeforeParent()
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        (await db.Apps.SingleAsync()).DeletionStatus = "queued";
        db.Apps.Add(new SelfrunApp { Id = "child", Name = "Child", Slug = "child", ParentAppId = app.Id, OrganizationId = org.Id, DeletionStatus = "queued" });
        await db.SaveChangesAsync();
        var processor = new AppDeletionProcessor(db, _ => new FakeProvider(), new Dns(), NullLogger<AppDeletionProcessor>.Instance);
        await processor.ProcessNextAsync(default);
        Assert.Equal(app.Id, (await db.Apps.SingleAsync()).Id);
        await processor.ProcessNextAsync(default);
        Assert.Empty(await db.Apps.ToListAsync());
    }

    [Fact]
    public async Task DeletesOnlyRegisteredAccountWhenAnotherAccountHasTheSameExternalId()
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync("account-delete");
        var (otherOrg, other) = await harness.SeedOrgAndAppAsync("account-other");
        await using var db = harness.CreateDbContext();
        foreach (var pair in new[] { (org, app), (otherOrg, other) })
        {
            db.ProviderAccounts.Add(new ProviderAccount { Id = pair.Item2.Id + "-account", OrganizationId = pair.Item1.Id,
                Name = "Hetzner", ProviderType = CloudProvider.Hetzner, CredentialPath = "synthetic/path", CredentialGeneration = "test" });
            db.ServerInstances.Add(new ServerInstance { Id = pair.Item2.Id, AppId = pair.Item2.Id, OrganizationId = pair.Item1.Id,
                ProviderAccountId = pair.Item2.Id + "-account", Provider = "hetzner", ProviderServerId = "same-id",
                Region = "nbg1", Status = "active", BootstrapStatus = "ready" });
        }
        await db.SaveChangesAsync();
        var provider = new FakeProvider();
        var factory = new AccountFactory(provider);
        var processor = new AppDeletionProcessor(db, _ => throw new Exception("Must not use global credentials."), new Dns(),
            NullLogger<AppDeletionProcessor>.Instance, accountClients: factory);
        await processor.DeleteInfrastructureAsync(app, default);
        Assert.Equal([app.Id + "-account"], factory.Accounts);
        Assert.Equal(["same-id"], provider.Deleted);
    }

    [Theory]
    [InlineData(DeploymentStatus.Failed, false)]
    [InlineData(DeploymentStatus.Canceled, false)]
    [InlineData(DeploymentStatus.Succeeded, false)]
    [InlineData(DeploymentStatus.Failed, true)]
    [InlineData(DeploymentStatus.Canceled, true)]
    public async Task MissingServerRegistrationDoesNotBlockAppDeletion(DeploymentStatus status, bool creationAttempted)
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        (await db.Apps.SingleAsync()).DeletionStatus = "queued";
        db.Deployments.Add(new Deployment { Id = "deployment", AppId = app.Id, OrganizationId = org.Id,
            Status = status, ProviderCreationAttempted = creationAttempted, StartedAt = DateTimeOffset.UtcNow });
        db.AuditEvents.Add(new AuditEvent { Id = "audit", AppId = app.Id, OrganizationId = org.Id,
            Actor = "user", Action = "app.delete_requested" });
        await db.SaveChangesAsync();
        var processor = new AppDeletionProcessor(db, _ => throw new Exception("No registered server; provider must not be used"),
            new Dns(), NullLogger<AppDeletionProcessor>.Instance);
        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Empty(await db.Apps.ToListAsync());
        Assert.Empty(await db.Deployments.ToListAsync());
        Assert.All(await db.AuditEvents.ToListAsync(), x => Assert.Null(x.AppId));
        Assert.Contains(await db.AuditEvents.ToListAsync(), x => x.Action == "app.deleted" && x.Details == app.Id);
    }

    [Fact]
    public async Task FailedProvisioningEnvironmentNoLongerBlocksParentDeletion()
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        (await db.Apps.SingleAsync()).DeletionStatus = "queued";
        db.Apps.Add(new SelfrunApp { Id = "child", Name = "Child", Slug = "child", ParentAppId = app.Id,
            OrganizationId = org.Id, Plan = AppPlan.P0H0, EnvironmentName = "production", DeletionStatus = "queued" });
        db.Deployments.Add(new Deployment { Id = "failed", AppId = "child", OrganizationId = org.Id, Status = DeploymentStatus.Failed });
        db.ServerInstances.Add(new ServerInstance { Id = "parent-server", AppId = app.Id, OrganizationId = org.Id,
            Provider = "hetzner", ProviderServerId = "owned", Region = "test", Status = "ready", BootstrapStatus = "ready" });
        await db.SaveChangesAsync();
        var provider = new FakeProvider();
        var processor = new AppDeletionProcessor(db, _ => provider, new Dns(), NullLogger<AppDeletionProcessor>.Instance);
        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Equal(app.Id, (await db.Apps.SingleAsync()).Id);
        Assert.Empty(provider.Deleted);
        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Empty(await db.Apps.ToListAsync());
        Assert.Equal(["owned"], provider.Deleted);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    public async Task UnregisteredAccountPlacementDoesNotRequireProviderAccess(
        bool canceledAttempt, bool serverExists, bool missingAccount)
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        var account = new ProviderAccount { Id = "reserved", OrganizationId = org.Id, Name = "Hetzner",
            ProviderType = CloudProvider.Hetzner, CredentialPath = "synthetic/path", CredentialGeneration = "test" };
        db.ProviderPlans.Add(new ProviderPlan { Id = "plan", ProviderAccount = account, ProviderAccountId = account.Id,
            OrganizationId = org.Id, Name = "Small", NormalizedName = "small", Region = "nbg1", Sku = "cx23" });
        app = await db.Apps.SingleAsync();
        app.PlanId = "plan";
        app.DeletionStatus = "queued";
        db.Deployments.Add(new Deployment { Id = "attempt", AppId = app.Id, OrganizationId = org.Id, PlanId = "plan",
            ProviderAccountId = missingAccount ? null : account.Id, ProviderType = "Hetzner",
            Status = canceledAttempt ? DeploymentStatus.Canceled : DeploymentStatus.Failed,
            ProviderCreationAttempted = canceledAttempt });
        await db.SaveChangesAsync();
        var provider = new FakeProvider { FoundServer = serverExists ? new("unregistered", "name", "192.0.2.1", "active") : null };
        var factory = new AccountFactory(provider);
        var processor = new AppDeletionProcessor(db, _ => throw new Exception("Must not use global credentials"),
            new Dns(), NullLogger<AppDeletionProcessor>.Instance, accountClients: factory);
        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Empty(factory.Accounts);
        Assert.Empty(provider.Deleted);
        Assert.Empty(provider.Lookups);
        Assert.Empty(await db.Apps.ToListAsync());
        Assert.Empty(await db.Deployments.ToListAsync());
    }

    private sealed class AccountFactory(IVpsProviderClient client) : ProviderAccountClientFactory(null!, null!, null!, null!, null!, null!, null!)
    {
        public List<string> Accounts { get; } = [];
        public override Task<IVpsProviderClient> CreateAsync(string organizationId, string providerAccountId, CancellationToken ct, bool allowDisabled = true)
        {
            Accounts.Add(providerAccountId);
            return Task.FromResult(client);
        }
    }

    private sealed class FakeProvider : IVpsProviderClient
    {
        public List<string> Deleted { get; } = [];
        public List<string> Lookups { get; } = [];
        public ProviderServerInfo? FoundServer { get; set; }
        public bool FailLookup { get; set; }
        public CloudProvider Provider => CloudProvider.Hetzner;
        public Task DeleteServerAsync(string id, CancellationToken cancellationToken = default) { Deleted.Add(id); return Task.CompletedTask; }
        public Task<ProviderServerInfo?> FindServerAsync(string name, CancellationToken cancellationToken = default)
        {
            Lookups.Add(name);
            if (FailLookup) { throw new HttpRequestException("Provider unavailable"); }
            return Task.FromResult(FoundServer);
        }
        public Task<ProviderServerInfo> CreateServerAsync(CreateServerRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ProviderServerStatus> GetServerStatusAsync(string id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
    private sealed class Dns : ICloudflareDnsClient
    {
        public bool Fail { get; set; }
        public Task DeleteDnsRecordsAsync(string hostname, CancellationToken cancellationToken = default) => Fail ? throw new Exception("DNS unavailable") : Task.CompletedTask;
        public Task UpsertDnsRecordAsync(string hostname, string ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task WaitForPropagationAsync(string hostname, string ipAddress, TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
