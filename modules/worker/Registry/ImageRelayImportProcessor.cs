using Amazon.S3;
using Microsoft.Extensions.Options;
using Selfrun.Common.Contracts;
using Selfrun.Common.Models;
using Selfrun.Common.Registry;
using Selfrun.Common.Services;
using Selfrun.Common.Validation;
using System.Text.Json;

namespace Selfrun.Worker.Registry;

public sealed class ImageRelayImportProcessor(
    IImagePublicationRelayRepository relayRepository,
    IImageRelayResolver relayResolver,
    RegistryClient registry,
    ImagePublicationService publications,
    IOptions<WorkerOptions> workerOptions,
    TimeProvider clock,
    ILogger<ImageRelayImportProcessor> logger)
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LeaseHeartbeatInterval = TimeSpan.FromSeconds(20);

    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        var claim = await relayRepository.ClaimNextAsync(
            workerOptions.Value.WorkerId,
            clock.GetUtcNow(),
            LeaseDuration,
            ct);
        if (claim is null)
        {
            return false;
        }

        using var heartbeatStop = new CancellationTokenSource();
        using var leaseSignal = new CancellationTokenSource();
        using var processing = CancellationTokenSource.CreateLinkedTokenSource(ct, leaseSignal.Token);
        var leaseState = new LeaseState();
        var heartbeat = RenewLeaseAsync(claim, leaseState, leaseSignal, heartbeatStop.Token);
        ImagePublicationRelayPlanSnapshot? snapshot = null;
        try
        {
            snapshot = await relayRepository.LoadClaimedSnapshotAsync(
                claim.PublicationId,
                claim.LeaseToken,
                processing.Token);
            if (snapshot is null)
            {
                return true;
            }

            if (snapshot.State == ImagePublicationRelayPlanState.CancelRequested)
            {
                await CancelAndCleanupAsync(claim, snapshot, ct);
                return true;
            }

            await publications.CheckMaintenanceAsync(processing.Token);
            ValidatePlan(snapshot);
            await ImportConfigAsync(claim, snapshot, processing.Token);

            var processedDigests = new HashSet<string>(StringComparer.Ordinal)
            {
                snapshot.ConfigDigest
            };
            foreach (var blob in snapshot.Blobs)
            {
                if (!processedDigests.Add(blob.Digest))
                {
                    continue;
                }

                await ImportLayerAsync(claim, snapshot, blob, processing.Token);
            }

            await ImportManifestAsync(claim, snapshot, processing.Token);
            var verified = await registry.VerifyAsync(
                snapshot.Repository,
                snapshot.ExpectedManifestDigest,
                snapshot.Platform,
                processing.Token);
            if (verified.Image.ManifestDigest != snapshot.ExpectedManifestDigest
                || !verified.Manifest.AsSpan().SequenceEqual(snapshot.ManifestBytes)
                || !verified.Config.AsSpan().SequenceEqual(snapshot.ConfigBytes))
            {
                throw new RelayImportFailureException(
                    "image_relay_digest_mismatch",
                    "Registry verification did not match the sealed relay image.");
            }

            var completed = await relayRepository.CompleteAsync(
                claim.PublicationId,
                claim.LeaseToken,
                verified.Image.ManifestDigest,
                processing.Token);
            switch (completed)
            {
                case ImagePublicationRelayFinishResult.Completed:
                    logger.LogInformation(
                        "Relay import completed; cleaning temporary objects for publication {PublicationId}.",
                        claim.PublicationId);
                    await CleanupRelayObjectsAsync(snapshot, ct);
                    logger.LogInformation(
                        "Relay temporary object cleanup completed for publication {PublicationId}.",
                        claim.PublicationId);
                    break;
                case ImagePublicationRelayFinishResult.CancellationRequested:
                    await CancelAndCleanupAsync(claim, snapshot, ct);
                    break;
                case ImagePublicationRelayFinishResult.LeaseLost:
                    leaseState.MarkLost();
                    break;
                case ImagePublicationRelayFinishResult.DigestMismatch:
                    await FailAndCleanupAsync(
                        claim,
                        snapshot,
                        "image_relay_digest_mismatch",
                        ct);
                    break;
                case ImagePublicationRelayFinishResult.Incomplete:
                    await FailAndCleanupAsync(
                        claim,
                        snapshot,
                        "image_relay_verification_failed",
                        ct);
                    break;
            }
        }
        catch (OperationCanceledException) when (leaseState.CancellationRequested)
        {
            if (snapshot is not null)
            {
                await CancelAndCleanupAsync(claim, snapshot, ct);
            }
        }
        catch (OperationCanceledException) when (leaseState.Lost)
        {
            logger.LogWarning(
                "Relay import lease was lost for publication {PublicationId}.",
                claim.PublicationId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            if (leaseState.CancellationRequested && snapshot is not null)
            {
                await CancelAndCleanupAsync(claim, snapshot, ct);
            }
            else if (error is RelayCancellationRequestedException && snapshot is not null)
            {
                await CancelAndCleanupAsync(claim, snapshot, ct);
            }
            else if (error is RelayLeaseLostException)
            {
                leaseState.MarkLost();
                logger.LogWarning(
                    "Relay import lease was lost for publication {PublicationId}.",
                    claim.PublicationId);
            }
            else if (!leaseState.Lost && snapshot is not null
                && FailureCode(error) is { } failureCode)
            {
                await FailAndCleanupAsync(claim, snapshot, failureCode, ct);
            }
            else
            {
                var s3Error = error as AmazonS3Exception;
                logger.LogWarning(
                    "Relay import deferred for publication {PublicationId} ({ErrorType}; S3 error {S3ErrorCode}, HTTP {S3StatusCode}).",
                    claim.PublicationId,
                    error.GetType().Name,
                    s3Error?.ErrorCode,
                    s3Error?.StatusCode);
            }
        }
        finally
        {
            heartbeatStop.Cancel();
            try
            {
                await heartbeat;
            }
            catch (OperationCanceledException) when (heartbeatStop.IsCancellationRequested)
            {
            }
        }

        return true;
    }

    private async Task RenewLeaseAsync(
        ImagePublicationRelayClaim claim,
        LeaseState state,
        CancellationTokenSource leaseSignal,
        CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(LeaseHeartbeatInterval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var result = await relayRepository.RenewLeaseAsync(
                    claim.PublicationId,
                    claim.LeaseToken,
                    clock.GetUtcNow(),
                    LeaseDuration,
                    stoppingToken);
                if (result == ImagePublicationRelayLeaseResult.Renewed)
                {
                    continue;
                }

                if (result == ImagePublicationRelayLeaseResult.CancellationRequested)
                {
                    state.MarkCancellationRequested();
                }
                else
                {
                    state.MarkLost();
                }
                leaseSignal.Cancel();
                return;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            logger.LogWarning(
                "Relay import lease heartbeat failed for publication {PublicationId} ({ErrorType}).",
                claim.PublicationId,
                error.GetType().Name);
            state.MarkLost();
            leaseSignal.Cancel();
        }
    }

    private async Task ImportManifestAsync(
        ImagePublicationRelayClaim claim,
        ImagePublicationRelayPlanSnapshot snapshot,
        CancellationToken ct)
    {
        if (snapshot.ManifestImportState is ImagePublicationRelayBlobState.Imported
            or ImagePublicationRelayBlobState.AlreadyPresent)
        {
            return;
        }

        await ChargeAsync(
            claim,
            snapshot.ExpectedManifestDigest,
            snapshot.ManifestSizeBytes,
            ct);
        using var manifest = JsonDocument.Parse(snapshot.ManifestBytes);
        var mediaType = manifest.RootElement.GetProperty("mediaType").GetString();
        if (mediaType is null)
        {
            throw new RelayImportFailureException(
                "image_relay_manifest_invalid",
                "Sealed image manifest has no media type.");
        }
        await publications.CheckMaintenanceAsync(ct);
        await registry.PushManifestAsync(
            snapshot.Repository,
            snapshot.ExpectedManifestDigest,
            mediaType,
            snapshot.ManifestBytes,
            ct);
        await RecordImportedAsync(claim, snapshot.ExpectedManifestDigest, ct);
    }

    private async Task ImportLayerAsync(
        ImagePublicationRelayClaim claim,
        ImagePublicationRelayPlanSnapshot snapshot,
        ImagePublicationRelayBlobSnapshot blob,
        CancellationToken ct)
    {
        if (blob.ImportState == ImagePublicationRelayBlobState.Imported)
        {
            return;
        }
        if (blob.ImportState == ImagePublicationRelayBlobState.AlreadyPresent)
        {
            if (!await registry.BlobExistsAsync(
                snapshot.Repository,
                blob.Digest,
                blob.SizeBytes,
                ct))
            {
                throw new RelayImportFailureException(
                    "image_relay_registry_blob_missing",
                    "A previously present registry blob is unavailable.");
            }
            return;
        }

        if (blob.ImportState == ImagePublicationRelayBlobState.Pending)
        {
            await ChargeAsync(claim, blob.Digest, blob.SizeBytes, ct);
        }
        else if (await registry.BlobExistsAsync(
            snapshot.Repository,
            blob.Digest,
            blob.SizeBytes,
            ct))
        {
            await RecordImportedAsync(claim, blob.Digest, ct);
            return;
        }

        if (blob.ObjectKey is null)
        {
            throw new RelayImportFailureException(
                "image_relay_object_missing",
                "Relay blob has no stored object key.");
        }

        // In-flight imports finish with the last known relay even if it was disabled after sealing.
        var relayStorage = (await relayResolver.ResolveLastKnownAsync(ct))?.Storage
            ?? throw new RelayImportFailureException(
                "image_relay_unavailable",
                "Image relay storage is no longer configured.");
        await using var relayObject = await relayStorage.GetObjectAsync(blob.ObjectKey, ct);
        if (relayObject.ContentLength != blob.SizeBytes)
        {
            throw new RelayImportFailureException(
                "image_relay_size_mismatch",
                "Relay object length does not match its descriptor.");
        }

        await publications.CheckMaintenanceAsync(ct);
        await registry.PushBlobAsync(
            snapshot.Repository,
            blob.Digest,
            blob.SizeBytes,
            relayObject.Content,
            ct);
        await RecordImportedAsync(claim, blob.Digest, ct);
    }

    private async Task ImportConfigAsync(
        ImagePublicationRelayClaim claim,
        ImagePublicationRelayPlanSnapshot snapshot,
        CancellationToken ct)
    {
        if (snapshot.ConfigImportState is ImagePublicationRelayBlobState.Imported
            or ImagePublicationRelayBlobState.AlreadyPresent)
        {
            if (snapshot.ConfigImportState == ImagePublicationRelayBlobState.AlreadyPresent
                && !await registry.BlobExistsAsync(
                    snapshot.Repository,
                    snapshot.ConfigDigest,
                    snapshot.ConfigSizeBytes,
                    ct))
            {
                throw new RelayImportFailureException(
                    "image_relay_registry_blob_missing",
                    "A previously present registry config is unavailable.");
            }
            return;
        }

        if (snapshot.ConfigImportState == ImagePublicationRelayBlobState.Pending)
        {
            await ChargeAsync(
                claim,
                snapshot.ConfigDigest,
                snapshot.ConfigSizeBytes,
                ct);
        }
        else if (await registry.BlobExistsAsync(
            snapshot.Repository,
            snapshot.ConfigDigest,
            snapshot.ConfigSizeBytes,
            ct))
        {
            await RecordImportedAsync(claim, snapshot.ConfigDigest, ct);
            return;
        }

        await publications.CheckMaintenanceAsync(ct);
        using var config = new MemoryStream(snapshot.ConfigBytes, writable: false);
        await registry.PushBlobAsync(
            snapshot.Repository,
            snapshot.ConfigDigest,
            snapshot.ConfigSizeBytes,
            config,
            ct);
        await RecordImportedAsync(claim, snapshot.ConfigDigest, ct);
    }

    private async Task ChargeAsync(
        ImagePublicationRelayClaim claim,
        string digest,
        long bytes,
        CancellationToken ct)
    {
        var result = await relayRepository.ChargeImportBytesAsync(
            claim.PublicationId,
            claim.LeaseToken,
            digest,
            bytes,
            ct);
        switch (result)
        {
            case ImagePublicationRelayChargeResult.Charged:
            case ImagePublicationRelayChargeResult.AlreadyCharged:
                return;
            case ImagePublicationRelayChargeResult.CancellationRequested:
                throw new RelayCancellationRequestedException();
            case ImagePublicationRelayChargeResult.LeaseLost:
                throw new RelayLeaseLostException();
            case ImagePublicationRelayChargeResult.InvalidBlob:
                throw new RelayImportFailureException(
                    "image_relay_plan_invalid",
                    "Relay blob descriptor does not match the sealed plan.");
            case ImagePublicationRelayChargeResult.ReserveExceeded:
                throw new RelayImportFailureException(
                    "image_relay_quota_exceeded",
                    "Registry storage reserve is exhausted.");
            default:
                throw new RelayImportFailureException(
                    "image_relay_plan_invalid",
                    "Relay blob charge result is invalid.");
        }
    }

    private async Task RecordImportedAsync(
        ImagePublicationRelayClaim claim,
        string digest,
        CancellationToken ct)
    {
        if (await relayRepository.RecordBlobImportedAsync(
            claim.PublicationId,
            digest,
            claim.LeaseToken,
            ct))
        {
            return;
        }

        var lease = await relayRepository.RenewLeaseAsync(
            claim.PublicationId,
            claim.LeaseToken,
            clock.GetUtcNow(),
            LeaseDuration,
            ct);
        if (lease == ImagePublicationRelayLeaseResult.CancellationRequested)
        {
            throw new RelayCancellationRequestedException();
        }
        if (lease == ImagePublicationRelayLeaseResult.Lost)
        {
            throw new RelayLeaseLostException();
        }
        throw new RelayImportFailureException(
            "image_relay_import_incomplete",
            "Relay blob progress could not be recorded.");
    }

    private void ValidatePlan(ImagePublicationRelayPlanSnapshot snapshot)
    {
        if (snapshot.ManifestBytes.LongLength != snapshot.ManifestSizeBytes
            || snapshot.ConfigBytes.LongLength != snapshot.ConfigSizeBytes)
        {
            throw new RelayImportFailureException(
                "image_relay_size_mismatch",
                "Sealed image document size does not match its descriptor.");
        }

        var verified = RegistryImageValidator.Verify(
            snapshot.ManifestBytes,
            snapshot.ConfigBytes,
            snapshot.ExpectedManifestDigest,
            snapshot.Platform);
        if (verified.Config.Digest != snapshot.ConfigDigest
            || verified.Config.Size != snapshot.ConfigSizeBytes
            || verified.Config.MediaType != snapshot.ConfigMediaType
            || verified.SizeBytes != snapshot.TotalSizeBytes)
        {
            throw new RelayImportFailureException(
                "image_relay_plan_invalid",
                "Sealed relay metadata does not match the image manifest.");
        }

        var expectedLayers = verified.Layers
            .DistinctBy(x => x.Digest)
            .ToDictionary(x => x.Digest, StringComparer.Ordinal);
        if (expectedLayers.Count != snapshot.Blobs.Count
            || snapshot.Blobs.Any(blob =>
                !expectedLayers.TryGetValue(blob.Digest, out var expected)
                || expected.Size != blob.SizeBytes
                || expected.MediaType != blob.MediaType))
        {
            throw new RelayImportFailureException(
                "image_relay_plan_invalid",
                "Sealed relay layer metadata does not match the image manifest.");
        }
    }

    private async Task CancelAndCleanupAsync(
        ImagePublicationRelayClaim claim,
        ImagePublicationRelayPlanSnapshot snapshot,
        CancellationToken ct)
    {
        await CleanupRelayObjectsAsync(snapshot, ct);
        if (!await relayRepository.CompleteCancelAsync(
            claim.PublicationId,
            claim.LeaseToken,
            ct))
        {
            logger.LogWarning(
                "Relay cancellation cleanup completed but the lease could not finalize publication {PublicationId}.",
                claim.PublicationId);
        }
    }

    private async Task FailAndCleanupAsync(
        ImagePublicationRelayClaim claim,
        ImagePublicationRelayPlanSnapshot snapshot,
        string failureCode,
        CancellationToken ct)
    {
        if (await relayRepository.FailAsync(
            claim.PublicationId,
            claim.LeaseToken,
            failureCode,
            ct))
        {
            try
            {
                await CleanupRelayObjectsAsync(snapshot, ct);
            }
            catch (Exception error)
            {
                logger.LogWarning(
                    "Relay failure cleanup deferred for publication {PublicationId} ({ErrorType}).",
                    claim.PublicationId,
                    error.GetType().Name);
            }
            return;
        }

        var lease = await relayRepository.RenewLeaseAsync(
            claim.PublicationId,
            claim.LeaseToken,
            clock.GetUtcNow(),
            LeaseDuration,
            ct);
        if (lease == ImagePublicationRelayLeaseResult.CancellationRequested)
        {
            await CancelAndCleanupAsync(claim, snapshot, ct);
        }
    }

    private async Task CleanupRelayObjectsAsync(
        ImagePublicationRelayPlanSnapshot snapshot,
        CancellationToken ct)
    {
        if ((await relayResolver.ResolveLastKnownAsync(ct))?.Storage is not { } relayStorage)
        {
            logger.LogWarning("Relay storage is no longer configured; leftover relay objects remain for bucket lifecycle expiry.");
            return;
        }

        var knownUploads = new HashSet<(string Key, string UploadId)>();
        foreach (var blob in snapshot.Blobs)
        {
            if (blob.MultipartCompleted || blob.ObjectKey is null || blob.UploadId is null)
            {
                continue;
            }
            knownUploads.Add((blob.ObjectKey, blob.UploadId));
        }

        foreach (var upload in knownUploads)
        {
            await AbortMultipartAsync(relayStorage, upload.Key, upload.UploadId, ct);
        }
        await foreach (var upload in relayStorage.ListMultipartUploadsByPrefixAsync(
            snapshot.ObjectPrefix,
            ct))
        {
            if (!knownUploads.Contains((upload.Key, upload.UploadId)))
            {
                await AbortMultipartAsync(relayStorage, upload.Key, upload.UploadId, ct);
            }
        }
        await relayStorage.DeleteObjectsByPrefixAsync(snapshot.ObjectPrefix, ct);
    }

    private static async Task AbortMultipartAsync(IImageRelayStorage relayStorage, string key, string uploadId, CancellationToken ct)
    {
        try
        {
            await relayStorage.AbortMultipartUploadAsync(key, uploadId, ct);
        }
        catch (AmazonS3Exception error) when (
            error.StatusCode == System.Net.HttpStatusCode.NotFound
            || error.ErrorCode == "NoSuchUpload")
        {
        }
    }

    private static string? FailureCode(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is RelayImportFailureException relayFailure)
            {
                return relayFailure.FailureCode;
            }
            if (current is AmazonS3Exception s3Error
                && (s3Error.StatusCode == System.Net.HttpStatusCode.NotFound
                    || s3Error.ErrorCode is "NoSuchKey" or "NoSuchObject"))
            {
                return "image_relay_object_missing";
            }
            if (current is RegistryImageValidationException validation)
            {
                return validation.Code switch
                {
                    "image_relay_digest_mismatch" => validation.Code,
                    "image_relay_size_mismatch" => validation.Code,
                    ImagePublicationErrors.Unsupported => "image_relay_manifest_invalid",
                    ImagePublicationErrors.Incomplete => "image_relay_verification_failed",
                    ImagePublicationErrors.PlatformMismatch => "image_relay_platform_mismatch",
                    ImagePublicationErrors.QuotaExceeded => "image_relay_quota_exceeded",
                    _ => null
                };
            }
        }
        return null;
    }

    private sealed class LeaseState
    {
        private int _state;
        public bool CancellationRequested => Volatile.Read(ref _state) == 1;
        public bool Lost => Volatile.Read(ref _state) == 2;
        public void MarkCancellationRequested() => Interlocked.CompareExchange(ref _state, 1, 0);
        public void MarkLost() => Interlocked.Exchange(ref _state, 2);
    }

    private sealed class RelayImportFailureException(string failureCode, string message) : Exception(message)
    {
        public string FailureCode { get; } = failureCode;
    }

    private sealed class RelayCancellationRequestedException() : Exception
    {
    }

    private sealed class RelayLeaseLostException() : Exception
    {
    }
}
