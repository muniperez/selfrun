using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Selfrun.Common.Contracts;
using Selfrun.Common.Models;
using Selfrun.Common.Providers.Common;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Services;
using Selfrun.Worker.Pipeline;
using Selfrun.Worker.Pipeline.Steps;

namespace Selfrun.Worker.Tests.Pipeline;

public sealed class ManagedDnsStoredCredentialTests(WorkerSqliteTestHarness harness) : IClassFixture<WorkerSqliteTestHarness>
{
    private const string ZoneId = "0123456789abcdef0123456789abcdef";
    private const string FirstPath = "env/test/orgs/org/integrations/managed-dns-cloudflare/credentials/first";
    private const string SecondPath = "env/test/orgs/org/integrations/managed-dns-cloudflare/credentials/second";
    private readonly CountingSecrets _secrets = new();

    [Fact]
    public async Task DnsSetupUsesStoredCredentialWithoutCloudflareConfiguration()
    {
        await StoreAsync(FirstPath, "synthetic-stored-token");
        var (org, app) = await harness.SeedOrgAndAppAsync("managed-dns-stored");
        var now = DateTimeOffset.UtcNow;
        await using (var db = harness.CreateDbContext())
        {
            db.Deployments.Add(new Deployment
            {
                Id = "dep-managed-dns-stored", OwnershipToken = "owner-managed-dns-stored", OrganizationId = org.Id,
                AppId = app.Id, Status = DeploymentStatus.Provisioning, Database = DatabaseMode.None,
                CreatedAt = now, UpdatedAt = now
            });
            db.DeploymentServices.Add(new DeploymentService
            {
                Id = "svc-managed-dns-stored", DeploymentId = "dep-managed-dns-stored", Name = "web",
                Image = "test/web:latest", Path = "/", HealthPath = "/health", Public = true, Port = 8080
            });
            db.Domains.Add(new Domain
            {
                Id = "domain-managed-dns-stored", OrganizationId = org.Id, AppId = app.Id, ServiceName = "web",
                Hostname = DomainBindingService.DefaultHostname(org.Slug, app.Slug, "web"),
                Kind = DomainBindingService.KindSelfrunSubdomain, PathPrefix = "/",
                Status = DomainBindingService.StatusPendingApply, DnsStatus = DomainBindingService.DnsPending,
                ApplyStatus = DomainBindingService.ApplyPending, SslStatus = DomainBindingService.SslPending,
                CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        var cloudflare = new CloudflareHandler();
        var client = CreateClient(cloudflare, CreateProvider(new CloudflareOptions()), new StaticResolver("192.0.2.44"));
        var step = new DnsSetupStep(harness.CreateScopeFactory(), client, Options.Create(new DeploymentPipelineOptions()),
            TimeProvider.System, NullLogger<DnsSetupStep>.Instance,
            Options.Create(new ManagedDomainOptions { ManageDnsRecords = true }));
        var context = new PipelineStepContext
        {
            DeploymentId = "dep-managed-dns-stored", OwnershipToken = "owner-managed-dns-stored",
            OrganizationId = org.Id, AppId = app.Id, OrganizationSlug = org.Slug, AppSlug = app.Slug,
            ServerIp = "192.0.2.44"
        };

        await step.ExecuteAsync(context, CancellationToken.None);

        Assert.Contains(cloudflare.Requests, x => x.Method == HttpMethod.Post);
        Assert.All(cloudflare.Requests, x =>
        {
            Assert.Equal("Bearer synthetic-stored-token", x.Authorization);
            Assert.Contains($"zones/{ZoneId}/dns_records", x.Uri);
        });
    }

    [Fact]
    public async Task ProviderCachesPerReferenceForAtMostSixtySecondsAndFollowsRotation()
    {
        await StoreAsync(FirstPath, "synthetic-first-token");
        var clock = new ManualClock();
        var provider = CreateProvider(new CloudflareOptions(), clock);

        Assert.Equal("synthetic-first-token", (await provider.ResolveAsync(default))!.Token);
        Assert.Equal("synthetic-first-token", (await provider.ResolveAsync(default))!.Token);
        Assert.Equal(1, _secrets.Reads);
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal("synthetic-first-token", (await provider.ResolveAsync(default))!.Token);
        Assert.Equal(2, _secrets.Reads);

        await StoreAsync(SecondPath, "synthetic-second-token");
        var rotated = await provider.ResolveAsync(default);
        Assert.Equal("synthetic-second-token", rotated!.Token);
        Assert.Equal(ManagedDnsSources.Stored, rotated.Source);
    }

    [Fact]
    public async Task LegacyConfigurationIsUsedOnlyWhenNothingIsStored()
    {
        await ClearAsync();
        var legacy = new CloudflareOptions { ApiToken = "synthetic-legacy-token", ZoneId = "legacyzone" };
        var provider = CreateProvider(legacy);
        Assert.Equal(ManagedDnsSources.LegacyConfiguration, await provider.GetSourceAsync(default));
        Assert.Equal("synthetic-legacy-token", (await provider.ResolveAsync(default))!.Token);
        Assert.Equal(ManagedDnsSources.None, await CreateProvider(new CloudflareOptions()).GetSourceAsync(default));
        Assert.Null(await CreateProvider(new CloudflareOptions()).ResolveAsync(default));

        await StoreAsync(FirstPath, "synthetic-stored-token");
        var resolved = await provider.ResolveAsync(default);
        Assert.Equal(ManagedDnsSources.Stored, resolved!.Source);
        Assert.Equal(("synthetic-stored-token", ZoneId), (resolved.Token, resolved.ZoneId));
    }

    [Fact]
    public async Task SecretStoreOutageIsNotReportedAsUnconfigured()
    {
        await StoreAsync(FirstPath, "synthetic-stored-token");
        _secrets.Available = false;
        var client = CreateClient(new CloudflareHandler(), CreateProvider(new CloudflareOptions()), new StaticResolver("192.0.2.1"));
        await Assert.ThrowsAsync<SecretStoreUnavailableException>(() => client.UpsertDnsRecordAsync("a.example.test", "192.0.2.1"));
    }

    [Fact]
    public async Task ProviderErrorsRedactTheResolvedToken()
    {
        await StoreAsync(FirstPath, "synthetic-stored-token-1234567890");
        var cloudflare = new CloudflareHandler { FailWith = "bad token synthetic-stored-token-1234567890" };
        var client = CreateClient(cloudflare, CreateProvider(new CloudflareOptions()), new StaticResolver("192.0.2.1"));
        var error = await Assert.ThrowsAsync<ProviderApiException>(() => client.UpsertDnsRecordAsync("a.example.test", "192.0.2.1"));
        Assert.DoesNotContain("synthetic-stored-token-1234567890", error.ToString());
    }

    private ManagedDnsCredentialProvider CreateProvider(CloudflareOptions options, TimeProvider? clock = null) =>
        new(harness.CreateScopeFactory(services => services.AddSingleton<ISecretStore>(_secrets)), Options.Create(options), clock);

    private static CloudflareDnsClient CreateClient(CloudflareHandler handler, IManagedDnsCredentialProvider provider, IDnsResolver resolver) =>
        new(new HttpClient(handler), Options.Create(new CloudflareOptions
        {
            BaseUrl = "https://cloudflare.example.test/client/v4/",
            PropagationPollInterval = TimeSpan.FromMilliseconds(5)
        }), provider, resolver);

    private async Task StoreAsync(string path, string token)
    {
        _secrets.Values[path] = token;
        await using var db = harness.CreateDbContext();
        var row = await db.ManagedDnsCredentials.SingleOrDefaultAsync();
        if (row is null)
        {
            row = new ManagedDnsCredential { ZoneId = ZoneId, CredentialGeneration = "g", CredentialPath = path };
            db.ManagedDnsCredentials.Add(row);
        }
        row.CredentialPath = path;
        row.CredentialVersion = "1";
        row.CredentialGeneration = path[(path.LastIndexOf('/') + 1)..];
        row.Revision++;
        await db.SaveChangesAsync();
    }

    private async Task ClearAsync()
    {
        await using var db = harness.CreateDbContext();
        db.ManagedDnsCredentials.RemoveRange(await db.ManagedDnsCredentials.ToListAsync());
        await db.SaveChangesAsync();
    }

    private sealed class CountingSecrets : ISecretStore
    {
        private int _reads;
        public ConcurrentDictionary<string, string> Values { get; } = new();
        public bool Available { get; set; } = true;
        public int Reads => _reads;

        public Task<StoredSecretReference> PutAsync(SecretStoreWriteRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<string> GetAsync(StoredSecretReference reference, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _reads);
            if (!Available || !Values.TryGetValue(reference.Path, out var value))
                throw new SecretStoreUnavailableException("Synthetic outage.");
            return Task.FromResult(value);
        }

        public Task DeleteAsync(StoredSecretReference reference, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.Parse("2026-12-12T00:00:00Z");
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class StaticResolver(string ip) : IDnsResolver
    {
        public Task<IReadOnlyList<string>> ResolveIpAddressesAsync(string hostname, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([ip]);
    }

    private sealed class CloudflareHandler : HttpMessageHandler
    {
        public ConcurrentQueue<(HttpMethod Method, string Uri, string? Authorization)> Requests { get; } = new();
        public string? FailWith { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue((request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString()));
            if (FailWith is not null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent(FailWith) });
            var body = request.Method == HttpMethod.Get
                ? """{"success":true,"result":[]}"""
                : """{"success":true,"result":{"id":"record"}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
