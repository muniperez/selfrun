using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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

    private sealed class DnsClient : ICloudflareDnsClient
    {
        public List<(string Host, string Ip)> Upserts { get; } = [];
        public int PropagationChecks { get; private set; }
        public bool Fail { get; set; }
        public Task DeleteDnsRecordsAsync(string hostname, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpsertDnsRecordAsync(string hostname, string ipAddress, CancellationToken cancellationToken = default)
        {
            if (Fail) { throw new InvalidOperationException("provider failure"); }
            Upserts.Add((hostname, ipAddress));
            return Task.CompletedTask;
        }
        public Task WaitForPropagationAsync(string hostname, string expectedIp, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            PropagationChecks++;
            return Task.CompletedTask;
        }
    }
}
