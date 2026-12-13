using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Amazon.S3;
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

    [Fact]
    public async Task Planning_propagates_unexpected_storage_probe_errors()
    {
        var storage = new TestRelayStorage
        {
            ProbeFailure = new InvalidOperationException("Unexpected programming error.")
        };
        var service = Publications(storage);
        var publication = NewPublication();
        _db.ImagePublications.Add(publication);
        await _db.SaveChangesAsync();
        var (manifest, config, layer) = ValidImage();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PlanRelayAsync(
                publication,
                new PlanImageRelayRequest(manifest, config, [layer]),
                Actor(),
                default
            )
        );

        Assert.Equal("Unexpected programming error.", error.Message);
        Assert.Equal(1, storage.ProbeCount);
        Assert.Empty(await _db.ImagePublicationRelayPlans.ToListAsync());
    }

    [Fact]
    public async Task Target_discovery_propagates_unexpected_storage_probe_errors()
    {
        var storage = new TestRelayStorage
        {
            ProbeFailure = new InvalidOperationException("Unexpected programming error.")
        };
        var service = Publications(storage);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.TargetResponseAsync(_app, default)
        );

        Assert.Equal("Unexpected programming error.", error.Message);
        Assert.Equal(1, storage.ProbeCount);
    }

    [Fact]
    public async Task Url_refresh_probes_storage_before_generating_presigned_urls()
    {
        var storage = new TestRelayStorage();
        var service = Publications(storage);
        var publication = NewPublication();
        publication.Status = ImagePublicationStatus.Uploading;
        _db.ImagePublications.Add(publication);
        var now = DateTimeOffset.UtcNow;
        var digest = "sha256:" + new string('a', 64);
        _db.ImagePublicationRelayPlans.Add(new ImagePublicationRelayPlan
        {
            PublicationId = publication.Id,
            Publication = publication,
            ExpectedManifestDigest = "sha256:" + new string('b', 64),
            ManifestSizeBytes = 10,
            ConfigDigest = "sha256:" + new string('c', 64),
            ConfigSizeBytes = 10,
            ConfigMediaType = "application/vnd.oci.image.config.v1+json",
            TotalSizeBytes = 20,
            ObjectPrefix = "selfrun-relay/org/app/publication/",
            State = ImagePublicationRelayPlanState.Planned,
            CreatedAt = now,
            UpdatedAt = now,
            Blobs =
            [
                new ImagePublicationRelayBlob
                {
                    PublicationId = publication.Id,
                    Digest = digest,
                    SizeBytes = 10,
                    MediaType = "application/vnd.oci.image.layer.v1.tar+gzip",
                    ObjectKey = "selfrun-relay/org/app/publication/sha256/blob",
                    ImportState = ImagePublicationRelayBlobState.Pending
                }
            ]
        });
        await _db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<RegistryImageValidationException>(() =>
            service.RefreshRelayUrlsAsync(
                publication,
                new RefreshImageRelayUrlsRequest(
                    [new RefreshImageRelayBlobUrlsRequest(digest, [])]
                ),
                default
            )
        );

        Assert.Equal(ImagePublicationErrors.RegistryUnavailable, error.Code);
        Assert.Equal(1, storage.ProbeCount);
    }

    [Fact]
    public async Task Seal_propagates_unexpected_object_metadata_errors()
    {
        var storage = new TestRelayStorage
        {
            MetadataFailure = new InvalidOperationException("Unexpected programming error.")
        };
        var service = Publications(storage);
        var publication = await AddPlannedPublicationAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CompleteRelayAsync(
                publication,
                new CompleteImageRelayRequest([]),
                Actor(),
                default
            )
        );

        Assert.Equal("Unexpected programming error.", error.Message);
    }

    [Fact]
    public async Task Seal_propagates_non_network_storage_errors()
    {
        var storage = new TestRelayStorage
        {
            MetadataFailure = new AmazonS3Exception("Synthetic access denied.")
            {
                StatusCode = HttpStatusCode.Forbidden
            }
        };
        var service = Publications(storage);
        var publication = await AddPlannedPublicationAsync();

        var error = await Assert.ThrowsAsync<AmazonS3Exception>(() =>
            service.CompleteRelayAsync(
                publication,
                new CompleteImageRelayRequest([]),
                Actor(),
                default
            )
        );

        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
    }

    [Fact]
    public async Task Seal_maps_expected_object_metadata_network_errors_to_incomplete()
    {
        var storage = new TestRelayStorage
        {
            MetadataFailure = new HttpRequestException("Synthetic network failure.")
        };
        var service = Publications(storage);
        var publication = await AddPlannedPublicationAsync();

        var error = await Assert.ThrowsAsync<RegistryImageValidationException>(() =>
            service.CompleteRelayAsync(
                publication,
                new CompleteImageRelayRequest([]),
                Actor(),
                default
            )
        );

        Assert.Equal(ImagePublicationErrors.Incomplete, error.Code);
    }

    [Fact]
    public async Task Seal_does_not_fallback_after_unexpected_multipart_completion_errors()
    {
        var storage = new TestRelayStorage();
        var service = Publications(storage);
        const long size = 32L * 1024 * 1024 + 1;
        var publication = await AddPlannedPublicationAsync(size, multipart: true);

        var error = await Assert.ThrowsAsync<NotSupportedException>(() =>
            service.CompleteRelayAsync(
                publication,
                new CompleteImageRelayRequest(
                    [
                        new CompleteImageRelayUploadRequest(
                            "sha256:" + new string('a', 64),
                            "upload-test",
                            [new ImageRelayCompletedPart(1, "etag-one"), new ImageRelayCompletedPart(2, "etag-two")]
                        )
                    ]
                ),
                Actor(),
                default
            )
        );

        Assert.Contains("NotSupportedException", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, storage.MetadataCheckCount);
    }

    [Fact]
    public async Task Seal_recovers_expected_multipart_completion_network_errors_by_metadata()
    {
        const long size = 32L * 1024 * 1024 + 1;
        var storage = new TestRelayStorage
        {
            CompletionFailure = new HttpRequestException("Synthetic network failure."),
            MetadataContentLength = size
        };
        var service = Publications(storage);
        var publication = await AddPlannedPublicationAsync(size, multipart: true);

        var result = await service.CompleteRelayAsync(
            publication,
            new CompleteImageRelayRequest(
                [
                    new CompleteImageRelayUploadRequest(
                        "sha256:" + new string('a', 64),
                        "upload-test",
                        [new ImageRelayCompletedPart(1, "etag-one"), new ImageRelayCompletedPart(2, "etag-two")]
                    )
                ]
            ),
            Actor(),
            default
        );

        Assert.Equal("importing", result.Status);
        Assert.Equal(2, storage.MetadataCheckCount);
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    private ImagePublicationService Publications(TestRelayStorage storage)
    {
        var options = new RegistryOptions
        {
            Enabled = true,
            PublicUrl = "https://registry.example.invalid",
            StoragePath = AppContext.BaseDirectory,
            PlannedPlatforms = new(StringComparer.Ordinal)
            {
                ["Hetzner_cx23"] = "linux/amd64"
            },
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

    private async Task<ImagePublication> AddPlannedPublicationAsync(
        long size = 10,
        bool multipart = false
    )
    {
        var publication = NewPublication();
        publication.Status = ImagePublicationStatus.Uploading;
        var now = DateTimeOffset.UtcNow;
        var digest = "sha256:" + new string('a', 64);
        _db.ImagePublications.Add(publication);
        _db.ImagePublicationRelayPlans.Add(new ImagePublicationRelayPlan
        {
            PublicationId = publication.Id,
            Publication = publication,
            ExpectedManifestDigest = "sha256:" + new string('b', 64),
            ManifestSizeBytes = 10,
            ConfigDigest = "sha256:" + new string('c', 64),
            ConfigSizeBytes = 10,
            ConfigMediaType = "application/vnd.oci.image.config.v1+json",
            TotalSizeBytes = size,
            ObjectPrefix = "selfrun-relay/org/app/publication/",
            State = ImagePublicationRelayPlanState.Planned,
            CreatedAt = now,
            UpdatedAt = now,
            Blobs =
            [
                new ImagePublicationRelayBlob
                {
                    PublicationId = publication.Id,
                    Digest = digest,
                    SizeBytes = size,
                    MediaType = "application/vnd.oci.image.layer.v1.tar+gzip",
                    ObjectKey = "selfrun-relay/org/app/publication/sha256/blob",
                    UploadId = multipart ? "upload-test" : null,
                    ImportState = ImagePublicationRelayBlobState.Pending
                }
            ]
        });
        await _db.SaveChangesAsync();
        return publication;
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
        public int MetadataCheckCount { get; private set; }
        public Exception? ProbeFailure { get; init; }
        public Exception? MetadataFailure { get; init; }
        public Exception? CompletionFailure { get; init; }
        public long MetadataContentLength { get; init; } = 10;

        public string CreatePresignedPutUrl(string key, string contentType, long contentLength, TimeSpan lifetime) =>
            throw new NotSupportedException();

        public Task<string> BeginMultipartUploadAsync(string key, string contentType, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public string CreatePresignedPartUrl(string key, string uploadId, int partNumber, long contentLength, TimeSpan lifetime) =>
            throw new NotSupportedException();

        public Task CompleteMultipartUploadAsync(string key, string uploadId, IReadOnlyList<ImageRelayCompletedPart> parts, CancellationToken cancellationToken) =>
            CompletionFailure is null
                ? Task.FromException(new NotSupportedException())
                : Task.FromException(CompletionFailure);

        public Task AbortMultipartUploadAsync(string key, string uploadId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ImageRelayObject> GetObjectAsync(string key, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<long?> GetObjectContentLengthAsync(string key, CancellationToken cancellationToken)
        {
            MetadataCheckCount++;
            return MetadataFailure is null
                ? Task.FromResult<long?>(MetadataContentLength)
                : Task.FromException<long?>(MetadataFailure);
        }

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
            if (ProbeFailure is not null)
            {
                throw ProbeFailure;
            }
            return Task.FromResult(new ImageRelayStorageProbeResult(false, "probe_failed"));
        }
    }
}
