using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Options;
using Selfrun.Common.Contracts;

namespace Selfrun.Common.Registry;

public sealed class S3ImageRelayStorage : IImageRelayStorage, IDisposable
{
    private readonly RegistryOptions _options;
    private readonly Lazy<IAmazonS3> _client;

    public S3ImageRelayStorage(IOptions<RegistryOptions> options)
        : this(options.Value, new Lazy<IAmazonS3>(() => CreateClient(options.Value))) { }

    public S3ImageRelayStorage(RegistryOptions options, IAmazonS3 client)
        : this(options, new Lazy<IAmazonS3>(() => client)) { }

    private S3ImageRelayStorage(RegistryOptions options, Lazy<IAmazonS3> client)
    {
        _options = options;
        _client = client;
    }

    public string CreatePresignedPutUrl(
        string key,
        string contentType,
        long contentLength,
        TimeSpan lifetime
    )
    {
        ValidatePresignInputs(key, lifetime);
        if (contentLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(contentLength));
        }
        return Client.GetPreSignedURL(
            new GetPreSignedUrlRequest
            {
                BucketName = _options.Relay.Bucket,
                Key = key,
                Verb = HttpVerb.PUT,
                ContentType = contentType,
                Expires = DateTime.UtcNow.Add(lifetime),
                Headers =
                {
                    ["Content-Length"] = contentLength.ToString(CultureInfo.InvariantCulture),
                },
            }
        );
    }

    public async Task<string> BeginMultipartUploadAsync(
        string key,
        string contentType,
        CancellationToken cancellationToken
    )
    {
        var response = await Client.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest
            {
                BucketName = _options.Relay.Bucket,
                Key = key,
                ContentType = contentType,
            },
            cancellationToken
        );
        return response.UploadId;
    }

    public string CreatePresignedPartUrl(
        string key,
        string uploadId,
        int partNumber,
        long contentLength,
        TimeSpan lifetime
    )
    {
        ValidatePresignInputs(key, lifetime);
        if (string.IsNullOrWhiteSpace(uploadId))
        {
            throw new ArgumentException("Upload ID is required.", nameof(uploadId));
        }
        if (partNumber is < 1 or > 10_000)
        {
            throw new ArgumentOutOfRangeException(nameof(partNumber));
        }
        if (contentLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(contentLength));
        }
        return Client.GetPreSignedURL(
            new GetPreSignedUrlRequest
            {
                BucketName = _options.Relay.Bucket,
                Key = key,
                Verb = HttpVerb.PUT,
                UploadId = uploadId,
                PartNumber = partNumber,
                Expires = DateTime.UtcNow.Add(lifetime),
                Headers =
                {
                    ["Content-Length"] = contentLength.ToString(CultureInfo.InvariantCulture),
                },
            }
        );
    }

    public async Task CompleteMultipartUploadAsync(
        string key,
        string uploadId,
        IReadOnlyList<ImageRelayCompletedPart> parts,
        CancellationToken cancellationToken
    )
    {
        if (parts.Count == 0)
        {
            throw new ArgumentException("At least one completed part is required.", nameof(parts));
        }
        await Client.CompleteMultipartUploadAsync(
            new CompleteMultipartUploadRequest
            {
                BucketName = _options.Relay.Bucket,
                Key = key,
                UploadId = uploadId,
                PartETags = parts.Select(part => new PartETag(part.PartNumber, part.ETag)).ToList(),
            },
            cancellationToken
        );
    }

    public async Task AbortMultipartUploadAsync(
        string key,
        string uploadId,
        CancellationToken cancellationToken
    )
    {
        await Client.AbortMultipartUploadAsync(
            new AbortMultipartUploadRequest
            {
                BucketName = _options.Relay.Bucket,
                Key = key,
                UploadId = uploadId,
            },
            cancellationToken
        );
    }

    public async Task<ImageRelayObject> GetObjectAsync(
        string key,
        CancellationToken cancellationToken
    )
    {
        var response = await Client.GetObjectAsync(_options.Relay.Bucket, key, cancellationToken);
        return new ImageRelayObject(response.ResponseStream, response.ContentLength, response);
    }

    public async Task DeleteObjectAsync(string key, CancellationToken cancellationToken)
    {
        await Client.DeleteObjectAsync(_options.Relay.Bucket, key, cancellationToken);
    }

    public async IAsyncEnumerable<string> ListObjectsByPrefixAsync(
        string prefix,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        string? continuationToken = null;
        do
        {
            var response = await Client.ListObjectsV2Async(
                new ListObjectsV2Request
                {
                    BucketName = _options.Relay.Bucket,
                    Prefix = prefix,
                    ContinuationToken = continuationToken,
                },
                cancellationToken
            );
            foreach (var item in response.S3Objects)
            {
                yield return item.Key;
            }
            continuationToken =
                response.IsTruncated == true ? response.NextContinuationToken : null;
        } while (continuationToken is not null);
    }

    public async Task DeleteObjectsByPrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        var batch = new List<KeyVersion>(1000);
        await foreach (var key in ListObjectsByPrefixAsync(prefix, cancellationToken))
        {
            batch.Add(new KeyVersion { Key = key });
            if (batch.Count == 1000)
            {
                await DeleteBatchAsync(batch, cancellationToken);
                batch.Clear();
            }
        }
        if (batch.Count != 0)
        {
            await DeleteBatchAsync(batch, cancellationToken);
        }
    }

    public async Task<ImageRelayStorageProbeResult> ProbeAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled || !_options.Relay.Enabled)
        {
            return new ImageRelayStorageProbeResult(false, "relay_disabled");
        }

        var key = $"{_options.Relay.Prefix.TrimEnd('/')}/.canary/{Guid.NewGuid():N}";
        var canary = Encoding.UTF8.GetBytes("selfrun-relay-canary");
        var written = false;
        try
        {
            await Client.PutObjectAsync(
                new PutObjectRequest
                {
                    BucketName = _options.Relay.Bucket,
                    Key = key,
                    ContentType = "text/plain",
                    InputStream = new MemoryStream(canary),
                    AutoCloseStream = true,
                },
                cancellationToken
            );
            written = true;

            using var response = await Client.GetObjectAsync(
                _options.Relay.Bucket,
                key,
                cancellationToken
            );
            using var content = new MemoryStream();
            await response.ResponseStream.CopyToAsync(content, cancellationToken);
            var matches = CryptographicOperations.FixedTimeEquals(content.ToArray(), canary);
            await Client.DeleteObjectAsync(_options.Relay.Bucket, key, cancellationToken);
            written = false;
            return matches
                ? new ImageRelayStorageProbeResult(true, null)
                : new ImageRelayStorageProbeResult(false, "relay_probe_content_mismatch");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (written)
                {
                    await Client.DeleteObjectAsync(
                        _options.Relay.Bucket,
                        key,
                        CancellationToken.None
                    );
                }
            }
            catch { }
            throw;
        }
        catch
        {
            try
            {
                if (written)
                {
                    await Client.DeleteObjectAsync(_options.Relay.Bucket, key, cancellationToken);
                }
            }
            catch { }
            return new ImageRelayStorageProbeResult(false, "relay_probe_failed");
        }
    }

    public void Dispose()
    {
        if (_client.IsValueCreated)
        {
            _client.Value.Dispose();
        }
    }

    private async Task DeleteBatchAsync(List<KeyVersion> keys, CancellationToken cancellationToken)
    {
        await Client.DeleteObjectsAsync(
            new DeleteObjectsRequest { BucketName = _options.Relay.Bucket, Objects = keys },
            cancellationToken
        );
    }

    private void ValidatePresignInputs(string key, TimeSpan lifetime)
    {
        if (string.IsNullOrWhiteSpace(key) || key.StartsWith('/'))
        {
            throw new ArgumentException("A bucket-relative object key is required.", nameof(key));
        }
        if (
            lifetime <= TimeSpan.Zero
            || lifetime > _options.Relay.UrlLifetime
            || lifetime > TimeSpan.FromHours(2)
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(lifetime),
                "Presigned URL lifetime exceeds the configured limit."
            );
        }
    }

    private IAmazonS3 Client
    {
        get
        {
            if (!_options.Enabled || !_options.Relay.Enabled)
            {
                throw new InvalidOperationException("Image relay storage is not enabled.");
            }
            return _client.Value;
        }
    }

    private static IAmazonS3 CreateClient(RegistryOptions options)
    {
        var relay = options.Relay;
        var credentials = new BasicAWSCredentials(
            ReadSecret(relay.AccessKeyIdFile),
            ReadSecret(relay.SecretAccessKeyFile)
        );
        return new AmazonS3Client(
            credentials,
            new AmazonS3Config
            {
                ServiceURL = relay.Endpoint,
                AuthenticationRegion = relay.Region,
                ForcePathStyle = true,
            }
        );
    }

    private static string ReadSecret(string path)
    {
        var value = File.ReadAllText(path).Trim();
        if (value.Length == 0)
        {
            throw new InvalidOperationException("Relay credential secret file is empty.");
        }
        return value;
    }
}
