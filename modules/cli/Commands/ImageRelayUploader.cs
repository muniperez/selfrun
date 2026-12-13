// SPDX-License-Identifier: MPL-2.0

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Selfrun.Cli.Api;
using Selfrun.Common.Contracts;

namespace Selfrun.Cli.Commands;

internal sealed class ImageRelayUploader : IDisposable
{
    public const int DefaultConcurrency = 8;
    public const int MinConcurrency = 1;
    public const int MaxConcurrency = 32;

    private readonly SelfrunApiClient _api;
    private readonly HttpClient _uploadClient;
    private readonly bool _ownsClient;
    private readonly SemaphoreSlim _concurrency;
    private readonly TimeProvider _time;

    public ImageRelayUploader(SelfrunApiClient api, int concurrency, HttpClient? uploadClient = null, TimeProvider? timeProvider = null)
    {
        _api = api;
        if (concurrency is < MinConcurrency or > MaxConcurrency) { throw new ArgumentOutOfRangeException(nameof(concurrency)); }
        _concurrency = new SemaphoreSlim(concurrency, concurrency);
        _time = timeProvider ?? TimeProvider.System;
        if (uploadClient is null)
        {
            _uploadClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _ownsClient = true;
        }
        else
        {
            if (uploadClient.DefaultRequestHeaders.Authorization is not null ||
                uploadClient.DefaultRequestHeaders.Contains("Authorization"))
            {
                throw new ArgumentException("The presigned upload client must not have default authorization headers.", nameof(uploadClient));
            }
            _uploadClient = uploadClient;
        }
    }

    public async Task<ImagePublicationResponse> PublishAsync(
        string appId,
        string publicationId,
        OciImageLayout layout,
        Action<long, long>? progress,
        Action<string>? activity,
        CancellationToken ct)
    {
        activity?.Invoke("Planning relay upload");
        var plan = await _api.PlanImageRelayAsync(appId, publicationId,
            new PlanImageRelayRequest(layout.Manifest, layout.Config, layout.Layers), ct);
        if (!string.Equals(plan.ManifestDigest, layout.ManifestDigest, StringComparison.Ordinal))
        {
            throw new CliCommandException(CliExitCodes.ValidationError, "Selfrun returned a relay plan for a different image manifest.");
        }

        var expectedDigests = layout.Layers.Select(x => x.Digest).ToHashSet(StringComparer.Ordinal);
        if (plan.Blobs.Count != expectedDigests.Count ||
            plan.Blobs.Select(x => x.Digest).Distinct(StringComparer.Ordinal).Count() != plan.Blobs.Count ||
            plan.Blobs.Any(x => !expectedDigests.Contains(x.Digest)))
        {
            throw new CliCommandException(CliExitCodes.ValidationError, "Selfrun returned an invalid relay plan.");
        }
        var plans = plan.Blobs.ToDictionary(x => x.Digest, StringComparer.Ordinal);
        var missing = layout.Layers.Where(x => !plans.TryGetValue(x.Digest, out var item) || !item.AlreadyPresent).ToArray();
        var totalBytes = layout.Layers.Sum(x => x.SizeBytes);
        var alreadyPresentBytes = layout.Layers
            .Where(x => plans[x.Digest].AlreadyPresent)
            .Sum(x => x.SizeBytes);
        var transferred = alreadyPresentBytes;
        var lastProgress = 0L;
        var uploads = new ConcurrentDictionary<string, IReadOnlyList<ImageRelayCompletedPart>>(StringComparer.Ordinal);
        var jobs = new List<(ImageRelayBlobDescriptor Descriptor, ImageRelayBlobPlan Plan, string Path)>();
        foreach (var layer in missing)
        {
            var blobPlan = plans[layer.Digest];
            if (!layout.LayerPaths.TryGetValue(layer.Digest, out var path))
            {
                throw new CliCommandException(CliExitCodes.ValidationError, "The local OCI image is missing a planned blob.");
            }
            ValidatePlan(layer, blobPlan, plan.PartSizeBytes);
            jobs.Add((layer, blobPlan, path));
        }

        void Report(long bytes)
        {
            Interlocked.Add(ref transferred, bytes);
            var now = _time.GetTimestamp();
            if (now - Interlocked.Read(ref lastProgress) < _time.TimestampFrequency / 4) { return; }
            Interlocked.Exchange(ref lastProgress, now);
            progress?.Invoke(Math.Min(Interlocked.Read(ref transferred), totalBytes), totalBytes);
        }

        await Parallel.ForEachAsync(jobs, ct, async (job, token) =>
        {
            var state = new BlobUrlState(appId, publicationId, job.Descriptor.Digest, job.Plan, plan.UrlsExpireAt);
            if (job.Plan.PutUrl is { } putUrl)
            {
                await PutWithRetryAsync(job.Path, 0, job.Descriptor.SizeBytes, job.Descriptor.MediaType, state, null, Report, token);
                return;
            }

            var completed = new ConcurrentDictionary<int, string>();
            var offsetByPart = new Dictionary<int, (long Offset, long Size)>();
            long offset = 0;
            foreach (var part in job.Plan.Parts.OrderBy(x => x.PartNumber))
            {
                offsetByPart.Add(part.PartNumber, (offset, part.SizeBytes));
                offset += part.SizeBytes;
            }

            await Parallel.ForEachAsync(job.Plan.Parts, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = MaxConcurrency },
                async (part, partToken) =>
                {
                    var range = offsetByPart[part.PartNumber];
                    var etag = await PutWithRetryAsync(job.Path, range.Offset, range.Size, null, state, part.PartNumber, Report, partToken);
                    completed[part.PartNumber] = etag ?? throw new CliCommandException(CliExitCodes.NetworkOrApiUnavailable, "An image relay part upload did not return an ETag.");
                });
            uploads[job.Descriptor.Digest] = completed
                .OrderBy(x => x.Key)
                .Select(x => new ImageRelayCompletedPart(x.Key, x.Value))
                .ToArray();
        });

        progress?.Invoke(totalBytes, totalBytes);
        activity?.Invoke("Sealing relay upload");
        var completion = new CompleteImageRelayRequest(
            uploads.OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(entry =>
                {
                    var uploadId = plans[entry.Key].UploadId;
                    if (string.IsNullOrWhiteSpace(uploadId))
                    {
                        throw new CliCommandException(CliExitCodes.ValidationError, "Selfrun returned an invalid multipart relay plan.");
                    }
                    return new CompleteImageRelayUploadRequest(entry.Key, uploadId, entry.Value);
                })
                .ToArray());
        var sealedPublication = await _api.CompleteImageRelayAsync(appId, publicationId, completion, ct);
        if (!string.Equals(sealedPublication.ManifestDigest, layout.ManifestDigest, StringComparison.Ordinal))
        {
            throw new CliCommandException(CliExitCodes.ValidationError, "Selfrun sealed a different image manifest than the local OCI export.");
        }

        activity?.Invoke("Waiting for image import");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var publication = await _api.GetImagePublicationAsync(appId, publicationId, ct);
            switch (publication.Status)
            {
                case "ready":
                    if (!string.Equals(publication.ManifestDigest, layout.ManifestDigest, StringComparison.Ordinal))
                    {
                        throw new CliCommandException(CliExitCodes.ValidationError, "The imported image digest did not match the local OCI export.");
                    }
                    return publication;
                case "failed":
                case "expired":
                    throw new CliCommandException(CliExitCodes.DeploymentFailed,
                        $"Image relay import failed ({publication.FailureCode ?? publication.Status}).");
                case "importing":
                case "uploading":
                    if (_time.GetUtcNow() >= publication.ExpiresAt)
                    {
                        throw new CliCommandException(CliExitCodes.DeploymentFailed, "Image relay publication expired before import completed.");
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), _time, ct);
                    break;
                default:
                    throw new CliCommandException(CliExitCodes.DeploymentFailed,
                        $"Image relay publication entered an unexpected state ({publication.Status}).");
            }
        }
    }

    private async Task<string?> PutWithRetryAsync(
        string path,
        long offset,
        long size,
        string? contentType,
        BlobUrlState state,
        int? partNumber,
        Action<long>? progress,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var url = ValidatePresignedUrl(await state.GetUrlAsync(_api, _time, partNumber, forceRefresh: false, ct));
            await _concurrency.WaitAsync(ct);
            HttpResponseMessage? response = null;
            CliCommandException? sendFailure = null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, url);
                request.Content = new StreamContent(new FileSliceStream(path, offset, size, progress));
                request.Content.Headers.ContentLength = size;
                if (contentType is not null) { request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType); }
                response = await SendPresignedPutAsync(request, ct);
            }
            catch (CliCommandException ex) { sendFailure = ex; }
            finally { _concurrency.Release(); }
            if (sendFailure is not null)
            {
                if (attempt == 3) { throw sendFailure; }
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (1 << attempt)), _time, ct);
                continue;
            }

            using (response!)
            {
                if (response!.IsSuccessStatusCode)
                {
                    return partNumber is null ? null : response.Headers.ETag?.ToString();
                }

                var expired = response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized;
                if (!expired && response.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests) && (int)response.StatusCode < 500)
                {
                    throw new CliCommandException(CliExitCodes.NetworkOrApiUnavailable, "Image relay upload was rejected by the object store.");
                }
                if (expired) { await state.GetUrlAsync(_api, _time, partNumber, forceRefresh: true, ct); }
                if (attempt < 3) { await Task.Delay(TimeSpan.FromMilliseconds(250 * (1 << attempt)), _time, ct); }
            }
        }
        throw new CliCommandException(CliExitCodes.NetworkOrApiUnavailable, "Image relay upload failed after retries.");
    }

    private async Task<HttpResponseMessage> SendPresignedPutAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await _uploadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new CliCommandException(CliExitCodes.NetworkOrApiUnavailable, "Image relay upload could not reach the object store.");
        }
    }

    private static void ValidatePlan(ImageRelayBlobDescriptor descriptor, ImageRelayBlobPlan plan, long partSize)
    {
        if (plan.SizeBytes != descriptor.SizeBytes)
        {
            throw new CliCommandException(CliExitCodes.ValidationError, "Selfrun returned a relay plan with an unexpected blob size.");
        }
        if (plan.AlreadyPresent) { return; }
        if (!string.IsNullOrWhiteSpace(plan.PutUrl) && plan.UploadId is null && plan.Parts.Count == 0)
        {
            _ = ValidatePresignedUrl(plan.PutUrl);
            return;
        }
        if (string.IsNullOrWhiteSpace(plan.UploadId) || plan.Parts.Count == 0)
        {
            throw new CliCommandException(CliExitCodes.ValidationError, "Selfrun returned an invalid relay upload plan.");
        }

        var parts = plan.Parts.OrderBy(x => x.PartNumber).ToArray();
        if (parts[0].PartNumber != 1 || parts.Where((part, index) => part.PartNumber != index + 1).Any() ||
            parts.Take(parts.Length - 1).Any(part => part.SizeBytes != partSize) ||
            parts.Any(part => part.SizeBytes <= 0) ||
            parts.Sum(part => part.SizeBytes) != descriptor.SizeBytes ||
            parts.Any(part => string.IsNullOrWhiteSpace(part.Url)))
        {
            throw new CliCommandException(CliExitCodes.ValidationError, "Selfrun returned an invalid multipart relay plan.");
        }
        foreach (var part in parts) { _ = ValidatePresignedUrl(part.Url); }
    }

    private static string ValidatePresignedUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0 ||
            !(uri.Scheme == Uri.UriSchemeHttps ||
              uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
        {
            throw new CliCommandException(CliExitCodes.ValidationError, "Selfrun returned an invalid presigned upload URL.");
        }
        return url;
    }

    public void Dispose()
    {
        _concurrency.Dispose();
        if (_ownsClient) { _uploadClient.Dispose(); }
    }

    private sealed class BlobUrlState(string appId, string publicationId, string digest, ImageRelayBlobPlan plan, DateTimeOffset expiresAt)
    {
        private readonly SemaphoreSlim _refreshGate = new(1, 1);
        private readonly Dictionary<int, string> _partUrls = plan.Parts.ToDictionary(x => x.PartNumber, x => x.Url);
        private readonly Dictionary<int, DateTimeOffset> _partUrlExpiries = plan.Parts.ToDictionary(x => x.PartNumber, _ => expiresAt);
        private string? _putUrl = plan.PutUrl;
        private DateTimeOffset _putUrlExpiresAt = expiresAt;

        public async Task<string> GetUrlAsync(SelfrunApiClient api, TimeProvider time, int? partNumber, bool forceRefresh, CancellationToken ct)
        {
            await _refreshGate.WaitAsync(ct);
            try
            {
                var expiresAt = partNumber is null
                    ? _putUrlExpiresAt
                    : _partUrlExpiries.GetValueOrDefault(partNumber.Value);
                if (!forceRefresh && expiresAt > time.GetUtcNow().AddMinutes(2))
                {
                    if (partNumber is null && _putUrl is not null) { return _putUrl; }
                    if (partNumber is { } part && _partUrls.TryGetValue(part, out var existing)) { return existing; }
                }

                var partNumbers = partNumber is { } requestedPart ? new[] { requestedPart } : Array.Empty<int>();
                var response = await api.RefreshImageRelayUrlsAsync(
                    appId,
                    publicationId,
                    new RefreshImageRelayUrlsRequest([new RefreshImageRelayBlobUrlsRequest(digest, partNumbers)]), ct);
                var refreshed = response.Blobs.SingleOrDefault(x => x.Digest == digest)
                    ?? throw new CliCommandException(CliExitCodes.ValidationError, "Selfrun returned no refreshed relay URL.");
                if (partNumber is null)
                {
                    _putUrl = refreshed.PutUrl is null ? null : ValidatePresignedUrl(refreshed.PutUrl);
                    _putUrlExpiresAt = response.UrlsExpireAt;
                    return _putUrl ?? throw new CliCommandException(CliExitCodes.ValidationError, "Selfrun returned no refreshed relay URL.");
                }
                var refreshedPart = refreshed.Parts.SingleOrDefault(x => x.PartNumber == partNumber.Value)
                    ?? throw new CliCommandException(CliExitCodes.ValidationError, "Selfrun returned no refreshed multipart URL.");
                var url = ValidatePresignedUrl(refreshedPart.Url);
                _partUrls[partNumber.Value] = url;
                _partUrlExpiries[partNumber.Value] = response.UrlsExpireAt;
                return url;
            }
            finally { _refreshGate.Release(); }
        }
    }

    private sealed class FileSliceStream : Stream
    {
        private readonly FileStream _stream;
        private readonly long _length;
        private readonly Action<long>? _progress;
        private long _remaining;

        public FileSliceStream(string path, long offset, long length, Action<long>? progress)
        {
            _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            _stream.Seek(offset, SeekOrigin.Begin);
            _length = length;
            _remaining = length;
            _progress = progress;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get => _length - _remaining; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int bufferOffset, int count)
        {
            if (_remaining == 0) { return 0; }
            var read = _stream.Read(buffer, bufferOffset, (int)Math.Min(count, _remaining));
            _remaining -= read;
            if (read > 0) { _progress?.Invoke(read); }
            return read;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining == 0) { return 0; }
            var read = await _stream.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken);
            _remaining -= read;
            if (read > 0) { _progress?.Invoke(read); }
            return read;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { _stream.Dispose(); }
            base.Dispose(disposing);
        }
        public override ValueTask DisposeAsync()
        {
            return _stream.DisposeAsync();
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int bufferOffset, int count) => throw new NotSupportedException();

    }
}
