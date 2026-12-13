using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Auth;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers.Cloudflare;
using Selfrun.Common.Registry;
using Selfrun.Common.Services;

namespace Selfrun.Tests;

public sealed class ImageRelayResolverTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private SelfrunDbContext _db = default!;
    private readonly SelfrunApp _app = new() { Id = "app_relay_resolver", OrganizationId = "org_relay_resolver", Slug = "resolver", Name = "Resolver" };

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = new SelfrunDbContext(new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        _db.Organizations.Add(new Organization { Id = _app.OrganizationId, Slug = "resolver", Name = "Resolver" });
        _db.Apps.Add(_app);
        await _db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public void DerivesR2CredentialsFromTheTokenIdAndTokenHash()
    {
        var derived = CloudflareR2Credentials.Derive("f0e1d2c3", "synthetic-token-value");
        Assert.Equal("f0e1d2c3", derived.AccessKeyId);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-token-value"))), derived.SecretAccessKey);
        Assert.Equal(64, derived.SecretAccessKey.Length);
        Assert.DoesNotContain("synthetic-token-value", derived.ToString());
        Assert.Equal("https://0123456789abcdef0123456789abcdef.r2.cloudflarestorage.com",
            CloudflareR2Credentials.Endpoint("0123456789abcdef0123456789abcdef"));

        var bucket = CloudflareR2Credentials.DefaultBucketName("installation-a");
        Assert.True(CloudflareR2Credentials.IsBucketName(bucket));
        Assert.Equal(bucket, CloudflareR2Credentials.DefaultBucketName("installation-a"));
        Assert.NotEqual(bucket, CloudflareR2Credentials.DefaultBucketName("installation-b"));
        Assert.False(CloudflareR2Credentials.IsBucketName("Bad_Bucket"));
        Assert.Equal(TimeSpan.FromDays(1), CloudflareR2RelayClient.LifecycleAge(TimeSpan.FromHours(2)));
        Assert.Equal(TimeSpan.FromDays(2), CloudflareR2RelayClient.LifecycleAge(TimeSpan.FromHours(25)));
    }

    [Fact]
    public async Task DiscoveryAdvertisesRelayOnlyWhileEffectiveAndSwitchesWithoutRestart()
    {
        var provider = new SwitchableProvider();
        var factory = new CountingFactory();
        var service = Publications(new ImageRelayResolver(provider, factory));

        Assert.Equal([ImagePublicationTransports.Direct], (await service.TargetResponseAsync(_app, default)).Transports);

        provider.Current = Resolution("bucket-a", "rev-1");
        Assert.Equal([ImagePublicationTransports.Direct, ImagePublicationTransports.Relay],
            (await service.TargetResponseAsync(_app, default)).Transports);
        await service.TargetResponseAsync(_app, default);
        Assert.Equal(1, factory.Count);

        provider.Current = Resolution("bucket-a", "rev-2");
        await service.TargetResponseAsync(_app, default);
        Assert.Equal(2, factory.Count);

        provider.Current = null;
        Assert.Equal([ImagePublicationTransports.Direct], (await service.TargetResponseAsync(_app, default)).Transports);
        var refused = await Assert.ThrowsAsync<RegistryImageValidationException>(() =>
            service.CreateAsync(_app, new CreateImagePublicationRequest("api", new string('b', 64),
                new ImageBuildTarget(new string('a', 64), "linux/amd64"), Guid.NewGuid().ToString("D"),
                ImagePublicationTransports.Relay), new ActorIdentity("api_key", null, "test-key", _app.OrganizationId, new HashSet<string>()), default));
        Assert.Equal(ImagePublicationErrors.Unavailable, refused.Code);
    }

    [Fact]
    public async Task DiscoveryFallsBackToDirectWhileTheCredentialCannotBeRead()
    {
        var provider = new SwitchableProvider { Current = Resolution("bucket-a", "rev-1", fail: true) };
        var factory = new CountingFactory();
        var resolver = new ImageRelayResolver(provider, factory);
        var service = Publications(resolver);

        Assert.Equal([ImagePublicationTransports.Direct], (await service.TargetResponseAsync(_app, default)).Transports);
        provider.Current = Resolution("bucket-a", "rev-1");
        Assert.Contains(ImagePublicationTransports.Relay, (await service.TargetResponseAsync(_app, default)).Transports);
        Assert.Equal(1, factory.Count);
    }

    [Fact]
    public async Task RegistryMustBeEnabledAndInstallerOptionsTakePrecedence()
    {
        var registry = new RegistryOptions { Enabled = false };
        Assert.Null(ImageRelayStorageSettingsProvider.InstallerSettings(registry));
        registry.Relay.Enabled = true;
        Assert.Null(ImageRelayStorageSettingsProvider.InstallerSettings(registry));
        registry.Enabled = true;
        registry.Relay.Bucket = "installer-bucket";
        Assert.Equal((ImageRelaySources.Installer, "installer-bucket"),
            (ImageRelayStorageSettingsProvider.InstallerSettings(registry)!.Source, ImageRelayStorageSettingsProvider.InstallerSettings(registry)!.Bucket));

        var row = new ImageRelaySetting
        {
            Enabled = true, AccountId = new string('a', 32), Bucket = "dashboard-bucket", Prefix = "selfrun-relay/",
            CredentialGeneration = "gen-1", TokenId = "token-id", ValidationStatus = ManagedDnsValidationStatuses.Valid
        };
        var credential = new ManagedDnsCredential { CredentialGeneration = "gen-1" };
        Assert.True(ImageRelayStorageSettingsProvider.IsEffective(row, credential));
        Assert.False(ImageRelayStorageSettingsProvider.IsEffective(row, new ManagedDnsCredential { CredentialGeneration = "gen-2" }));
        Assert.False(ImageRelayStorageSettingsProvider.IsEffective(row, null));
        row.ValidationStatus = ManagedDnsValidationStatuses.Invalid;
        Assert.False(ImageRelayStorageSettingsProvider.IsEffective(row, credential));
        await Task.CompletedTask;
    }

    private static ImageRelayStorageResolution Resolution(string bucket, string revision, bool fail = false) =>
        new(new ImageRelayStorageSettings(ImageRelaySources.Cloudflare, "https://example.r2.cloudflarestorage.com", "auto", bucket,
                "selfrun-relay/", 64L * 1024 * 1024, TimeSpan.FromMinutes(30), TimeSpan.FromHours(24)),
            $"cloudflare|{bucket}|{revision}",
            _ => fail
                ? Task.FromException<ImageRelayStorageCredentials>(new SecretStoreUnavailableException("Synthetic outage."))
                : Task.FromResult(new ImageRelayStorageCredentials("id", "secret")));

    private ImagePublicationService Publications(IImageRelayResolver resolver)
    {
        var option = Options.Create(new RegistryOptions
        {
            Enabled = true,
            PublicUrl = "https://registry.example.invalid",
            StoragePath = AppContext.BaseDirectory,
            PlannedPlatforms = new(StringComparer.Ordinal) { ["Hetzner_cx23"] = "linux/amd64" }
        });
        var ids = new IdGenerator();
        var clock = TimeProvider.System;
        return new ImagePublicationService(_db, option, new ImageBuildTargetService(_db, option, Options.Create(new ProviderPlanOptions())),
            new ImagePublicationLifecycleService(ids, clock),
            new RegistryClient(new HttpClient(new NoHttp()), option, new RegistryTokens(option, clock), clock),
            new ControlPlaneAuthorization(_db), ids, clock, new AuditEventService(_db, ids, clock), relayResolver: resolver);
    }

    private sealed class SwitchableProvider : IImageRelayStorageSettingsProvider
    {
        public ImageRelayStorageResolution? Current { get; set; }
        public Task<ImageRelayStorageResolution?> ResolveAsync(CancellationToken ct) => Task.FromResult(Current);
        public Task<ImageRelayStorageResolution?> ResolveLastKnownAsync(CancellationToken ct) => Task.FromResult(Current);
    }

    private sealed class CountingFactory : IImageRelayStorageFactory
    {
        public int Count;
        public IImageRelayStorage Create(ImageRelayStorageSettings settings, ImageRelayStorageCredentials credentials)
        {
            Interlocked.Increment(ref Count);
            return new RecordingStorage(settings.Bucket);
        }
    }

    private sealed class NoHttp : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No HTTP expected.");
    }

    /// <summary>Storage that reports itself available and records no objects.</summary>
    internal sealed class RecordingStorage(string bucket) : IImageRelayStorage
    {
        public string Bucket { get; } = bucket;
        public string CreatePresignedPutUrl(string key, string contentType, long contentLength, TimeSpan lifetime) => $"https://relay.invalid/{Bucket}/{key}";
        public Task<string> BeginMultipartUploadAsync(string key, string contentType, CancellationToken cancellationToken) => Task.FromResult("upload");
        public string CreatePresignedPartUrl(string key, string uploadId, int partNumber, long contentLength, TimeSpan lifetime) => $"https://relay.invalid/{Bucket}/{key}?part={partNumber}";
        public Task CompleteMultipartUploadAsync(string key, string uploadId, IReadOnlyList<ImageRelayCompletedPart> parts, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AbortMultipartUploadAsync(string key, string uploadId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<long?> GetObjectContentLengthAsync(string key, CancellationToken cancellationToken) => Task.FromResult<long?>(null);
        public Task<ImageRelayObject> GetObjectAsync(string key, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteObjectAsync(string key, CancellationToken cancellationToken) => Task.CompletedTask;
        public IAsyncEnumerable<ImageRelayListedObject> ListObjectsByPrefixAsync(string prefix, CancellationToken cancellationToken) => AsyncEnumerable.Empty<ImageRelayListedObject>();
        public Task DeleteObjectsByPrefixAsync(string prefix, CancellationToken cancellationToken) => Task.CompletedTask;
        public IAsyncEnumerable<ImageRelayMultipartUpload> ListMultipartUploadsByPrefixAsync(string prefix, CancellationToken cancellationToken) => AsyncEnumerable.Empty<ImageRelayMultipartUpload>();
        public Task<int> AbortMultipartUploadsByPrefixAsync(string prefix, DateTimeOffset initiatedBefore, CancellationToken cancellationToken) => Task.FromResult(0);
        public Task<ImageRelayStorageProbeResult> ProbeAsync(CancellationToken cancellationToken) => Task.FromResult(new ImageRelayStorageProbeResult(true, null));
    }
}
