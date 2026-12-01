using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using Selfrun.Worker.Pipeline;
using Selfrun.Worker.Pipeline.Steps;
using Selfrun.Common.Providers.Dns;

namespace Selfrun.Worker.Tests.Pipeline;

public sealed class DnsSetupStepTests : IClassFixture<WorkerSqliteTestHarness>
{
    private readonly WorkerSqliteTestHarness _harness;

    public DnsSetupStepTests(WorkerSqliteTestHarness harness)
    {
        _harness = harness;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpsertsDnsRecordForPublicServices(bool manageDnsRecords)
    {
        var (org, app) = await _harness.SeedOrgAndAppAsync("dns-" + manageDnsRecords);
        var now = DateTimeOffset.UtcNow;

        await using (var db = _harness.CreateDbContext())
        {
            var dep = new Deployment
            {
                Id = $"dep-dns-{manageDnsRecords}",
                OwnershipToken = $"owner-dns-{manageDnsRecords}",
                OrganizationId = org.Id,
                AppId = app.Id,
                Status = DeploymentStatus.Provisioning,
                Domain = "custom.example.com",
                Database = DatabaseMode.None,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Deployments.Add(dep);
            db.DeploymentServices.Add(new DeploymentService
            {
                Id = $"svc-web-{manageDnsRecords}",
                DeploymentId = dep.Id,
                Name = "web",
                Image = "test/web:latest",
                Path = "/",
                HealthPath = "/health",
                Public = true,
                Port = 8080
            });
            db.Domains.Add(new Domain
            {
                Id = $"domain-web-{manageDnsRecords}",
                OrganizationId = org.Id,
                AppId = app.Id,
                ServiceName = "web",
                Hostname = DomainBindingService.DefaultHostname(org.Slug, app.Slug, "web"),
                Kind = DomainBindingService.KindSelfrunSubdomain,
                PathPrefix = "/",
                Status = DomainBindingService.StatusPendingApply,
                DnsStatus = DomainBindingService.DnsPending,
                ApplyStatus = DomainBindingService.ApplyPending,
                SslStatus = DomainBindingService.SslPending,
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        var upserted = new List<(string Hostname, string Ip)>();
        var waited = new List<string>();

        var mockDns = new MockCloudflareDnsClient(
            upsert: (host, ip) =>
            {
                upserted.Add((host, ip));
                return Task.CompletedTask;
            },
            waitForProp: (host, ip, timeout) =>
            {
                waited.Add(host);
                return Task.CompletedTask;
            });

        var step = new DnsSetupStep(
            _harness.CreateScopeFactory(),
            mockDns,
            Options.Create(new DeploymentPipelineOptions()),
            TimeProvider.System,
            NullLogger<DnsSetupStep>.Instance,
            Options.Create(new ManagedDomainOptions { ManageDnsRecords = manageDnsRecords }));

        var context = new PipelineStepContext
        {
            DeploymentId = $"dep-dns-{manageDnsRecords}",
            OwnershipToken = $"owner-dns-{manageDnsRecords}",
            OrganizationId = org.Id,
            AppId = app.Id,
            OrganizationSlug = org.Slug,
            AppSlug = app.Slug,
            ServerIp = "192.0.2.100"
        };

        await step.ExecuteAsync(context, CancellationToken.None);

        if (manageDnsRecords)
        {
            Assert.NotEmpty(upserted);
            Assert.Equal("192.0.2.100", upserted[0].Ip);
        }
        else
        {
            Assert.Empty(upserted);
        }
        Assert.NotEmpty(waited);
        Assert.Contains(context.PrimaryHostname, waited);
    }

    [Fact]
    public async Task MissingBindingDoesNotSynthesizeOrPublishDefaultHostname()
    {
        var (org, app) = await _harness.SeedOrgAndAppAsync("dns-no-binding");
        var now = DateTimeOffset.UtcNow;
        await using (var db = _harness.CreateDbContext())
        {
            db.Deployments.Add(new Deployment
            {
                Id = "dep-no-domain-binding",
                OwnershipToken = "owner-no-domain-binding",
                OrganizationId = org.Id,
                AppId = app.Id,
                Status = DeploymentStatus.Provisioning,
                Database = DatabaseMode.None,
                CreatedAt = now,
                UpdatedAt = now
            });
            db.DeploymentServices.Add(new DeploymentService
            {
                Id = "svc-no-domain-binding",
                DeploymentId = "dep-no-domain-binding",
                Name = "web",
                Image = "test/web:latest",
                Path = "/",
                HealthPath = "/health",
                Public = true,
                Port = 8080
            });
            await db.SaveChangesAsync();
        }

        var dnsCalls = 0;
        var step = new DnsSetupStep(_harness.CreateScopeFactory(),
            new MockCloudflareDnsClient(
                upsert: (_, _) => { dnsCalls++; return Task.CompletedTask; },
                waitForProp: (_, _, _) => { dnsCalls++; return Task.CompletedTask; }),
            Options.Create(new DeploymentPipelineOptions()), TimeProvider.System,
            NullLogger<DnsSetupStep>.Instance);
        var context = new PipelineStepContext
        {
            DeploymentId = "dep-no-domain-binding",
            OwnershipToken = "owner-no-domain-binding",
            OrganizationId = org.Id,
            AppId = app.Id,
            OrganizationSlug = org.Slug,
            AppSlug = app.Slug,
            ServerIp = "192.0.2.100"
        };

        var missingBinding = await Assert.ThrowsAsync<PipelineStepException>(
            () => step.ResolveAndAssignHostnamesAsync(context, default));
        Assert.Equal("provider_provision_failed", missingBinding.FailureCode);

        context.DnsHostnamesResolved = true;
        context.Hostnames = [DomainBindingService.DefaultHostname(org.Slug, app.Slug, "web")];
        await step.ExecuteAsync(context, default);

        Assert.Equal(0, dnsCalls);
    }

    [Fact]
    public async Task DoesNotPublishWhenBindingIsReassignedAfterHostnameResolution()
    {
        var (org, app) = await _harness.SeedOrgAndAppAsync("dns-step-reassigned");
        var (newOrganization, newApp) = await _harness.SeedOrgAndAppAsync("dns-step-new-owner");
        var now = DateTimeOffset.UtcNow;
        var hostname = DomainBindingService.DefaultHostname(org.Slug, app.Slug, "web");
        await using (var db = _harness.CreateDbContext())
        {
            db.Deployments.Add(new Deployment
            {
                Id = "dep-dns-step-reassigned",
                OwnershipToken = "owner-dns-step-reassigned",
                OrganizationId = org.Id,
                AppId = app.Id,
                Status = DeploymentStatus.Provisioning,
                Database = DatabaseMode.None,
                CreatedAt = now,
                UpdatedAt = now
            });
            db.DeploymentServices.Add(new DeploymentService
            {
                Id = "svc-dns-step-reassigned",
                DeploymentId = "dep-dns-step-reassigned",
                Name = "web",
                Image = "test/web:latest",
                Path = "/",
                HealthPath = "/health",
                Public = true,
                Port = 8080
            });
            db.Domains.Add(new Domain
            {
                Id = "domain-dns-step-reassigned",
                OrganizationId = org.Id,
                AppId = app.Id,
                ServiceName = "web",
                Hostname = hostname,
                Kind = DomainBindingService.KindSelfrunSubdomain,
                PathPrefix = "/",
                Status = DomainBindingService.StatusPendingApply,
                DnsStatus = DomainBindingService.DnsPending,
                ApplyStatus = DomainBindingService.ApplyPending,
                SslStatus = DomainBindingService.SslPending,
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        var upserts = new List<string>();
        var step = new DnsSetupStep(_harness.CreateScopeFactory(),
            new MockCloudflareDnsClient(upsert: (host, _) =>
            {
                upserts.Add(host);
                return Task.CompletedTask;
            }),
            Options.Create(new DeploymentPipelineOptions()), TimeProvider.System,
            NullLogger<DnsSetupStep>.Instance);
        var context = new PipelineStepContext
        {
            DeploymentId = "dep-dns-step-reassigned",
            OwnershipToken = "owner-dns-step-reassigned",
            OrganizationId = org.Id,
            AppId = app.Id,
            OrganizationSlug = org.Slug,
            AppSlug = app.Slug,
            ServerIp = "192.0.2.100"
        };

        await step.ResolveAndAssignHostnamesAsync(context, default);
        Assert.Contains(hostname, context.Hostnames);

        await using (var reassignmentDb = _harness.CreateDbContext())
        {
            var current = await reassignmentDb.Domains.SingleAsync(x => x.Id == "domain-dns-step-reassigned");
            current.AppId = newApp.Id;
            current.OrganizationId = newOrganization.Id;
            await reassignmentDb.SaveChangesAsync();
        }

        await step.ExecuteAsync(context, default);

        Assert.Empty(upserts);
    }

    [Fact]
    public async Task SkipsDnsWhenNoPublicServices()
    {
        var (org, app) = await _harness.SeedOrgAndAppAsync("nopub");
        var now = DateTimeOffset.UtcNow;

        await using (var db = _harness.CreateDbContext())
        {
            var dep = new Deployment
            {
                Id = "dep-nopub-1",
                OwnershipToken = "owner-nopub-1",
                OrganizationId = org.Id,
                AppId = app.Id,
                Status = DeploymentStatus.Provisioning,
                Database = DatabaseMode.None,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Deployments.Add(dep);
            db.DeploymentServices.Add(new DeploymentService
            {
                Id = "svc-internal",
                DeploymentId = dep.Id,
                Name = "worker",
                Image = "test/worker:latest",
                Path = "/",
                HealthPath = "/health",
                Public = false,
                Port = 8080
            });
            await db.SaveChangesAsync();
        }

        var called = false;
        var mockDns = new MockCloudflareDnsClient(
            upsert: (host, ip) =>
            {
                called = true;
                return Task.CompletedTask;
            });

        var step = new DnsSetupStep(
            _harness.CreateScopeFactory(),
            mockDns,
            Options.Create(new DeploymentPipelineOptions()),
            TimeProvider.System,
            NullLogger<DnsSetupStep>.Instance);

        var context = new PipelineStepContext
        {
            DeploymentId = "dep-nopub-1",
            OwnershipToken = "owner-nopub-1",
            OrganizationId = org.Id,
            AppId = app.Id,
            ServerIp = "192.0.2.100"
        };

        await step.ExecuteAsync(context, CancellationToken.None);

        Assert.False(called, "DNS should not be called when no services are public");
    }

    [Fact]
    public async Task DisabledBindingIsNotReplacedWithGeneratedDefaultHostname()
    {
        var (org, app) = await _harness.SeedOrgAndAppAsync("disabled-domain");
        var now = DateTimeOffset.UtcNow;
        await using (var db = _harness.CreateDbContext())
        {
            var deployment = new Deployment
            {
                Id = "dep-disabled-domain",
                OwnershipToken = "owner-disabled-domain",
                OrganizationId = org.Id,
                AppId = app.Id,
                Status = DeploymentStatus.Provisioning,
                Database = DatabaseMode.None,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Deployments.Add(deployment);
            db.DeploymentServices.Add(new DeploymentService
            {
                Id = "svc-disabled-domain",
                DeploymentId = deployment.Id,
                Name = "web",
                Image = "test/web:latest",
                Path = "/",
                HealthPath = "/health",
                Public = true,
                Port = 8080
            });
            db.Domains.Add(new Domain
            {
                Id = "dom-disabled",
                OrganizationId = org.Id,
                AppId = app.Id,
                ServiceName = "web",
                Hostname = "disabled.app.muni.dev",
                Kind = DomainBindingService.KindSelfrunSubdomain,
                PathPrefix = "/",
                DnsStatus = DomainBindingService.DnsVerified,
                ApplyStatus = DomainBindingService.ApplyApplied,
                SslStatus = DomainBindingService.SslReady,
                Status = DomainBindingService.StatusDisabled,
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        var dnsCalls = 0;
        var step = new DnsSetupStep(_harness.CreateScopeFactory(),
            new MockCloudflareDnsClient(
                upsert: (_, _) => { dnsCalls++; return Task.CompletedTask; },
                waitForProp: (_, _, _) => { dnsCalls++; return Task.CompletedTask; }),
            Options.Create(new DeploymentPipelineOptions()), TimeProvider.System,
            NullLogger<DnsSetupStep>.Instance);
        var context = new PipelineStepContext
        {
            DeploymentId = "dep-disabled-domain",
            OwnershipToken = "owner-disabled-domain",
            OrganizationId = org.Id,
            AppId = app.Id,
            OrganizationSlug = org.Slug,
            AppSlug = app.Slug,
            ServerIp = "192.0.2.100",
            DnsHostnamesResolved = true,
            Hostnames = ["disabled.app.muni.dev"]
        };

        await step.ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(0, dnsCalls);
        Assert.Empty(context.ServiceHostnames);
        Assert.Equal(["disabled.app.muni.dev"], context.Hostnames);
    }

    [Fact]
    public async Task PreservesEveryEnabledServiceBinding()
    {
        var (org, app) = await _harness.SeedOrgAndAppAsync("multiple-domains");
        var now = DateTimeOffset.UtcNow;
        await using (var db = _harness.CreateDbContext())
        {
            db.Deployments.Add(new Deployment
            {
                Id = "dep-multiple-domains",
                OwnershipToken = "owner-multiple-domains",
                OrganizationId = org.Id,
                AppId = app.Id,
                Status = DeploymentStatus.Provisioning,
                Database = DatabaseMode.None,
                CreatedAt = now,
                UpdatedAt = now
            });
            foreach (var name in new[] { "portal", "worker" })
            {
                db.DeploymentServices.Add(new DeploymentService
                {
                    Id = "svc-multiple-" + name,
                    DeploymentId = "dep-multiple-domains",
                    Name = name,
                    Image = "test/web:latest",
                    Path = "/",
                    HealthPath = "/health",
                    Public = name == "portal",
                    Port = 8080
                });
            }
            foreach (var host in new[] { "nexus.app.muni.dev", "legacy.app.muni.dev", "disabled-multiple.app.muni.dev", "private-multiple.app.muni.dev", "custom.example.com", "unverified.example.com", "moved.example.com" })
            {
                db.Domains.Add(new Domain
                {
                    Id = host,
                    OrganizationId = org.Id,
                    AppId = app.Id,
                    ServiceName = host.StartsWith("private") ? "worker" : "portal",
                    Hostname = host,
                    Kind = host.EndsWith(".app.muni.dev") ? DomainBindingService.KindSelfrunSubdomain : DomainBindingService.KindCustomDomain,
                    TargetIp = host.StartsWith("moved") ? "192.0.2.101" : "192.0.2.100",
                    PathPrefix = "/",
                    DnsStatus = host.StartsWith("unverified") ? DomainBindingService.DnsPending : DomainBindingService.DnsVerified,
                    ApplyStatus = DomainBindingService.ApplyPending,
                    SslStatus = DomainBindingService.SslPending,
                    Status = host.StartsWith("disabled") ? DomainBindingService.StatusDisabled : DomainBindingService.StatusPendingApply,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            await db.SaveChangesAsync();
        }
        var upserted = new List<string>();
        var waited = new List<string>();
        var step = new DnsSetupStep(_harness.CreateScopeFactory(),
            new MockCloudflareDnsClient(
                upsert: (host, _) => { upserted.Add(host); return Task.CompletedTask; },
                waitForProp: (host, _, _) => { waited.Add(host); return Task.CompletedTask; }),
            Options.Create(new DeploymentPipelineOptions { MaxParallelNetworkOperations = 1 }), TimeProvider.System);
        var context = new PipelineStepContext
        {
            DeploymentId = "dep-multiple-domains",
            OwnershipToken = "owner-multiple-domains",
            OrganizationId = org.Id,
            AppId = app.Id,
            ServerIp = "192.0.2.100"
        };
        await step.ExecuteAsync(context, CancellationToken.None);
        var expected = new[] { "custom.example.com", "legacy.app.muni.dev", "nexus.app.muni.dev" };
        var managed = expected.Where(x => x.EndsWith(".app.muni.dev")).ToArray();
        Assert.Equal(expected, context.ServiceHostnames["portal"]);
        Assert.Equal(expected, context.Hostnames);
        Assert.Equal(managed, upserted);
        Assert.Equal(managed, waited);
        Assert.DoesNotContain("custom.example.com", waited);
        Assert.False(context.ServiceHostnames.ContainsKey("worker"));
    }

    [Fact]
    public async Task ThrowsWhenServerIpMissing()
    {
        var step = new DnsSetupStep(
            _harness.CreateScopeFactory(),
            new MockCloudflareDnsClient(),
            Options.Create(new DeploymentPipelineOptions()),
            TimeProvider.System,
            NullLogger<DnsSetupStep>.Instance);

        var context = new PipelineStepContext
        {
            DeploymentId = "dep-noip-1",
            OrganizationId = "org-1",
            AppId = "app-1",
            ServerIp = ""
        };

        var ex = await Assert.ThrowsAsync<PipelineStepException>(() => step.ExecuteAsync(context, CancellationToken.None));
        Assert.Equal("provider_provision_failed", ex.FailureCode);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("2001:db8::42", false)]
    [InlineData(null, true)]
    [InlineData("2001:db8::42", true)]
    public async Task ManualDnsTimeout_NamesAllRequiredRecordsAndAllowsRetry(string? ipv6, bool sleepEnabled)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var hostname = $"web.{suffix}.apps.example.test";
        var organizationId = "org-manual-" + suffix;
        var appId = "app-manual-" + suffix;
        var deploymentId = "dep-manual-" + suffix;
        var ownershipToken = "owner-manual-" + suffix;
        var hostnames = new[] { hostname, "second." + hostname };
        await SeedDeploymentAsync(deploymentId, ownershipToken, organizationId, appId, hostnames);
        await SeedSleepSettingsAsync(appId, sleepEnabled);
        var pending = true;
        var upserts = 0;
        var step = new DnsSetupStep(_harness.CreateScopeFactory(),
            new MockCloudflareDnsClient(
                upsert: (_, _) => { upserts++; return Task.CompletedTask; },
                waitForProp: (host, ip, _) =>
                {
                    Assert.EndsWith(".apps.example.test", host);
                    Assert.Equal("192.0.2.42", ip);
                    return pending ? Task.FromException(new TimeoutException("not propagated")) : Task.CompletedTask;
                }),
            Options.Create(new DeploymentPipelineOptions()), TimeProvider.System,
            managedDomains: Options.Create(new ManagedDomainOptions { Suffix = "apps.example.test", ManageDnsRecords = false }));
        var context = new PipelineStepContext
        {
            DeploymentId = deploymentId, OwnershipToken = ownershipToken,
            OrganizationId = organizationId, AppId = appId,
            ServerIp = "192.0.2.42", ServerIpv6 = ipv6, DnsHostnamesResolved = true,
            Hostnames = [hostname, "second." + hostname, "custom.example.test"]
        };

        var failure = await Assert.ThrowsAsync<PipelineStepException>(() => step.ExecuteAsync(context, default));

        Assert.Equal("dns_pending", failure.FailureCode);
        foreach (var host in context.Hostnames.Where(host => host.EndsWith(".apps.example.test")))
        {
            Assert.Contains($"A {host} -> 192.0.2.42", failure.Message);
            Assert.Contains(sleepEnabled || ipv6 is null
                ? $"remove any AAAA record for {host}"
                : $"AAAA {host} -> {ipv6}", failure.Message);
        }
        if (sleepEnabled)
        {
            Assert.Contains("IPv4-only", failure.Message);
            Assert.DoesNotContain("if using IPv6", failure.Message);
            if (ipv6 is not null)
                Assert.DoesNotContain(ipv6, failure.Message);
        }
        Assert.Contains("Use the application server IP, not the control-plane IP", failure.Message);
        Assert.Contains("retry the deployment on the existing server", failure.Message);
        Assert.DoesNotContain("custom.example.test", failure.Message);
        Assert.Equal(0, upserts);

        pending = false;
        await step.ExecuteAsync(context, default);
        Assert.Equal(0, upserts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManualDnsSuccess_UsesPersistedSleepPolicyForIpv6Guidance(bool sleepEnabled)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var hostname = $"web.{suffix}.apps.example.test";
        var organizationId = "org-manual-" + suffix;
        var appId = "app-manual-" + suffix;
        var deploymentId = "dep-manual-" + suffix;
        var ownershipToken = "owner-manual-" + suffix;
        await SeedDeploymentAsync(deploymentId, ownershipToken, organizationId, appId, [hostname]);
        await SeedSleepSettingsAsync(appId, sleepEnabled);
        var step = new DnsSetupStep(_harness.CreateScopeFactory(),
            new MockCloudflareDnsClient(
                upsert: (_, _) => throw new InvalidOperationException("Manual DNS must not be changed")),
            Options.Create(new DeploymentPipelineOptions()), TimeProvider.System,
            managedDomains: Options.Create(new ManagedDomainOptions { Suffix = "apps.example.test", ManageDnsRecords = false }));
        var context = new PipelineStepContext
        {
            DeploymentId = deploymentId, OwnershipToken = ownershipToken,
            OrganizationId = organizationId, AppId = appId,
            ServerIp = "192.0.2.42", ServerIpv6 = "2001:db8::/64",
            DnsHostnamesResolved = true, Hostnames = [hostname]
        };

        await step.ExecuteAsync(context, default);

        await using var db = _harness.CreateDbContext();
        var message = await db.DeploymentEvents
            .Where(x => x.DeploymentId == deploymentId && x.Message.StartsWith("Manual DNS:"))
            .Select(x => x.Message).SingleAsync();
        Assert.Contains($"A {hostname} -> 192.0.2.42", message);
        Assert.Contains("Use the application server IP, not the control-plane IP", message);
        if (sleepEnabled)
        {
            Assert.Contains($"remove any AAAA record for {hostname}", message);
            Assert.Contains("IPv4-only", message);
            Assert.DoesNotContain("if using IPv6", message);
            Assert.DoesNotContain(context.ServerIpv6, message);
        }
        else
        {
            Assert.Contains($"if using IPv6, AAAA {hostname} -> {context.ServerIpv6}", message);
        }
        var binding = await db.Domains.SingleAsync(x => x.AppId == appId);
        Assert.Equal(DomainBindingService.DnsVerified, binding.DnsStatus);
        Assert.Equal(context.ServerIp, binding.TargetIp);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CustomHostOutsideManagedSuffix_DoesNotRequireRawServerIpPropagation(bool manageDnsRecords)
    {
        var step = new DnsSetupStep(_harness.CreateScopeFactory(),
            new MockCloudflareDnsClient(
                upsert: (_, _) => throw new InvalidOperationException("Custom DNS must not be changed"),
                waitForProp: (_, _, _) => throw new TimeoutException("Synthetic CDN hostname does not resolve to the origin IP")),
            Options.Create(new DeploymentPipelineOptions()), TimeProvider.System,
            managedDomains: Options.Create(new ManagedDomainOptions { Suffix = "apps.example.test", ManageDnsRecords = manageDnsRecords }));
        var context = new PipelineStepContext
        {
            DeploymentId = "dep-custom-proxy", OrganizationId = "org-custom", AppId = "app-custom",
            ServerIp = "192.0.2.42", DnsHostnamesResolved = true, Hostnames = ["custom.example.test"]
        };

        await step.ExecuteAsync(context, default);

        Assert.Equal("custom.example.test", context.PrimaryHostname);
    }

    [Fact]
    public async Task ManagedDnsTimeout_RetainsProvisioningFailureCode()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var organizationId = "org-managed-" + suffix;
        var appId = "app-managed-" + suffix;
        var deploymentId = "dep-managed-" + suffix;
        var ownershipToken = "owner-managed-" + suffix;
        await SeedDeploymentAsync(deploymentId, ownershipToken, organizationId, appId, ["web.app.muni.dev"]);
        var upserted = false;
        var step = new DnsSetupStep(_harness.CreateScopeFactory(),
            new MockCloudflareDnsClient(
                upsert: (_, _) => { upserted = true; return Task.CompletedTask; },
                waitForProp: (_, _, _) => Task.FromException(new TimeoutException("not propagated"))),
            Options.Create(new DeploymentPipelineOptions()), TimeProvider.System);
        var context = new PipelineStepContext
        {
            DeploymentId = deploymentId, OwnershipToken = ownershipToken,
            OrganizationId = organizationId, AppId = appId,
            ServerIp = "192.0.2.43", DnsHostnamesResolved = true, Hostnames = ["web.app.muni.dev"]
        };

        var failure = await Assert.ThrowsAsync<PipelineStepException>(() => step.ExecuteAsync(context, default));

        Assert.Equal("provider_provision_failed", failure.FailureCode);
        Assert.True(upserted);
    }

    private async Task SeedSleepSettingsAsync(string appId, bool enabled)
    {
        await using var db = _harness.CreateDbContext();
        db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
        {
            EnvironmentId = appId,
            SleepAfterMinutes = enabled ? 30 : null,
            AddressMode = EnvironmentAddressModes.Retained,
            StateChangedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private async Task SeedDeploymentAsync(
        string deploymentId,
        string ownershipToken,
        string organizationId,
        string appId,
        IReadOnlyList<string> hostnames)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = _harness.CreateDbContext();
        var organization = new Organization
        {
            Id = organizationId,
            Name = organizationId,
            Slug = organizationId,
            CreatedAt = now,
            UpdatedAt = now
        };
        var app = new SelfrunApp
        {
            Id = appId,
            OrganizationId = organizationId,
            Name = appId,
            Slug = appId,
            CreatedAt = now,
            UpdatedAt = now
        };
        var deployment = new Deployment
        {
            Id = deploymentId,
            OrganizationId = organizationId,
            AppId = appId,
            OwnershipToken = ownershipToken,
            Status = DeploymentStatus.Provisioning,
            CreatedAt = now,
            UpdatedAt = now
        };
        deployment.Services.Add(new DeploymentService
        {
            Id = "svc-" + deploymentId,
            DeploymentId = deploymentId,
            Name = "web",
            Image = "test/web:latest",
            Port = 8080,
            Public = true,
            Path = "/",
            HealthPath = "/health"
        });
        db.Organizations.Add(organization);
        db.Apps.Add(app);
        db.Deployments.Add(deployment);
        foreach (var hostname in hostnames)
        {
            db.Domains.Add(new Domain
            {
                Id = "dom-" + Guid.NewGuid().ToString("N"),
                OrganizationId = organizationId,
                AppId = appId,
                ServiceName = "web",
                Hostname = hostname,
                Kind = DomainBindingService.KindSelfrunSubdomain,
                PathPrefix = "/",
                DnsStatus = DomainBindingService.DnsPending,
                ApplyStatus = DomainBindingService.ApplyPending,
                SslStatus = DomainBindingService.SslPending,
                Status = DomainBindingService.StatusPendingApply,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
        await db.SaveChangesAsync();
    }

    private sealed class MockCloudflareDnsClient(
        Func<string, string, Task>? upsert = null,
        Func<string, string, TimeSpan, Task>? waitForProp = null) : ICloudflareDnsClient
    {
        public Task DeleteDnsRecordsAsync(string hostname, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpsertDnsRecordAsync(string hostname, string ipAddress, CancellationToken cancellationToken = default) =>
            upsert is not null
                ? upsert(hostname, ipAddress)
                : Task.CompletedTask;

        public Task WaitForPropagationAsync(string hostname, string expectedIp, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            waitForProp is not null
                ? waitForProp(hostname, expectedIp, timeout)
                : Task.CompletedTask;
    }
}
