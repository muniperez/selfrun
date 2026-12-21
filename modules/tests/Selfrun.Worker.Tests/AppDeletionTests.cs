using System.Diagnostics;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Worker.Deletion;
using Selfrun.Worker.Pipeline;
using Selfrun.Common.Providers;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Providers.Models;
using Selfrun.Common.Providers.DigitalOcean;
using Selfrun.Common.Providers.Regional;
using Selfrun.Common.Services;
using Selfrun.Worker.Tests.Providers;

namespace Selfrun.Worker.Tests;

public sealed class AppDeletionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownAllocationIntentSurvivesDeletionWithoutProviderLookup(bool parentDeletion)
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, _) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        var app = await db.Apps.SingleAsync();
        app.DeletionStatus = "queued";
        if (parentDeletion)
        {
            db.Applications.Add(new SelfrunApplication { Id = "parent", OrganizationId = org.Id, Name = "Demo", Slug = "demo", NormalizedSlug = "demo", DeletionStatus = "queued" });
            app.ApplicationId = "parent";
        }
        db.ProviderAccounts.Add(new ProviderAccount { Id = "account", OrganizationId = org.Id, Name = "DO", ProviderType = CloudProvider.DigitalOcean, CredentialPath = "synthetic", CredentialGeneration = "test" });
        db.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
        {
            Id = "intent", EnvironmentId = app.Id, OrganizationId = org.Id, Provider = "digitalocean",
            ProviderAccountId = "account", ProviderAddressId = "pending:intent", Ipv4 = "pending:intent",
            Region = "nyc1", State = EnvironmentRetainedAddressStates.Unassigned, CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        var handler = new TestHttpMessageHandler();
        var provider = new DigitalOceanClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.digitalocean.com/v2/") },
            new DigitalOceanOptions { ApiToken = "fixture" });
        var processor = new AppDeletionProcessor(db, _ => provider, new Dns(), NullLogger<AppDeletionProcessor>.Instance, accountClients: new AccountFactory(provider));

        Assert.True(await processor.ProcessNextAsync(default));
        await using var fresh = harness.CreateDbContext();
        var remaining = await fresh.Apps.SingleAsync();
        Assert.Equal("failed", remaining.DeletionStatus);
        Assert.Contains("retained address", remaining.DeletionError);
        Assert.Equal("pending:intent", (await fresh.EnvironmentRetainedAddresses.SingleAsync()).ProviderAddressId);
        Assert.Empty(handler.RecordedRequests);
        if (parentDeletion) Assert.Equal("failed", (await fresh.Applications.SingleAsync()).DeletionStatus);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task DeletionCleansUnsentIntentWithoutProviderOrDeletesConcreteAddress(bool unsent, bool parentDeletion)
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, _) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        var app = await db.Apps.SingleAsync();
        app.DeletionStatus = "queued";
        if (parentDeletion)
        {
            db.Applications.Add(new SelfrunApplication { Id = "parent", OrganizationId = org.Id, Name = "Demo", Slug = "demo", NormalizedSlug = "demo", DeletionStatus = "queued" });
            app.ApplicationId = "parent";
        }
        db.ProviderAccounts.Add(new ProviderAccount { Id = "account", OrganizationId = org.Id, Name = "DO", ProviderType = CloudProvider.DigitalOcean, CredentialPath = "synthetic", CredentialGeneration = "test" });
        db.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
        {
            Id = "address", EnvironmentId = app.Id, OrganizationId = org.Id, Provider = "digitalocean",
            ProviderAccountId = "account", ProviderAddressId = unsent ? "pending:intent" : "203.0.113.60",
            Ipv4 = unsent ? "pending:intent" : "203.0.113.60", LastErrorCode = unsent ? "allocation_not_dispatched" : null,
            Region = "nyc1", State = EnvironmentRetainedAddressStates.Unassigned, CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        var handler = new TestHttpMessageHandler();
        if (!unsent)
        {
            handler.QueueJsonResponse("""{"reserved_ip":{"ip":"203.0.113.60","droplet":null}}""");
            handler.QueueJsonResponse("""{"reserved_ip":{"ip":"203.0.113.60","droplet":null}}""");
            handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
        var provider = new DigitalOceanClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.digitalocean.com/v2/") },
            new DigitalOceanOptions { ApiToken = "fixture" });
        var factory = new AccountFactory(provider);
        var processor = new AppDeletionProcessor(db, _ => provider, new Dns(), NullLogger<AppDeletionProcessor>.Instance, accountClients: factory);
        Assert.True(await processor.ProcessNextAsync(default));
        await using var fresh = harness.CreateDbContext();
        Assert.Empty(await fresh.Apps.ToListAsync());
        Assert.Empty(await fresh.EnvironmentRetainedAddresses.ToListAsync());
        if (parentDeletion) Assert.Empty(await fresh.Applications.ToListAsync());
        if (unsent)
        {
            Assert.Empty(factory.Accounts);
            Assert.Empty(handler.RecordedRequests);
        }
        else Assert.Contains(handler.RecordedRequests, request => request.Method == HttpMethod.Delete && request.Uri.EndsWith("/203.0.113.60"));
    }

    [Fact]
    public async Task DeletionDefersWhileAllocationOwnsAdmissionFence()
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, _) = await harness.SeedOrgAndAppAsync();
        await using var allocationDb = harness.CreateDbContext();
        await using var workerDb = harness.CreateDbContext();
        var app = await workerDb.Apps.SingleAsync();
        app.DeletionStatus = "queued";
        workerDb.ProviderAccounts.Add(new ProviderAccount { Id = "account", OrganizationId = org.Id, Name = "DO", ProviderType = CloudProvider.DigitalOcean, CredentialPath = "synthetic", CredentialGeneration = "test" });
        workerDb.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
        {
            Id = "intent", EnvironmentId = app.Id, OrganizationId = org.Id, Provider = "digitalocean",
            ProviderAccountId = "account", ProviderAddressId = "pending:intent", Ipv4 = "pending:intent",
            LastErrorCode = "allocation_not_dispatched", Region = "nyc1",
            State = EnvironmentRetainedAddressStates.Unassigned, CreatedAt = DateTimeOffset.UtcNow
        });
        await workerDb.SaveChangesAsync();
        await using var held = await RetainedAddressAdmissionLock.AcquireAsync(allocationDb, app.Id, default);
        var processor = new AppDeletionProcessor(workerDb, _ => throw new Exception("Unexpected provider"),
            new Dns(), NullLogger<AppDeletionProcessor>.Instance);
        Assert.True(await processor.ProcessNextAsync(default));
        await using var fresh = harness.CreateDbContext();
        var deferred = await fresh.Apps.SingleAsync();
        Assert.Equal("queued", deferred.DeletionStatus);
        Assert.Contains("retained-address admission", deferred.DeletionError);
        Assert.NotNull(deferred.DeletionNextAttemptAt);
        Assert.Equal("pending:intent", (await fresh.EnvironmentRetainedAddresses.SingleAsync()).ProviderAddressId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunningDigitalOceanDispatchDefersDeletionUntilRealIdentityIsRecorded(bool parentDeletion)
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, _) = await harness.SeedOrgAndAppAsync();
        await using var allocationDb = harness.CreateDbContext();
        var app = await allocationDb.Apps.SingleAsync();
        app.DeletionStatus = "queued";
        if (parentDeletion)
        {
            allocationDb.Applications.Add(new SelfrunApplication { Id = "parent", OrganizationId = org.Id, Name = "Demo", Slug = "demo", NormalizedSlug = "demo", DeletionStatus = "queued" });
            app.ApplicationId = "parent";
        }
        allocationDb.ProviderAccounts.Add(new ProviderAccount { Id = "account", OrganizationId = org.Id, Name = "DO", ProviderType = CloudProvider.DigitalOcean, CredentialPath = "synthetic", CredentialGeneration = "test" });
        var intent = new EnvironmentRetainedAddress
        {
            Id = "intent", EnvironmentId = app.Id, OrganizationId = org.Id, Provider = "digitalocean",
            ProviderAccountId = "account", ProviderAddressId = "pending:intent", Ipv4 = "pending:intent",
            Region = "nyc1", State = EnvironmentRetainedAddressStates.Unassigned, CreatedAt = DateTimeOffset.UtcNow
        };
        allocationDb.EnvironmentRetainedAddresses.Add(intent);
        await allocationDb.SaveChangesAsync();
        var handler = new BlockingAddressHandler();
        var provider = new DigitalOceanClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.digitalocean.com/v2/") },
            new DigitalOceanOptions { ApiToken = "fixture" });
        var held = await RetainedAddressAdmissionLock.AcquireAsync(allocationDb, app.Id, default);
        var dispatch = provider.RetainServerAddressAsync("600");
        try
        {
            await handler.DispatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using var workerDb = harness.CreateDbContext();
            var processor = new AppDeletionProcessor(workerDb, _ => provider, new Dns(),
                NullLogger<AppDeletionProcessor>.Instance, accountClients: new AccountFactory(provider));
            Assert.True(await processor.ProcessNextAsync(default));
            await using (var fresh = harness.CreateDbContext())
            {
                Assert.Equal("queued", (await fresh.Apps.SingleAsync()).DeletionStatus);
                Assert.Equal("pending:intent", (await fresh.EnvironmentRetainedAddresses.SingleAsync()).ProviderAddressId);
            }
            Assert.Equal(3, handler.Requests.Count);
            Assert.DoesNotContain(handler.Requests, uri => uri.Contains("pending", StringComparison.Ordinal));
            handler.ReleaseDispatch.TrySetResult();
            var result = await dispatch;
            intent.ProviderAddressId = result.Id;
            intent.Ipv4 = result.Ipv4Address;
            await allocationDb.SaveChangesAsync();
        }
        finally
        {
            handler.ReleaseDispatch.TrySetResult();
            await held.DisposeAsync();
        }

        await using var retryDb = harness.CreateDbContext();
        var retry = await retryDb.Apps.SingleAsync();
        retry.DeletionNextAttemptAt = null;
        await retryDb.SaveChangesAsync();
        var retryProcessor = new AppDeletionProcessor(retryDb, _ => provider, new Dns(),
            NullLogger<AppDeletionProcessor>.Instance, accountClients: new AccountFactory(provider));
        Assert.True(await retryProcessor.ProcessNextAsync(default));
        await using var verify = harness.CreateDbContext();
        Assert.Empty(await verify.Apps.ToListAsync());
        Assert.Empty(await verify.EnvironmentRetainedAddresses.ToListAsync());
        if (parentDeletion) Assert.Empty(await verify.Applications.ToListAsync());
        Assert.Contains(handler.Requests, uri => uri.EndsWith("DELETE /v2/reserved_ips/203.0.113.60", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Requests, uri => uri.Contains("pending", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PostgresDeletionDefersWithoutDeadlockingRetainedAddressAdmission()
    {
        await WithPostgres(async connectionString =>
        {
            var options = new DbContextOptionsBuilder<SelfrunDbContext>().UseNpgsql(connectionString).Options;
            await using var seed = new SelfrunDbContext(options);
            await seed.Database.MigrateAsync();
            seed.Organizations.Add(new Organization { Id = "org_fence", Name = "Synthetic", Slug = "fence" });
            seed.Apps.Add(new SelfrunApp { Id = "app_fence", OrganizationId = "org_fence", Name = "Synthetic",
                Slug = "fence", DeletionStatus = "queued", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await seed.SaveChangesAsync();
            await using var allocation = new SelfrunDbContext(options);
            await using var worker = new SelfrunDbContext(options);
            await using var held = await RetainedAddressAdmissionLock.AcquireAsync(allocation, "app_fence", default);
            var processor = new AppDeletionProcessor(worker, _ => throw new Exception("Unexpected provider"),
                new Dns(), NullLogger<AppDeletionProcessor>.Instance);
            Assert.True(await processor.ProcessNextAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
            await using var fresh = new SelfrunDbContext(options);
            var app = await fresh.Apps.SingleAsync();
            Assert.Equal("queued", app.DeletionStatus);
            Assert.Contains("retained-address admission", app.DeletionError);
            Assert.NotNull(app.DeletionNextAttemptAt);
        });
    }

    private sealed class BlockingAddressHandler : HttpMessageHandler
    {
        public TaskCompletionSource DispatchStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseDispatch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            var path = request.RequestUri.AbsolutePath;
            if (request.Method == HttpMethod.Post)
            {
                DispatchStarted.TrySetResult();
                await ReleaseDispatch.Task.WaitAsync(ct);
                return Json("""{"reserved_ip":{"ip":"203.0.113.60","region":{"slug":"nyc1"},"droplet":{"id":600}}}""");
            }
            if (request.Method == HttpMethod.Delete) return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (path.EndsWith("/droplets/600", StringComparison.Ordinal)) return Json("""{"droplet":{"id":600}}""");
            if (path.EndsWith("/reserved_ips", StringComparison.Ordinal)) return Json("""{"reserved_ips":[]}""");
            return Json("""{"reserved_ip":{"ip":"203.0.113.60","droplet":null}}""");
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
    }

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
    public async Task RegionalDeletionDeletesOwnedOriginsOnceAndIgnoresRetiredRuntimeEvenIfItsIdWasReused()
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync("regional-delete");
        await using var db = harness.CreateDbContext();
        var provider = new FakeProvider();
        await SeedRegionalDeletionAsync(db, app, provider);
        db.Apps.Add(new SelfrunApp
        {
            Id = "other-environment", OrganizationId = org.Id, Name = "Other environment", Slug = "other-environment"
        });
        db.ServerInstances.Add(new ServerInstance
        {
            Id = "reused", AppId = "other-environment", OrganizationId = org.Id, ProviderAccountId = "regional-account",
            Provider = "hetzner", ProviderServerId = "retired-id", Region = "fsn1", Status = "active", BootstrapStatus = "ready"
        });
        await db.SaveChangesAsync();

        Assert.True(await RegionalDeletionProcessor(db, provider).ProcessNextAsync(default));

        Assert.False(await db.Apps.AnyAsync(x => x.Id == app.Id));
        Assert.True(await db.ServerInstances.AnyAsync(x => x.Id == "reused"));
        Assert.Equal(["first-id", "second-id"], provider.Deleted.Order());
        Assert.DoesNotContain(provider.ServerStatusChecks, x => x.Id == "retired-id");
        Assert.Equal(["first-id", "second-id"], provider.ServerStatusChecks.Where(x => x.RawStatus == "404").Select(x => x.Id).Order());
    }

    [Fact]
    public async Task RegionalDeletionRetrySkipsAbsentOriginAndConfirmsRemainingOriginBeforeRemovingEnvironment()
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (_, app) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        var provider = new FakeProvider();
        await SeedRegionalDeletionAsync(db, app, provider);
        provider.ServerStatusOverrides["second-id"] = new("second-id", "running", IsRunning: true, RawStatus: "running");
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var processor = RegionalDeletionProcessor(db, provider, clock);

        Assert.True(await processor.ProcessNextAsync(default));
        var queued = await db.Apps.SingleAsync();
        Assert.Equal("queued", queued.DeletionStatus);
        Assert.NotNull(queued.DeletionNextAttemptAt);
        Assert.Contains("second-id", queued.DeletionError);
        Assert.Equal(["first-id", "second-id"], provider.Deleted.Order());

        clock.Advance(TimeSpan.FromMinutes(2));
        provider.ServerStatusOverrides.Remove("second-id");
        // The second DELETE was accepted but did not remove the server.
        provider.Deleted.Remove("second-id");
        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Empty(await db.Apps.ToListAsync());
        Assert.Equal(["first-id", "second-id"], provider.Deleted.Order());
        Assert.Contains(provider.ServerStatusChecks, x => x.Id == "second-id" && x.RawStatus == "404");
    }

    [Theory]
    [InlineData("unmatched-runtime")]
    [InlineData("wrong-runtime-account")]
    [InlineData("foreign-target-server")]
    [InlineData("foreign-runtime")]
    [InlineData("reused-active-id")]
    [InlineData("legacy")]
    public async Task ConflictingRegistrationsFailClosedBeforeDeletingRegionalOrigins(string conflict)
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (_, app) = await harness.SeedOrgAndAppAsync("regional-delete");
        await using var db = harness.CreateDbContext();
        var provider = new FakeProvider();
        await SeedRegionalDeletionAsync(db, app, provider);
        const string otherEnvironmentId = "other-environment";
        db.Apps.Add(new SelfrunApp
        {
            Id = otherEnvironmentId, OrganizationId = app.OrganizationId, Name = "Other environment", Slug = otherEnvironmentId
        });
        switch (conflict)
        {
            case "unmatched-runtime":
                (await db.RuntimeServers.SingleAsync(x => x.Id == "retired-runtime")).ProviderServerId = "unknown";
                break;
            case "wrong-runtime-account":
                (await db.RuntimeServers.SingleAsync(x => x.Id == "retired-runtime")).ProviderAccountId = null;
                break;
            case "foreign-target-server":
                (await db.ServerInstances.SingleAsync(x => x.Id == "second-target")).AppId = otherEnvironmentId;
                break;
            case "foreign-runtime":
                (await db.RuntimeServers.SingleAsync(x => x.Id == "first-runtime")).AppId = otherEnvironmentId;
                break;
            case "reused-active-id":
                var label = RegionalServerIdentity.NameFor(app.OrganizationId, app.Id, "second-target");
                provider.FoundServers[label] = provider.FoundServers[label] with { Labels = null };
                break;
            case "legacy":
                db.EnvironmentTargets.RemoveRange(db.EnvironmentTargets);
                break;
        }
        await db.SaveChangesAsync();

        Assert.True(await RegionalDeletionProcessor(db, provider).ProcessNextAsync(default));

        Assert.Empty(provider.Deleted);
        Assert.Equal("failed", (await db.Apps.SingleAsync(x => x.Id == app.Id)).DeletionStatus);
        if (conflict != "reused-active-id")
            Assert.Empty(provider.ServerStatusChecks);
    }

    private static AppDeletionProcessor RegionalDeletionProcessor(SelfrunDbContext db, FakeProvider provider,
        TimeProvider? clock = null) =>
        new(db, _ => throw new InvalidOperationException("Regional deletion must use the registered provider account."),
            new Dns(), NullLogger<AppDeletionProcessor>.Instance, accountClients: new AccountFactory(provider), timeProvider: clock);

    private static async Task SeedRegionalDeletionAsync(SelfrunDbContext db, SelfrunApp app, FakeProvider provider)
    {
        (await db.Apps.SingleAsync(x => x.Id == app.Id)).DeletionStatus = "queued";
        var account = new ProviderAccount { Id = "regional-account", OrganizationId = app.OrganizationId,
            Name = "Hetzner", ProviderType = CloudProvider.Hetzner, CredentialPath = "synthetic/path", CredentialGeneration = "test" };
        db.ProviderAccounts.Add(account);
        db.EnvironmentPlacementConfigurations.Add(new() { AppId = app.Id, OrganizationId = app.OrganizationId, Revision = 3 });
        foreach (var (key, region, ordinal, retired) in new[]
        {
            ("first", "fsn1", 1, false), ("second", "ash", 1, false), ("retired", "fsn1", 2, true)
        })
        {
            if (ordinal == 1)
                db.EnvironmentPlacements.Add(new()
                {
                    Id = region, AppId = app.Id, OrganizationId = app.OrganizationId, Name = region, NormalizedName = region,
                    DesiredCount = 1, Active = true, PlanId = $"{region}-plan", PlanRevision = 1,
                    ProviderAccountId = account.Id, ProviderType = "Hetzner", Region = region, Sku = "cx23", BuildPlatform = "linux/amd64"
                });
            var targetId = $"{key}-target";
            var providerId = $"{key}-id";
            db.EnvironmentTargets.Add(new()
            {
                Id = targetId, AppId = app.Id, OrganizationId = app.OrganizationId, PlacementId = region,
                Ordinal = ordinal, ServerInstanceId = targetId, Desired = !retired,
                Status = retired ? RegionalTargetStatuses.Retired : RegionalTargetStatuses.Ready
            });
            db.ServerInstances.Add(new()
            {
                Id = targetId, AppId = app.Id, OrganizationId = app.OrganizationId, ProviderAccountId = account.Id,
                Provider = "hetzner", ProviderServerId = providerId, Region = region,
                Status = retired ? ServerInstance.RetiredStatus : "active", BootstrapStatus = "ready"
            });
            db.RuntimeServers.Add(new()
            {
                Id = $"{key}-runtime", AppId = app.Id, OrganizationId = app.OrganizationId, ProviderAccountId = account.Id,
                Provider = "Hetzner", ProviderServerId = providerId
            });
            var label = RegionalServerIdentity.NameFor(app.OrganizationId, app.Id, targetId);
            provider.FoundServers.Add(label, new(providerId, label, "192.0.2.1", "active",
                Labels: new Dictionary<string, string> { ["selfrun-target"] = label }));
        }
        await db.SaveChangesAsync();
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

    [Fact]
    public async Task AsleepEnvironmentRetainsRuntimeRecordButNoVmForDeletion()
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        app = await db.Apps.SingleAsync();
        app.DeletionStatus = "queued";
        var account = new ProviderAccount
        {
            Id = "sleep-account",
            OrganizationId = org.Id,
            Name = "Hetzner",
            ProviderType = CloudProvider.Hetzner,
            CredentialPath = "synthetic/sleep",
            CredentialGeneration = "test"
        };
        db.ProviderAccounts.Add(account);
        db.ServerInstances.Add(new ServerInstance
        {
            Id = "retired-server",
            AppId = app.Id,
            OrganizationId = org.Id,
            ProviderAccountId = account.Id,
            Provider = "hetzner",
            ProviderServerId = "stale-asleep-id",
            Region = "nbg1",
            Status = ServerInstance.RetiredStatus,
            BootstrapStatus = "ready"
        });
        db.RuntimeServers.Add(new RuntimeServer
        {
            Id = "runtime",
            AppId = app.Id,
            OrganizationId = org.Id,
            ProviderAccountId = account.Id,
            Provider = "hetzner",
            ProviderServerId = null
        });
        db.EnvironmentSnapshots.Add(new EnvironmentSnapshot
        {
            Id = "sleep-snapshot",
            EnvironmentId = app.Id,
            OrganizationId = org.Id,
            Provider = "hetzner",
            ProviderAccountId = account.Id,
            ProviderImageId = "snapshot-1",
            Region = "nbg1",
            Sku = "cx23",
            ServerName = "sleep-server",
            AddressMode = EnvironmentAddressModes.Retained,
            Status = EnvironmentSnapshotStatuses.Current,
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
        {
            Id = "sleep-address",
            EnvironmentId = app.Id,
            OrganizationId = org.Id,
            Provider = "hetzner",
            ProviderAccountId = account.Id,
            ProviderAddressId = "address-1",
            Ipv4 = "192.0.2.10",
            Region = "nbg1",
            State = EnvironmentRetainedAddressStates.Unassigned,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var provider = new FakeProvider();
        provider.Snapshots["snapshot-1"] = new Dictionary<string, string>
        {
            ["managed-by"] = "selfrun",
            ["organization-id"] = org.Id,
            ["environment-id"] = app.Id,
            ["operation-id"] = "sleep-snapshot"
        };
        var processor = new AppDeletionProcessor(db, _ => provider, new Dns(),
            NullLogger<AppDeletionProcessor>.Instance, accountClients: new AccountFactory(provider));
        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Empty(await db.Apps.ToListAsync());
        Assert.Empty(await db.ServerInstances.ToListAsync());
        Assert.Empty(await db.EnvironmentSnapshots.ToListAsync());
        Assert.Empty(await db.EnvironmentRetainedAddresses.ToListAsync());
        Assert.Empty(provider.Deleted);
        Assert.Equal(["snapshot-1"], provider.DeletedSnapshots);
        Assert.Equal(["address-1"], provider.ReleasedAddresses);
    }

    [Fact]
    public async Task WakeRestoredEnvironmentDeletesActiveVmSnapshotAndAddress()
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        app = await db.Apps.SingleAsync();
        app.DeletionStatus = "queued";
        var account = new ProviderAccount
        {
            Id = "wake-account",
            OrganizationId = org.Id,
            Name = "Hetzner",
            ProviderType = CloudProvider.Hetzner,
            CredentialPath = "synthetic/wake",
            CredentialGeneration = "test"
        };
        db.ProviderAccounts.Add(account);
        db.ServerInstances.Add(new ServerInstance
        {
            Id = "active-server",
            AppId = app.Id,
            OrganizationId = org.Id,
            ProviderAccountId = account.Id,
            Provider = "hetzner",
            ProviderServerId = "vm-after-wake",
            Region = "nbg1",
            Status = "ready",
            BootstrapStatus = "ready"
        });
        db.RuntimeServers.Add(new RuntimeServer
        {
            Id = "runtime",
            AppId = app.Id,
            OrganizationId = org.Id,
            ProviderAccountId = account.Id,
            Provider = "hetzner",
            ProviderServerId = "vm-after-wake"
        });
        db.EnvironmentSnapshots.Add(new EnvironmentSnapshot
        {
            Id = "wake-snapshot",
            EnvironmentId = app.Id,
            OrganizationId = org.Id,
            Provider = "hetzner",
            ProviderAccountId = account.Id,
            ProviderImageId = "snapshot-after-wake",
            Region = "nbg1",
            Sku = "cx23",
            ServerName = "wake-server",
            AddressMode = EnvironmentAddressModes.Retained,
            Status = EnvironmentSnapshotStatuses.Current,
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
        {
            Id = "wake-address",
            EnvironmentId = app.Id,
            OrganizationId = org.Id,
            Provider = "hetzner",
            ProviderAccountId = account.Id,
            ProviderAddressId = "address-after-wake",
            Ipv4 = "192.0.2.11",
            Region = "nbg1",
            State = EnvironmentRetainedAddressStates.Assigned,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var provider = new FakeProvider();
        provider.Snapshots["snapshot-after-wake"] = new Dictionary<string, string>
        {
            ["managed-by"] = "selfrun",
            ["organization-id"] = org.Id,
            ["environment-id"] = app.Id,
            ["operation-id"] = "wake-snapshot"
        };
        var processor = new AppDeletionProcessor(db, _ => provider, new Dns(),
            NullLogger<AppDeletionProcessor>.Instance, accountClients: new AccountFactory(provider));
        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Equal(["vm-after-wake"], provider.Deleted);
        Assert.Equal(["snapshot-after-wake"], provider.DeletedSnapshots);
        Assert.Equal(["address-after-wake"], provider.ReleasedAddresses);
        Assert.Empty(await db.Apps.ToListAsync());
    }

    [Fact]
    public async Task HetznerDeletionWaitsForServerDeleteActionBeforeReleasingRetainedAddress()
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        app = await db.Apps.SingleAsync();
        app.DeletionStatus = "queued";
        var account = new ProviderAccount
        {
            Id = "hetzner-account",
            OrganizationId = org.Id,
            Name = "Hetzner",
            ProviderType = CloudProvider.Hetzner,
            CredentialPath = "synthetic/hetzner",
            CredentialGeneration = "test"
        };
        db.ProviderAccounts.Add(account);
        db.ServerInstances.Add(new ServerInstance
        {
            Id = "active-server",
            AppId = app.Id,
            OrganizationId = org.Id,
            ProviderAccountId = account.Id,
            Provider = "hetzner",
            ProviderServerId = "41",
            Region = "fsn1",
            Status = "ready",
            BootstrapStatus = "ready"
        });
        db.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
        {
            Id = "retained",
            EnvironmentId = app.Id,
            OrganizationId = org.Id,
            Provider = "hetzner",
            ProviderAccountId = account.Id,
            ProviderAddressId = "21",
            Ipv4 = "192.0.2.21",
            Region = "fsn1",
            State = EnvironmentRetainedAddressStates.Assigned,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var hetzner = new AsyncServerDeleteHetzner();
        var client = new Selfrun.Common.Providers.Hetzner.HetznerClient(
            new HttpClient(hetzner) { BaseAddress = new Uri("https://api.hetzner.cloud/v1/") },
            new Selfrun.Common.Providers.Hetzner.HetznerOptions
            {
                ApiToken = "fixture",
                ActionPollInterval = TimeSpan.FromMilliseconds(5)
            });
        var processor = new AppDeletionProcessor(db, _ => client, new Dns(),
            NullLogger<AppDeletionProcessor>.Instance, accountClients: new AccountFactory(client));

        Assert.True(await processor.ProcessNextAsync(default));

        Assert.True(hetzner.PrimaryIpDeleted);
        Assert.Empty(await db.EnvironmentRetainedAddresses.ToListAsync());
        Assert.Empty(await db.Apps.ToListAsync());
        Assert.Equal(1, hetzner.RejectedPrimaryIpDeletes);
    }

    [Fact]
    public async Task NoVmEnvironmentDeletionDoesNotRequireProviderConfiguration()
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        (await db.Apps.SingleAsync()).DeletionStatus = "queued";
        await db.SaveChangesAsync();
        var processor = new AppDeletionProcessor(db, _ => throw new Exception("Provider should not be used"),
            new Dns(), NullLogger<AppDeletionProcessor>.Instance);
        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Empty(await db.Apps.ToListAsync());
    }

    [Fact]
    public async Task RetriesTransientSnapshotAndAddressCleanup()
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        app = await db.Apps.SingleAsync();
        app.DeletionStatus = "queued";
        var account = new ProviderAccount
        {
            Id = "retry-account",
            OrganizationId = org.Id,
            Name = "Hetzner",
            ProviderType = CloudProvider.Hetzner,
            CredentialPath = "synthetic/retry",
            CredentialGeneration = "test"
        };
        db.ProviderAccounts.Add(account);
        db.EnvironmentSnapshots.Add(new EnvironmentSnapshot
        {
            Id = "retry-snapshot",
            EnvironmentId = app.Id,
            OrganizationId = org.Id,
            Provider = "hetzner",
            ProviderAccountId = account.Id,
            ProviderImageId = "retry-snapshot-id",
            Region = "nbg1",
            Sku = "cx23",
            ServerName = "retry-server",
            AddressMode = EnvironmentAddressModes.Retained,
            Status = EnvironmentSnapshotStatuses.Current,
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
        {
            Id = "retry-address",
            EnvironmentId = app.Id,
            OrganizationId = org.Id,
            Provider = "hetzner",
            ProviderAccountId = account.Id,
            ProviderAddressId = "retry-address-id",
            Ipv4 = "192.0.2.12",
            Region = "nbg1",
            State = EnvironmentRetainedAddressStates.Unassigned,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var provider = new FakeProvider { SnapshotFailures = 2, AddressFailures = 2 };
        provider.Snapshots["retry-snapshot-id"] = new Dictionary<string, string>
        {
            ["managed-by"] = "selfrun",
            ["organization-id"] = org.Id,
            ["environment-id"] = app.Id,
            ["operation-id"] = "retry-snapshot"
        };
        var processor = new AppDeletionProcessor(db, _ => provider, new Dns(),
            NullLogger<AppDeletionProcessor>.Instance, accountClients: new AccountFactory(provider));
        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Equal(["retry-snapshot-id"], provider.DeletedSnapshots);
        Assert.Equal(["retry-address-id"], provider.ReleasedAddresses);
        Assert.Empty(await db.Apps.ToListAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnconfirmedVmDeletionPreservesSnapshotAndAddress(bool deleteFails)
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        app = await db.Apps.SingleAsync();
        app.DeletionStatus = "queued";
        var account = new ProviderAccount
        {
            Id = "vm-failure-account",
            OrganizationId = org.Id,
            Name = "Hetzner",
            ProviderType = CloudProvider.Hetzner,
            CredentialPath = "synthetic/vm-failure",
            CredentialGeneration = "test"
        };
        db.ProviderAccounts.Add(account);
        db.ServerInstances.Add(new ServerInstance
        {
            Id = "vm-failure-server",
            AppId = app.Id,
            OrganizationId = org.Id,
            ProviderAccountId = account.Id,
            Provider = "hetzner",
            ProviderServerId = "vm-failure-id",
            Region = "nbg1",
            Status = "ready",
            BootstrapStatus = "ready"
        });
        db.EnvironmentSnapshots.Add(new EnvironmentSnapshot
        {
            Id = "vm-failure-snapshot",
            EnvironmentId = app.Id,
            OrganizationId = org.Id,
            Provider = "hetzner",
            ProviderAccountId = account.Id,
            ProviderImageId = "vm-failure-image",
            Region = "nbg1",
            Sku = "cx23",
            ServerName = "vm-failure-server",
            AddressMode = EnvironmentAddressModes.Retained,
            Status = EnvironmentSnapshotStatuses.Current,
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
        {
            Id = "vm-failure-address",
            EnvironmentId = app.Id,
            OrganizationId = org.Id,
            Provider = "hetzner",
            ProviderAccountId = account.Id,
            ProviderAddressId = "vm-failure-address-id",
            Ipv4 = "192.0.2.13",
            Region = "nbg1",
            State = EnvironmentRetainedAddressStates.Assigned,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var provider = new FakeProvider
        {
            DeleteFailures = deleteFails ? 3 : 0,
            ServerStatusOverride = new ProviderServerStatus("vm-failure-id", "deleting", RawStatus: "deleting")
        };
        provider.Snapshots["vm-failure-image"] = new Dictionary<string, string>
        {
            ["managed-by"] = "selfrun",
            ["organization-id"] = org.Id,
            ["environment-id"] = app.Id,
            ["operation-id"] = "vm-failure-snapshot"
        };
        var processor = new AppDeletionProcessor(db, _ => provider, new Dns(),
            NullLogger<AppDeletionProcessor>.Instance, accountClients: new AccountFactory(provider));

        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Equal("queued", (await db.Apps.SingleAsync()).DeletionStatus);
        Assert.Contains("provider server vm-failure-id", (await db.Apps.SingleAsync()).DeletionError);
        if (deleteFails)
            Assert.Empty(provider.Deleted);
        else
            Assert.Equal(["vm-failure-id"], provider.Deleted);
        Assert.Equal(6, provider.ServerStatusChecks.Count);
        Assert.All(provider.ServerStatusChecks, status => Assert.Equal("vm-failure-id", status.Id));
        Assert.Empty(provider.Lookups);
        Assert.Single(await db.ServerInstances.ToListAsync());
        Assert.Single(await db.EnvironmentSnapshots.ToListAsync());
        Assert.Single(await db.EnvironmentRetainedAddresses.ToListAsync());
        Assert.Empty(provider.DeletedSnapshots);
        Assert.Empty(provider.ReleasedAddresses);
    }

    [Fact]
    public async Task RenamedVmWithAcceptedDeleteRemainsRetryableUntilProviderIdConfirmsAbsence()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 29, 4, 0, 0, TimeSpan.Zero));
        await using var fixture = await CreateVmDeletionFixture(clock);
        fixture.Provider.FoundServer = null;
        fixture.Provider.DeleteAcceptedButStillPresent = true;
        fixture.Provider.ServerStatuses.Enqueue(new ProviderServerStatus("ignored", "running", IsRunning: true, RawStatus: "running"));
        fixture.Provider.ServerStatuses.Enqueue(new ProviderServerStatus("ignored", "deleting", RawStatus: "deleting"));
        fixture.Provider.ServerStatuses.Enqueue(new ProviderServerStatus("ignored", "unknown", RawStatus: "unknown"));
        fixture.Provider.ServerStatuses.Enqueue(new ProviderServerStatus("ignored", "deleting", RawStatus: "deleting"));
        fixture.Provider.ServerStatuses.Enqueue(new ProviderServerStatus("ignored", "deleting", RawStatus: "deleting"));
        fixture.Provider.ServerStatuses.Enqueue(new ProviderServerStatus("ignored", "deleting", RawStatus: "deleting"));

        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        Assert.Equal("queued", (await fixture.Db.Apps.SingleAsync()).DeletionStatus);
        Assert.Contains("vm-failure-id", fixture.Provider.Deleted);
        Assert.Equal(6, fixture.Provider.ServerStatusChecks.Count);
        Assert.All(fixture.Provider.ServerStatusChecks, status => Assert.Equal("vm-failure-id", status.Id));
        Assert.Empty(fixture.Provider.Lookups);
        Assert.Single(await fixture.Db.ServerInstances.ToListAsync());
        Assert.Single(await fixture.Db.EnvironmentSnapshots.ToListAsync());
        Assert.Single(await fixture.Db.EnvironmentRetainedAddresses.ToListAsync());
        Assert.Empty(fixture.Provider.DeletedSnapshots);
        Assert.Empty(fixture.Provider.ReleasedAddresses);

        clock.Advance(fixture.Db.Apps.Local.Single().DeletionNextAttemptAt!.Value - clock.GetUtcNow());
        fixture.Provider.ServerStatuses.Enqueue(new ProviderServerStatus("ignored", "deleting", RawStatus: "deleting"));
        fixture.Provider.ServerStatuses.Enqueue(new ProviderServerStatus("ignored", "deleting", RawStatus: "deleting"));
        fixture.Provider.ServerStatuses.Enqueue(new ProviderServerStatus("ignored", "not_found", RawStatus: "404"));
        Assert.True(await fixture.Processor.ProcessNextAsync(default));

        var remainingApps = await fixture.Db.Apps.ToListAsync();
        Assert.True(remainingApps.Count == 0,
            string.Join("; ", remainingApps.Select(x => $"{x.DeletionStatus}: {x.DeletionError}")));
        Assert.Empty(await fixture.Db.ServerInstances.ToListAsync());
        Assert.Empty(await fixture.Db.EnvironmentSnapshots.ToListAsync());
        Assert.Empty(await fixture.Db.EnvironmentRetainedAddresses.ToListAsync());
        Assert.Equal(["vm-failure-id", "vm-failure-id"], fixture.Provider.Deleted);
        Assert.Equal(9, fixture.Provider.ServerStatusChecks.Count);
        Assert.Equal(["vm-failure-image"], fixture.Provider.DeletedSnapshots);
        Assert.Equal(["vm-failure-address-id"], fixture.Provider.ReleasedAddresses);
    }

    [Fact]
    public async Task ProviderStatusTransportFailureDefersWithoutReleasingRecoveryResources()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 29, 4, 0, 0, TimeSpan.Zero));
        await using var fixture = await CreateVmDeletionFixture(clock);
        fixture.Provider.ServerStatusFailures = 1;

        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        Assert.Equal("queued", (await fixture.Db.Apps.SingleAsync()).DeletionStatus);
        Assert.Empty(fixture.Provider.Deleted);
        Assert.Empty(fixture.Provider.ServerStatusChecks);
        Assert.Single(await fixture.Db.EnvironmentSnapshots.ToListAsync());
        Assert.Single(await fixture.Db.EnvironmentRetainedAddresses.ToListAsync());
        Assert.Empty(fixture.Provider.DeletedSnapshots);
        Assert.Empty(fixture.Provider.ReleasedAddresses);

        clock.Advance(fixture.Db.Apps.Local.Single().DeletionNextAttemptAt!.Value - clock.GetUtcNow());
        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        var remainingApps = await fixture.Db.Apps.ToListAsync();
        Assert.True(remainingApps.Count == 0,
            string.Join("; ", remainingApps.Select(x => $"{x.DeletionStatus}: {x.DeletionError}")));
        Assert.Equal(["vm-failure-image"], fixture.Provider.DeletedSnapshots);
        Assert.Equal(["vm-failure-address-id"], fixture.Provider.ReleasedAddresses);
    }

    [Fact]
    public async Task DeferredDeletionBackoffIsFairAndSurvivesWorkerRestart()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 29, 4, 0, 0, TimeSpan.Zero));
        await using var fixture = await CreateVmDeletionFixture(clock);
        fixture.Provider.DeleteAcceptedButStillPresent = true;
        fixture.Provider.ServerStatusOverrides["vm-failure-id"] =
            new ProviderServerStatus("vm-failure-id", "deleting", RawStatus: "deleting");
        fixture.Provider.ServerStatusOverrides["second-vm-id"] =
            new ProviderServerStatus("second-vm-id", "not_found", RawStatus: "404");

        var first = await fixture.Db.Apps.SingleAsync(x => x.Id == fixture.AppId);
        var second = new SelfrunApp
        {
            Id = "z-second-deletion",
            OrganizationId = first.OrganizationId,
            Name = "Second deletion",
            Slug = "second-deletion",
            Plan = AppPlan.P0V0,
            Database = DatabaseMode.None,
            DeletionStatus = "queued",
            CreatedAt = clock.GetUtcNow(),
            UpdatedAt = clock.GetUtcNow()
        };
        fixture.Db.Apps.Add(second);
        fixture.Db.ServerInstances.Add(new ServerInstance
        {
            Id = "second-server-instance",
            AppId = second.Id,
            OrganizationId = second.OrganizationId,
            ProviderAccountId = "vm-failure-account",
            Provider = "hetzner",
            ProviderServerId = "second-vm-id",
            Region = "nbg1",
            Status = "ready",
            BootstrapStatus = "ready"
        });
        await fixture.Db.SaveChangesAsync();

        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        var deferred = await fixture.Db.Apps.SingleAsync(x => x.Id == fixture.AppId);
        Assert.Equal("queued", deferred.DeletionStatus);
        Assert.Equal(clock.GetUtcNow().AddMinutes(1), deferred.DeletionNextAttemptAt);
        Assert.Equal(6, fixture.Provider.ServerStatusChecks.Count);
        Assert.Single(await fixture.Db.EnvironmentSnapshots.ToListAsync());
        Assert.Single(await fixture.Db.EnvironmentRetainedAddresses.ToListAsync());

        Assert.True(await fixture.Processor.ProcessNextAsync(default));
        Assert.Null(await fixture.Db.Apps.SingleOrDefaultAsync(x => x.Id == "z-second-deletion"));
        Assert.Single(await fixture.Db.Apps.ToListAsync());
        Assert.Equal(7, fixture.Provider.ServerStatusChecks.Count);
        Assert.Equal("second-vm-id", fixture.Provider.ServerStatusChecks[^1].Id);

        Assert.False(await fixture.Processor.ProcessNextAsync(default));
        Assert.False(await fixture.Processor.ProcessNextAsync(default));
        Assert.Equal(7, fixture.Provider.ServerStatusChecks.Count);

        var retryAt = deferred.DeletionNextAttemptAt!.Value;
        await using (var restartedDb = fixture.Harness.CreateDbContext())
        {
            var restarted = CreateDeletionProcessor(restartedDb, fixture.Provider, clock);
            Assert.False(await restarted.ProcessNextAsync(default));
            Assert.Equal(retryAt,
                (await restartedDb.Apps.AsNoTracking().SingleAsync(x => x.Id == fixture.AppId)).DeletionNextAttemptAt);
        }

        clock.Advance(retryAt - clock.GetUtcNow());
        await using var retryDb = fixture.Harness.CreateDbContext();
        var retryProcessor = CreateDeletionProcessor(retryDb, fixture.Provider, clock);
        Assert.True(await retryProcessor.ProcessNextAsync(default));
        var retried = await retryDb.Apps.SingleAsync(x => x.Id == fixture.AppId);
        Assert.Equal("queued", retried.DeletionStatus);
        Assert.Equal(clock.GetUtcNow().AddMinutes(1), retried.DeletionNextAttemptAt);
        Assert.Equal(13, fixture.Provider.ServerStatusChecks.Count);
        Assert.Single(await retryDb.EnvironmentSnapshots.ToListAsync());
        Assert.Single(await retryDb.EnvironmentRetainedAddresses.ToListAsync());
    }

    [Fact]
    public async Task ConcurrentWorkersSkipDeferredDeletionUntilRetryCommitsAndFreshWorkerResumesWhenDue()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 29, 4, 0, 0, TimeSpan.Zero));
        var provider = new FakeProvider
        {
            DeleteAcceptedButStillPresent = true,
            ServerStatusOverride = new ProviderServerStatus("first-vm-id", "deleting", RawStatus: "deleting")
        };
        var retryScheduleReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persistRetrySchedule = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await WithPostgres(async connectionString =>
        {
            DbContextOptions<SelfrunDbContext> OptionsFor(string worker) =>
                new DbContextOptionsBuilder<SelfrunDbContext>()
                    .UseNpgsql($"{connectionString};Application Name={worker}").Options;

            await using (var seedDb = new SelfrunDbContext(OptionsFor("deletion-seed")))
            {
                await seedDb.Database.MigrateAsync();
                var now = clock.GetUtcNow();
                seedDb.Organizations.Add(new Organization { Id = "org_deletion_fairness", Name = "Synthetic", Slug = "deletion-fairness" });
                seedDb.ProviderAccounts.Add(new ProviderAccount
                {
                    Id = "deletion-fairness-account",
                    OrganizationId = "org_deletion_fairness",
                    Name = "Synthetic",
                    ProviderType = CloudProvider.Hetzner,
                    CredentialPath = "synthetic/deletion-fairness",
                    CredentialGeneration = "test"
                });
                seedDb.Apps.AddRange(
                    new SelfrunApp
                    {
                        Id = "a-deferred",
                        OrganizationId = "org_deletion_fairness",
                        Name = "Deferred deletion",
                        Slug = "deferred-deletion",
                        DeletionStatus = "queued",
                        CreatedAt = now,
                        UpdatedAt = now
                    },
                    new SelfrunApp
                    {
                        Id = "z-runnable",
                        OrganizationId = "org_deletion_fairness",
                        Name = "Runnable deletion",
                        Slug = "runnable-deletion",
                        DeletionStatus = "queued",
                        CreatedAt = now,
                        UpdatedAt = now
                    });
                seedDb.ServerInstances.Add(new ServerInstance
                {
                    Id = "first-server-instance",
                    AppId = "a-deferred",
                    OrganizationId = "org_deletion_fairness",
                    ProviderAccountId = "deletion-fairness-account",
                    Provider = "hetzner",
                    ProviderServerId = "first-vm-id",
                    Region = "nbg1",
                    Status = "ready",
                    BootstrapStatus = "ready"
                });
                seedDb.EnvironmentSnapshots.Add(new EnvironmentSnapshot
                {
                    Id = "first-snapshot-record",
                    EnvironmentId = "a-deferred",
                    OrganizationId = "org_deletion_fairness",
                    Provider = "hetzner",
                    ProviderAccountId = "deletion-fairness-account",
                    ProviderImageId = "first-image-id",
                    Region = "nbg1",
                    Sku = "cx23",
                    ServerName = "first-vm",
                    AddressMode = EnvironmentAddressModes.Retained,
                    Status = EnvironmentSnapshotStatuses.Current,
                    CreatedAt = now
                });
                seedDb.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
                {
                    Id = "first-address-record",
                    EnvironmentId = "a-deferred",
                    OrganizationId = "org_deletion_fairness",
                    Provider = "hetzner",
                    ProviderAccountId = "deletion-fairness-account",
                    ProviderAddressId = "first-address-id",
                    Ipv4 = "192.0.2.44",
                    Region = "nbg1",
                    State = EnvironmentRetainedAddressStates.Assigned,
                    CreatedAt = now
                });
                await seedDb.SaveChangesAsync();
            }

            await using var firstDb = new SelfrunDbContext(OptionsFor("deletion-worker-one"));
            await using var secondDb = new SelfrunDbContext(OptionsFor("deletion-worker-two"));
            var firstProcessor = new AppDeletionProcessor(firstDb, _ => provider, new Dns(),
                new DeferredScheduleGateLogger<AppDeletionProcessor>(retryScheduleReady, persistRetrySchedule),
                accountClients: new AccountFactory(provider), timeProvider: clock);
            var secondProcessor = new AppDeletionProcessor(secondDb, _ => provider, new Dns(),
                NullLogger<AppDeletionProcessor>.Instance, accountClients: new AccountFactory(provider), timeProvider: clock);

            var firstWorker = Task.Run(() => firstProcessor.ProcessNextAsync(default));
            Exception? secondWorkerFailure = null;
            var secondWorkerCompleted = false;
            try
            {
                await retryScheduleReady.Task.WaitAsync(TimeSpan.FromSeconds(15));
                secondWorkerCompleted = await secondProcessor.ProcessNextAsync(default).WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal(6, provider.ServerStatusChecks.Count);
                Assert.Single(provider.Deleted);
                await using var verifyDuringDeferral = new SelfrunDbContext(OptionsFor("deletion-observer"));
                Assert.Null(await verifyDuringDeferral.Apps.SingleOrDefaultAsync(x => x.Id == "z-runnable"));
                Assert.Equal("queued", (await verifyDuringDeferral.Apps.SingleAsync(x => x.Id == "a-deferred")).DeletionStatus);
                Assert.Single(await verifyDuringDeferral.EnvironmentSnapshots.ToListAsync());
                Assert.Single(await verifyDuringDeferral.EnvironmentRetainedAddresses.ToListAsync());
                Assert.Empty(provider.DeletedSnapshots);
                Assert.Empty(provider.ReleasedAddresses);
            }
            catch (Exception ex)
            {
                secondWorkerFailure = ex;
            }
            finally
            {
                persistRetrySchedule.TrySetResult();
            }

            Assert.True(await firstWorker.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Null(secondWorkerFailure);
            Assert.True(secondWorkerCompleted);
            var retryAt = clock.GetUtcNow().AddMinutes(1);
            await using (var committedDb = new SelfrunDbContext(OptionsFor("deletion-commit-check")))
            {
                var deferred = await committedDb.Apps.SingleAsync(x => x.Id == "a-deferred");
                Assert.Equal("queued", deferred.DeletionStatus);
                Assert.Equal(retryAt, deferred.DeletionNextAttemptAt);
                Assert.Single(await committedDb.EnvironmentSnapshots.ToListAsync());
                Assert.Single(await committedDb.EnvironmentRetainedAddresses.ToListAsync());
            }

            await using (var earlyDb = new SelfrunDbContext(OptionsFor("deletion-restart-early")))
            {
                var earlyWorker = CreateDeletionProcessor(earlyDb, provider, clock);
                Assert.False(await earlyWorker.ProcessNextAsync(default));
            }
            Assert.Equal(6, provider.ServerStatusChecks.Count);

            clock.Advance(retryAt - clock.GetUtcNow());
            await using var retryDb = new SelfrunDbContext(OptionsFor("deletion-restart-due"));
            var retryWorker = CreateDeletionProcessor(retryDb, provider, clock);
            Assert.True(await retryWorker.ProcessNextAsync(default));
            Assert.Equal(12, provider.ServerStatusChecks.Count);
            Assert.Equal("queued", (await retryDb.Apps.SingleAsync(x => x.Id == "a-deferred")).DeletionStatus);
            Assert.Equal(clock.GetUtcNow().AddMinutes(1),
                (await retryDb.Apps.SingleAsync(x => x.Id == "a-deferred")).DeletionNextAttemptAt);
            Assert.Single(await retryDb.EnvironmentSnapshots.ToListAsync());
            Assert.Single(await retryDb.EnvironmentRetainedAddresses.ToListAsync());
            Assert.Empty(provider.DeletedSnapshots);
            Assert.Empty(provider.ReleasedAddresses);
        });
    }

    [Fact]
    public async Task DnsCleanupFailurePreservesSnapshotAndAddress()
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        app = await db.Apps.SingleAsync();
        app.DeletionStatus = "queued";
        var account = new ProviderAccount
        {
            Id = "dns-failure-account",
            OrganizationId = org.Id,
            Name = "Hetzner",
            ProviderType = CloudProvider.Hetzner,
            CredentialPath = "synthetic/dns-failure",
            CredentialGeneration = "test"
        };
        db.ProviderAccounts.Add(account);
        db.ServerInstances.Add(new ServerInstance
        {
            Id = "dns-failure-server",
            AppId = app.Id,
            OrganizationId = org.Id,
            ProviderAccountId = account.Id,
            Provider = "hetzner",
            ProviderServerId = "dns-failure-id",
            Region = "nbg1",
            Status = "ready",
            BootstrapStatus = "ready"
        });
        db.Domains.Add(new Domain
        {
            Id = "dns-failure-domain",
            AppId = app.Id,
            OrganizationId = org.Id,
            ServiceName = "web",
            Status = "active",
            DnsStatus = "verified",
            ApplyStatus = "applied",
            Hostname = "dns-failure.app.muni.dev",
            Kind = "selfrun_subdomain",
            SslStatus = "ready"
        });
        db.EnvironmentSnapshots.Add(new EnvironmentSnapshot
        {
            Id = "dns-failure-snapshot",
            EnvironmentId = app.Id,
            OrganizationId = org.Id,
            Provider = "hetzner",
            ProviderAccountId = account.Id,
            ProviderImageId = "dns-failure-image",
            Region = "nbg1",
            Sku = "cx23",
            ServerName = "dns-failure-server",
            AddressMode = EnvironmentAddressModes.Dynamic,
            Status = EnvironmentSnapshotStatuses.Current,
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
        {
            Id = "dns-failure-address",
            EnvironmentId = app.Id,
            OrganizationId = org.Id,
            Provider = "hetzner",
            ProviderAccountId = account.Id,
            ProviderAddressId = "dns-failure-address-id",
            Ipv4 = "192.0.2.14",
            Region = "nbg1",
            State = EnvironmentRetainedAddressStates.Unassigned,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var provider = new FakeProvider();
        provider.Snapshots["dns-failure-image"] = new Dictionary<string, string>
        {
            ["managed-by"] = "selfrun",
            ["organization-id"] = org.Id,
            ["environment-id"] = app.Id,
            ["operation-id"] = "dns-failure-snapshot"
        };
        var dns = new Dns { Fail = true };
        var processor = new AppDeletionProcessor(db, _ => provider, dns,
            NullLogger<AppDeletionProcessor>.Instance, accountClients: new AccountFactory(provider));

        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Equal("failed", (await db.Apps.SingleAsync()).DeletionStatus);
        Assert.Equal(3, dns.DeleteCalls);
        Assert.Empty(provider.Deleted);
        Assert.Empty(provider.DeletedSnapshots);
        Assert.Empty(provider.ReleasedAddresses);
        Assert.Single(await db.EnvironmentSnapshots.ToListAsync());
        Assert.Single(await db.EnvironmentRetainedAddresses.ToListAsync());
    }

    [Theory]
    [InlineData(EnvironmentPowerOperationStatuses.Queued)]
    [InlineData(EnvironmentPowerOperationStatuses.Running)]
    [InlineData(EnvironmentPowerOperationStatuses.Cancelling)]
    public async Task ActivePowerOperationBlocksDeletionBeforeProviderCleanup(string status)
    {
        await using var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, app) = await harness.SeedOrgAndAppAsync();
        await using var db = harness.CreateDbContext();
        app = await db.Apps.SingleAsync();
        app.DeletionStatus = "queued";
        db.EnvironmentPowerOperations.Add(new EnvironmentPowerOperation
        {
            Id = "active-power-operation",
            OrganizationId = org.Id,
            EnvironmentId = app.Id,
            Kind = "wake",
            Trigger = "manual_dashboard",
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        db.ServerInstances.Add(new ServerInstance
        {
            Id = "active-power-server",
            AppId = app.Id,
            OrganizationId = org.Id,
            Provider = "hetzner",
            ProviderServerId = "must-not-delete",
            Region = "nbg1",
            Status = "ready",
            BootstrapStatus = "ready"
        });
        await db.SaveChangesAsync();

        var provider = new FakeProvider();
        var processor = new AppDeletionProcessor(db, _ => provider, new Dns(),
            NullLogger<AppDeletionProcessor>.Instance);
        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Equal("queued", (await db.Apps.SingleAsync()).DeletionStatus);
        Assert.Contains("active environment power work", (await db.Apps.SingleAsync()).DeletionError);
        Assert.Empty(provider.Deleted);
        Assert.Single(await db.ServerInstances.ToListAsync());
        Assert.Single(await db.EnvironmentPowerOperations.ToListAsync());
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

    // Mirrors real Hetzner: the server disappears immediately, but its Primary IP stays
    // assigned until the delete action completes and delete is briefly rejected afterwards.
    private sealed class AsyncServerDeleteHetzner : HttpMessageHandler
    {
        private bool _serverDeleted;
        private int _actionPolls;
        private bool _actionComplete;
        public int RejectedPrimaryIpDeletes { get; private set; }
        public bool PrimaryIpDeleted { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            return Task.FromResult((request.Method.Method, path) switch
            {
                ("GET", "/v1/servers/41") when !_serverDeleted =>
                    Json("""{"server":{"id":41,"status":"running","public_net":{"ipv4":{"id":21,"ip":"192.0.2.21"}}}}"""),
                ("GET", "/v1/servers/41") => new HttpResponseMessage(HttpStatusCode.NotFound),
                ("DELETE", "/v1/servers/41") => DeleteServer(),
                ("GET", "/v1/servers/actions/7") => PollAction(),
                ("GET", "/v1/primary_ips/21") when PrimaryIpDeleted => new HttpResponseMessage(HttpStatusCode.NotFound),
                ("GET", "/v1/primary_ips/21") => Json(_actionComplete
                    ? """{"primary_ip":{"id":21,"ip":"192.0.2.21","assignee_type":"unassigned","assignee_id":null,"auto_delete":false}}"""
                    : """{"primary_ip":{"id":21,"ip":"192.0.2.21","assignee_type":"server","assignee_id":41,"auto_delete":false}}"""),
                ("DELETE", "/v1/primary_ips/21") => DeletePrimaryIp(),
                _ => new HttpResponseMessage(HttpStatusCode.BadRequest)
            });
        }

        private HttpResponseMessage DeleteServer()
        {
            _serverDeleted = true;
            return Json("""{"action":{"id":7,"command":"delete_server","status":"running"}}""");
        }

        private HttpResponseMessage PollAction()
        {
            _actionComplete = ++_actionPolls >= 2;
            return Json(_actionComplete
                ? """{"action":{"id":7,"status":"success"}}"""
                : """{"action":{"id":7,"status":"running"}}""");
        }

        private HttpResponseMessage DeletePrimaryIp()
        {
            if (!_actionComplete || RejectedPrimaryIpDeletes == 0)
            {
                RejectedPrimaryIpDeletes++;
                return Json("""{"error":{"code":"must_be_unassigned","message":"Primary IP must be unassigned"}}""",
                    HttpStatusCode.UnprocessableEntity);
            }
            PrimaryIpDeleted = true;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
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

    private static async Task<VmDeletionFixture> CreateVmDeletionFixture(TimeProvider? timeProvider = null)
    {
        var harness = new WorkerSqliteTestHarness();
        await harness.InitializeAsync();
        var (org, _) = await harness.SeedOrgAndAppAsync();
        var db = harness.CreateDbContext();
        var app = await db.Apps.SingleAsync();
        app.DeletionStatus = "queued";
        var account = new ProviderAccount
        {
            Id = "vm-failure-account",
            OrganizationId = org.Id,
            Name = "Hetzner",
            ProviderType = CloudProvider.Hetzner,
            CredentialPath = "synthetic/vm-failure",
            CredentialGeneration = "test"
        };
        db.ProviderAccounts.Add(account);
        db.ServerInstances.Add(new ServerInstance
        {
            Id = "vm-failure-server",
            AppId = app.Id,
            OrganizationId = org.Id,
            ProviderAccountId = account.Id,
            Provider = "hetzner",
            ProviderServerId = "vm-failure-id",
            Region = "nbg1",
            Status = "ready",
            BootstrapStatus = "ready"
        });
        db.EnvironmentSnapshots.Add(new EnvironmentSnapshot
        {
            Id = "vm-failure-snapshot",
            EnvironmentId = app.Id,
            OrganizationId = org.Id,
            Provider = "hetzner",
            ProviderAccountId = account.Id,
            ProviderImageId = "vm-failure-image",
            Region = "nbg1",
            Sku = "cx23",
            ServerName = "vm-failure-server",
            AddressMode = EnvironmentAddressModes.Retained,
            Status = EnvironmentSnapshotStatuses.Current,
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.EnvironmentRetainedAddresses.Add(new EnvironmentRetainedAddress
        {
            Id = "vm-failure-address",
            EnvironmentId = app.Id,
            OrganizationId = org.Id,
            Provider = "hetzner",
            ProviderAccountId = account.Id,
            ProviderAddressId = "vm-failure-address-id",
            Ipv4 = "192.0.2.13",
            Region = "nbg1",
            State = EnvironmentRetainedAddressStates.Assigned,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        var provider = new FakeProvider();
        provider.Snapshots["vm-failure-image"] = new Dictionary<string, string>
        {
            ["managed-by"] = "selfrun",
            ["organization-id"] = org.Id,
            ["environment-id"] = app.Id,
            ["operation-id"] = "vm-failure-snapshot"
        };
        var processor = new AppDeletionProcessor(db, _ => provider, new Dns(),
            NullLogger<AppDeletionProcessor>.Instance, accountClients: new AccountFactory(provider),
            timeProvider: timeProvider);
        return new VmDeletionFixture(harness, db, app.Id, provider, processor);
    }

    private sealed class VmDeletionFixture(
        WorkerSqliteTestHarness harness,
        Selfrun.Common.Data.SelfrunDbContext db,
        string appId,
        FakeProvider provider,
        AppDeletionProcessor processor) : IAsyncDisposable
    {
        public WorkerSqliteTestHarness Harness { get; } = harness;
        public Selfrun.Common.Data.SelfrunDbContext Db { get; } = db;
        public string AppId { get; } = appId;
        public FakeProvider Provider { get; } = provider;
        public AppDeletionProcessor Processor { get; } = processor;

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await Harness.DisposeAsync();
        }
    }

    private static AppDeletionProcessor CreateDeletionProcessor(
        Selfrun.Common.Data.SelfrunDbContext db, FakeProvider provider, TimeProvider timeProvider) =>
        new(db, _ => provider, new Dns(), NullLogger<AppDeletionProcessor>.Instance,
            accountClients: new AccountFactory(provider), timeProvider: timeProvider);

    private sealed class DeferredScheduleGateLogger<T>(
        TaskCompletionSource scheduleReady,
        TaskCompletionSource persistSchedule) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Information &&
                formatter(state, exception).StartsWith("Application deletion retry schedule for ", StringComparison.Ordinal))
            {
                scheduleReady.TrySetResult();
                persistSchedule.Task.GetAwaiter().GetResult();
            }
        }
    }

    private static async Task WithPostgres(Func<string, Task> test)
    {
        var name = "selfrun-app-deletion-" + Guid.NewGuid().ToString("N");
        var containerStarted = false;
        try
        {
            await Docker("run", "--rm", "-d", "--name", name, "-e", "POSTGRES_PASSWORD=" + name,
                "-p", "127.0.0.1::5432", "postgres:16-alpine");
            containerStarted = true;
            var port = (await Docker("port", name, "5432/tcp")).Trim().Split(':')[^1];
            var connectionString = $"Host=127.0.0.1;Port={port};Database=postgres;Username=postgres;Password={name}";
            for (var attempt = 0; attempt < 60; attempt++)
            {
                await using var probe = new SelfrunDbContext(new DbContextOptionsBuilder<SelfrunDbContext>()
                    .UseNpgsql(connectionString).Options);
                if (await probe.Database.CanConnectAsync()) break;
                await Task.Delay(250);
            }
            await test(connectionString);
        }
        finally
        {
            if (containerStarted)
                await Docker("rm", "-f", name);
        }
    }

    private static async Task<string> Docker(params string[] args)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in args) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Disposable PostgreSQL fixture command failed: " + await stderr);
        return await stdout;
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan amount) => _now = _now.Add(amount);
    }

    private sealed class FakeProvider : IVpsProviderClient, IVpsProviderSnapshotClient, IVpsProviderAddressClient
    {
        public List<string> Deleted { get; } = [];
        public List<string> Lookups { get; } = [];
        public List<string> DeletedSnapshots { get; } = [];
        public List<string> ReleasedAddresses { get; } = [];
        public Dictionary<string, IReadOnlyDictionary<string, string>> Snapshots { get; } = new(StringComparer.Ordinal);
        public int SnapshotFailures { get; set; }
        public int AddressFailures { get; set; }
        public int DeleteFailures { get; set; }
        public int ServerStatusFailures { get; set; }
        public bool DeleteAcceptedButStillPresent { get; set; }
        public Queue<ProviderServerStatus> ServerStatuses { get; } = new();
        public Dictionary<string, ProviderServerStatus> ServerStatusOverrides { get; } = new(StringComparer.Ordinal);
        public ProviderServerStatus? ServerStatusOverride { get; set; }
        public List<ProviderServerStatus> ServerStatusChecks { get; } = [];
        public ProviderServerInfo? FoundServer { get; set; }
        public Dictionary<string, ProviderServerInfo> FoundServers { get; } = new(StringComparer.Ordinal);
        public bool FailLookup { get; set; }
        public CloudProvider Provider => CloudProvider.Hetzner;
        public Task DeleteServerAsync(string id, CancellationToken cancellationToken = default)
        {
            if (DeleteFailures > 0)
            {
                DeleteFailures--;
                throw new HttpRequestException("Synthetic transient VM deletion failure");
            }
            Deleted.Add(id);
            if (!DeleteAcceptedButStillPresent)
                FoundServer = null;
            return Task.CompletedTask;
        }
        public Task<ProviderServerInfo?> FindServerAsync(string name, CancellationToken cancellationToken = default)
        {
            Lookups.Add(name);
            if (FailLookup) { throw new HttpRequestException("Provider unavailable"); }
            return Task.FromResult(FoundServers.GetValueOrDefault(name) ?? FoundServer);
        }
        public Task<ProviderServerInfo> CreateServerAsync(CreateServerRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ProviderServerStatus> GetServerStatusAsync(string id, CancellationToken cancellationToken = default)
        {
            if (ServerStatusFailures > 0)
            {
                ServerStatusFailures--;
                throw new HttpRequestException("Synthetic provider status transport failure");
            }
            if (ServerStatuses.TryDequeue(out var queued))
            {
                var observed = queued with { Id = id };
                ServerStatusChecks.Add(observed);
                return Task.FromResult(observed);
            }
            if (ServerStatusOverrides.TryGetValue(id, out var overriddenById))
            {
                ServerStatusChecks.Add(overriddenById);
                return Task.FromResult(overriddenById);
            }
            if (ServerStatusOverride is { } overridden)
            {
                var observed = overridden with { Id = id };
                ServerStatusChecks.Add(observed);
                return Task.FromResult(observed);
            }
            var status = Deleted.Contains(id) && !DeleteAcceptedButStillPresent
                ? new ProviderServerStatus(id, "not_found", RawStatus: "404")
                : new ProviderServerStatus(id, "running", IsRunning: true, RawStatus: "running");
            ServerStatusChecks.Add(status);
            return Task.FromResult(status);
        }
        public Task PowerOffAsync(string serverId, CancellationToken ct) => throw new NotImplementedException();
        public Task PowerOnAsync(string serverId, CancellationToken ct) => throw new NotImplementedException();
        public Task<ProviderSnapshot> CreateSnapshotAsync(string serverId, string description,
            IReadOnlyDictionary<string, string> labels, CancellationToken ct) => throw new NotImplementedException();
        public Task<ProviderSnapshot?> GetSnapshotAsync(string snapshotId, CancellationToken ct)
        {
            Snapshots.TryGetValue(snapshotId, out var labels);
            labels ??= new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["managed-by"] = "selfrun",
                ["operation-id"] = snapshotId
            };
            return Task.FromResult<ProviderSnapshot?>(new ProviderSnapshot(
                snapshotId, "synthetic", true, 10, DateTimeOffset.UtcNow, ["nbg1"], labels));
        }
        public Task<IReadOnlyList<ProviderSnapshot>> ListSnapshotsAsync(
            IReadOnlyDictionary<string, string> labels, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderSnapshot>>([]);
        public Task DeleteSnapshotAsync(string snapshotId, CancellationToken ct)
        {
            if (SnapshotFailures > 0)
            {
                SnapshotFailures--;
                throw new HttpRequestException("Synthetic transient snapshot failure");
            }
            DeletedSnapshots.Add(snapshotId);
            return Task.CompletedTask;
        }
        public Task<ProviderServerInfo> CreateServerFromSnapshotAsync(CreateServerRequest request,
            string snapshotId, string? retainedAddressId, CancellationToken ct) => throw new NotImplementedException();
        public Task<ProviderServerInfo?> FindRestoredServerAsync(
            string serverName, string restoreOperationId, CancellationToken ct) =>
            Task.FromResult<ProviderServerInfo?>(null);
        public Task<ProviderRetainedAddress> RetainServerAddressAsync(string serverId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task<ProviderRetainedAddress?> GetRetainedAddressAsync(string addressId, CancellationToken cancellationToken = default)
        {
            var ipv4 = addressId == "address-1" ? "192.0.2.10" :
                addressId == "address-after-wake" ? "192.0.2.11" :
                addressId == "retry-address-id" ? "192.0.2.12" :
                addressId == "vm-failure-address-id" ? "192.0.2.13" : "192.0.2.99";
            return Task.FromResult<ProviderRetainedAddress?>(new ProviderRetainedAddress(addressId, ipv4, "nbg1"));
        }
        public Task EnsureSurvivesServerDeletionAsync(string addressId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task AssignRetainedAddressAsync(string addressId, string serverId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task ReleaseRetainedAddressAsync(string addressId, CancellationToken cancellationToken = default)
        {
            if (AddressFailures > 0)
            {
                AddressFailures--;
                throw new HttpRequestException("Synthetic transient address failure");
            }
            ReleasedAddresses.Add(addressId);
            return Task.CompletedTask;
        }
    }
    private sealed class Dns : ICloudflareDnsClient
    {
        public bool Fail { get; set; }
        public int DeleteCalls { get; private set; }
        public Task DeleteDnsRecordsAsync(string hostname, CancellationToken cancellationToken = default)
        {
            DeleteCalls++;
            return Fail ? throw new Exception("DNS unavailable") : Task.CompletedTask;
        }
        public Task UpsertDnsRecordAsync(string hostname, string ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task WaitForPropagationAsync(string hostname, string ipAddress, TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
