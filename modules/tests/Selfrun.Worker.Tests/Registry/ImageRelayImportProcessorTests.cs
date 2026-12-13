using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Amazon.S3;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Selfrun.Common.Auth;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Registry;
using Selfrun.Common.Services;
using Selfrun.Common.Validation;
using Selfrun.Worker;
using Selfrun.Worker.Registry;

namespace Selfrun.Worker.Tests.Registry;

public sealed class ImageRelayImportProcessorTests
{
    [Fact]
    public async Task Import_pushes_and_verifies_image_then_cleans_relay_objects()
    {
        await using var fixture = await ImportFixture.CreateAsync();

        await fixture.Processor.ProcessNextAsync(default);

        Assert.True(fixture.Repository.Completed);
        Assert.Null(fixture.Repository.FailureCode);
        Assert.True(fixture.Registry.HasManifest(fixture.Image.Repository, fixture.Image.ExpectedManifestDigest));
        Assert.Empty(fixture.Storage.Objects);
        Assert.Empty(fixture.Storage.MultipartUploads);
        Assert.Contains(fixture.Image.ObjectPrefix, fixture.Storage.DeletedPrefixes);
    }

    [Fact]
    public async Task Import_pushes_manifest_after_all_referenced_blobs_are_available()
    {
        await using var fixture = await ImportFixture.CreateAsync();

        await fixture.Processor.ProcessNextAsync(default);

        Assert.True(fixture.Repository.Completed);
        Assert.True(fixture.Registry.ManifestPushSawAllReferencedBlobs);
    }

    [Fact]
    public async Task Tampered_object_fails_with_digest_code_and_cleans_uploads()
    {
        await using var fixture = await ImportFixture.CreateAsync(tamperLayer: true);

        await fixture.Processor.ProcessNextAsync(default);

        Assert.Equal("image_relay_digest_mismatch", fixture.Repository.FailureCode);
        Assert.False(fixture.Repository.Completed);
        Assert.Empty(fixture.Storage.Objects);
        Assert.Empty(fixture.Storage.MultipartUploads);
    }

    [Fact]
    public async Task Missing_object_fails_with_specific_code_and_cleans_publication_prefix()
    {
        await using var fixture = await ImportFixture.CreateAsync(includeLayer: false);

        await fixture.Processor.ProcessNextAsync(default);

        Assert.Equal("image_relay_object_missing", fixture.Repository.FailureCode);
        Assert.Contains(fixture.Image.ObjectPrefix, fixture.Storage.DeletedPrefixes);
        Assert.Empty(fixture.Storage.MultipartUploads);
    }

    [Fact]
    public async Task Restart_resumes_charged_blob_after_registry_accepted_upload_but_response_was_lost()
    {
        await using var fixture = await ImportFixture.CreateAsync();
        fixture.Registry.FailDigestResponseAfterStore = fixture.Image.Blobs[0].Digest;

        await fixture.Processor.ProcessNextAsync(default);

        Assert.Null(fixture.Repository.FailureCode);
        Assert.False(fixture.Repository.Completed);
        Assert.Equal(ImagePublicationRelayBlobState.Charged, fixture.Repository.LayerState);

        await fixture.Processor.ProcessNextAsync(default);

        Assert.True(fixture.Repository.Completed);
        Assert.Equal(1, fixture.Storage.GetObjectCalls);
        Assert.Empty(fixture.Storage.Objects);
    }

    [Fact]
    public async Task Cancel_requested_import_cleans_objects_before_terminal_cancel()
    {
        await using var fixture = await ImportFixture.CreateAsync(
            state: ImagePublicationRelayPlanState.CancelRequested);

        await fixture.Processor.ProcessNextAsync(default);

        Assert.True(fixture.Repository.Canceled);
        Assert.Empty(fixture.Storage.Objects);
        Assert.Empty(fixture.Storage.MultipartUploads);
    }

    [Fact]
    public async Task Zero_byte_layer_is_imported_with_its_empty_content_digest()
    {
        await using var fixture = await ImportFixture.CreateAsync(emptyLayer: true);

        await fixture.Processor.ProcessNextAsync(default);

        Assert.True(fixture.Repository.Completed);
        Assert.True(fixture.Registry.HasBlob(
            fixture.Image.Repository,
            fixture.Image.Blobs[0].Digest));
        Assert.Empty(fixture.Storage.Objects);
    }

    private sealed class ImportFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly string _artifactDirectory;
        private readonly HttpClient _http;

        private ImportFixture(
            SqliteConnection connection,
            SelfrunDbContext db,
            ImagePublicationRelayPlanSnapshot snapshot,
            bool missingLayer,
            RegistryOptions options,
            string artifactDirectory)
        {
            _connection = connection;
            Db = db;
            Image = snapshot;
            _artifactDirectory = artifactDirectory;
            Storage = new RelayStorage();
            Repository = new RelayRepository(snapshot);
            Registry = new RegistrySimulator();
            _http = new HttpClient(Registry);
            var option = Microsoft.Extensions.Options.Options.Create(options);
            var clock = TimeProvider.System;
            var ids = new IdGenerator();
            var registryClient = new RegistryClient(
                _http,
                option,
                new RegistryTokens(option, clock),
                clock);
            var lifecycle = new ImagePublicationLifecycleService(ids, clock);
            var targets = new ImageBuildTargetService(
                db,
                option,
                Microsoft.Extensions.Options.Options.Create(new ProviderPlanOptions()));
            var publications = new ImagePublicationService(
                db,
                option,
                targets,
                lifecycle,
                registryClient,
                new ControlPlaneAuthorization(db),
                ids,
                clock,
                new AuditEventService(db, ids, clock),
                Storage,
                Repository);
            Processor = new ImageRelayImportProcessor(
                Repository,
                new FixedImageRelayResolver(option.Value, Storage),
                registryClient,
                publications,
                Microsoft.Extensions.Options.Options.Create(new WorkerOptions { WorkerId = "relay-test-worker" }),
                clock,
                NullLogger<ImageRelayImportProcessor>.Instance);
        }

        public SelfrunDbContext Db { get; }
        public ImagePublicationRelayPlanSnapshot Image { get; }
        public RelayStorage Storage { get; }
        public RelayRepository Repository { get; }
        public RegistrySimulator Registry { get; }
        public ImageRelayImportProcessor Processor { get; }

        public static async Task<ImportFixture> CreateAsync(
            bool tamperLayer = false,
            bool includeLayer = true,
            ImagePublicationRelayPlanState state = ImagePublicationRelayPlanState.Sealed,
            bool emptyLayer = false)
        {
            var repository = "org/org_relay_test/app/app_relay_test/service/api";
            var layer = emptyLayer ? Array.Empty<byte>() : Encoding.UTF8.GetBytes("relay-layer-bytes");
            var layerDigest = RegistryImageValidator.Digest(layer);
            var config = Encoding.UTF8.GetBytes(new JsonObject
            {
                ["os"] = "linux",
                ["architecture"] = "amd64",
                ["rootfs"] = new JsonObject
                {
                    ["type"] = "layers",
                    ["diff_ids"] = new JsonArray(layerDigest)
                }
            }.ToJsonString());
            var manifest = Encoding.UTF8.GetBytes(new JsonObject
            {
                ["schemaVersion"] = 2,
                ["mediaType"] = RegistryImageValidator.OciManifest,
                ["config"] = new JsonObject
                {
                    ["mediaType"] = "application/vnd.oci.image.config.v1+json",
                    ["digest"] = RegistryImageValidator.Digest(config),
                    ["size"] = config.Length
                },
                ["layers"] = new JsonArray(new JsonObject
                {
                    ["mediaType"] = "application/vnd.oci.image.layer.v1.tar",
                    ["digest"] = layerDigest,
                    ["size"] = layer.Length
                })
            }.ToJsonString());
            var objectPrefix = "selfrun-relay/org_relay_test/app_relay_test/img_relay_test/";
            var objectKey = objectPrefix + "sha256/" + layerDigest["sha256:".Length..];
            var snapshot = new ImagePublicationRelayPlanSnapshot(
                "img_relay_test",
                "org_relay_test",
                "app_relay_test",
                repository,
                "linux/amd64",
                objectPrefix,
                manifest,
                RegistryImageValidator.Digest(manifest),
                manifest.LongLength,
                ImagePublicationRelayBlobState.Pending,
                config,
                RegistryImageValidator.Digest(config),
                config.LongLength,
                "application/vnd.oci.image.config.v1+json",
                ImagePublicationRelayBlobState.Pending,
                manifest.LongLength + config.LongLength + layer.LongLength,
                state,
                [
                    new ImagePublicationRelayBlobSnapshot(
                        layerDigest,
                        layer.LongLength,
                        "application/vnd.oci.image.layer.v1.tar",
                        objectKey,
                        "multipart-test",
                        false,
                        ImagePublicationRelayBlobState.Pending)
                ]);
            var options = new RegistryOptions
            {
                Enabled = true,
                PublicUrl = "https://registry.example.invalid",
                BackendUrl = "http://registry.internal:5000",
                StoragePath = AppContext.BaseDirectory,
                MinFreeBytes = 0,
                Relay = { Enabled = true }
            };
            var root = FindRepositoryRoot();
            var artifactDirectory = Path.Combine(
                root,
                ".local",
                "artifacts",
                "issue-617-registry-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(artifactDirectory);
            var certificatePath = Path.Combine(artifactDirectory, "registry-test-cert.pem");
            var keyPath = Path.Combine(artifactDirectory, "registry-test-key.pem");
            options.CertificatePath = certificatePath;
            options.KeyPath = keyPath;
            using (var rsa = RSA.Create(2048))
            {
                var request = new CertificateRequest(
                    "CN=Selfrun relay registry test",
                    rsa,
                    HashAlgorithmName.SHA256,
                    RSASignaturePadding.Pkcs1);
                using var certificate = request.CreateSelfSigned(
                    DateTimeOffset.UtcNow.AddMinutes(-5),
                    DateTimeOffset.UtcNow.AddHours(1));
                File.WriteAllText(certificatePath, certificate.ExportCertificatePem());
                File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());
            }

            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new SelfrunDbContext(
                new DbContextOptionsBuilder<SelfrunDbContext>()
                    .UseSqlite(connection)
                    .Options);
            await db.Database.EnsureCreatedAsync();
            var fixture = new ImportFixture(
                connection,
                db,
                snapshot,
                !includeLayer,
                options,
                artifactDirectory);
            if (tamperLayer && includeLayer)
            {
                fixture.Storage.Objects[objectKey] = Encoding.UTF8.GetBytes("tampered-layer!!!");
            }
            else if (includeLayer)
            {
                fixture.Storage.Objects[objectKey] = layer;
            }
            fixture.Storage.MultipartUploads.Add(new ImageRelayMultipartUpload(
                objectKey,
                "multipart-test",
                DateTimeOffset.UtcNow));
            return fixture;
        }

        private static string FindRepositoryRoot()
        {
            for (var directory = new DirectoryInfo(Environment.CurrentDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "AGENTS.md"))
                    && Directory.Exists(Path.Combine(directory.FullName, "modules")))
                {
                    return directory.FullName;
                }
            }
            throw new InvalidOperationException("Could not locate the Selfrun repository root for test artifacts.");
        }

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
            if (Directory.Exists(_artifactDirectory))
            {
                Directory.Delete(_artifactDirectory, recursive: true);
            }
        }
    }

    private sealed class RelayRepository(ImagePublicationRelayPlanSnapshot snapshot)
        : IImagePublicationRelayRepository
    {
        private ImagePublicationRelayPlanState _planState = snapshot.State;
        private ImagePublicationRelayBlobState _manifestState = snapshot.ManifestImportState;
        private ImagePublicationRelayBlobState _configState = snapshot.ConfigImportState;
        private readonly Dictionary<string, ImagePublicationRelayBlobState> _layerStates =
            snapshot.Blobs.ToDictionary(x => x.Digest, x => x.ImportState, StringComparer.Ordinal);
        private string? _leaseToken;
        private int _attempt;

        public bool Completed { get; private set; }
        public bool Canceled { get; private set; }
        public string? FailureCode { get; private set; }
        public ImagePublicationRelayBlobState LayerState => _layerStates[snapshot.Blobs[0].Digest];

        public Task<ImagePublicationRelayClaim?> ClaimNextAsync(
            string workerId,
            DateTimeOffset now,
            TimeSpan leaseDuration,
            CancellationToken ct)
        {
            _leaseToken = "lease-" + (++_attempt);
            if (_planState == ImagePublicationRelayPlanState.Sealed)
            {
                _planState = ImagePublicationRelayPlanState.Importing;
            }
            return Task.FromResult<ImagePublicationRelayClaim?>(
                new ImagePublicationRelayClaim(
                    snapshot.PublicationId,
                    _leaseToken,
                    now.Add(leaseDuration)));
        }

        public Task<ImagePublicationRelayPlanSnapshot?> LoadClaimedSnapshotAsync(
            string publicationId,
            string leaseToken,
            CancellationToken ct)
        {
            if (publicationId != snapshot.PublicationId || leaseToken != _leaseToken)
            {
                return Task.FromResult<ImagePublicationRelayPlanSnapshot?>(null);
            }
            var blobs = snapshot.Blobs
                .Select(x => x with { ImportState = _layerStates[x.Digest] })
                .ToArray();
            return Task.FromResult<ImagePublicationRelayPlanSnapshot?>(snapshot with
            {
                State = _planState,
                ManifestImportState = _manifestState,
                ConfigImportState = _configState,
                Blobs = blobs
            });
        }

        public Task<ImagePublicationRelayLeaseResult> RenewLeaseAsync(
            string publicationId,
            string leaseToken,
            DateTimeOffset now,
            TimeSpan leaseDuration,
            CancellationToken ct) =>
            Task.FromResult(
                publicationId != snapshot.PublicationId || leaseToken != _leaseToken
                    ? ImagePublicationRelayLeaseResult.Lost
                    : _planState == ImagePublicationRelayPlanState.CancelRequested
                        ? ImagePublicationRelayLeaseResult.CancellationRequested
                        : ImagePublicationRelayLeaseResult.Renewed);

        public Task<bool> RecordBlobImportedAsync(
            string publicationId,
            string digest,
            string leaseToken,
            CancellationToken ct)
        {
            if (publicationId != snapshot.PublicationId || leaseToken != _leaseToken
                || _planState != ImagePublicationRelayPlanState.Importing)
            {
                return Task.FromResult(false);
            }
            if (digest == snapshot.ExpectedManifestDigest)
            {
                _manifestState = ImagePublicationRelayBlobState.Imported;
            }
            if (digest == snapshot.ConfigDigest)
            {
                _configState = ImagePublicationRelayBlobState.Imported;
            }
            if (_layerStates.ContainsKey(digest))
            {
                _layerStates[digest] = ImagePublicationRelayBlobState.Imported;
            }
            return Task.FromResult(true);
        }

        public Task<ImagePublicationRelayChargeResult> ChargeImportBytesAsync(
            string publicationId,
            string leaseToken,
            string digest,
            long bytes,
            CancellationToken ct)
        {
            if (publicationId != snapshot.PublicationId || leaseToken != _leaseToken)
            {
                return Task.FromResult(ImagePublicationRelayChargeResult.LeaseLost);
            }
            if (_planState == ImagePublicationRelayPlanState.CancelRequested)
            {
                return Task.FromResult(ImagePublicationRelayChargeResult.CancellationRequested);
            }
            if (digest == snapshot.ExpectedManifestDigest)
            {
                if (_manifestState is ImagePublicationRelayBlobState.Charged or ImagePublicationRelayBlobState.Imported)
                {
                    return Task.FromResult(ImagePublicationRelayChargeResult.AlreadyCharged);
                }
                _manifestState = ImagePublicationRelayBlobState.Charged;
                return Task.FromResult(ImagePublicationRelayChargeResult.Charged);
            }
            if (digest == snapshot.ConfigDigest)
            {
                if (_configState is ImagePublicationRelayBlobState.Charged or ImagePublicationRelayBlobState.Imported)
                {
                    return Task.FromResult(ImagePublicationRelayChargeResult.AlreadyCharged);
                }
                _configState = ImagePublicationRelayBlobState.Charged;
                return Task.FromResult(ImagePublicationRelayChargeResult.Charged);
            }
            if (_layerStates.TryGetValue(digest, out var state))
            {
                if (state is ImagePublicationRelayBlobState.Charged or ImagePublicationRelayBlobState.Imported)
                {
                    return Task.FromResult(ImagePublicationRelayChargeResult.AlreadyCharged);
                }
                _layerStates[digest] = ImagePublicationRelayBlobState.Charged;
                return Task.FromResult(ImagePublicationRelayChargeResult.Charged);
            }
            return Task.FromResult(ImagePublicationRelayChargeResult.InvalidBlob);
        }

        public Task<ImagePublicationRelayFinishResult> CompleteAsync(
            string publicationId,
            string leaseToken,
            string verifiedManifestDigest,
            CancellationToken ct)
        {
            if (_planState == ImagePublicationRelayPlanState.CancelRequested)
            {
                return Task.FromResult(ImagePublicationRelayFinishResult.CancellationRequested);
            }
            if (publicationId != snapshot.PublicationId || leaseToken != _leaseToken)
            {
                return Task.FromResult(ImagePublicationRelayFinishResult.LeaseLost);
            }
            if (verifiedManifestDigest != snapshot.ExpectedManifestDigest)
            {
                return Task.FromResult(ImagePublicationRelayFinishResult.DigestMismatch);
            }
            if (_manifestState is not (ImagePublicationRelayBlobState.Imported or ImagePublicationRelayBlobState.AlreadyPresent)
                || _configState is not (ImagePublicationRelayBlobState.Imported or ImagePublicationRelayBlobState.AlreadyPresent)
                || _layerStates.Values.Any(x => x is not (ImagePublicationRelayBlobState.Imported or ImagePublicationRelayBlobState.AlreadyPresent)))
            {
                return Task.FromResult(ImagePublicationRelayFinishResult.Incomplete);
            }
            _planState = ImagePublicationRelayPlanState.Completed;
            Completed = true;
            return Task.FromResult(ImagePublicationRelayFinishResult.Completed);
        }

        public Task<bool> FailAsync(
            string publicationId,
            string leaseToken,
            string failureCode,
            CancellationToken ct)
        {
            if (publicationId != snapshot.PublicationId || leaseToken != _leaseToken
                || _planState != ImagePublicationRelayPlanState.Importing)
            {
                return Task.FromResult(false);
            }
            FailureCode = failureCode;
            _planState = ImagePublicationRelayPlanState.Failed;
            return Task.FromResult(true);
        }

        public Task<ImagePublicationRelayCancelResult> RequestCancelAsync(
            string publicationId,
            CancellationToken ct)
        {
            _planState = ImagePublicationRelayPlanState.CancelRequested;
            return Task.FromResult(ImagePublicationRelayCancelResult.Requested);
        }

        public Task<bool> CompleteCancelAsync(
            string publicationId,
            string leaseToken,
            CancellationToken ct)
        {
            if (publicationId != snapshot.PublicationId || leaseToken != _leaseToken
                || _planState != ImagePublicationRelayPlanState.CancelRequested)
            {
                return Task.FromResult(false);
            }
            _planState = ImagePublicationRelayPlanState.Canceled;
            Canceled = true;
            return Task.FromResult(true);
        }
    }

    private sealed class RelayStorage : IImageRelayStorage
    {
        public Dictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);
        public List<ImageRelayMultipartUpload> MultipartUploads { get; } = [];
        public List<string> DeletedPrefixes { get; } = [];
        public int GetObjectCalls { get; private set; }

        public string CreatePresignedPutUrl(string key, string contentType, long contentLength, TimeSpan lifetime) =>
            throw new NotSupportedException();

        public Task<string> BeginMultipartUploadAsync(string key, string contentType, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public string CreatePresignedPartUrl(string key, string uploadId, int partNumber, long contentLength, TimeSpan lifetime) =>
            throw new NotSupportedException();

        public Task CompleteMultipartUploadAsync(
            string key,
            string uploadId,
            IReadOnlyList<ImageRelayCompletedPart> parts,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task AbortMultipartUploadAsync(string key, string uploadId, CancellationToken cancellationToken)
        {
            MultipartUploads.RemoveAll(x => x.Key == key && x.UploadId == uploadId);
            return Task.CompletedTask;
        }

        public Task<ImageRelayObject> GetObjectAsync(string key, CancellationToken cancellationToken)
        {
            GetObjectCalls++;
            if (!Objects.TryGetValue(key, out var bytes))
            {
                throw new AmazonS3Exception("Object not found")
                {
                    StatusCode = System.Net.HttpStatusCode.NotFound,
                    ErrorCode = "NoSuchKey"
                };
            }
            var stream = new MemoryStream(bytes, writable: false);
            return Task.FromResult(new ImageRelayObject(stream, bytes.LongLength, stream));
        }

        public Task<long?> GetObjectContentLengthAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(Objects.TryGetValue(key, out var bytes) ? (long?)bytes.LongLength : null);

        public Task DeleteObjectAsync(string key, CancellationToken cancellationToken)
        {
            Objects.Remove(key);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<ImageRelayListedObject> ListObjectsByPrefixAsync(
            string prefix,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var key in Objects.Keys.Where(x => x.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new ImageRelayListedObject(key, DateTimeOffset.UtcNow);
                await Task.Yield();
            }
        }

        public Task DeleteObjectsByPrefixAsync(string prefix, CancellationToken cancellationToken)
        {
            DeletedPrefixes.Add(prefix);
            foreach (var key in Objects.Keys.Where(x => x.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
            {
                Objects.Remove(key);
            }
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<ImageRelayMultipartUpload> ListMultipartUploadsByPrefixAsync(
            string prefix,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var upload in MultipartUploads.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return upload;
                await Task.Yield();
            }
        }

        public Task<int> AbortMultipartUploadsByPrefixAsync(
            string prefix,
            DateTimeOffset initiatedBefore,
            CancellationToken cancellationToken)
        {
            var uploads = MultipartUploads
                .Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal)
                    && x.InitiatedAt is { } initiated && initiated <= initiatedBefore)
                .ToArray();
            foreach (var upload in uploads)
            {
                MultipartUploads.Remove(upload);
            }
            return Task.FromResult(uploads.Length);
        }

        public Task<ImageRelayStorageProbeResult> ProbeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ImageRelayStorageProbeResult(true, null));
    }

    private sealed class RegistrySimulator : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<(string Repository, string Digest), byte[]> _blobs = new();
        private readonly ConcurrentDictionary<(string Repository, string Digest), byte[]> _manifests = new();
        private int _failLayerResponse;
        private int _uploadNumber;

        public bool ManifestPushSawAllReferencedBlobs { get; private set; }

        public string? FailDigestResponseAfterStore
        {
            set
            {
                _failDigest = value;
                _failLayerResponse = value is null ? 0 : 1;
            }
        }
        private string? _failDigest;

        public bool HasManifest(string repository, string digest) =>
            _manifests.ContainsKey((repository, digest));

        public bool HasBlob(string repository, string digest) =>
            _blobs.ContainsKey((repository, digest));

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("/blobs/uploads/", StringComparison.Ordinal))
            {
                var id = Interlocked.Increment(ref _uploadNumber);
                return new HttpResponseMessage(System.Net.HttpStatusCode.Accepted)
                {
                    Headers = { Location = new Uri(path + $"upload-{id}?_state=opaque", UriKind.Relative) }
                };
            }

            if (request.Method == HttpMethod.Put && path.Contains("/blobs/uploads/", StringComparison.Ordinal))
            {
                var bytes = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                var digest = QueryValue(request.RequestUri.Query, "digest");
                var repository = RepositoryFromPath(path, "/blobs/uploads/");
                if (RegistryImageValidator.Digest(bytes) != digest)
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest);
                }
                _blobs[(repository, digest)] = bytes;
                if (digest == _failDigest && Interlocked.Exchange(ref _failLayerResponse, 0) == 1)
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
                }
                var response = new HttpResponseMessage(System.Net.HttpStatusCode.Created);
                response.Headers.TryAddWithoutValidation("Docker-Content-Digest", digest);
                return response;
            }

            if (request.Method == HttpMethod.Put && path.Contains("/manifests/", StringComparison.Ordinal))
            {
                var bytes = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                var (repository, digest) = RepositoryAndIdentity(path, "/manifests/");
                if (RegistryImageValidator.Digest(bytes) != digest)
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest);
                }
                using var document = JsonDocument.Parse(bytes);
                var config = document.RootElement.GetProperty("config");
                var allBlobsAvailable = HasBlob(repository, config);
                foreach (var layer in document.RootElement.GetProperty("layers").EnumerateArray())
                {
                    allBlobsAvailable &= HasBlob(repository, layer);
                }
                ManifestPushSawAllReferencedBlobs = allBlobsAvailable;
                if (!allBlobsAvailable)
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest);
                }
                _manifests[(repository, digest)] = bytes;
                var response = new HttpResponseMessage(System.Net.HttpStatusCode.Created);
                response.Headers.TryAddWithoutValidation("Docker-Content-Digest", digest);
                return response;
            }

            if (request.Method == HttpMethod.Delete && path.Contains("/blobs/uploads/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.NoContent);
            }

            if (request.Method == HttpMethod.Head && path.Contains("/blobs/", StringComparison.Ordinal))
            {
                var (repository, digest) = RepositoryAndIdentity(path, "/blobs/");
                if (!_blobs.TryGetValue((repository, digest), out var bytes))
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
                }
                var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK);
                response.Content = new ByteArrayContent([]);
                response.Content.Headers.ContentLength = bytes.LongLength;
                return response;
            }

            if (request.Method == HttpMethod.Get && path.Contains("/manifests/", StringComparison.Ordinal))
            {
                var (repository, digest) = RepositoryAndIdentity(path, "/manifests/");
                return _manifests.TryGetValue((repository, digest), out var bytes)
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                    : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            }

            if (request.Method == HttpMethod.Get && path.Contains("/blobs/", StringComparison.Ordinal))
            {
                var (repository, digest) = RepositoryAndIdentity(path, "/blobs/");
                return _blobs.TryGetValue((repository, digest), out var bytes)
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                    : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }

        private bool HasBlob(string repository, JsonElement descriptor)
        {
            var digest = descriptor.GetProperty("digest").GetString();
            var size = descriptor.GetProperty("size").GetInt64();
            return digest is not null
                && _blobs.TryGetValue((repository, digest), out var bytes)
                && bytes.LongLength == size;
        }

        private static string RepositoryFromPath(string path, string marker)
        {
            var start = path.IndexOf("/v2/", StringComparison.Ordinal) + 4;
            var end = path.IndexOf(marker, start, StringComparison.Ordinal);
            return path[start..end];
        }

        private static (string Repository, string Digest) RepositoryAndIdentity(string path, string marker)
        {
            var start = path.IndexOf("/v2/", StringComparison.Ordinal) + 4;
            var end = path.IndexOf(marker, start, StringComparison.Ordinal);
            return (path[start..end], Uri.UnescapeDataString(path[(end + marker.Length)..]));
        }

        private static string QueryValue(string query, string name)
        {
            foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = pair.IndexOf('=');
                if (separator > 0 && pair[..separator] == name)
                {
                    return Uri.UnescapeDataString(pair[(separator + 1)..]);
                }
            }
            return "";
        }
    }
}
