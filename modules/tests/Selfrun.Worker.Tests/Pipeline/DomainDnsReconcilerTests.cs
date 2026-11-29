using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Selfrun.Common.Contracts;
using Selfrun.Common.Models;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Services;
using Selfrun.Worker.Pipeline;

namespace Selfrun.Worker.Tests.Pipeline;

public sealed class DomainDnsReconcilerTests : IClassFixture<WorkerSqliteTestHarness>
{
    private readonly WorkerSqliteTestHarness _harness;
    public DomainDnsReconcilerTests(WorkerSqliteTestHarness harness) => _harness = harness;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddedAliasGetsDnsWithoutDeploymentAndVerifiedBindingIsSkipped(bool manageDnsRecords)
    {
        var (app, domain) = await SeedAsync("dns-alias-" + manageDnsRecords);
        var dns = new DnsClient();
        await using var db = _harness.CreateDbContext();
        var service = new DomainDnsReconciler(db, dns, TimeProvider.System, NullLogger<DomainDnsReconciler>.Instance,
            Preparations(db), Ownership(db), Options.Create(new ManagedDomainOptions { ManageDnsRecords = manageDnsRecords }));
        await service.ReconcileAsync(default);
        if (manageDnsRecords) Assert.Contains((domain.Hostname, "192.0.2.10"), dns.Upserts);
        else Assert.Empty(dns.Upserts);
        Assert.Equal(1, dns.PropagationChecks);
        var updated = await db.Domains.FindAsync(domain.Id);
        Assert.Equal(DomainBindingService.DnsVerified, updated!.DnsStatus);
        Assert.Equal("192.0.2.10", updated.TargetIp);
        Assert.Equal(DomainBindingService.StatusPendingApply, updated.Status);
        await service.ReconcileAsync(default);
        Assert.Equal(manageDnsRecords ? 1 : 0, dns.Upserts.Count);
    }

    [Fact]
    public async Task DisabledBindingAndActiveDeploymentDoNotMutateDns()
    {
        var (app, domain) = await SeedAsync("dns-skip");
        await using var db = _harness.CreateDbContext();
        var deployment = await db.Deployments.SingleAsync(d => d.AppId == app.Id);
        deployment.OwnershipToken = "owned";
        await db.SaveChangesAsync();
        var dns = new DnsClient();
        var service = new DomainDnsReconciler(db, dns, TimeProvider.System,
            NullLogger<DomainDnsReconciler>.Instance, Preparations(db), Ownership(db));
        await service.ReconcileAsync(default);
        Assert.Empty(dns.Upserts);
        deployment.OwnershipToken = null;
        (await db.Domains.FindAsync(domain.Id))!.Status = DomainBindingService.StatusDisabled;
        await db.SaveChangesAsync();
        await service.ReconcileAsync(default);
        Assert.Empty(dns.Upserts);
    }

    [Fact]
    public async Task ProviderFailureRemainsPendingAndIsRetried()
    {
        var (_, domain) = await SeedAsync("dns-retry");
        await using var db = _harness.CreateDbContext();
        var dns = new DnsClient { Fail = true };
        var service = new DomainDnsReconciler(db, dns, TimeProvider.System,
            NullLogger<DomainDnsReconciler>.Instance, Preparations(db), Ownership(db));
        await service.ReconcileAsync(default);
        var unchanged = await db.Domains.FindAsync(domain.Id);
        Assert.Equal(DomainBindingService.DnsPending, unchanged!.DnsStatus);
        Assert.Null(unchanged.TargetIp);
        dns.Fail = false;
        await service.ReconcileAsync(default);
        Assert.Equal(DomainBindingService.DnsVerified, unchanged.DnsStatus);
    }

    [Fact]
    public async Task DisabledBindingIsRevalidatedBeforeReconcilerPublishes()
    {
        var (_, domain) = await SeedAsync("dns-disabled-before-pass");
        await using var db = _harness.CreateDbContext();
        var staleCandidate = await db.Domains.SingleAsync(x => x.Id == domain.Id);
        await using (var concurrentDb = _harness.CreateDbContext())
        {
            var current = await concurrentDb.Domains.SingleAsync(x => x.Id == domain.Id);
            current.Status = DomainBindingService.StatusDisabled;
            current.DnsStatus = DomainBindingService.DnsPending;
            current.TargetIp = null;
            await concurrentDb.SaveChangesAsync();
        }
        var dns = new DnsClient();
        var service = new DomainDnsReconciler(db, dns, TimeProvider.System,
            NullLogger<DomainDnsReconciler>.Instance, Preparations(db), Ownership(db));

        await service.ReconcileCandidateAsync(staleCandidate, default);

        Assert.Empty(dns.Upserts);
        Assert.Equal(DomainBindingService.StatusDisabled, staleCandidate.Status);
    }

    [Fact]
    public async Task ReassignedBindingIsNotPublishedAfterCandidateRead()
    {
        var (app, domain) = await SeedAsync("dns-reassigned-before-pass");
        var (newOrganization, newApp) = await _harness.SeedOrgAndAppAsync("dns-new-owner");
        await using var db = _harness.CreateDbContext();
        var staleCandidate = await db.Domains.SingleAsync(x => x.Id == domain.Id);
        await using (var reassignmentDb = _harness.CreateDbContext())
        {
            var current = await reassignmentDb.Domains.SingleAsync(x => x.Id == domain.Id);
            current.AppId = newApp.Id;
            current.OrganizationId = newOrganization.Id;
            await reassignmentDb.SaveChangesAsync();
        }

        var dns = new DnsClient();
        var service = new DomainDnsReconciler(db, dns, TimeProvider.System,
            NullLogger<DomainDnsReconciler>.Instance, Preparations(db), Ownership(db));

        await service.ReconcileCandidateAsync(staleCandidate, default);

        Assert.Empty(dns.Upserts);
        Assert.Equal(newApp.Id, (await db.Domains.AsNoTracking().SingleAsync(x => x.Id == domain.Id)).AppId);
        Assert.NotEqual(app.Id, newApp.Id);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ReconcilerIgnoresRetiredServerHistoryWhenSelectingCurrentAddress(int retiredServerCount)
    {
        var (app, domain) = await SeedAsync($"retired-{retiredServerCount}-dns-history");
        await using (var seedDb = _harness.CreateDbContext())
        {
            var now = DateTimeOffset.UtcNow;
            for (var index = 0; index < retiredServerCount; index++)
            {
                seedDb.ServerInstances.Add(new ServerInstance
                {
                    Id = $"srv-dns-retired-{retiredServerCount}-{index}",
                    OrganizationId = app.OrganizationId,
                    AppId = app.Id,
                    Provider = "hetzner",
                    ProviderServerId = $"dns-retired-{retiredServerCount}-{index}",
                    IpAddress = $"192.0.2.{20 + index}",
                    Region = "test",
                    Status = ServerInstance.RetiredStatus,
                    BootstrapStatus = "ready",
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            await seedDb.SaveChangesAsync();
        }

        await using var db = _harness.CreateDbContext();
        var dns = new DnsClient();
        var service = new DomainDnsReconciler(db, dns, TimeProvider.System,
            NullLogger<DomainDnsReconciler>.Instance, Preparations(db), Ownership(db));

        await service.ReconcileAsync(default);

        Assert.Equal([(domain.Hostname, "192.0.2.10")], dns.Upserts);
        var reconciled = await db.Domains.SingleAsync(x => x.Id == domain.Id);
        Assert.Equal("192.0.2.10", reconciled.TargetIp);
        Assert.Equal(DomainBindingService.DnsVerified, reconciled.DnsStatus);
    }

    [Fact]
    public async Task ReconcilerFailsClosedWhenMultipleCurrentServersExist()
    {
        var (app, domain) = await SeedAsync("dns-multiple-current-servers");
        await using (var seedDb = _harness.CreateDbContext())
        {
            var now = DateTimeOffset.UtcNow;
            seedDb.ServerInstances.Add(new ServerInstance
            {
                Id = "srv-dns-current-duplicate",
                OrganizationId = app.OrganizationId,
                AppId = app.Id,
                Provider = "hetzner",
                ProviderServerId = "dns-current-duplicate",
                IpAddress = "192.0.2.11",
                Region = "test",
                Status = "active",
                BootstrapStatus = "ready",
                CreatedAt = now,
                UpdatedAt = now
            });
            await seedDb.SaveChangesAsync();
        }

        await using var db = _harness.CreateDbContext();
        var dns = new DnsClient();
        var service = new DomainDnsReconciler(db, dns, TimeProvider.System,
            NullLogger<DomainDnsReconciler>.Instance, Preparations(db), Ownership(db));

        await service.ReconcileAsync(default);

        Assert.Empty(dns.Upserts);
        var unchanged = await db.Domains.SingleAsync(x => x.Id == domain.Id);
        Assert.Equal(DomainBindingService.DnsPending, unchanged.DnsStatus);
        Assert.Null(unchanged.TargetIp);
    }

    [Fact]
    public async Task PartialPublicToPrivateDeleteRollsBackToDurableReconciliationAndRetries()
    {
        var (org, app) = await _harness.SeedOrgAndAppAsync("dns-partial-cleanup");
        var now = DateTimeOffset.UtcNow;
        var hostnameOne = DomainBindingService.DefaultHostname(org.Slug, app.Slug, "web");
        var hostnameTwo = "second-" + DomainBindingService.DefaultHostname(org.Slug, app.Slug, "web");
        await using (var seedDb = _harness.CreateDbContext())
        {
            var deployment = new Deployment
            {
                Id = "dep-dns-partial-cleanup",
                OrganizationId = org.Id,
                AppId = app.Id,
                Status = DeploymentStatus.Succeeded,
                Database = DatabaseMode.None,
                CreatedAt = now,
                UpdatedAt = now,
                CompletedAt = now
            };
            deployment.Services.Add(new DeploymentService
            {
                Id = "svc-dns-partial-cleanup",
                DeploymentId = deployment.Id,
                Name = "web",
                Public = true,
                Port = 8080,
                Image = "fixture",
                Path = "/",
                HealthPath = "/health"
            });
            seedDb.Deployments.Add(deployment);
            seedDb.ServerInstances.Add(new ServerInstance
            {
                Id = "srv-dns-partial-cleanup",
                OrganizationId = org.Id,
                AppId = app.Id,
                Provider = "hetzner",
                ProviderServerId = "dns-partial-cleanup",
                IpAddress = "192.0.2.44",
                Region = "test",
                Status = "active",
                BootstrapStatus = "ready",
                CreatedAt = now,
                UpdatedAt = now
            });
            seedDb.Domains.AddRange(
                ManagedBinding("dom-dns-partial-one", hostnameOne, org.Id, app.Id, now),
                ManagedBinding("dom-dns-partial-two", hostnameTwo, org.Id, app.Id, now));
            await seedDb.SaveChangesAsync();
        }

        var dns = new DnsClient { FailDeleteAttempt = 2, VerifyPropagationRecord = true };
        dns.Records.Add(hostnameOne, "192.0.2.44");
        dns.Records.Add(hostnameTwo, "192.0.2.44");
        var managedDomains = Options.Create(new ManagedDomainOptions { ManageDnsRecords = true });
        var recoveryScopes = _harness.CreateScopeFactory();
        ManagedDomainDnsCleanupException failure;
        await using (var cleanupDb = _harness.CreateDbContext())
        {
            var cleanup = new ManagedDomainDnsCleanupService(cleanupDb, dns,
                Ownership(cleanupDb), managedDomains, recoveryScopes);
            var bindingService = new DomainBindingService(cleanupDb, new IdGenerator(),
                TimeProvider.System, managedDomains, cleanup);
            await using var transaction = await cleanupDb.Database.BeginTransactionAsync();
            var organization = await cleanupDb.Organizations.SingleAsync(x => x.Id == org.Id);
            var currentApp = await cleanupDb.Apps.SingleAsync(x => x.Id == app.Id);
            failure = await Assert.ThrowsAsync<ManagedDomainDnsCleanupException>(() =>
                bindingService.EnsureDefaultBindingsAsync(organization, currentApp,
                    [new DeploymentServiceRequest("web", "fixture", 8080, false, "/", "/health")],
                    CancellationToken.None));
            Assert.Equal(2, failure.RecoveryBindings.Count);
            Assert.Single(dns.Records);
            await transaction.RollbackAsync();

            await cleanup.MarkPendingForReconciliationAsync(failure.RecoveryBindings, default);
        }

        await using (var fresh = _harness.CreateDbContext())
        {
            var pending = await fresh.Domains.Where(x => x.AppId == app.Id).ToListAsync();
            Assert.Equal(2, pending.Count);
            Assert.All(pending, binding =>
            {
                Assert.Equal(DomainBindingService.DnsPending, binding.DnsStatus);
                Assert.Null(binding.TargetIp);
            });
        }

        dns.FailDeleteAttempt = null;
        await using (var reconcileDb = _harness.CreateDbContext())
        {
            var reconciler = new DomainDnsReconciler(reconcileDb, dns, TimeProvider.System,
                NullLogger<DomainDnsReconciler>.Instance, Preparations(reconcileDb), Ownership(reconcileDb),
                managedDomains);
            await reconciler.ReconcileAsync(default);
        }

        Assert.Equal("192.0.2.44", dns.Records[hostnameOne]);
        Assert.Equal("192.0.2.44", dns.Records[hostnameTwo]);
        await using (var fresh = _harness.CreateDbContext())
        {
            var recovered = await fresh.Domains.Where(x => x.AppId == app.Id).ToListAsync();
            Assert.All(recovered, binding =>
            {
                Assert.Equal(DomainBindingService.DnsVerified, binding.DnsStatus);
                Assert.Equal("192.0.2.44", binding.TargetIp);
            });
        }

        await using (var retryDb = _harness.CreateDbContext())
        {
            var organization = await retryDb.Organizations.SingleAsync(x => x.Id == org.Id);
            var currentApp = await retryDb.Apps.SingleAsync(x => x.Id == app.Id);
            var cleanup = new ManagedDomainDnsCleanupService(retryDb, dns,
                Ownership(retryDb), managedDomains, recoveryScopes);
            var bindingService = new DomainBindingService(retryDb, new IdGenerator(),
                TimeProvider.System, managedDomains, cleanup);
            var remaining = await bindingService.EnsureDefaultBindingsAsync(organization, currentApp,
                [new DeploymentServiceRequest("web", "fixture", 8080, false, "/", "/health")],
                CancellationToken.None);
            await retryDb.SaveChangesAsync();
            Assert.Empty(remaining);
        }

        Assert.Empty(dns.Records);
        await using var verify = _harness.CreateDbContext();
        var disabled = await verify.Domains.Where(x => x.AppId == app.Id).ToListAsync();
        Assert.Equal(2, disabled.Count);
        Assert.All(disabled, binding =>
        {
            Assert.Equal(DomainBindingService.StatusDisabled, binding.Status);
            Assert.Equal(DomainBindingService.DnsPending, binding.DnsStatus);
            Assert.Null(binding.TargetIp);
            Assert.Equal(org.Id, binding.OrganizationId);
            Assert.Equal(app.Id, binding.AppId);
        });
    }

    private static DeploymentPreparationService Preparations(Selfrun.Common.Data.SelfrunDbContext db)
    {
        var clock = TimeProvider.System;
        return new DeploymentPreparationService(db,
            new DeploymentLifecycleService(new IdGenerator(), clock), clock);
    }

    private static ManagedDomainDnsOwnershipService Ownership(Selfrun.Common.Data.SelfrunDbContext db) =>
        new(db);

    private async Task<(SelfrunApp App, Domain Domain)> SeedAsync(string name)
    {
        var (org, app) = await _harness.SeedOrgAndAppAsync(name);
        var now = DateTimeOffset.UtcNow;
        await using var db = _harness.CreateDbContext();
        var deployment = new Deployment
        {
            Id = "dep-" + name,
            OrganizationId = org.Id,
            AppId = app.Id,
            Status = DeploymentStatus.Succeeded,
            CreatedAt = now,
            UpdatedAt = now,
            CompletedAt = now
        };
        deployment.Services.Add(new DeploymentService
        {
            Id = "svc-" + name,
            Name = "web",
            Public = true,
            Port = 8080,
            Image = "fixture",
            Path = "/",
            HealthPath = "/health"
        });
        db.Deployments.Add(deployment);
        db.ServerInstances.Add(new ServerInstance
        {
            Id = "srv-" + name,
            OrganizationId = org.Id,
            AppId = app.Id,
            Provider = "hetzner",
            ProviderServerId = name,
            IpAddress = "192.0.2.10",
            Region = "test",
            Status = "ready",
            BootstrapStatus = "ready",
            CreatedAt = now,
            UpdatedAt = now
        });
        var domain = new Domain
        {
            Id = "dom-" + name,
            OrganizationId = org.Id,
            AppId = app.Id,
            ServiceName = "web",
            Hostname = name + ".app.muni.dev",
            Kind = DomainBindingService.KindSelfrunSubdomain,
            PathPrefix = "/",
            Status = DomainBindingService.StatusPendingApply,
            DnsStatus = DomainBindingService.DnsPending,
            ApplyStatus = DomainBindingService.ApplyPending,
            SslStatus = DomainBindingService.SslPending,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Domains.Add(domain);
        await db.SaveChangesAsync();
        return (app, domain);
    }

    private static Domain ManagedBinding(string id, string hostname, string organizationId, string appId, DateTimeOffset now) =>
        new()
        {
            Id = id,
            OrganizationId = organizationId,
            AppId = appId,
            ServiceName = "web",
            Hostname = hostname,
            Kind = DomainBindingService.KindSelfrunSubdomain,
            PathPrefix = "/",
            Status = DomainBindingService.StatusActive,
            DnsStatus = DomainBindingService.DnsVerified,
            TargetIp = "192.0.2.44",
            ApplyStatus = DomainBindingService.ApplyPending,
            SslStatus = DomainBindingService.SslPending,
            CreatedAt = now,
            UpdatedAt = now
        };

    private sealed class DnsClient : ICloudflareDnsClient
    {
        public List<(string Host, string Ip)> Upserts { get; } = [];
        public Dictionary<string, string> Records { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int PropagationChecks { get; private set; }
        public int DeleteAttempts { get; private set; }
        public int? FailDeleteAttempt { get; set; }
        public bool Fail { get; set; }
        public bool VerifyPropagationRecord { get; set; }
        public Task DeleteDnsRecordsAsync(string hostname, CancellationToken cancellationToken = default)
        {
            DeleteAttempts++;
            if (DeleteAttempts == FailDeleteAttempt)
                throw new InvalidOperationException("Synthetic DNS failure.");
            Records.Remove(hostname);
            return Task.CompletedTask;
        }
        public Task UpsertDnsRecordAsync(string hostname, string ipAddress, CancellationToken cancellationToken = default)
        {
            if (Fail) { throw new InvalidOperationException("provider failure"); }
            Upserts.Add((hostname, ipAddress));
            Records[hostname] = ipAddress;
            return Task.CompletedTask;
        }
        public Task WaitForPropagationAsync(string hostname, string expectedIp, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            PropagationChecks++;
            if (VerifyPropagationRecord &&
                (!Records.TryGetValue(hostname, out var actualIp) || actualIp != expectedIp))
                throw new InvalidOperationException("Synthetic DNS propagation did not confirm the requested IP.");
            return Task.CompletedTask;
        }
    }
}
