using Selfrun.Common.Contracts;

namespace Selfrun.Common.Registry;

public sealed record ImageRelayStorageProbeResult(bool Available, string? FailureCode);

public sealed record ImageRelayListedObject(string Key, DateTimeOffset? LastModified);

public sealed record ImageRelayMultipartUpload(
    string Key,
    string UploadId,
    DateTimeOffset? InitiatedAt
);

public sealed class ImageRelayObject(Stream content, long contentLength, IDisposable owner)
    : IAsyncDisposable
{
    public Stream Content { get; } = content;
    public long ContentLength { get; } = contentLength;

    public ValueTask DisposeAsync()
    {
        Content.Dispose();
        owner.Dispose();
        return ValueTask.CompletedTask;
    }
}

public interface IImageRelayStorage
{
    string CreatePresignedPutUrl(
        string key,
        string contentType,
        long contentLength,
        TimeSpan lifetime
    );
    Task<string> BeginMultipartUploadAsync(
        string key,
        string contentType,
        CancellationToken cancellationToken
    );
    string CreatePresignedPartUrl(
        string key,
        string uploadId,
        int partNumber,
        long contentLength,
        TimeSpan lifetime
    );
    Task CompleteMultipartUploadAsync(
        string key,
        string uploadId,
        IReadOnlyList<ImageRelayCompletedPart> parts,
        CancellationToken cancellationToken
    );
    Task AbortMultipartUploadAsync(
        string key,
        string uploadId,
        CancellationToken cancellationToken
    );
    Task<long?> GetObjectContentLengthAsync(string key, CancellationToken cancellationToken);
    Task<ImageRelayObject> GetObjectAsync(string key, CancellationToken cancellationToken);
    Task DeleteObjectAsync(string key, CancellationToken cancellationToken);
    IAsyncEnumerable<ImageRelayListedObject> ListObjectsByPrefixAsync(
        string prefix,
        CancellationToken cancellationToken
    );
    Task DeleteObjectsByPrefixAsync(string prefix, CancellationToken cancellationToken);
    IAsyncEnumerable<ImageRelayMultipartUpload> ListMultipartUploadsByPrefixAsync(
        string prefix,
        CancellationToken cancellationToken
    );
    Task<int> AbortMultipartUploadsByPrefixAsync(
        string prefix,
        DateTimeOffset initiatedBefore,
        CancellationToken cancellationToken
    );
    Task<ImageRelayStorageProbeResult> ProbeAsync(CancellationToken cancellationToken);
}
