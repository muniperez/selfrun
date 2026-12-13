using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Selfrun.Common.Contracts;
using Selfrun.Common.Services;
using Selfrun.Common.Validation;

namespace Selfrun.Common.Registry;

public sealed class RegistryClient(HttpClient http, IOptions<RegistryOptions> options, RegistryTokens tokens, TimeProvider clock)
{
    private readonly RegistryOptions _options = options.Value;

    public async Task PingAsync(CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, "/v2/", "maintenance");
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }

    public HttpRequestMessage Request(HttpMethod method, string path, string repository, bool write = false)
    {
        var request = new HttpRequestMessage(method, new Uri(new Uri(_options.BackendUrl.TrimEnd('/') + "/"), path.TrimStart('/')));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.Issue("selfrun-internal", repository, write, clock.GetUtcNow().AddMinutes(5), delete: method == HttpMethod.Delete));
        request.Headers.TryAddWithoutValidation("Accept", RegistryImageValidator.OciManifest + ", " + RegistryImageValidator.DockerManifest);
        return request;
    }

    public async Task<bool> BlobExistsAsync(string repository, string digest, long expectedSize, CancellationToken ct)
    {
        if (!ValidRepository(repository) || !ImagePublicationValidation.IsDigest(digest) || expectedSize < 0)
        {
            throw new RegistryImageValidationException(ImagePublicationErrors.Unsupported, "Registry blob identity is invalid.");
        }

        using var request = Request(HttpMethod.Head, $"/v2/{repository}/blobs/{digest}", repository);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) { return false; }
        if (response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentLength == expectedSize) { return true; }
        if (response.StatusCode == HttpStatusCode.OK)
        {
            throw new RegistryImageValidationException(ImagePublicationErrors.Incomplete, "Registry blob has an incorrect size.");
        }
        throw new RegistryImageValidationException(ImagePublicationErrors.RegistryUnavailable, "Registry blob lookup failed.");
    }

    public async Task PushBlobAsync(
        string repository,
        string digest,
        long expectedSize,
        Stream content,
        CancellationToken ct)
    {
        if (!ValidRepository(repository) || !ImagePublicationValidation.IsDigest(digest) || expectedSize < 0)
        {
            throw new RegistryImageValidationException(ImagePublicationErrors.Unsupported, "Registry blob identity is invalid.");
        }

        Uri upload;
        using (var start = Request(HttpMethod.Post, $"/v2/{repository}/blobs/uploads/", repository, write: true))
        using (var started = await http.SendAsync(start, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            if (started.StatusCode != HttpStatusCode.Accepted || started.Headers.Location is null)
            {
                throw new RegistryImageValidationException(ImagePublicationErrors.RegistryUnavailable, "Registry blob upload could not be started.");
            }

            upload = ValidateUploadLocation(started.Headers.Location, repository);
        }

        var uploadPath = upload.PathAndQuery + (upload.Query.Length == 0 ? "?" : "&") + "digest=" + Uri.EscapeDataString(digest);
        var completed = false;
        try
        {
            using var request = Request(HttpMethod.Put, uploadPath, repository, write: true);
            using var body = new DigestVerifyingContent(content, expectedSize, digest);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Content = body;
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!body.Verified)
            {
                throw new RegistryImageValidationException(
                    ImagePublicationErrors.RegistryUnavailable,
                    "Registry did not consume the complete relay blob.");
            }
            if (response.StatusCode != HttpStatusCode.Created && response.StatusCode != HttpStatusCode.Accepted)
            {
                throw new RegistryImageValidationException(ImagePublicationErrors.RegistryUnavailable, "Registry blob import failed.");
            }
            if (response.Headers.TryGetValues("Docker-Content-Digest", out var digests)
                && !string.Equals(digests.FirstOrDefault(), digest, StringComparison.Ordinal))
            {
                throw new RegistryImageValidationException("image_relay_digest_mismatch", "Registry returned a different blob digest.");
            }
            completed = true;
        }
        finally
        {
            if (!completed)
            {
                await TryAbortUploadAsync(upload, repository);
            }
        }
    }

    public async Task PushManifestAsync(
        string repository,
        string digest,
        string mediaType,
        ReadOnlyMemory<byte> manifest,
        CancellationToken ct)
    {
        if (!ValidRepository(repository) || !ImagePublicationValidation.IsDigest(digest))
        {
            throw new RegistryImageValidationException(ImagePublicationErrors.Unsupported, "Registry manifest identity is invalid.");
        }
        if (mediaType is not (RegistryImageValidator.OciManifest or RegistryImageValidator.DockerManifest))
        {
            throw new RegistryImageValidationException(ImagePublicationErrors.Unsupported, "Registry manifest media type is unsupported.");
        }
        if (manifest.Length == 0 || RegistryImageValidator.Digest(manifest.Span) != digest)
        {
            throw new RegistryImageValidationException("image_relay_digest_mismatch", "Relay manifest digest or size does not match its descriptor.");
        }

        using var request = Request(HttpMethod.Put, $"/v2/{repository}/manifests/{digest}", repository, write: true);
        request.Content = new ByteArrayContent(manifest.ToArray());
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new RegistryImageValidationException(ImagePublicationErrors.RegistryUnavailable, "Registry manifest import failed.");
        }
        if (response.Headers.TryGetValues("Docker-Content-Digest", out var digests)
            && !string.Equals(digests.FirstOrDefault(), digest, StringComparison.Ordinal))
        {
            throw new RegistryImageValidationException("image_relay_digest_mismatch", "Registry returned a different manifest digest.");
        }
    }

    public async Task DeleteAsync(string repository, string kind, string identity, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Delete, $"/v2/{repository}/{kind}/{identity}", repository, true);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
        { throw new RegistryImageValidationException(ImagePublicationErrors.RegistryUnavailable, "Registry cleanup failed; writes remain fenced."); }
    }

    public async Task<byte[]> ReadAsync(string repository, string kind, string identity, int limit, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, $"/v2/{repository}/{kind}/{identity}", repository);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new RegistryImageValidationException(ImagePublicationErrors.Incomplete, "Registry image content is unavailable.");
        }
        if (!response.IsSuccessStatusCode)
        {
            throw new RegistryImageValidationException(ImagePublicationErrors.RegistryUnavailable, "Registry image content could not be read.");
        }
        if (response.Content.Headers.ContentLength > limit) { throw new RegistryImageValidationException(ImagePublicationErrors.Unsupported, "Registry document exceeds its limit."); }
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[65536];
        int count;
        while ((count = await input.ReadAsync(buffer, ct)) > 0)
        {
            if (output.Length + count > limit) { throw new RegistryImageValidationException(ImagePublicationErrors.Unsupported, "Registry document exceeds its limit."); }
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    public async Task<(VerifiedRegistryImage Image, byte[] Manifest, byte[] Config)> VerifyAsync(string repository, string digest, string platform, CancellationToken ct)
    {
        if (!ImagePublicationValidation.IsDigest(digest)) { throw new RegistryImageValidationException(ImagePublicationErrors.Unsupported, "Invalid image digest."); }
        var manifest = await ReadAsync(repository, "manifests", digest, ImagePublicationValidation.MaxManifestBytes, ct);
        using var document = JsonDocument.Parse(manifest, new JsonDocumentOptions { MaxDepth = 32 });
        var configDigest = document.RootElement.GetProperty("config").GetProperty("digest").GetString();
        if (!ImagePublicationValidation.IsDigest(configDigest)) { throw new RegistryImageValidationException(ImagePublicationErrors.Unsupported, "Invalid config digest."); }
        var config = await ReadAsync(repository, "blobs", configDigest!, ImagePublicationValidation.MaxConfigBytes, ct);
        var image = RegistryImageValidator.Verify(manifest, config, digest, platform);
        foreach (var layer in image.Layers.DistinctBy(x => x.Digest))
        {
            using var request = Request(HttpMethod.Head, $"/v2/{repository}/blobs/{layer.Digest}", repository);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength != layer.Size)
            {
                throw new RegistryImageValidationException(ImagePublicationErrors.Incomplete, "Image layer is missing or has an incorrect size.");
            }
        }
        return (image, manifest, config);
    }

    private static bool ValidRepository(string repository)
    {
        var segments = repository.Split('/');
        if (segments.Length != 6 || segments[0] != "org" || segments[2] != "app" || segments[4] != "service")
        {
            return false;
        }
        try
        {
            return ImagePublicationValidation.Repository(segments[1], segments[3], segments[5]) == repository;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private Uri ValidateUploadLocation(Uri location, string repository)
    {
        var backend = new Uri(_options.BackendUrl.TrimEnd('/') + "/");
        var upload = location.IsAbsoluteUri ? location : new Uri(backend, location);
        var expectedPrefix = $"/v2/{repository}/blobs/uploads/";
        if (upload.Scheme != backend.Scheme || upload.Authority != backend.Authority
            || !upload.AbsolutePath.StartsWith(expectedPrefix, StringComparison.Ordinal)
            || upload.AbsolutePath.Contains("..", StringComparison.Ordinal))
        {
            throw new RegistryImageValidationException(ImagePublicationErrors.RegistryUnavailable, "Registry returned an invalid blob upload location.");
        }
        return upload;
    }

    private async Task TryAbortUploadAsync(Uri upload, string repository)
    {
        try
        {
            using var request = Request(HttpMethod.Delete, upload.PathAndQuery, repository, write: true);
            using var response = await http.SendAsync(request, CancellationToken.None);
        }
        catch (Exception)
        {
        }
    }

    private sealed class DigestVerifyingContent(Stream source, long expectedSize, string expectedDigest) : HttpContent
    {
        public bool Verified { get; private set; }

        protected override bool TryComputeLength(out long length)
        {
            length = expectedSize;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            System.Net.TransportContext? context,
            CancellationToken cancellationToken)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            long total = 0;
            int count;
            while ((count = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                if (total > expectedSize - count)
                {
                    throw new RegistryImageValidationException("image_relay_size_mismatch", "Relay blob exceeds its declared size.");
                }
                total += count;
                hash.AppendData(buffer, 0, count);
                await stream.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            }

            var actualDigest = "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
            if (total != expectedSize)
            {
                throw new RegistryImageValidationException("image_relay_size_mismatch", "Relay blob size does not match its descriptor.");
            }
            if (!string.Equals(actualDigest, expectedDigest, StringComparison.Ordinal))
            {
                throw new RegistryImageValidationException("image_relay_digest_mismatch", "Relay blob digest does not match its descriptor.");
            }
            Verified = true;
        }
    }
}
