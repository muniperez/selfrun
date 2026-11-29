extern alias WorkerAssembly;

using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Services;
using WorkerAssembly::Selfrun.Worker.Pipeline;

namespace Selfrun.Tests;

public sealed partial class ApplicationEnvironmentMigrationPostgresTests
{
    [Fact]
    public async Task RedispatchWaitsForDnsPublisherAndPersistsPartialDeleteRecovery()
    {
        await WithPostgres(async options =>
        {
            var baseConnectionString = options.Extensions
                .OfType<RelationalOptionsExtension>()
                .Single().ConnectionString!;
            var apiConnectionString = baseConnectionString + ";Application Name=selfrun-dns-api";
            var publisherConnectionString = baseConnectionString + ";Application Name=selfrun-dns-publisher";
            var probeOptions = new DbContextOptionsBuilder<SelfrunDbContext>()
                .UseNpgsql(baseConnectionString + ";Application Name=selfrun-dns-probe")
                .Options;

            var now = DateTimeOffset.UtcNow;
            var tokens = new ApiKeyTokenService();
            var apiKey = tokens.Generate();
            string dispatchNumber;
            await using (var seed = new SelfrunDbContext(options))
            {
                await seed.Database.MigrateAsync();
                seed.Organizations.Add(new Organization
                {
                    Id = "dns-org", Name = "DNS concurrency", Slug = "dns-concurrency",
                    CreatedAt = now, UpdatedAt = now
                });
                seed.ApiKeys.Add(new ApiKey
                {
                    Id = "dns-key", OrganizationId = "dns-org", Name = "DNS test",
                    KeyPrefix = apiKey.Prefix, KeyHash = tokens.Hash(apiKey.Token),
                    ScopesJson = JsonSerializer.Serialize(new[] { ApiKeyScopes.DeploymentsCreate }),
                    CreatedAt = now, UpdatedAt = now
                });
                seed.Apps.Add(new SelfrunApp
                {
                    Id = "dns-app", OrganizationId = "dns-org", Name = "DNS app", Slug = "dns-app",
                    Database = DatabaseMode.None, CreatedAt = now, UpdatedAt = now
                });

                var previousDeployment = new Deployment
                {
                    Id = "dns-previous", OrganizationId = "dns-org", AppId = "dns-app",
                    Status = DeploymentStatus.Succeeded, Database = DatabaseMode.None,
                    CreatedAt = now.AddMinutes(-2), UpdatedAt = now.AddMinutes(-1), CompletedAt = now.AddMinutes(-1)
                };
                previousDeployment.Services.AddRange([
                    Service("dns-previous-web", previousDeployment.Id, "web", isPublic: true),
                    Service("dns-previous-api", previousDeployment.Id, "api", isPublic: true)
                ]);
                var redispatch = new Deployment
                {
                    Id = "dns-redispatch", OrganizationId = "dns-org", AppId = "dns-app",
                    Status = DeploymentStatus.Queued, Database = DatabaseMode.None,
                    CreatedAt = now, UpdatedAt = now
                };
                redispatch.Services.AddRange([
                    Service("dns-redispatch-web", redispatch.Id, "web", isPublic: false),
                    Service("dns-redispatch-api", redispatch.Id, "api", isPublic: false)
                ]);
                seed.Deployments.AddRange(previousDeployment, redispatch);

                seed.ServerInstances.Add(new ServerInstance
                {
                    Id = "dns-server", OrganizationId = "dns-org", AppId = "dns-app",
                    Provider = "hetzner", ProviderServerId = "synthetic-dns-server",
                    IpAddress = "192.0.2.44", Region = "synthetic", Status = "active",
                    BootstrapStatus = "ready", CreatedAt = now, UpdatedAt = now
                });
                seed.Domains.AddRange(
                    Binding("dns-binding-web", "web.app.muni.dev", "web", now),
                    Binding("dns-binding-api", "api.app.muni.dev", "api", now));
                await seed.SaveChangesAsync();
                dispatchNumber = await seed.Deployments
                    .Where(x => x.Id == redispatch.Id)
                    .Select(x => x.Number)
                    .SingleAsync();
            }

            var dns = new BlockingDnsClient { FailDeleteAttempt = 2 };
            dns.Records["web.app.muni.dev"] = "192.0.2.44";
            dns.Records["api.app.muni.dev"] = "192.0.2.44";
            var lockInterceptor = new DispatchLockInterceptor();
            await using var factory = new DnsDispatchApiFactory(apiConnectionString, dns, lockInterceptor);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Token);

            var publisherOptions = new DbContextOptionsBuilder<SelfrunDbContext>()
                .UseNpgsql(publisherConnectionString)
                .Options;
            await using var publisherDb = new SelfrunDbContext(publisherOptions);
            var publisher = new DomainDnsReconciler(
                publisherDb, dns, TimeProvider.System,
                NullLogger<DomainDnsReconciler>.Instance,
                Preparations(publisherDb), new ManagedDomainDnsOwnershipService(publisherDb),
                Options.Create(new ManagedDomainOptions { ManageDnsRecords = true }));
            var stalePublisherCandidate = await publisherDb.Domains
                .SingleAsync(x => x.Id == "dns-binding-web");
            var publishTask = publisher.ReconcileCandidateAsync(stalePublisherCandidate, CancellationToken.None);
            await dns.PublishEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var dispatchTask = client.PostAsync(
                $"/api/deployments/{dispatchNumber}/dispatch?organizationId=dns-org", null);
            try
            {
                await lockInterceptor.AppRowLockAttempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await WaitForBlockedApiConnectionAsync(probeOptions);
                Assert.False(dispatchTask.IsCompleted, "Redispatch must wait for the DNS publisher's app-row fence.");
                Assert.Equal(0, dns.DeleteAttempts);
            }
            finally
            {
                dns.ReleasePublish.TrySetResult();
            }

            await publishTask.WaitAsync(TimeSpan.FromSeconds(10));
            using (var failedDispatch = await dispatchTask.WaitAsync(TimeSpan.FromSeconds(10)))
                Assert.Equal(HttpStatusCode.ServiceUnavailable, failedDispatch.StatusCode);

            await using (var fresh = new SelfrunDbContext(options))
            {
                var afterPartialDelete = await fresh.Domains
                    .Where(x => x.AppId == "dns-app")
                    .OrderBy(x => x.Id)
                    .ToListAsync();
                Assert.Equal(2, afterPartialDelete.Count);
                Assert.All(afterPartialDelete, binding =>
                {
                    Assert.Equal(DomainBindingService.StatusActive, binding.Status);
                    Assert.Equal(DomainBindingService.DnsPending, binding.DnsStatus);
                    Assert.Equal("192.0.2.44", binding.TargetIp);
                });
            }
            Assert.Single(dns.Records);

            await using (var retryPublisherDb = new SelfrunDbContext(publisherOptions))
            {
                var retryPublisher = new DomainDnsReconciler(
                    retryPublisherDb, dns, TimeProvider.System,
                    NullLogger<DomainDnsReconciler>.Instance,
                    Preparations(retryPublisherDb), new ManagedDomainDnsOwnershipService(retryPublisherDb),
                    Options.Create(new ManagedDomainOptions { ManageDnsRecords = true }));
                await retryPublisher.ReconcileAsync(CancellationToken.None);
            }

            Assert.Equal(2, dns.Records.Count);
            await using (var fresh = new SelfrunDbContext(options))
            {
                var repaired = await fresh.Domains.Where(x => x.AppId == "dns-app").ToListAsync();
                Assert.All(repaired, binding =>
                {
                    Assert.Equal(DomainBindingService.DnsVerified, binding.DnsStatus);
                    Assert.Equal("192.0.2.44", binding.TargetIp);
                });
            }

            dns.FailDeleteAttempt = null;
            using (var retryDispatch = await client.PostAsync(
                $"/api/deployments/{dispatchNumber}/dispatch?organizationId=dns-org", null))
                Assert.Equal(HttpStatusCode.OK, retryDispatch.StatusCode);

            Assert.Empty(dns.Records);
            await using var verify = new SelfrunDbContext(options);
            var disabled = await verify.Domains.Where(x => x.AppId == "dns-app").ToListAsync();
            Assert.Equal(2, disabled.Count);
            Assert.All(disabled, binding =>
            {
                Assert.Equal(DomainBindingService.StatusDisabled, binding.Status);
                Assert.Equal(DomainBindingService.DnsPending, binding.DnsStatus);
                Assert.Null(binding.TargetIp);
            });
        });
    }

    private static DeploymentService Service(string id, string deploymentId, string name, bool isPublic) => new()
    {
        Id = id, DeploymentId = deploymentId, Name = name, Image = "example/test:latest",
        Port = 8080, Public = isPublic, Path = "/", HealthPath = "/health"
    };

    private static Domain Binding(string id, string hostname, string serviceName, DateTimeOffset now) => new()
    {
        Id = id, OrganizationId = "dns-org", AppId = "dns-app", ServiceName = serviceName,
        Hostname = hostname, Kind = DomainBindingService.KindSelfrunSubdomain, PathPrefix = "/",
        DnsStatus = DomainBindingService.DnsVerified, ApplyStatus = DomainBindingService.ApplyPending,
        SslStatus = DomainBindingService.SslPending, Status = DomainBindingService.StatusActive,
        TargetIp = "192.0.2.44", CreatedAt = now, UpdatedAt = now
    };

    private static DeploymentPreparationService Preparations(SelfrunDbContext db) =>
        new(db, new DeploymentLifecycleService(new IdGenerator(), TimeProvider.System), TimeProvider.System);

    private static async Task WaitForBlockedApiConnectionAsync(DbContextOptions<SelfrunDbContext> options)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(10))
        {
            await using var db = new SelfrunDbContext(options);
            await db.Database.OpenConnectionAsync();
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = """
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_stat_activity
                    WHERE application_name = 'selfrun-dns-api'
                      AND wait_event_type = 'Lock'
                      AND cardinality(pg_blocking_pids(pid)) > 0
                )
                """;
            if (await command.ExecuteScalarAsync() is true)
                return;
            await Task.Delay(50);
        }

        throw new TimeoutException("Redispatch never appeared blocked on the publisher's PostgreSQL row lock.");
    }

    private sealed class DispatchLockInterceptor : DbCommandInterceptor
    {
        public TaskCompletionSource AppRowLockAttempted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM apps", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase))
                AppRowLockAttempted.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class DnsDispatchApiFactory(
        string connectionString,
        ICloudflareDnsClient dns,
        DispatchLockInterceptor interceptor) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Database:Provider"] = "Postgres",
                    ["Database:RunMigrationsOnStartup"] = "false",
                    ["ConnectionStrings:Selfrun"] = connectionString,
                    ["Secrets:EncryptionKey"] = "synthetic-dns-concurrency-test-key",
                    ["Providers:AllowLegacyConfiguration"] = "true",
                    ["ManagedDomains:Suffix"] = "app.muni.dev",
                    ["ManagedDomains:ManageDnsRecords"] = "true",
                    ["Firebase:ProjectId"] = "selfrun-test"
                }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<SelfrunDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<SelfrunDbContext>>();
                services.AddDbContext<SelfrunDbContext>(dbOptions =>
                    dbOptions.UseNpgsql(connectionString).AddInterceptors(interceptor));
                services.RemoveAll<ICloudflareDnsClient>();
                services.AddSingleton(dns);
            });
        }
    }

    private sealed class BlockingDnsClient : ICloudflareDnsClient
    {
        private int _upsertAttempts;
        private int _deleteAttempts;

        public TaskCompletionSource PublishEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleasePublish { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Dictionary<string, string> Records { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int DeleteAttempts => Volatile.Read(ref _deleteAttempts);
        public int? FailDeleteAttempt { get; set; }

        public async Task UpsertDnsRecordAsync(string hostname, string ipAddress, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _upsertAttempts) == 1)
            {
                PublishEntered.TrySetResult();
                await ReleasePublish.Task.WaitAsync(cancellationToken);
            }
            Records[hostname] = ipAddress;
        }

        public Task DeleteDnsRecordsAsync(string hostname, CancellationToken cancellationToken = default)
        {
            var attempt = Interlocked.Increment(ref _deleteAttempts);
            if (attempt == FailDeleteAttempt)
                throw new InvalidOperationException("Synthetic DNS delete failure.");
            Records.Remove(hostname);
            return Task.CompletedTask;
        }

        public Task WaitForPropagationAsync(string hostname, string expectedIp, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (!Records.TryGetValue(hostname, out var actualIp) || actualIp != expectedIp)
                throw new InvalidOperationException("Synthetic DNS propagation did not confirm the requested IP.");
            return Task.CompletedTask;
        }
    }
}
