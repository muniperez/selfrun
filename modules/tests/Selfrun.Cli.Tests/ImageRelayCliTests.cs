// SPDX-License-Identifier: MPL-2.0

using System.Formats.Tar;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Selfrun.Cli;
using Selfrun.Cli.Api;
using Selfrun.Cli.Auth;
using Selfrun.Cli.Commands;
using Selfrun.Common.Contracts;

namespace Selfrun.Tests;

public sealed class ImageRelayCliTests
{
    [Fact]
    public async Task Oci_layout_reads_target_manifest_and_verifies_each_blob()
    {
        var directory = Directory.CreateTempSubdirectory("selfrun-oci-layout-");
        try
        {
            var config = Encoding.UTF8.GetBytes("""{"architecture":"amd64","os":"linux"}""");
            var layer = Encoding.UTF8.GetBytes("compressed-layer-data");
            var configDigest = Digest(config);
            var layerDigest = Digest(layer);
            var manifest = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                schemaVersion = 2,
                mediaType = "application/vnd.oci.image.manifest.v1+json",
                config = new { mediaType = "application/vnd.oci.image.config.v1+json", digest = configDigest, size = config.Length },
                layers = new[] { new { mediaType = "application/vnd.oci.image.layer.v1.tar+gzip", digest = layerDigest, size = layer.Length } }
            }));
            var manifestDigest = Digest(manifest);
            var index = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 2,
                manifests = new[] { new
                {
                    mediaType = "application/vnd.oci.image.manifest.v1+json",
                    digest = manifestDigest,
                    size = manifest.Length,
                    platform = new { os = "linux", architecture = "amd64" }
                } }
            });
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, "index.json"), index);
            await WriteBlobAsync(directory.FullName, manifestDigest, manifest);
            await WriteBlobAsync(directory.FullName, configDigest, config);
            await WriteBlobAsync(directory.FullName, layerDigest, layer);

            var layout = await OciImageLayout.ReadAsync(directory.FullName, "linux/amd64", default);
            Assert.Equal(manifestDigest, layout.ManifestDigest);
            Assert.Equal(manifest, layout.Manifest);
            Assert.Equal(config, layout.Config);
            Assert.Equal(new ImageRelayBlobDescriptor(layerDigest, layer.Length, "application/vnd.oci.image.layer.v1.tar+gzip"), Assert.Single(layout.Layers));
            Assert.Equal(layer, await File.ReadAllBytesAsync(layout.LayerPaths[layerDigest]));

            var tampered = await File.ReadAllBytesAsync(layout.LayerPaths[layerDigest]);
            tampered[0] ^= 0xff;
            await File.WriteAllBytesAsync(layout.LayerPaths[layerDigest], tampered);
            var error = await Assert.ThrowsAsync<CliCommandException>(() => OciImageLayout.ReadAsync(directory.FullName, "linux/amd64", default));
            Assert.Contains("invalid digest", error.Message);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task Oci_export_extraction_rejects_archive_path_traversal()
    {
        var root = Directory.CreateTempSubdirectory("selfrun-oci-archive-");
        var archivePath = Path.Combine(root.FullName, "layout.tar");
        var output = Path.Combine(root.FullName, "out");
        Directory.CreateDirectory(output);
        try
        {
            await using (var stream = File.Create(archivePath))
            using (var writer = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true))
            {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "index.json")
                {
                    DataStream = new MemoryStream([1, 2])
                });
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "../outside")
                {
                    DataStream = new MemoryStream([1])
                });
            }
            var error = await Assert.ThrowsAsync<CliCommandException>(() => OciImageLayout.ExtractAsync(archivePath, output, default));
            Assert.Contains("invalid OCI image layout", error.Message);
            Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(Path.Combine(output, "index.json")));
            Assert.False(File.Exists(Path.Combine(root.FullName, "outside")));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task Multipart_upload_splits_parts_and_completes_without_authorization()
    {
        var fixture = new RelayFixture();
        await using var disposable = fixture;
        using var uploadClient = new HttpClient(fixture.UploadHandler);
        using var uploader = new ImageRelayUploader(fixture.Api, 1, uploadClient);
        var layout = fixture.CreateLayout(Encoding.UTF8.GetBytes("abcdefghijk"));
        fixture.ApiHandler.Plan = new ImageRelayPlanResponse(
            layout.ManifestDigest,
            layout.Layers.Sum(x => x.SizeBytes),
            5,
            DateTimeOffset.UtcNow.AddMinutes(20),
            [new ImageRelayBlobPlan(
                layout.Layers[0].Digest,
                11,
                false,
                null,
                "multipart-upload",
                [
                    new ImageRelayPartUrl(1, 5, "https://objects.example/one?sig=secret"),
                    new ImageRelayPartUrl(2, 5, "https://objects.example/two?sig=secret"),
                    new ImageRelayPartUrl(3, 1, "https://objects.example/three?sig=secret")
                ])]);
        fixture.ApiHandler.PublicationStatuses.Enqueue("importing");
        fixture.ApiHandler.PublicationStatuses.Enqueue("ready");

        var ready = await uploader.PublishAsync("app", "publication", layout, null, null, default);
        Assert.Equal("ready", ready.Status);
        Assert.Equal(2, fixture.ApiHandler.Requests.Count(x => x.EndsWith("/image-publications/publication", StringComparison.Ordinal)));
        Assert.Equal(1, fixture.UploadHandler.MaxActive);
        var uploaded = fixture.UploadHandler.RequestUris.Zip(fixture.UploadHandler.Bodies)
            .ToDictionary(item => item.First.Split('/').Last().Split('?')[0], item => item.Second, StringComparer.Ordinal);
        Assert.Equal(new byte[] { 97, 98, 99, 100, 101 }, uploaded["one"]);
        Assert.Equal(new byte[] { 102, 103, 104, 105, 106 }, uploaded["two"]);
        Assert.Equal(new byte[] { 107 }, uploaded["three"]);
        Assert.All(fixture.UploadHandler.AuthorizationHeaders, header => Assert.Null(header));
        var completeBody = JsonDocument.Parse(Assert.Single(fixture.ApiHandler.Bodies, x => x.Path.EndsWith("/relay/complete", StringComparison.Ordinal)).Body);
        var upload = completeBody.RootElement.GetProperty("uploads")[0];
        Assert.Equal("multipart-upload", upload.GetProperty("uploadId").GetString());
        Assert.Equal(new[] { 1, 2, 3 }, upload.GetProperty("parts").EnumerateArray().Select(x => x.GetProperty("partNumber").GetInt32()));
    }

    [Fact]
    public async Task Expired_presigned_url_refreshes_then_retries_and_refresh_body_uses_digest()
    {
        var fixture = new RelayFixture();
        await using var disposable = fixture;
        using var uploadClient = new HttpClient(fixture.UploadHandler);
        using var uploader = new ImageRelayUploader(fixture.Api, 1, uploadClient);
        var layout = fixture.CreateLayout(Encoding.UTF8.GetBytes("layer"));
        var descriptor = Assert.Single(layout.Layers);
        fixture.ApiHandler.Plan = new ImageRelayPlanResponse(
            layout.ManifestDigest,
            descriptor.SizeBytes,
            5,
            DateTimeOffset.UtcNow.AddMinutes(20),
            [new ImageRelayBlobPlan(descriptor.Digest, descriptor.SizeBytes, false, "https://objects.example/expired?sig=old", null, [])]);
        fixture.UploadHandler.Responses.Enqueue(HttpStatusCode.Forbidden);
        fixture.UploadHandler.Responses.Enqueue(HttpStatusCode.OK);
        fixture.ApiHandler.RefreshedUrl = "https://objects.example/refreshed?sig=new";

        var ready = await uploader.PublishAsync("app", "publication", layout, null, null, default);
        Assert.Equal("ready", ready.Status);
        Assert.Equal(2, fixture.UploadHandler.RequestUris.Count);
        Assert.Contains("sig=old", fixture.UploadHandler.RequestUris[0]);
        Assert.Contains("sig=new", fixture.UploadHandler.RequestUris[1]);
        Assert.All(fixture.UploadHandler.ContentTypes, type => Assert.Equal("application/vnd.oci.image.layer.v1.tar+gzip", type));
        Assert.All(fixture.UploadHandler.AuthorizationHeaders, header => Assert.Null(header));
        var refreshBody = JsonDocument.Parse(Assert.Single(fixture.ApiHandler.Bodies, x => x.Path.EndsWith("/relay/urls", StringComparison.Ordinal)).Body);
        Assert.Equal(descriptor.Digest, refreshBody.RootElement.GetProperty("blobs")[0].GetProperty("digest").GetString());
        Assert.Empty(refreshBody.RootElement.GetProperty("blobs")[0].GetProperty("partNumbers").EnumerateArray());
    }

    [Fact]
    public async Task Refreshing_one_multipart_url_does_not_extend_another_parts_expiry()
    {
        var fixture = new RelayFixture();
        await using var disposable = fixture;
        using var uploadClient = new HttpClient(fixture.UploadHandler);
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var uploader = new ImageRelayUploader(fixture.Api, 1, uploadClient, time);
        var layout = fixture.CreateLayout(Encoding.UTF8.GetBytes("ab"));
        var descriptor = Assert.Single(layout.Layers);
        fixture.ApiHandler.Plan = new ImageRelayPlanResponse(
            layout.ManifestDigest,
            descriptor.SizeBytes,
            1,
            time.GetUtcNow().AddMinutes(1),
            [new ImageRelayBlobPlan(descriptor.Digest, descriptor.SizeBytes, false, null, "multipart-upload",
            [
                new ImageRelayPartUrl(1, 1, "https://objects.example/part1?sig=old"),
                new ImageRelayPartUrl(2, 1, "https://objects.example/part2?sig=old")
            ])]);
        fixture.ApiHandler.RefreshExpiry = () => time.GetUtcNow().AddMinutes(20);
        var refreshCount = 0;
        fixture.ApiHandler.AfterRefresh = () =>
        {
            if (Interlocked.Increment(ref refreshCount) == 1) { time.Advance(TimeSpan.FromMinutes(2)); }
        };
        fixture.ApiHandler.PublicationStatuses.Enqueue("ready");

        var ready = await uploader.PublishAsync("app", "publication", layout, null, null, default);

        Assert.Equal("ready", ready.Status);
        var refreshBodies = fixture.ApiHandler.Bodies
            .Where(x => x.Path.EndsWith("/relay/urls", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, refreshBodies.Length);
        var refreshedPartNumbers = new List<int>();
        foreach (var body in refreshBodies)
        {
            using var json = JsonDocument.Parse(body.Body);
            refreshedPartNumbers.AddRange(json.RootElement.GetProperty("blobs")[0]
                .GetProperty("partNumbers").EnumerateArray().Select(number => number.GetInt32()));
        }
        Assert.Equal(new[] { 1, 2 }, refreshedPartNumbers.Order().ToArray());
    }

    [Fact]
    public async Task Repeated_object_store_failures_do_not_expose_presigned_urls()
    {
        var fixture = new RelayFixture();
        await using var disposable = fixture;
        using var uploadClient = new HttpClient(fixture.UploadHandler);
        using var uploader = new ImageRelayUploader(fixture.Api, 1, uploadClient);
        var layout = fixture.CreateLayout(Encoding.UTF8.GetBytes("layer"));
        var descriptor = Assert.Single(layout.Layers);
        fixture.ApiHandler.Plan = new ImageRelayPlanResponse(
            layout.ManifestDigest,
            descriptor.SizeBytes,
            5,
            DateTimeOffset.UtcNow.AddMinutes(20),
            [new ImageRelayBlobPlan(descriptor.Digest, descriptor.SizeBytes, false, "https://objects.example/expired?sig=private", null, [])]);
        for (var i = 0; i < 4; i++) { fixture.UploadHandler.Responses.Enqueue(HttpStatusCode.Forbidden); }

        var error = await Assert.ThrowsAsync<CliCommandException>(() => uploader.PublishAsync("app", "publication", layout, null, null, default));
        Assert.DoesNotContain("sig=", error.Message);
        Assert.DoesNotContain("objects.example", error.Message);
    }

    private static async Task WriteBlobAsync(string root, string digest, byte[] bytes)
    {
        var path = Path.Combine(root, "blobs", "sha256", digest[7..]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes);
    }

    private static string Digest(byte[] bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private readonly object _lock = new();
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock) { return _now; }
        }

        public void Advance(TimeSpan duration)
        {
            lock (_lock) { _now += duration; }
        }
    }

    private sealed class RelayFixture : IAsyncDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("selfrun-relay-upload-");
        private readonly HttpClient _apiHttp;
        public RelayApiHandler ApiHandler { get; } = new();
        public RecordingUploadHandler UploadHandler { get; } = new();
        public SelfrunApiClient Api { get; }

        public RelayFixture()
        {
            var environment = CliEnvironment.ForTests("https://api.example", _directory.FullName);
            var tokens = new TokenStore(environment);
            tokens.SaveToken("test");
            _apiHttp = new HttpClient(ApiHandler);
            Api = new SelfrunApiClient(environment, tokens, _apiHttp);
        }

        public OciImageLayout CreateLayout(byte[] layer)
        {
            var config = Encoding.UTF8.GetBytes("{}");
            var manifest = Encoding.UTF8.GetBytes("{}");
            var digest = Digest(layer);
            var path = Path.Combine(_directory.FullName, digest[7..]);
            File.WriteAllBytes(path, layer);
            return new OciImageLayout(manifest, config, Digest(manifest),
                [new ImageRelayBlobDescriptor(digest, layer.Length, "application/vnd.oci.image.layer.v1.tar+gzip")],
                new Dictionary<string, string>(StringComparer.Ordinal) { [digest] = path });
        }

        public ValueTask DisposeAsync()
        {
            _apiHttp.Dispose();
            _directory.Delete(true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RelayApiHandler : HttpMessageHandler
    {
        public ImageRelayPlanResponse Plan { get; set; } = new("", 0, 5, DateTimeOffset.UtcNow.AddMinutes(20), []);
        public string RefreshedUrl { get; set; } = "https://objects.example/refreshed?sig=new";
        public Func<DateTimeOffset>? RefreshExpiry { get; set; }
        public Action? AfterRefresh { get; set; }
        public List<(string Path, string Body)> Bodies { get; } = [];
        public List<string> Requests { get; } = [];
        public Queue<string> PublicationStatuses { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Bodies.Add((path, body));
            object response = path switch
            {
                "/api/environments/app/image-publications/publication/relay" => Plan,
                "/api/environments/app/image-publications/publication/relay/urls" => CreateRefreshResponse(body),
                "/api/environments/app/image-publications/publication/relay/complete" =>
                    new CompleteImageRelayResponse(Plan.ManifestDigest, "importing"),
                "/api/environments/app/image-publications/publication" =>
                    Publication(PublicationStatuses.Count == 0 ? "ready" : PublicationStatuses.Dequeue(), Plan.ManifestDigest),
                _ => throw new InvalidOperationException($"Unexpected API request: {request.Method} {path}")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
        }

        private RefreshImageRelayUrlsResponse CreateRefreshResponse(string body)
        {
            using var request = JsonDocument.Parse(body);
            var blobRequest = request.RootElement.GetProperty("blobs")[0];
            var digest = blobRequest.GetProperty("digest").GetString()!;
            var partNumbers = blobRequest.GetProperty("partNumbers").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            var plan = Plan.Blobs.Single(x => x.Digest == digest);
            var parts = partNumbers.Select(number =>
            {
                var part = plan.Parts.Single(x => x.PartNumber == number);
                return new ImageRelayPartUrl(number, part.SizeBytes, $"https://objects.example/part{number}?sig=new");
            }).ToArray();
            var response = new RefreshImageRelayUrlsResponse(
                RefreshExpiry?.Invoke() ?? DateTimeOffset.UtcNow.AddMinutes(20),
                [new ImageRelayBlobUrlsResponse(digest, partNumbers.Length == 0 ? RefreshedUrl : null, parts)]);
            AfterRefresh?.Invoke();
            return response;
        }

        private static ImagePublicationResponse Publication(string status, string manifestDigest) =>
            new("publication", "app", "web", status, "repo", "tag", new ImageBuildTarget("v1", "linux/amd64"),
                new string('a', 64), manifestDigest, 11, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1), null,
                ImagePublicationTransports.Relay);
    }

    private sealed class RecordingUploadHandler : HttpMessageHandler
    {
        private int _active;
        public int MaxActive { get; private set; }
        public List<byte[]> Bodies { get; } = [];
        public List<string> RequestUris { get; } = [];
        public List<string?> ContentTypes { get; } = [];
        public List<AuthenticationHeaderValue?> AuthorizationHeaders { get; } = [];
        public Queue<HttpStatusCode> Responses { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var active = Interlocked.Increment(ref _active);
            MaxActive = Math.Max(MaxActive, active);
            try
            {
                Assert.Equal(HttpMethod.Put, request.Method);
                RequestUris.Add(request.RequestUri!.ToString());
                AuthorizationHeaders.Add(request.Headers.Authorization);
                var content = request.Content!;
                ContentTypes.Add(content.Headers.ContentType?.MediaType);
                var declaredLength = content.Headers.ContentLength;
                var bytes = await content.ReadAsByteArrayAsync(ct);
                Assert.Equal((long)bytes.Length, declaredLength);
                Bodies.Add(bytes);
                await Task.Delay(10, ct);
                var status = Responses.Count == 0 ? HttpStatusCode.OK : Responses.Dequeue();
                var response = new HttpResponseMessage(status);
                if (status == HttpStatusCode.OK) { response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"part-etag\""); }
                return response;
            }
            finally { Interlocked.Decrement(ref _active); }
        }
    }
}
