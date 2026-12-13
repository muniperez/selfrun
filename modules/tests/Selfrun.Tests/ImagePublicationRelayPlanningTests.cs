using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Auth;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Registry;
using Selfrun.Common.Services;
using Selfrun.Common.Validation;

namespace Selfrun.Tests;

public sealed class ImagePublicationRelayPlanningTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private SelfrunDbContext _db = default!;
    private readonly SelfrunApp _app = new()
    {
        Id = "app_relay_planning",
        OrganizationId = "org_relay_planning",
        Slug = "relay-planning",
        Name = "Relay planning"
    };

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = new SelfrunDbContext(
            new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(_connection).Options
        );
        await _db.Database.EnsureCreatedAsync();
        _db.Organizations.Add(new Organization
        {
            Id = _app.OrganizationId,
            Slug = "relay-planning",
            Name = "Relay planning"
        });
        _db.Apps.Add(_app);
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task Planning_probes_relay_storage_before_creating_a_plan_or_urls()
    {
        var storage = new TestRelayStorage();
        var service = Publications(storage);
        var publication = NewPublication();
        _db.ImagePublications.Add(publication);
        await _db.SaveChangesAsync();
        var (manifest, config, layer) = ValidImage();

        var error = await Assert.ThrowsAsync<RegistryImageValidationException>(() =>
            service.PlanRelayAsync(
                publication,
                new PlanImageRelayRequest(manifest, config, [layer]),
                Actor(),
                default
            )
        );

        Assert.Equal(ImagePublicationErrors.RegistryUnavailable, error.Code);
        Assert.Equal(1, storage.ProbeCount);
        Assert.Empty(await _db.ImagePublicationRelayPlans.ToListAsync());
    }

    [Fact]
    public async Task Planning_rejects_layer_descriptor_mismatch_before_storage_probe()
    {
        var storage = new TestRelayStorage();
        var service = Publications(storage);
        var publication = NewPublication();
        _db.ImagePublications.Add(publication);
        await _db.SaveChangesAsync();
        var (manifest, config, layer) = ValidImage();

        var error = await Assert.ThrowsAsync<RegistryImageValidationException>(() =>
            service.PlanRelayAsync(
                publication,
                new PlanImageRelayRequest(
                    manifest,
                    config,
                    [layer with { Digest = "sha256:" + new string('e', 64) }]
                ),
                Actor(),
                default
            )
        );

        Assert.Equal(ImagePublicationErrors.Incomplete, error.Code);
        Assert.Equal(0, storage.ProbeCount);
        Assert.Empty(await _db.ImagePublicationRelayPlans.ToListAsync());
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    private ImagePublicationService Publications(TestRelayStorage storage)
    {
        var options = new RegistryOptions
        {
            Enabled = true,
            PublicUrl = "https://registry.example.invalid",
            StoragePath = AppContext.BaseDirectory,
            Relay = { Enabled = true }
        };
        var option = Options.Create(options);
        var ids = new IdGenerator();
        var clock = TimeProvider.System;
        var targets = new ImageBuildTargetService(
            _db,
            option,
            Options.Create(new ProviderPlanOptions())
        );
        return new ImagePublicationService(
            _db,
            option,
            targets,
            new ImagePublicationLifecycleService(ids, clock),
            new RegistryClient(
                new HttpClient(new NeverCalledHandler()),
                option,
                new RegistryTokens(option, clock),
                clock
            ),
            new ControlPlaneAuthorization(_db),
            ids,
            clock,
            new AuditEventService(_db, ids, clock),
            storage
        );
    }

    private ImagePublication NewPublication()
    {
        var target = new ImageBuildTarget(new string('a', 64), "linux/amd64");
        return new ImagePublicationLifecycleService(new IdGenerator(), TimeProvider.System).Create(
            _app,
            new CreateImagePublicationRequest(
                "api",
                new string('b', 64),
                target,
                Guid.NewGuid().ToString("D"),
                ImagePublicationTransports.Relay
            ),
            target
        );
    }

    private ActorIdentity Actor() =>
        new("api_key", null, "test-key", _app.OrganizationId, new HashSet<string>());

    private static (byte[] Manifest, byte[] Config, ImageRelayBlobDescriptor Layer) ValidImage()
    {
        var layerDigest = "sha256:" + new string('a', 64);
        var config = Encoding.UTF8.GetBytes(
            new JsonObject
            {
                ["os"] = "linux",
                ["architecture"] = "amd64",
                ["rootfs"] = new JsonObject
                {
                    ["type"] = "layers",
                    ["diff_ids"] = new JsonArray("sha256:" + new string('b', 64))
                }
            }.ToJsonString()
        );
        var manifest = Encoding.UTF8.GetBytes(
            new JsonObject
            {
                ["schemaVersion"] = 2,
                ["mediaType"] = RegistryImageValidator.OciManifest,
                ["config"] = new JsonObject
                {
                    ["mediaType"] = "application/vnd.oci.image.config.v1+json",
                    ["digest"] = RegistryImageValidator.Digest(config),
                    ["size"] = config.Length
                },
                ["layers"] = new JsonArray(
                    new JsonObject
                    {
                        ["mediaType"] = "application/vnd.oci.image.layer.v1.tar+gzip",
                        ["digest"] = layerDigest,
                        ["size"] = 10
                    }
                )
            }.ToJsonString()
        );
        return (
            manifest,
            config,
            new ImageRelayBlobDescriptor(
                layerDigest,
                10,
                "application/vnd.oci.image.layer.v1.tar+gzip"
            )
        );
    }

    private sealed class NeverCalledHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException("Registry request was not expected.");
    }

    private sealed class TestRelayStorage : IImageRelayStorage
    {
        public int ProbeCount { get; private set; }

        public string CreatePresignedPutUrl(string key, string contentType, long contentLength, TimeSpan lifetime) =>
            throw new NotSupportedException();

        public Task<string> BeginMultipartUploadAsync(string key, string contentType, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public string CreatePresignedPartUrl(string key, string uploadId, int partNumber, long contentLength, TimeSpan lifetime) =>
            throw new NotSupportedException();

        public Task CompleteMultipartUploadAsync(string key, string uploadId, IReadOnlyList<ImageRelayCompletedPart> parts, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task AbortMultipartUploadAsync(string key, string uploadId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ImageRelayObject> GetObjectAsync(string key, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task DeleteObjectAsync(string key, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ImageRelayListedObject> ListObjectsByPrefixAsync(string prefix, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task DeleteObjectsByPrefixAsync(string prefix, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ImageRelayMultipartUpload> ListMultipartUploadsByPrefixAsync(string prefix, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<int> AbortMultipartUploadsByPrefixAsync(string prefix, DateTimeOffset initiatedBefore, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ImageRelayStorageProbeResult> ProbeAsync(CancellationToken cancellationToken)
        {
            ProbeCount++;
            return Task.FromResult(new ImageRelayStorageProbeResult(false, "probe_failed"));
        }
    }
}
