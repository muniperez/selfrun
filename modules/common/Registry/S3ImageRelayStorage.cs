using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Selfrun.Common.Contracts;

namespace Selfrun.Common.Registry;

public sealed class S3ImageRelayStorage : IImageRelayStorage, IDisposable
{
    private readonly RegistryOptions _options;
    private readonly Lazy<IAmazonS3> _client;
    private readonly ILogger<S3ImageRelayStorage>? _logger;

    public S3ImageRelayStorage(
        IOptions<RegistryOptions> options,
        ILogger<S3ImageRelayStorage>? logger = null
    )
        : this(options.Value, new Lazy<IAmazonS3>(() => CreateClient(options.Value)), logger) { }

    public S3ImageRelayStorage(
        RegistryOptions options,
        IAmazonS3 client,
        ILogger<S3ImageRelayStorage>? logger = null
    )
        : this(options, new Lazy<IAmazonS3>(() => client), logger) { }

    private S3ImageRelayStorage(
        RegistryOptions options,
        Lazy<IAmazonS3> client,
        ILogger<S3ImageRelayStorage>? logger
    )
    {
        _options = options;
        _client = client;
        _logger = logger;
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

    public async Task<long?> GetObjectContentLengthAsync(
        string key,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var response = await Client.GetObjectMetadataAsync(
                _options.Relay.Bucket,
                key,
                cancellationToken
            );
            return response.ContentLength;
        }
        catch (AmazonS3Exception exception) when (
            exception.StatusCode == HttpStatusCode.NotFound
            || string.Equals(exception.ErrorCode, "NoSuchKey", StringComparison.Ordinal)
        )
        {
            return null;
        }
    }

    public async Task DeleteObjectAsync(string key, CancellationToken cancellationToken)
    {
        await Client.DeleteObjectAsync(_options.Relay.Bucket, key, cancellationToken);
    }

    public async IAsyncEnumerable<ImageRelayListedObject> ListObjectsByPrefixAsync(
        string prefix,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        ValidatePrefix(prefix);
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
            foreach (var item in response.S3Objects ?? [])
            {
                yield return new ImageRelayListedObject(item.Key, Utc(item.LastModified));
            }
            continuationToken =
                response.IsTruncated == true ? response.NextContinuationToken : null;
        } while (continuationToken is not null);
    }

    public async Task DeleteObjectsByPrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        var batch = new List<KeyVersion>(1000);
        var deletedObjectCount = 0;
        await foreach (var item in ListObjectsByPrefixAsync(prefix, cancellationToken))
        {
            batch.Add(new KeyVersion { Key = item.Key });
            if (batch.Count == 1000)
            {
                await DeleteBatchAsync(batch, cancellationToken);
                deletedObjectCount += batch.Count;
                batch.Clear();
            }
        }
        if (batch.Count != 0)
        {
            await DeleteBatchAsync(batch, cancellationToken);
            deletedObjectCount += batch.Count;
        }
        _logger?.LogInformation(
            "Deleted {ObjectCount} relay objects by configured prefix.",
            deletedObjectCount);
    }

    public async IAsyncEnumerable<ImageRelayMultipartUpload> ListMultipartUploadsByPrefixAsync(
        string prefix,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        ValidatePrefix(prefix);
        string? keyMarker = null;
        string? uploadIdMarker = null;
        do
        {
            var response = await Client.ListMultipartUploadsAsync(
                new ListMultipartUploadsRequest
                {
                    BucketName = _options.Relay.Bucket,
                    Prefix = prefix,
                    KeyMarker = keyMarker,
                    UploadIdMarker = uploadIdMarker,
                },
                cancellationToken
            );
            foreach (var upload in response.MultipartUploads ?? [])
            {
                yield return new ImageRelayMultipartUpload(
                    upload.Key,
                    upload.UploadId,
                    Utc(upload.Initiated)
                );
            }

            if (response.IsTruncated == true)
            {
                var nextKeyMarker = response.NextKeyMarker;
                var nextUploadIdMarker = response.NextUploadIdMarker;
                if (
                    nextKeyMarker is null && nextUploadIdMarker is null
                    || nextKeyMarker == keyMarker && nextUploadIdMarker == uploadIdMarker
                )
                {
                    throw new InvalidOperationException(
                        "Relay multipart listing returned no next-page marker."
                    );
                }
                keyMarker = nextKeyMarker;
                uploadIdMarker = nextUploadIdMarker;
            }
            else
            {
                keyMarker = null;
                uploadIdMarker = null;
            }
        } while (keyMarker is not null || uploadIdMarker is not null);
    }

    public async Task<int> AbortMultipartUploadsByPrefixAsync(
        string prefix,
        DateTimeOffset initiatedBefore,
        CancellationToken cancellationToken
    )
    {
        var aborted = 0;
        await foreach (var upload in ListMultipartUploadsByPrefixAsync(prefix, cancellationToken))
        {
            if (upload.InitiatedAt is { } initiatedAt && initiatedAt <= initiatedBefore)
            {
                await AbortMultipartUploadAsync(upload.Key, upload.UploadId, cancellationToken);
                aborted++;
            }
        }
        return aborted;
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
                    // R2 rejects the SDK's chunked signing for this fixed-length PUT.
                    UseChunkEncoding = false,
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
            throw;
        }
        catch (Exception exception) when (IsExpectedStorageFailure(exception))
        {
            _logger?.LogWarning(
                "S3 relay canary probe failed ({FailureType}).",
                exception.GetType().Name
            );
            return new ImageRelayStorageProbeResult(false, "relay_probe_failed");
        }
        finally
        {
            if (written)
            {
                await CleanupCanaryAsync(key);
            }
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
        var response = await Client.DeleteObjectsAsync(
            new DeleteObjectsRequest
            {
                BucketName = _options.Relay.Bucket,
                Objects = keys,
                ChecksumAlgorithm = ChecksumAlgorithm.SHA256,
            },
            cancellationToken
        );
        if (response.DeleteErrors is { Count: > 0 })
        {
            throw new InvalidOperationException("One or more relay objects failed to delete.");
        }
    }

    private async Task CleanupCanaryAsync(string key)
    {
        try
        {
            await Client.DeleteObjectAsync(_options.Relay.Bucket, key, CancellationToken.None);
        }
        catch (Exception exception) when (IsExpectedStorageFailure(exception))
        {
            _logger?.LogWarning(
                "S3 relay canary cleanup failed ({FailureType}).",
                exception.GetType().Name
            );
        }
    }

    internal static bool IsExpectedStorageFailure(Exception exception) =>
        exception
            is AmazonClientException
                or AmazonServiceException
                or HttpRequestException
                or SocketException
                or IOException
                or TimeoutException
                or OperationCanceledException;

    internal static bool IsExpectedRelayNetworkFailure(Exception exception)
    {
        if (IsNetworkFailure(exception))
        {
            return true;
        }

        if (exception is AmazonS3Exception s3Exception)
        {
            return s3Exception.StatusCode is HttpStatusCode.RequestTimeout
                or HttpStatusCode.TooManyRequests
                || (int)s3Exception.StatusCode >= 500
                || string.Equals(s3Exception.ErrorCode, "NoSuchUpload", StringComparison.Ordinal);
        }

        return exception is AmazonClientException clientException
            && HasNetworkFailureInnerException(clientException.InnerException);
    }

    private static bool HasNetworkFailureInnerException(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (IsNetworkFailure(current))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsNetworkFailure(Exception exception) =>
        exception is HttpRequestException or SocketException or TimeoutException
            || (exception is IOException
                and not FileNotFoundException
                and not DirectoryNotFoundException);

    private static DateTimeOffset? Utc(DateTime? timestamp) =>
        timestamp is null ? null
        : timestamp.Value.Kind == DateTimeKind.Utc ? new DateTimeOffset(timestamp.Value)
        : timestamp.Value.Kind == DateTimeKind.Local
            ? new DateTimeOffset(timestamp.Value.ToUniversalTime())
        : new DateTimeOffset(DateTime.SpecifyKind(timestamp.Value, DateTimeKind.Utc));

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

    private static void ValidatePrefix(string prefix)
    {
        if (
            string.IsNullOrWhiteSpace(prefix)
            || prefix.StartsWith('/')
            || prefix.Contains('\\')
            || prefix.Any(char.IsControl)
            || prefix.Split('/').Any(segment => segment == "..")
        )
        {
            throw new ArgumentException(
                "Relay storage prefix must be bucket-relative and non-empty.",
                nameof(prefix)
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

    /// <summary>Registry options equivalent to resolved relay settings, for a storage bound to them.</summary>
    public static RegistryOptions OptionsFor(ImageRelayStorageSettings settings) => new()
    {
        Enabled = true,
        Relay = new RegistryRelayOptions
        {
            Enabled = true,
            AllowInsecureLoopback = settings.AllowInsecureLoopback,
            Endpoint = settings.Endpoint,
            Region = settings.Region,
            Bucket = settings.Bucket,
            Prefix = settings.Prefix,
            PartSizeBytes = settings.PartSizeBytes,
            UrlLifetime = settings.UrlLifetime,
            ObjectMaxAge = settings.ObjectMaxAge,
        },
    };

    internal static string ReadSecret(string path)
    {
        var value = File.ReadAllText(path).Trim();
        if (value.Length == 0)
        {
            throw new InvalidOperationException("Relay credential secret file is empty.");
        }
        return value;
    }
}
