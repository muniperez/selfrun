using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Auth;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Registry;
using Selfrun.Common.Services;

namespace Selfrun.Worker.Tests.Registry;

public sealed class RegistryMaintenanceRelaySweepTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sweep_retires_expired_planned_publication_and_cleans_objects_and_multipart(bool dashboardRelayDisabled)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SelfrunDbContext(
            new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var now = DateTimeOffset.UtcNow;
        var org = new Organization
        {
            Id = "org_relay_sweep",
            Slug = "relay-sweep",
            Name = "Relay sweep",
            CreatedAt = now,
            UpdatedAt = now
        };
        var app = new SelfrunApp
        {
            Id = "app_relay_sweep",
            OrganizationId = org.Id,
            Slug = "relay-sweep",
            Name = "Relay sweep",
            CreatedAt = now,
            UpdatedAt = now
        };
        var ids = new IdGenerator();
        var clock = new FixedTimeProvider(now);
        var target = new ImageBuildTarget(new string('a', 64), "linux/amd64");
        var publication = new ImagePublicationLifecycleService(ids, clock).Create(
            app,
            new CreateImagePublicationRequest(
                "api",
                new string('b', 64),
                target,
                Guid.NewGuid().ToString("D"),
                ImagePublicationTransports.Relay),
            target);
        publication.Status = ImagePublicationStatus.Uploading;
        publication.ExpiresAt = now.AddMinutes(-31);
        var objectPrefix = "selfrun-relay/org_relay_sweep/app_relay_sweep/" + publication.Id + "/";
        var objectKey = objectPrefix + "sha256/" + new string('c', 64);
        var plan = new ImagePublicationRelayPlan
        {
            PublicationId = publication.Id,
            Publication = publication,
            ManifestBytes = [],
            ExpectedManifestDigest = "sha256:" + new string('d', 64),
            ManifestSizeBytes = 0,
            ConfigBytes = [],
            ConfigDigest = "sha256:" + new string('e', 64),
            ConfigSizeBytes = 0,
            ConfigMediaType = "application/vnd.oci.image.config.v1+json",
            TotalSizeBytes = 0,
            ReservedBytes = 0,
            ObjectPrefix = objectPrefix,
            State = ImagePublicationRelayPlanState.Planned,
            CreatedAt = now.AddHours(-25),
            UpdatedAt = now.AddHours(-25),
            Revision = 1,
            Blobs =
            [
                new ImagePublicationRelayBlob
                {
                    PublicationId = publication.Id,
                    Digest = "sha256:" + new string('c', 64),
                    SizeBytes = 10,
                    MediaType = "application/vnd.oci.image.layer.v1.tar",
                    ObjectKey = objectKey,
                    UploadId = "multipart-expired",
                    MultipartCompleted = false,
                    ImportState = ImagePublicationRelayBlobState.Pending
                }
            ]
        };
        db.Organizations.Add(org);
        db.Apps.Add(app);
        db.ImagePublications.Add(publication);
        db.ImagePublicationRelayPlans.Add(plan);
        await db.SaveChangesAsync();

        var options = new RegistryOptions
        {
            Enabled = true,
            StoragePath = AppContext.BaseDirectory,
            MinFreeBytes = 0,
            Relay =
            {
                Enabled = true,
                Prefix = "selfrun-relay/",
                ObjectMaxAge = TimeSpan.FromHours(24),
                UrlLifetime = TimeSpan.FromMinutes(30)
            }
        };
        var option = Options.Create(options);
        var storage = new RelayStorage(objectKey, "multipart-expired", now.AddHours(-1));
        var registry = new RegistryClient(
            new HttpClient(new NeverCalledHandler()),
            option,
            new RegistryTokens(option, clock),
            clock);
        var audit = new AuditEventService(db, ids, clock);
        var lifecycle = new ImagePublicationLifecycleService(ids, clock);
        var publications = new ImagePublicationService(
            db,
            option,
            new ImageBuildTargetService(db, option, Options.Create(new ProviderPlanOptions())),
            lifecycle,
            registry,
            new ControlPlaneAuthorization(db),
            ids,
            clock,
            audit,
            storage);
        // A disabled dashboard relay resolves no settings for new work, only the last known ones for cleanup.
        var maintenance = dashboardRelayDisabled
            ? new RegistryMaintenanceService(db, publications, registry, clock,
                Options.Create(new RegistryOptions { Enabled = true, StoragePath = AppContext.BaseDirectory, MinFreeBytes = 0 }),
                relayResolver: new LastKnownOnlyResolver(options, storage))
            : new RegistryMaintenanceService(
                db,
                publications,
                registry,
                clock,
                option,
                storage);

        var owner = await maintenance.BeginAsync(default);
        await maintenance.SweepAsync(owner, default);

        Assert.Equal(ImagePublicationStatus.Expired, publication.Status);
        Assert.NotNull(publication.RetiredAt);
        Assert.Equal(ImagePublicationRelayPlanState.Planned, plan.State);
        Assert.Empty(storage.Objects);
        Assert.Empty(storage.MultipartUploads);
        Assert.Contains(objectPrefix, storage.DeletedPrefixes);
        Assert.Equal(1, storage.AbortCount);
    }

    [Fact]
    public async Task Relay_sweep_preserves_expired_planned_objects_until_signed_urls_expire()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SelfrunDbContext(
            new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var now = DateTimeOffset.UtcNow;
        var org = new Organization
        {
            Id = "org_relay_active",
            Slug = "relay-active",
            Name = "Relay active",
            CreatedAt = now,
            UpdatedAt = now
        };
        var app = new SelfrunApp
        {
            Id = "app_relay_active",
            OrganizationId = org.Id,
            Slug = "relay-active",
            Name = "Relay active",
            CreatedAt = now,
            UpdatedAt = now
        };
        var ids = new IdGenerator();
        var clock = new FixedTimeProvider(now);
        var target = new ImageBuildTarget(new string('a', 64), "linux/amd64");
        var publication = new ImagePublicationLifecycleService(ids, clock).Create(
            app,
            new CreateImagePublicationRequest(
                "api",
                new string('b', 64),
                target,
                Guid.NewGuid().ToString("D"),
                ImagePublicationTransports.Relay),
            target);
        publication.Status = ImagePublicationStatus.Uploading;
        publication.ExpiresAt = now.AddMinutes(-1);
        var objectPrefix = "selfrun-relay/org_relay_active/app_relay_active/" + publication.Id + "/";
        var objectKey = objectPrefix + "sha256/" + new string('c', 64);
        var plan = new ImagePublicationRelayPlan
        {
            PublicationId = publication.Id,
            Publication = publication,
            ManifestBytes = [1],
            ExpectedManifestDigest = "sha256:" + new string('d', 64),
            ManifestSizeBytes = 1,
            ConfigBytes = [2],
            ConfigDigest = "sha256:" + new string('e', 64),
            ConfigSizeBytes = 1,
            ConfigMediaType = "application/vnd.oci.image.config.v1+json",
            TotalSizeBytes = 2,
            ReservedBytes = 2,
            ObjectPrefix = objectPrefix,
            State = ImagePublicationRelayPlanState.Planned,
            CreatedAt = now.AddHours(-25),
            UpdatedAt = now.AddHours(-25),
            Revision = 1,
            Blobs =
            [
                new ImagePublicationRelayBlob
                {
                    PublicationId = publication.Id,
                    Digest = "sha256:" + new string('c', 64),
                    SizeBytes = 10,
                    MediaType = "application/vnd.oci.image.layer.v1.tar",
                    ObjectKey = objectKey,
                    UploadId = "multipart-active",
                    MultipartCompleted = false,
                    ImportState = ImagePublicationRelayBlobState.Pending
                }
            ]
        };
        db.Organizations.Add(org);
        db.Apps.Add(app);
        db.ImagePublications.Add(publication);
        db.ImagePublicationRelayPlans.Add(plan);
        await db.SaveChangesAsync();

        var options = new RegistryOptions
        {
            Enabled = true,
            Relay =
            {
                Enabled = true,
                Prefix = "selfrun-relay/",
                ObjectMaxAge = TimeSpan.FromHours(24),
                UrlLifetime = TimeSpan.FromMinutes(30)
            }
        };
        var option = Options.Create(options);
        var storage = new RelayStorage(objectKey, "multipart-active", now.AddHours(-25));
        var registry = new RegistryClient(
            new HttpClient(new NeverCalledHandler()),
            option,
            new RegistryTokens(option, clock),
            clock);
        var audit = new AuditEventService(db, ids, clock);
        var publications = new ImagePublicationService(
            db,
            option,
            new ImageBuildTargetService(db, option, Options.Create(new ProviderPlanOptions())),
            new ImagePublicationLifecycleService(ids, clock),
            registry,
            new ControlPlaneAuthorization(db),
            ids,
            clock,
            audit,
            storage);
        var maintenance = new RegistryMaintenanceService(
            db,
            publications,
            registry,
            clock,
            option,
            storage);

        await maintenance.SweepRelayAsync(default);

        Assert.Contains(objectKey, storage.Objects.Keys);
        Assert.Single(storage.MultipartUploads);
        Assert.Empty(storage.DeletedPrefixes);
        Assert.Equal(0, storage.AbortCount);
    }

    private sealed class LastKnownOnlyResolver(RegistryOptions options, IImageRelayStorage storage) : IImageRelayResolver
    {
        public Task<ResolvedImageRelay?> ResolveAsync(CancellationToken ct) => Task.FromResult<ResolvedImageRelay?>(null);

        public Task<ResolvedImageRelay?> ResolveLastKnownAsync(CancellationToken ct) =>
            Task.FromResult<ResolvedImageRelay?>(new(ImageRelayStorageSettingsProvider.InstallerSettings(options)! with
            {
                Source = ImageRelaySources.Cloudflare
            }, storage));
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class NeverCalledHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Registry request was not expected.");
    }

    private sealed class RelayStorage(string objectKey, string uploadId, DateTimeOffset updatedAt)
        : IImageRelayStorage
    {
        public Dictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal)
        {
            [objectKey] = [1]
        };
        public List<ImageRelayMultipartUpload> MultipartUploads { get; } =
        [
            new ImageRelayMultipartUpload(objectKey, uploadId, updatedAt)
        ];
        public List<string> DeletedPrefixes { get; } = [];
        public int AbortCount { get; private set; }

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
            AbortCount++;
            MultipartUploads.RemoveAll(x => x.Key == key && x.UploadId == uploadId);
            return Task.CompletedTask;
        }

        public Task<ImageRelayObject> GetObjectAsync(string key, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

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
                yield return new ImageRelayListedObject(key, updatedAt);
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
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ImageRelayStorageProbeResult> ProbeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ImageRelayStorageProbeResult(true, null));
    }
}
