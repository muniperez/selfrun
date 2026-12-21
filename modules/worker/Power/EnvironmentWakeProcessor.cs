using System.Data;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers;
using Selfrun.Common.Providers.Common;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Providers.Extensibility;
using Selfrun.Common.Providers.Models;
using Selfrun.Common.Registry;
using Selfrun.Common.Services;
using Selfrun.Common.Validation;
using Selfrun.Worker.Pipeline;
using Selfrun.Worker.Pipeline.Steps;
using Selfrun.Worker.Ssh;

namespace Selfrun.Worker.Power;

public sealed class EnvironmentWakeProcessor(
    SelfrunDbContext db,
    ProviderAccountClientFactory providerClients,
    ICloudflareDnsClient dns,
    ISshDeploymentClient ssh,
    IOptions<SshDeploymentOptions> sshOptions,
    IOptions<ManagedDomainOptions> managedDomains,
    IOptions<EnvironmentPowerOptions> powerOptions,
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<EnvironmentWakeProcessor>? logger = null,
    MaintenanceParticipant? maintenance = null,
    ILoggerFactory? loggerFactory = null,
    CustomDomainVerificationService? customDomainVerification = null,
    IOptions<DeploymentPipelineOptions>? deploymentOptions = null,
    IServerHostKeyProbe? hostKeyProbe = null)
{
    private const string Restore = "restore_server";
    private const string RestorePending = "restore_pending";
    private const string StartServices = "start_services";
    private const string PublishDns = "publish_dns";
    private const string Finish = "finish";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly EnvironmentPowerOptions options = powerOptions.Value;
    private readonly DeploymentPipelineOptions deployment = deploymentOptions?.Value ?? new();
    private readonly IServerHostKeyProbe? enrollmentProbe = hostKeyProbe;
    private readonly MaintenanceParticipant authority = maintenance ?? MaintenanceParticipant.CreateLocal("worker", clock);

    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        var claim = await ClaimNextAsync(cancellationToken);
        if (claim is null)
            return false;

        using var ownerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var lease = new EnvironmentPowerOperationLease(
            scopes, clock, claim.Id, claim.OwnerToken, options.LeaseDuration, options.HeartbeatInterval,
            loggerFactory?.CreateLogger<EnvironmentPowerOperationLease>());
        using var leaseRegistration = lease.Lost.Register(ownerCancellation.Cancel);

        try
        {
            await ExecuteWithRestoreRetryAsync(claim, ownerCancellation.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (lease.Lost.IsCancellationRequested)
        {
            logger?.LogWarning("Wake operation {OperationId} stopped after its lease was fenced.", claim.Id);
        }
        catch (UnauthorizedAccessException)
        {
            logger?.LogWarning("Wake operation {OperationId} stopped after ownership changed.", claim.Id);
        }
        catch (Exception error)
        {
            await HandleFailureAsync(claim, error, cancellationToken);
        }

        return true;
    }

    private async Task ExecuteWithRestoreRetryAsync(ClaimedOperation operation, CancellationToken ct)
    {
        DateTimeOffset? failureSince = null;
        while (true)
        {
            try
            {
                await ExecuteAsync(operation, ct);
                return;
            }
            catch (Exception error) when (error is not (OperationCanceledException or UnauthorizedAccessException))
            {
                await EnsureOwnedAsync(operation, ct);
                var current = await db.EnvironmentPowerOperations.AsNoTracking()
                    .SingleAsync(x => x.Id == operation.Id, ct);
                if (current.Step != RestorePending ||
                    current.RestoreDispatchState != EnvironmentRestoreDispatchStates.Acknowledged)
                    throw;
                failureSince ??= clock.GetUtcNow();
                if (error is RestoreReadinessTimeoutException ||
                    clock.GetUtcNow() - failureSince >= options.RestoreMissingServerTimeout)
                {
                    logger?.LogWarning("Wake operation {OperationId} could not complete its acknowledged restore ({FailureType}).",
                        operation.Id, error.GetType().Name);
                    await DeferRestoreReconciliationAsync(operation, ct, processingFailure: true);
                    return;
                }
                await Task.Delay(options.PollInterval, clock, ct);
            }
        }
    }

    private async Task<ClaimedOperation?> ClaimNextAsync(CancellationToken ct)
    {
        ClaimedOperation? claimed = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            if (!await authority.CanClaimAsync(db, ct))
            {
                await transaction.RollbackAsync(ct);
                return;
            }

            var now = clock.GetUtcNow();
            EnvironmentPowerOperation? operation;
            if (db.Database.IsNpgsql())
            {
                operation = await db.EnvironmentPowerOperations.FromSqlInterpolated($"""
                    SELECT power.* FROM environment_power_operations power
                    WHERE power.kind = 'wake'
                      AND (
                        power.status = 'queued'
                        OR (power.status IN ('running', 'cancelling')
                            AND (power.lease_expires_at IS NULL OR power.lease_expires_at <= {now}))
                      )
                      AND (power.status <> 'queued' OR power.step IS DISTINCT FROM 'restore_pending'
                        OR power.restore_reconcile_after IS NULL OR power.restore_reconcile_after <= {now})
                      AND NOT EXISTS (
                        SELECT 1 FROM environment_power_operations sleep
                        WHERE sleep.environment_id = power.environment_id
                          AND sleep.kind = 'sleep'
                          AND sleep.status IN ('queued', 'running', 'cancelling'))
                      AND NOT EXISTS (
                        SELECT 1 FROM deployments deployment
                        WHERE deployment.app_id = power.environment_id
                          AND (deployment.ownership_token IS NOT NULL
                            OR lower(deployment.status::text) IN
                              ('queued', 'waitingforbuild', 'waiting_for_build', 'dispatching',
                               'provisioning', 'deploying', 'verifying'))
                          AND (power.deployment_id IS NULL OR deployment.id <> power.deployment_id))
                    ORDER BY power.updated_at, power.created_at
                    FOR UPDATE OF power SKIP LOCKED
                    LIMIT 1
                    """).FirstOrDefaultAsync(ct);
            }
            else
            {
                var candidates = (await db.EnvironmentPowerOperations
                    .Where(x => x.Kind == "wake" &&
                        (x.Status == EnvironmentPowerOperationStatuses.Queued ||
                         x.Status == EnvironmentPowerOperationStatuses.Running ||
                         x.Status == EnvironmentPowerOperationStatuses.Cancelling))
                    .ToListAsync(ct))
                    .Where(x => x.Status == EnvironmentPowerOperationStatuses.Queued ||
                        x.LeaseExpiresAt is null || x.LeaseExpiresAt <= now)
                    .Where(x => x.Status != EnvironmentPowerOperationStatuses.Queued ||
                        x.Step != RestorePending || x.RestoreReconcileAfter is null ||
                        x.RestoreReconcileAfter <= now)
                    .OrderBy(x => x.UpdatedAt)
                    .ThenBy(x => x.CreatedAt);
                operation = null;
                foreach (var candidate in candidates)
                {
                    if (await HasActiveSleepAsync(candidate.EnvironmentId, ct))
                        continue;
                    if (await HasConflictingDeploymentAsync(candidate, ct))
                        continue;
                    operation = candidate;
                    break;
                }
            }

            if (operation is null)
            {
                await transaction.RollbackAsync(ct);
                return;
            }

            var app = db.Database.IsNpgsql()
                ? await db.Apps.FromSqlInterpolated(
                    $"SELECT * FROM apps WHERE id = {operation.EnvironmentId} AND organization_id = {operation.OrganizationId} FOR UPDATE")
                    .SingleOrDefaultAsync(ct)
                : await db.Apps.SingleOrDefaultAsync(x =>
                    x.Id == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId, ct);
            var settings = await db.EnvironmentSleepSettings.SingleOrDefaultAsync(
                x => x.EnvironmentId == operation.EnvironmentId, ct);
            var expiredLeaseReclaim =
                (operation.Status is EnvironmentPowerOperationStatuses.Running or EnvironmentPowerOperationStatuses.Cancelling) &&
                (operation.LeaseExpiresAt is null || operation.LeaseExpiresAt <= now);
            // A wake admitted while a sleep was in progress becomes redundant when that sleep
            // rolls back and leaves the original server running. No sleep is active here.
            if (operation.Status == EnvironmentPowerOperationStatuses.Queued &&
                app is not null && app.DeletionStatus is null &&
                settings?.PowerState == EnvironmentPowerStates.Awake)
            {
                CompleteRedundantWake(operation, settings, now);
                await authority.EnsureCommitAuthorityAsync(db, ct);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return;
            }

            if (app is null || app.DeletionStatus is not null || settings is null ||
                (settings.PowerState is not (EnvironmentPowerStates.Asleep or
                    EnvironmentPowerStates.SleepFailed or EnvironmentPowerStates.WakeFailed) &&
                 !(settings.PowerState == EnvironmentPowerStates.Waking &&
                   (expiredLeaseReclaim ||
                    operation.Status == EnvironmentPowerOperationStatuses.Queued &&
                    operation.Step == RestorePending &&
                    operation.RestoreDispatchState == EnvironmentRestoreDispatchStates.Acknowledged &&
                    operation.ErrorCode == "provider_restore_outcome_ambiguous"))) ||
                !await db.EnvironmentSnapshots.AnyAsync(x => x.EnvironmentId == operation.EnvironmentId &&
                    x.OrganizationId == operation.OrganizationId &&
                    x.Status == EnvironmentSnapshotStatuses.Current && x.ProviderImageId != null, ct))
            {
                FailClaim(operation, settings, now, "environment_wake_ineligible",
                    "The environment has no restorable snapshot or is not eligible to wake.");
                await FailLinkedDeploymentAsync(operation, now,
                    "The environment could not be restored.", ct);
                await authority.EnsureCommitAuthorityAsync(db, ct);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return;
            }

            if (operation.DeploymentId is { } deploymentId &&
                !await db.Deployments.AnyAsync(x => x.Id == deploymentId &&
                    x.AppId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId &&
                    (x.Status == DeploymentStatus.Queued ||
                     x.Status == DeploymentStatus.WaitingForBuild) &&
                    x.OwnershipToken == null, ct))
            {
                FailClaim(operation, settings, now, "deployment_wake_cancelled",
                    "The deployment that requested wake is no longer queued.");
                await FailLinkedDeploymentAsync(operation, now,
                    "The deployment was cancelled before the environment finished waking.", ct);
                await authority.EnsureCommitAuthorityAsync(db, ct);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return;
            }

            var ownerToken = Guid.NewGuid().ToString("N");
            operation.Status = EnvironmentPowerOperationStatuses.Running;
            operation.OwnershipToken = ownerToken;
            operation.LeaseExpiresAt = now + options.LeaseDuration;
            operation.AttemptCount++;
            operation.Step ??= Restore;
            operation.CompletedAt = null;
            operation.UpdatedAt = now;
            if (operation.Step != RestorePending || settings.PowerState != EnvironmentPowerStates.WakeFailed)
            {
                settings.PowerState = EnvironmentPowerStates.Waking;
                settings.StateChangedAt = now;
                settings.LastErrorCode = null;
                settings.LastErrorMessage = null;
            }
            await authority.EnsureCommitAuthorityAsync(db, ct);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            claimed = new ClaimedOperation(operation.Id, operation.OrganizationId,
                operation.EnvironmentId, ownerToken);
        });
        return claimed;
    }

    private async Task<bool> HasActiveSleepAsync(string environmentId, CancellationToken ct) =>
        await db.EnvironmentPowerOperations.AnyAsync(x => x.EnvironmentId == environmentId &&
            x.Kind == "sleep" &&
            (x.Status == EnvironmentPowerOperationStatuses.Queued ||
             x.Status == EnvironmentPowerOperationStatuses.Running ||
             x.Status == EnvironmentPowerOperationStatuses.Cancelling), ct);

    private async Task<bool> HasConflictingDeploymentAsync(EnvironmentPowerOperation operation, CancellationToken ct) =>
        await db.Deployments.AnyAsync(x => x.AppId == operation.EnvironmentId &&
            (x.OwnershipToken != null ||
             x.Status == DeploymentStatus.Queued ||
             x.Status == DeploymentStatus.WaitingForBuild ||
             x.Status == DeploymentStatus.Dispatching ||
             x.Status == DeploymentStatus.Provisioning ||
             x.Status == DeploymentStatus.Deploying ||
             x.Status == DeploymentStatus.Verifying) &&
            x.Id != operation.DeploymentId, ct);

    private async Task ExecuteAsync(ClaimedOperation operation, CancellationToken ct)
    {
        var current = await db.EnvironmentPowerOperations.AsNoTracking()
            .SingleAsync(x => x.Id == operation.Id, ct);
        switch (current.Step)
        {
            case Restore:
                if (!await RestoreServerAsync(operation, ct))
                    return;
                await SaveStepAsync(operation, StartServices, ct);
                goto case StartServices;
            case RestorePending:
                if (!await RestoreServerAsync(operation, ct))
                    return;
                await SaveStepAsync(operation, StartServices, ct);
                goto case StartServices;
            case StartServices:
                await StartServicesAsync(operation, ct);
                await SaveStepAsync(operation, PublishDns, ct);
                goto case PublishDns;
            case PublishDns:
                await PublishDnsAsync(operation, ct);
                await SaveStepAsync(operation, Finish, ct);
                goto case Finish;
            case Finish:
                await FinishWakeAsync(operation, ct);
                return;
            default:
                throw new InvalidOperationException("The wake operation contains an unknown worker step.");
        }
    }

    private async Task<bool> RestoreServerAsync(ClaimedOperation operation, CancellationToken ct)
    {
        var context = await LoadContextAsync(operation, ct);
        _ = await LoadVerifiedSnapshotAsync(context, ct);
        var dispatch = await db.EnvironmentPowerOperations.AsNoTracking()
            .Where(x => x.Id == operation.Id && x.OrganizationId == operation.OrganizationId &&
                x.EnvironmentId == operation.EnvironmentId && x.OwnershipToken == operation.OwnerToken)
            .Select(x => new { x.Step, x.RestoreDispatchState, x.RestoreProviderServerId })
            .SingleAsync(ct);

        ProviderServerInfo? existing = null;
        var acknowledgedByCreateResponse = false;
        if (dispatch.RestoreDispatchState == EnvironmentRestoreDispatchStates.Acknowledged &&
            !string.IsNullOrWhiteSpace(dispatch.RestoreProviderServerId))
        {
            var serverStatus = await WaitForServerObservationAsync(
                context, dispatch.RestoreProviderServerId, null, requireReady: false, ct);
            if (serverStatus is null)
                return await DeferRestoreReconciliationAsync(operation, ct, acknowledgedGraceElapsed: true);
            existing = new ProviderServerInfo(
                serverStatus.Id, context.Snapshot.ServerName, serverStatus.Ipv4Address ?? string.Empty,
                serverStatus.Status);
            acknowledgedByCreateResponse = true;
        }

        existing ??= await context.Snapshots.FindRestoredServerAsync(
            context.Snapshot.ServerName, operation.Id, ct);
        if (existing is null && dispatch.RestoreDispatchState is
            EnvironmentRestoreDispatchStates.Dispatching or
            EnvironmentRestoreDispatchStates.Ambiguous or
            EnvironmentRestoreDispatchStates.Acknowledged ||
            existing is null && dispatch.Step == RestorePending &&
            dispatch.RestoreDispatchState is null)
        {
            return await DeferRestoreReconciliationAsync(operation, ct);
        }

        if (existing is not null && !acknowledgedByCreateResponse)
            VerifyServerOwnership(context, existing);
        if (existing is not null)
            await SaveRestoreAcknowledgementAsync(operation, existing.Id, ct);

        if (existing is null && dispatch.RestoreDispatchState == EnvironmentRestoreDispatchStates.Rejected)
            throw new InvalidOperationException(
                "The provider definitively rejected the previous restore request; start a new wake after correcting the provider error.");

        if (existing is null)
        {
            var nameConflict = await context.Provider.FindServerAsync(context.Snapshot.ServerName, ct);
            if (nameConflict is not null)
                throw new InvalidOperationException(
                    "A server with the restore name exists without this wake operation's identity tag; it was not adopted and no replacement was created.");
        }

        var registration = await PrepareRestoredRegistrationAsync(operation, context, existing?.Id, ct);
        var server = existing;
        if (server is null)
        {
            var placement = ParsePlacement(context.Snapshot.PlacementJson);
            var sshReferences = placement.SshKeyReferences
                ?? throw new InvalidDataException("Snapshot SSH key placement metadata is missing.");
            var retainedAddressId = context.Settings.AddressMode == EnvironmentAddressModes.Retained
                ? context.Address?.ProviderAddressId
                    ?? throw new InvalidOperationException("The retained address is missing.")
                : null;
            var enrollmentSecret = await ReadEnrollmentSecretAsync(registration.Id, ct);
            string cloudInit;
            try
            {
                var priorHostKeyFingerprint = context.SnapshotSourceServer?.HostKeyFingerprint
                    ?? throw new InvalidOperationException(
                        "The current snapshot source has no verified host-key pin for restore authentication.");
                cloudInit = ResolveProvisionServerStep.BuildWakeCloudInit(
                    deployment.SshPublicKey,
                    ServerHostKeyEnrollment.RestoreCloudInitScript(
                        registration.Id, operation.Id, priorHostKeyFingerprint, enrollmentSecret));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(enrollmentSecret);
            }
            var restoreTag = $"selfrun-restore-{operation.Id}";
            var labels = new Dictionary<string, string>
            {
                ["managed-by"] = "selfrun",
                ["customer"] = context.Organization.Slug,
                ["app"] = context.App.Slug,
                ["env"] = "production",
                ["selfrun-restore-operation"] = operation.Id
            };
            var request = new CreateServerRequest(
                context.Snapshot.ServerName,
                context.Snapshot.Sku,
                context.Snapshot.Region,
                sshReferences,
                cloudInit,
                labels,
                [$"selfrun-customer-{context.Organization.Slug}",
                 $"selfrun-app-{context.App.Slug}", "selfrun-env-production", restoreTag],
                Image: context.Snapshot.ProviderImageId,
                RetainedAddressId: retainedAddressId);
            await SaveRestoreDispatchIntentAsync(operation, ct);
            try
            {
                server = await context.Snapshots.CreateServerFromSnapshotAsync(
                    request, context.Snapshot.ProviderImageId!, retainedAddressId, ct);
                if (string.IsNullOrWhiteSpace(server.Id))
                    throw new ProviderApiException(
                        "The provider accepted a restore but did not return its server identity.",
                        provider: context.Provider.Provider, isAmbiguousOutcome: true);
                await SaveRestoreAcknowledgementAsync(operation, server.Id, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error) when (IsDefinitiveRestoreRejection(error))
            {
                await SaveRestoreRejectionAsync(operation, ct);
                throw;
            }
            catch (Exception)
            {
                await SaveRestoreAmbiguityAsync(operation, ct);
                throw;
            }
            VerifyServerOwnership(context, server);
        }

        string? retainedIpv4 = null;
        if (context.Settings.AddressMode == EnvironmentAddressModes.Retained)
        {
            var address = context.Address
                ?? throw new InvalidOperationException("The retained address is missing.");
            var addressClient = context.AddressProvider
                ?? throw new InvalidOperationException("The provider does not support retained addresses.");
            var offlineClient = context.Provider as IVpsProviderOfflineAddressClient;
            if (offlineClient is not null &&
                await offlineClient.RequiresOfflineAssignmentAsync(address.ProviderAddressId, address.Ipv4, server.Id, ct))
            {
                await EnsureRestoreIdentityAsync(operation, context, server.Id, ct);
                if (await offlineClient.RequiresOfflineAssignmentAsync(address.ProviderAddressId, address.Ipv4, server.Id, ct))
                {
                    await EnsureOwnedAsync(operation, ct);
                    await context.Snapshots.PowerOffAsync(server.Id, ct);
                    await EnsureRestoreIdentityAsync(operation, context, server.Id, ct);
                }
            }
            await EnsureOwnedAsync(operation, ct);
            await addressClient.AssignRetainedAddressAsync(address.ProviderAddressId, server.Id, ct);
            var observed = await addressClient.GetRetainedAddressAsync(address.ProviderAddressId, ct);
            if (observed is null || observed.Id != address.ProviderAddressId ||
                observed.Ipv4Address != address.Ipv4)
                throw new InvalidOperationException("The retained address could not be verified after server restore.");
            retainedIpv4 = observed.Ipv4Address;
            if (offlineClient is not null)
            {
                if (await offlineClient.RequiresOfflineAssignmentAsync(address.ProviderAddressId, address.Ipv4, server.Id, ct))
                    throw new InvalidOperationException("The retained address is not assigned to the restored server.");
                var powerStatus = await context.Provider.GetServerStatusAsync(server.Id, ct);
                if (powerStatus.Id != server.Id)
                    throw new InvalidOperationException("The provider returned a different server identity during restore.");
                if (powerStatus.Status == "off")
                {
                    await EnsureRestoreIdentityAsync(operation, context, server.Id, ct);
                    if (await offlineClient.RequiresOfflineAssignmentAsync(address.ProviderAddressId, address.Ipv4, server.Id, ct))
                        throw new InvalidOperationException("The retained address is not assigned to the restored server.");
                    await EnsureOwnedAsync(operation, ct);
                    await context.Snapshots.PowerOnAsync(server.Id, ct);
                }
            }
        }

        var status = await WaitForServerObservationAsync(context, server.Id, retainedIpv4, requireReady: true, ct);
        if (status is null)
            return await DeferRestoreReconciliationAsync(operation, ct, acknowledgedGraceElapsed: true);
        if (retainedIpv4 is not null)
            status = status with { Ipv4Address = retainedIpv4 };

        await SaveRestoredServerAsync(operation, context, status, ct);
        await EnrollRestoredHostKeyAsync(operation, registration.Id,
            Required(status.Ipv4Address, "Restored server address is missing."), ct);
        await AttachVolumesAsync(operation, context, status.Id, ct);
        return true;
    }

    private async Task EnsureRestoreIdentityAsync(
        ClaimedOperation operation, WakeContext context, string serverId, CancellationToken ct)
    {
        await EnsureOwnedAsync(operation, ct);
        var current = await context.Snapshots.FindRestoredServerAsync(context.Snapshot.ServerName, operation.Id, ct);
        if (current is null || current.Id != serverId ||
            current.Labels?.GetValueOrDefault("selfrun-restore-operation") != operation.Id)
            throw new InvalidOperationException("The restored server identity could not be verified before power or address changes.");
        VerifyServerOwnership(context, current);
        var status = await context.Provider.GetServerStatusAsync(serverId, ct);
        if (status.Id != serverId || status.Status == "not_found")
            throw new InvalidOperationException("The restored server identity could not be verified before power or address changes.");
        await EnsureOwnedAsync(operation, ct);
    }

    private async Task SaveRestoreDispatchIntentAsync(ClaimedOperation operation, CancellationToken ct)
    {
        await EnsureOwnedAsync(operation, ct);
        db.ChangeTracker.Clear();
        var row = await db.EnvironmentPowerOperations.SingleAsync(x => x.Id == operation.Id, ct);
        if (row.RestoreDispatchState is not null)
            throw new InvalidOperationException("A restore dispatch intent already exists for this wake operation.");
        var now = clock.GetUtcNow();
        row.Step = RestorePending;
        row.RestoreDispatchState = EnvironmentRestoreDispatchStates.Dispatching;
        row.RestoreDispatchedAt = now;
        row.RestoreReconcileAfter = now + options.PollInterval;
        row.UpdatedAt = now;
        await SaveOwnedAsync(operation, ct);
    }

    private async Task SaveRestoreAcknowledgementAsync(
        ClaimedOperation operation, string providerServerId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerServerId))
            throw new ArgumentException("A provider server ID is required.", nameof(providerServerId));
        await EnsureOwnedAsync(operation, ct);
        db.ChangeTracker.Clear();
        var row = await db.EnvironmentPowerOperations.SingleAsync(x => x.Id == operation.Id, ct);
        if (row.RestoreProviderServerId is not null && row.RestoreProviderServerId != providerServerId)
            throw new InvalidOperationException("The restore operation is already bound to a different provider server.");
        if (row.RestoreDispatchState == EnvironmentRestoreDispatchStates.Acknowledged &&
            row.ErrorCode is "provider_restore_server_unavailable" or "provider_restore_outcome_ambiguous")
        {
            var settings = await db.EnvironmentSleepSettings.SingleAsync(
                x => x.EnvironmentId == operation.EnvironmentId, ct);
            settings.PowerState = EnvironmentPowerStates.Waking;
            settings.StateChangedAt = clock.GetUtcNow();
            settings.LastErrorCode = null;
            settings.LastErrorMessage = null;
        }
        row.RestoreDispatchState = EnvironmentRestoreDispatchStates.Acknowledged;
        row.RestoreProviderServerId = providerServerId;
        row.RestoreReconcileAfter = null;
        if (row.ErrorCode != "provider_restore_processing_failed")
        {
            row.ErrorCode = null;
            row.ErrorMessage = null;
        }
        row.UpdatedAt = clock.GetUtcNow();
        await SaveOwnedAsync(operation, ct);
    }

    private async Task SaveRestoreRejectionAsync(ClaimedOperation operation, CancellationToken ct)
    {
        await EnsureOwnedAsync(operation, ct);
        db.ChangeTracker.Clear();
        var row = await db.EnvironmentPowerOperations.SingleAsync(x => x.Id == operation.Id, ct);
        row.RestoreDispatchState = EnvironmentRestoreDispatchStates.Rejected;
        row.RestoreReconcileAfter = null;
        row.UpdatedAt = clock.GetUtcNow();
        await SaveOwnedAsync(operation, ct);
    }

    private async Task SaveRestoreAmbiguityAsync(ClaimedOperation operation, CancellationToken ct)
    {
        await EnsureOwnedAsync(operation, ct);
        db.ChangeTracker.Clear();
        var row = await db.EnvironmentPowerOperations.SingleAsync(x => x.Id == operation.Id, ct);
        if (row.RestoreDispatchState != EnvironmentRestoreDispatchStates.Acknowledged)
            row.RestoreDispatchState = EnvironmentRestoreDispatchStates.Ambiguous;
        row.RestoreReconcileAfter = clock.GetUtcNow() + options.PollInterval;
        row.UpdatedAt = clock.GetUtcNow();
        await SaveOwnedAsync(operation, ct);
    }

    private async Task<bool> DeferRestoreReconciliationAsync(
        ClaimedOperation operation, CancellationToken ct, bool acknowledgedGraceElapsed = false,
        bool processingFailure = false)
    {
        await EnsureOwnedAsync(operation, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ChangeTracker.Clear();
        var row = await GetOwnedOperationForUpdateAsync(operation, ct);
        var settings = await db.EnvironmentSleepSettings.SingleAsync(
            x => x.EnvironmentId == operation.EnvironmentId, ct);
        var now = clock.GetUtcNow();
        var legacyAmbiguous = row.RestoreDispatchState is null && row.Step == RestorePending;
        if (row.RestoreDispatchState == EnvironmentRestoreDispatchStates.Dispatching || legacyAmbiguous)
            row.RestoreDispatchState = EnvironmentRestoreDispatchStates.Ambiguous;
        var acknowledged = row.RestoreDispatchState == EnvironmentRestoreDispatchStates.Acknowledged;
        var beyondDiscoveryPeriod = row.RestoreDispatchedAt is { } dispatchedAt &&
            now >= dispatchedAt + options.RestoreDiscoveryTimeout;
        var code = acknowledged
            ? processingFailure || row.ErrorCode == "provider_restore_processing_failed"
                ? "provider_restore_processing_failed"
            : acknowledgedGraceElapsed || row.ErrorCode == "provider_restore_server_unavailable"
                ? "provider_restore_server_unavailable" : "provider_restore_outcome_ambiguous"
            : legacyAmbiguous
            ? "provider_restore_legacy_ambiguous"
            : beyondDiscoveryPeriod
            ? "provider_restore_reconciliation_required"
            : "provider_restore_outcome_ambiguous";
        var tag = $"selfrun-restore-{operation.Id}";
        var message = legacyAmbiguous
            ? $"Wake operation {operation.Id} was left at restore_pending without durable dispatch evidence by an older worker. Its provider create outcome cannot be proven. Selfrun will not create or adopt a name-only server; inspect the provider for the expected restore and reconcile manually while preserving the snapshot."
            : acknowledged && code == "provider_restore_processing_failed"
            ? $"Wake operation {operation.Id} could not complete the acknowledged restore of server {row.RestoreProviderServerId}. No second create will be sent; inspect worker logs, provider account access, the server and its retained address or snapshot, then reconcile the operation."
            : acknowledged
            ? $"The provider acknowledged restored server {row.RestoreProviderServerId}, but its restore could not be verified or completed. No second create will be sent; check provider account access and inspect that exact server ID, then reconcile wake operation {operation.Id}."
            : $"The restore request may have been accepted, but no server with operation tag {tag} is visible. Selfrun will continue exact-tag discovery and will not send another create. If unresolved, inspect the provider account for this tag and reconcile operation {operation.Id}; the current snapshot and restore intent are retained.";
        if (beyondDiscoveryPeriod && row.RestoreDispatchState != EnvironmentRestoreDispatchStates.Acknowledged)
            message = $"Automatic restore reconciliation is unresolved beyond the discovery interval. No second create will be sent. Inspect the provider account for tag {tag}, reconcile wake operation {operation.Id}, and retain the current snapshot and restore intent.";
        row.Step = RestorePending;
        row.Status = EnvironmentPowerOperationStatuses.Queued;
        row.ErrorCode = code;
        row.ErrorMessage = message;
        row.CompletedAt = null;
        row.OwnershipToken = null;
        row.LeaseExpiresAt = null;
        row.RestoreReconcileAfter = now + options.PollInterval;
        row.UpdatedAt = now;
        var transientAcknowledged = acknowledged && code == "provider_restore_outcome_ambiguous";
        settings.PowerState = transientAcknowledged ? EnvironmentPowerStates.Waking : EnvironmentPowerStates.WakeFailed;
        settings.StateChangedAt = now;
        settings.LastErrorCode = transientAcknowledged ? null : code;
        settings.LastErrorMessage = transientAcknowledged ? null : message;
        await authority.EnsureCommitAuthorityAsync(db, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (!transientAcknowledged)
            logger?.LogWarning(
                "Wake operation {OperationId} is waiting for exact provider restore reconciliation; no new create will be sent.",
                operation.Id);
        return false;
    }

    private static bool IsDefinitiveRestoreRejection(Exception error)
    {
        if (error is ProviderApiException { IsAmbiguousOutcome: true })
            return false;
        if (error is ProviderApiException { IsAmbiguousOutcome: false })
            return true;
        if (error is ProviderApiException { StatusCode: { } status })
            return (int)status is >= 400 and < 500 &&
                status is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);
        return error is ArgumentException or NotSupportedException;
    }

    private async Task<ServerInstance> PrepareRestoredRegistrationAsync(
        ClaimedOperation operation, WakeContext context, string? discoveredProviderServerId, CancellationToken ct)
    {
        await EnsureOwnedAsync(operation, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ChangeTracker.Clear();
        var powerOperation = await GetOwnedOperationForUpdateAsync(operation, ct);
        var snapshot = await db.EnvironmentSnapshots.SingleAsync(x =>
            x.Id == context.Snapshot.Id && x.EnvironmentId == operation.EnvironmentId &&
            x.OrganizationId == operation.OrganizationId &&
            x.Status == EnvironmentSnapshotStatuses.Current, ct);
        var active = await db.ServerInstances.Where(x =>
            x.AppId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId &&
            x.Status != ServerInstance.RetiredStatus).ToListAsync(ct);
        if (active.Count > 1)
            throw new InvalidOperationException("Wake found multiple active server registrations.");

        if (active.Count == 1)
        {
            var registration = active[0];
            if (registration.ProviderAccountId != context.Account.Id ||
                !string.Equals(registration.Provider, context.Snapshot.Provider, StringComparison.OrdinalIgnoreCase) ||
                (registration.ProviderServerId is not null &&
                 registration.ProviderServerId != discoveredProviderServerId) ||
                (registration.ProviderServerId is not null && discoveredProviderServerId is null))
                throw new InvalidOperationException("The pending restore registration points at a different provider server.");
            if (registration.HostKeyFingerprint is null &&
                string.IsNullOrWhiteSpace(registration.HostKeyEnrollmentSecret))
                throw new InvalidOperationException("The pending restore registration has no host-key enrollment secret.");
            var lineage = ImageBuildTargetSnapshotLineageJson.Read(snapshot.PlacementJson);
            if (lineage is not null &&
                (lineage.RestoredServerInstanceId is not null || lineage.RestoredProviderServerId is not null))
            {
                if (lineage.PendingRestore is not null ||
                    lineage.RestoredServerInstanceId != registration.Id ||
                    lineage.RestoredProviderServerId != discoveredProviderServerId ||
                    string.IsNullOrWhiteSpace(discoveredProviderServerId) ||
                    registration.Status != "active" ||
                    registration.Region != snapshot.Region || registration.Sku != snapshot.Sku ||
                    registration.ProviderServerId != discoveredProviderServerId ||
                    powerOperation.RestoreDispatchState != EnvironmentRestoreDispatchStates.Acknowledged ||
                    powerOperation.RestoreProviderServerId != discoveredProviderServerId ||
                    !await db.RuntimeServers.AnyAsync(x =>
                        x.AppId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId &&
                        x.ProviderServerId == discoveredProviderServerId, ct))
                    throw new InvalidDataException("Restored snapshot lineage does not match this acknowledged placement.");

                // Finalizing placement clears pendingRestore, so re-prove the wake identity at the provider.
                await EnsureRestoreIdentityAsync(operation, context, discoveredProviderServerId, ct);
            }
            else
            {
                SavePendingRestoreLineage(snapshot, operation, registration.Id);
            }
            await authority.EnsureCommitAuthorityAsync(db, ct);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return registration;
        }

        if (discoveredProviderServerId is not null)
            throw new InvalidOperationException("A restored provider server exists without its pending server identity.");

        byte[] secret = ServerHostKeyEnrollment.CreateSecret();
        string protectedSecret;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            protectedSecret = scope.ServiceProvider.GetRequiredService<SecretEncryptionService>()
                .Encrypt(Convert.ToHexString(secret));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }

        var now = clock.GetUtcNow();
        var created = new ServerInstance
        {
            Id = Guid.NewGuid().ToString("N"),
            OrganizationId = operation.OrganizationId,
            AppId = operation.EnvironmentId,
            ProviderAccountId = context.Account.Id,
            PlanId = context.Server.PlanId,
            Sku = context.Snapshot.Sku,
            Image = context.Snapshot.ProviderImageId,
            Provider = context.Snapshot.Provider.ToLowerInvariant(),
            Region = context.Snapshot.Region,
            Status = "provisioning",
            BootstrapStatus = "pending",
            HostKeyEnrollmentSecret = protectedSecret,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.ServerInstances.Add(created);
        SavePendingRestoreLineage(snapshot, operation, created.Id);
        await authority.EnsureCommitAuthorityAsync(db, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return created;
    }

    private static void SavePendingRestoreLineage(
        EnvironmentSnapshot snapshot, ClaimedOperation operation, string serverInstanceId)
    {
        var lineage = ImageBuildTargetSnapshotLineageJson.Read(snapshot.PlacementJson);
        if (lineage is null)
            return;

        var pending = lineage.PendingRestore;
        if (pending is not null &&
            (pending.WakeOperationId != operation.Id || pending.SnapshotId != snapshot.Id ||
             pending.ServerInstanceId != serverInstanceId))
            throw new InvalidDataException("Snapshot lineage contains a different pending restore.");
        if (pending is null)
            snapshot.PlacementJson = ImageBuildTargetSnapshotLineageJson.SetPendingRestore(
                snapshot.PlacementJson, operation.Id, snapshot.Id, serverInstanceId);
    }

    private async Task<byte[]> ReadEnrollmentSecretAsync(string serverInstanceId, CancellationToken ct)
    {
        var encrypted = await db.ServerInstances.AsNoTracking()
            .Where(x => x.Id == serverInstanceId)
            .Select(x => x.HostKeyEnrollmentSecret)
            .SingleOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("The pending restore host-key enrollment secret is missing.");
        await using var scope = scopes.CreateAsyncScope();
        var secret = Convert.FromHexString(scope.ServiceProvider.GetRequiredService<SecretEncryptionService>()
            .Decrypt(encrypted));
        if (secret.Length != ServerHostKeyEnrollment.SecretLength)
        {
            CryptographicOperations.ZeroMemory(secret);
            throw new InvalidOperationException("The pending restore host-key enrollment secret is invalid.");
        }
        return secret;
    }

    private async Task AttachVolumesAsync(
        ClaimedOperation operation, WakeContext context, string serverId, CancellationToken ct)
    {
        var volumes = await db.AppStorageVolumes.AsNoTracking().Where(x =>
            x.AppId == operation.EnvironmentId && x.ProviderVolumeId != null).ToListAsync(ct);
        var placement = ParsePlacement(context.Snapshot.PlacementJson);
        var savedVolumeIds = placement.VolumeIds
            ?? throw new InvalidDataException("Snapshot volume placement metadata is missing.");
        if (!savedVolumeIds.Order(StringComparer.Ordinal).SequenceEqual(
            volumes.Select(x => x.ProviderVolumeId!).Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new InvalidOperationException("Snapshot volume placement no longer matches the durable storage records.");
        if (volumes.Count == 0)
            return;

        if (context.Provider is not IStorageVolumeProvider storage)
            throw new InvalidOperationException("The restored provider does not support durable volume attachment.");
        foreach (var volume in volumes)
        {
            if (volume.ProviderAccountId != context.Account.Id ||
                !string.Equals(volume.Provider, context.Snapshot.Provider, StringComparison.OrdinalIgnoreCase) ||
                volume.Region != context.Snapshot.Region)
                throw new InvalidOperationException("Durable volume ownership does not match the snapshot placement.");
            var remote = await storage.GetVolumeAsync(volume.ProviderVolumeId!, ct)
                ?? throw new InvalidOperationException("A durable provider volume is missing.");
            var expectedLabels = new Dictionary<string, string>
            {
                ["managed-by"] = "selfrun",
                ["app-id"] = operation.EnvironmentId,
                ["storage-name"] = volume.Name,
                ["purpose"] = "customer-storage"
            };
            if (remote.Id != volume.ProviderVolumeId || remote.Region != volume.Region ||
                remote.Name != AppStorageService.VolumeName(operation.EnvironmentId, volume.Name) ||
                expectedLabels.Any(x => !remote.Labels.TryGetValue(x.Key, out var value) || value != x.Value) ||
                (remote.ServerId is not null && remote.ServerId != serverId))
                throw new InvalidOperationException("Provider volume ownership could not be verified before attachment.");
            if (remote.ServerId is null)
            {
                await EnsureOwnedAsync(operation, ct);
                await storage.AttachVolumeAsync(remote.Id, serverId, ct);
            }
            var attached = await storage.GetVolumeAsync(remote.Id, ct);
            if (attached?.ServerId != serverId)
                throw new InvalidOperationException("The durable volume was not attached to the restored server.");
        }
    }

    private async Task<ProviderServerStatus?> WaitForServerObservationAsync(
        WakeContext context, string serverId, string? ipv4Fallback, bool requireReady, CancellationToken ct)
    {
        var startedAt = clock.GetUtcNow();
        var deadline = startedAt + (requireReady ? options.SshReadyTimeout : options.RestoreMissingServerTimeout);
        DateTimeOffset? missingDeadline = startedAt + options.RestoreMissingServerTimeout;
        var observedServer = false;
        HttpStatusCode? accessFailure = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var observationDeadline = missingDeadline is { } missing && missing < deadline ? missing : deadline;
            var remaining = observationDeadline - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                if (accessFailure is { } statusCode)
                {
                    logger?.LogWarning("Provider access to acknowledged restore server {ServerId} failed (HTTP {StatusCode}).",
                        serverId, (int)statusCode);
                    throw new RestoreReadinessTimeoutException("Provider access to the restored server could not be verified.");
                }
                if (requireReady && observedServer && observationDeadline == deadline)
                    throw new RestoreReadinessTimeoutException("The restored provider server did not become ready.");
                return null;
            }

            ProviderServerStatus? status;
            using var timeout = new CancellationTokenSource(remaining, clock);
            using var observation = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            try
            {
                status = await context.Provider.GetServerStatusAsync(serverId, observation.Token);
                accessFailure = null;
            }
            catch (HttpRequestException error) when (error.StatusCode is null or
                HttpStatusCode.NotFound or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
                error.StatusCode is { } statusCode && (int)statusCode >= 500)
            {
                // Access can recover just after a provider acknowledges a create. Give it the
                // same grace period as a missing server, but report sustained denial separately.
                if (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    accessFailure = error.StatusCode;
                else if (error.StatusCode == HttpStatusCode.NotFound)
                    accessFailure = null;
                status = null;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                status = null;
            }
            ct.ThrowIfCancellationRequested();
            if (status is not null && status.Id != serverId)
                throw new InvalidOperationException("The provider returned a different server identity during restore.");
            if (status is null || status.Status == "not_found")
                missingDeadline ??= clock.GetUtcNow() + options.RestoreMissingServerTimeout;
            else
            {
                missingDeadline = null;
                observedServer = true;
                if (!requireReady || status.IsRunning &&
                    (!string.IsNullOrWhiteSpace(status.Ipv4Address) || !string.IsNullOrWhiteSpace(ipv4Fallback)))
                    return status;
            }

            observationDeadline = missingDeadline is { } nextMissing && nextMissing < deadline ? nextMissing : deadline;
            remaining = observationDeadline - clock.GetUtcNow();
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining < options.PollInterval ? remaining : options.PollInterval, clock, ct);
        }
    }

    private async Task SaveRestoredServerAsync(
        ClaimedOperation operation, WakeContext context, ProviderServerStatus status, CancellationToken ct)
    {
        await EnsureOwnedAsync(operation, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ChangeTracker.Clear();
        var powerOperation = await GetOwnedOperationForUpdateAsync(operation, ct);
        if (powerOperation.RestoreDispatchState != EnvironmentRestoreDispatchStates.Acknowledged ||
            powerOperation.RestoreProviderServerId != status.Id)
            throw new InvalidOperationException("The restored provider server has no durable acknowledgement for this wake operation.");
        var servers = await db.ServerInstances.Where(x =>
            x.AppId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId &&
            x.Status != ServerInstance.RetiredStatus).ToListAsync(ct);
        if (servers.Count != 1)
            throw new InvalidOperationException("Wake requires exactly one current server registration.");
        var server = servers[0];
        var snapshot = await db.EnvironmentSnapshots.SingleAsync(x =>
            x.Id == context.Snapshot.Id &&
            x.EnvironmentId == operation.EnvironmentId &&
            x.OrganizationId == operation.OrganizationId &&
            x.Status == EnvironmentSnapshotStatuses.Current, ct);
        var lineage = ImageBuildTargetSnapshotLineageJson.Read(snapshot.PlacementJson);
        ServerInstance? snapshotSource = null;
        if (lineage is not null)
        {
            snapshotSource = await db.ServerInstances.SingleOrDefaultAsync(x =>
                x.Id == lineage.SnapshotSourceServerInstanceId &&
                x.AppId == operation.EnvironmentId &&
                x.OrganizationId == operation.OrganizationId, ct);
            if (lineage.Version != 1 ||
                lineage.RestoredServerInstanceId is not null && lineage.RestoredServerInstanceId != server.Id ||
                lineage.RestoredProviderServerId is not null && lineage.RestoredProviderServerId != status.Id ||
                snapshotSource is null ||
                snapshotSource.ProviderAccountId != lineage.ProviderAccountId ||
                !string.Equals(snapshotSource.Provider, lineage.Provider, StringComparison.OrdinalIgnoreCase) ||
                snapshotSource.Region != lineage.Region ||
                (snapshotSource.Sku ?? "unknown") != lineage.Sku ||
                snapshotSource.BuildPlatform != lineage.Platform ||
                snapshotSource.BuildPlatformObservedAt != lineage.PlatformObservedAt ||
                server.ProviderServerId is not null && server.ProviderServerId != status.Id &&
                    !(server.Id == snapshotSource.Id &&
                      server.ProviderServerId == lineage.SnapshotSourceProviderServerId &&
                      lineage.RestoredProviderServerId is null) ||
                snapshotSource.ProviderServerId != lineage.SnapshotSourceProviderServerId &&
                    !(snapshotSource.Id == server.Id &&
                      lineage.RestoredServerInstanceId == server.Id &&
                      lineage.RestoredProviderServerId == status.Id &&
                      server.ProviderServerId == status.Id) ||
                snapshotSource.Id != server.Id && snapshotSource.Status != ServerInstance.RetiredStatus ||
                snapshot.ProviderAccountId != lineage.ProviderAccountId ||
                !string.Equals(snapshot.Provider, lineage.Provider, StringComparison.OrdinalIgnoreCase) ||
                snapshot.Region != lineage.Region ||
                snapshot.Sku != lineage.Sku)
                throw new InvalidOperationException("The restored server does not match the snapshot's verified build-target lineage.");
        }
        var runtime = await db.RuntimeServers.SingleAsync(x =>
            x.AppId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId, ct);
        var placement = ParsePlacement(snapshot.PlacementJson);
        var source = context.SnapshotSourceServer;
        if (placement.SnapshotSource is { } sourceIdentity &&
            (source is null || sourceIdentity.ServerInstanceId != source.Id ||
             sourceIdentity.ProviderServerId != source.ProviderServerId ||
             sourceIdentity.ProviderAccountId != source.ProviderAccountId ||
             !string.Equals(sourceIdentity.Provider, source.Provider, StringComparison.OrdinalIgnoreCase) ||
             sourceIdentity.Region != source.Region))
            throw new InvalidDataException("The selected retired server does not match snapshot source metadata.");
        if (placement.BuildTarget is { } buildTarget)
        {
            if (source is null ||
                buildTarget.Version != 1 ||
                buildTarget.SnapshotSourceServerInstanceId != source.Id ||
                buildTarget.SnapshotSourceProviderServerId != source.ProviderServerId ||
                buildTarget.ProviderAccountId != source.ProviderAccountId ||
                !string.Equals(buildTarget.Provider, source.Provider, StringComparison.OrdinalIgnoreCase) ||
                buildTarget.Region != source.Region ||
                buildTarget.Sku != (source.Sku ?? "unknown") ||
                buildTarget.ProviderAccountId != snapshot.ProviderAccountId ||
                !string.Equals(buildTarget.Provider, snapshot.Provider, StringComparison.OrdinalIgnoreCase) ||
                buildTarget.Region != snapshot.Region ||
                buildTarget.Sku != snapshot.Sku)
                throw new InvalidDataException("Build-target lineage does not match the retired snapshot source.");
            if (!await db.EnvironmentPowerOperations.AsNoTracking().AnyAsync(x =>
                    x.Id == snapshot.Id && x.EnvironmentId == operation.EnvironmentId &&
                    x.OrganizationId == operation.OrganizationId && x.Kind == "sleep" &&
                    x.Status == EnvironmentPowerOperationStatuses.Completed, ct))
                throw new InvalidDataException("Build-target lineage does not belong to a completed sleep snapshot.");
            var pending = buildTarget.PendingRestore;
            var alreadyRestored = buildTarget.RestoredServerInstanceId == server.Id &&
                buildTarget.RestoredProviderServerId == status.Id;
            if (!alreadyRestored && (pending is null || pending.WakeOperationId != operation.Id ||
                pending.SnapshotId != snapshot.Id || pending.ServerInstanceId != server.Id))
                throw new InvalidDataException("Snapshot lineage is not bound to this restore operation.");
            snapshot.PlacementJson = ImageBuildTargetSnapshotLineageJson.SetRestoredServer(
                snapshot.PlacementJson, server.Id, status.Id);
            server.BuildPlatform = buildTarget.Platform;
            server.BuildPlatformObservedAt = buildTarget.PlatformObservedAt;
        }
        if (server.ProviderAccountId != context.Account.Id ||
            !string.Equals(server.Provider, context.Snapshot.Provider, StringComparison.OrdinalIgnoreCase) ||
            (server.ProviderServerId is not null && server.ProviderServerId != status.Id) ||
            runtime.ProviderAccountId != context.Account.Id ||
            !string.Equals(runtime.Provider, context.Snapshot.Provider, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The pending server registration and runtime ownership do not match the snapshot.");
        if (await db.ServerInstances.AsNoTracking().AnyAsync(x =>
                x.Id != server.Id && x.ProviderAccountId == context.Account.Id &&
                x.Provider.ToLower() == context.Snapshot.Provider.ToLower() &&
                x.ProviderServerId == status.Id, ct) ||
            await db.RuntimeServers.AsNoTracking().AnyAsync(x =>
                (x.AppId != operation.EnvironmentId || x.OrganizationId != operation.OrganizationId) &&
                x.ProviderAccountId == context.Account.Id &&
                x.Provider.ToLower() == context.Snapshot.Provider.ToLower() &&
                x.ProviderServerId == status.Id, ct))
            throw new InvalidOperationException("The restored provider server is registered to another environment.");

        var now = clock.GetUtcNow();
        server.ProviderServerId = status.Id;
        server.IpAddress = status.Ipv4Address;
        server.Region = context.Snapshot.Region;
        server.Sku = context.Snapshot.Sku;
        if (lineage is not null)
        {
            server.BuildPlatform = lineage.Platform;
            server.BuildPlatformObservedAt = lineage.PlatformObservedAt;
        }
        server.Status = "active";
        if (server.HostKeyFingerprint is null)
            server.BootstrapStatus = "pending";
        server.UpdatedAt = now;
        if (lineage is not null)
            snapshot.PlacementJson = ImageBuildTargetSnapshotLineageJson.SetRestoredServer(
                snapshot.PlacementJson, server.Id, status.Id);
        runtime.ProviderServerId = status.Id;
        runtime.UpdatedAt = now;
        var settings = await db.EnvironmentSleepSettings.SingleAsync(
            x => x.EnvironmentId == operation.EnvironmentId, ct);
        if (powerOperation.ErrorCode != "provider_restore_processing_failed")
        {
            settings.PowerState = EnvironmentPowerStates.Waking;
            settings.StateChangedAt = now;
            settings.LastErrorCode = null;
            settings.LastErrorMessage = null;
        }
        if (context.Address is not null)
        {
            var address = await db.EnvironmentRetainedAddresses.SingleAsync(x =>
                x.Id == context.Address.Id && x.EnvironmentId == operation.EnvironmentId, ct);
            address.State = EnvironmentRetainedAddressStates.Assigned;
        }
        await authority.EnsureCommitAuthorityAsync(db, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task EnrollRestoredHostKeyAsync(
        ClaimedOperation operation, string serverInstanceId, string ipAddress, CancellationToken ct)
    {
        var server = await db.ServerInstances.AsNoTracking().SingleAsync(x =>
            x.Id == serverInstanceId && x.AppId == operation.EnvironmentId &&
            x.OrganizationId == operation.OrganizationId &&
            x.Status != ServerInstance.RetiredStatus, ct);
        if (server.HostKeyFingerprint is not null)
        {
            if (server.HostKeyEnrollmentSecret is not null || server.BootstrapStatus != "ready")
                await PersistRestoredHostKeyAsync(operation, serverInstanceId, server.HostKeyFingerprint, ct);
            return;
        }

        if (enrollmentProbe is null)
            throw new InvalidOperationException("SSH host-key enrollment is unavailable during wake.");
        var secret = await ReadEnrollmentSecretAsync(serverInstanceId, ct);
        try
        {
            var deadline = clock.GetUtcNow() + options.SshReadyTimeout;
            while (clock.GetUtcNow() < deadline)
            {
                ct.ThrowIfCancellationRequested();
                var remaining = deadline - clock.GetUtcNow();
                var timeout = remaining < TimeSpan.FromSeconds(5) ? remaining : TimeSpan.FromSeconds(5);
                var observation = await enrollmentProbe.ObserveAsync(ipAddress, 22, timeout, ct);
                var fingerprint = ServerHostKeyEnrollment.VerifyRestore(
                    serverInstanceId, operation.Id, secret, observation);
                if (fingerprint is not null)
                {
                    await PersistRestoredHostKeyAsync(operation, serverInstanceId, fingerprint, ct);
                    return;
                }
                var wait = deadline - clock.GetUtcNow();
                if (wait <= TimeSpan.Zero)
                    break;
                await Task.Delay(wait < options.PollInterval ? wait : options.PollInterval, clock, ct);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }

        throw new RestoreReadinessTimeoutException(
            "The restored server did not publish a verifiable SSH host-key enrollment proof.");
    }

    private async Task PersistRestoredHostKeyAsync(
        ClaimedOperation operation, string serverInstanceId, string fingerprint, CancellationToken ct)
    {
        await EnsureOwnedAsync(operation, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ChangeTracker.Clear();
        _ = await GetOwnedOperationForUpdateAsync(operation, ct);
        var server = await db.ServerInstances.SingleAsync(x =>
            x.Id == serverInstanceId && x.AppId == operation.EnvironmentId &&
            x.OrganizationId == operation.OrganizationId &&
            x.Status != ServerInstance.RetiredStatus, ct);
        if (server.HostKeyFingerprint is not null && server.HostKeyFingerprint != fingerprint)
            throw new InvalidOperationException("The restored server registration already has a different host-key pin.");
        server.HostKeyFingerprint = fingerprint;
        server.HostKeyVerifiedAt ??= clock.GetUtcNow();
        server.HostKeyEnrollmentSecret = null;
        server.BootstrapStatus = "ready";
        server.UpdatedAt = clock.GetUtcNow();
        await authority.EnsureCommitAuthorityAsync(db, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task StartServicesAsync(ClaimedOperation operation, CancellationToken ct)
    {
        var context = await LoadContextAsync(operation, ct);
        var server = await LoadActiveServerAsync(operation, ct);
        if (string.IsNullOrWhiteSpace(server.HostKeyFingerprint) || server.BootstrapStatus != "ready")
            throw new InvalidOperationException("The restored server has no newly verified SSH host key.");
        var command = await BuildStartServicesCommandAsync(operation.EnvironmentId, context.App.Slug, ct);
        await EnsureOwnedAsync(operation, ct);
        var result = await ssh.ExecuteCommandAsync(
            new SshTarget(server.Id, Required(server.IpAddress, "Restored server address is missing."),
                server.HostKeyFingerprint),
            sshOptions.Value.Username,
            GetPrivateKey(),
            command,
            (_, _) => Task.CompletedTask,
            ct);
        if (result != 0)
            throw new InvalidOperationException("The restored environment services did not become healthy.");
    }

    private async Task<string> BuildStartServicesCommandAsync(
        string environmentId, string appSlug, CancellationToken ct)
    {
        var successfulDeployments = await db.Deployments.AsNoTracking()
            .Where(x => x.AppId == environmentId && x.Status == DeploymentStatus.Succeeded &&
                x.AssetReleaseId == null && x.Services.Any())
            .Select(x => new { x.Id, x.CompletedAt, x.CreatedAt })
            .ToListAsync(ct);
        var deploymentId = successfulDeployments
            .OrderByDescending(x => x.CompletedAt)
            .ThenByDescending(x => x.CreatedAt)
            .Select(x => x.Id)
            .FirstOrDefault();
        var services = deploymentId is null
            ? new List<DeploymentService>()
            : await db.DeploymentServices.AsNoTracking()
                .Where(x => x.DeploymentId == deploymentId)
                .OrderBy(x => x.Name)
                .ToListAsync(ct);
        var healthChecks = services.Select((service, index) => (service, index))
            .Where(x => x.service.Public)
            .Select(x => (Port: 18080 + x.index, x.service.HealthPath))
            .ToArray();
        var volumeIds = await db.AppStorageVolumes.AsNoTracking()
            .Where(x => x.AppId == environmentId && x.ProviderVolumeId != null)
            .Select(x => x.ProviderVolumeId!)
            .ToListAsync(ct);
        return EnvironmentComposeCommands.StartServices(appSlug, healthChecks, volumeIds);
    }

    private async Task PublishDnsAsync(ClaimedOperation operation, CancellationToken ct)
    {
        var context = await LoadContextAsync(operation, ct);
        var server = await LoadActiveServerAsync(operation, ct);
        var address = Required(server.IpAddress, "Restored server address is missing.");
        if (context.Settings.AddressMode == EnvironmentAddressModes.Retained)
        {
            var retained = context.Address
                ?? throw new InvalidOperationException("The retained address is missing.");
            if (retained.Ipv4 != address)
                throw new InvalidOperationException("The restored server is not using the environment's retained address.");
            var managed = await db.Domains.AsNoTracking().Where(x =>
                x.AppId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId &&
                x.Status != DomainBindingService.StatusDisabled &&
                x.Kind == DomainBindingService.KindSelfrunSubdomain).ToListAsync(ct);
            foreach (var domain in managed)
            {
                if (managedDomains.Value.ManageDnsRecords &&
                    !managedDomains.Value.Contains(domain.Hostname))
                    throw new InvalidOperationException("A Selfrun domain is outside the configured managed DNS suffix.");
                var published = await WithCurrentOwnedManagedBindingAsync(operation, domain, async (_, current) =>
                {
                    if (managedDomains.Value.ManageDnsRecords)
                        await dns.UpsertDnsRecordAsync(current.Hostname, address, ct);
                }, ct);
                if (!published)
                    continue;
                await dns.WaitForPropagationAsync(domain.Hostname, address, TimeSpan.FromSeconds(30), ct);
                await SaveDomainTargetIfStillOwnedAsync(operation, domain, address, ct);
            }

            var custom = await db.Domains.Where(x =>
                x.AppId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId &&
                x.Status != DomainBindingService.StatusDisabled &&
                x.Kind == DomainBindingService.KindCustomDomain &&
                x.DnsStatus == DomainBindingService.DnsVerified).ToListAsync(ct);
            foreach (var domain in custom)
            {
                if (customDomainVerification is null)
                    throw new InvalidOperationException("Custom-domain verification is unavailable during wake.");
                await EnsureOwnedAsync(operation, ct);
                await customDomainVerification.VerifyAsync(domain, ct);
            }
            return;
        }
        if (context.Settings.AddressMode != EnvironmentAddressModes.Dynamic ||
            !managedDomains.Value.ManageDnsRecords)
            throw new InvalidOperationException("Managed DNS publication is unavailable for this address mode.");

        var domains = await db.Domains.AsNoTracking().Where(x =>
            x.AppId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId &&
            x.Status != DomainBindingService.StatusDisabled &&
            x.Kind == DomainBindingService.KindSelfrunSubdomain).ToListAsync(ct);
        foreach (var domain in domains)
        {
            if (!managedDomains.Value.Contains(domain.Hostname))
                throw new InvalidOperationException("A Selfrun domain is outside the configured managed DNS suffix.");
            var published = await WithCurrentOwnedManagedBindingAsync(operation, domain,
                (_, current) => dns.UpsertDnsRecordAsync(current.Hostname, address, ct), ct);
            if (!published)
                continue;
            await dns.WaitForPropagationAsync(domain.Hostname, address, TimeSpan.FromSeconds(30), ct);
            await SaveDomainTargetIfStillOwnedAsync(operation, domain, address, ct);
        }
    }

    private async Task<bool> WithCurrentOwnedManagedBindingAsync(
        ClaimedOperation operation, Domain candidate,
        Func<SelfrunDbContext, Domain, Task> mutation, CancellationToken ct)
    {
        await EnsureOwnedAsync(operation, ct);
        await using var scope = scopes.CreateAsyncScope();
        var mutationDb = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var preparations = scope.ServiceProvider.GetRequiredService<DeploymentPreparationService>();
        var ownership = scope.ServiceProvider.GetRequiredService<ManagedDomainDnsOwnershipService>();
        return await preparations.LockedAsync(candidate.AppId, async () =>
        {
            var now = clock.GetUtcNow();
            var currentOperation = await mutationDb.EnvironmentPowerOperations.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == operation.Id &&
                    x.OrganizationId == operation.OrganizationId &&
                    x.EnvironmentId == operation.EnvironmentId &&
                    x.OwnershipToken == operation.OwnerToken &&
                    x.Status == EnvironmentPowerOperationStatuses.Running, ct);
            if (currentOperation?.LeaseExpiresAt is not { } leaseExpiresAt || leaseExpiresAt <= now)
                throw new UnauthorizedAccessException("Wake operation ownership changed before DNS publication.");

            var current = await ownership.FindCurrentOwnedBindingAsync(
                candidate.Id, candidate.AppId, candidate.OrganizationId, candidate.Hostname, ct);
            if (current is null || current.Status == DomainBindingService.StatusDisabled ||
                await mutationDb.RegionalHostnameRoutes.AnyAsync(route => route.Hostname == current.Hostname, ct))
                return false;
            await authority.EnsureCommitAuthorityAsync(mutationDb, ct);
            await mutation(mutationDb, current);
            return true;
        }, ct);
    }

    private async Task SaveDomainTargetIfStillOwnedAsync(
        ClaimedOperation operation, Domain candidate, string address, CancellationToken ct)
    {
        await WithCurrentOwnedManagedBindingAsync(operation, candidate, async (mutationDb, current) =>
        {
            var tracked = await mutationDb.Domains.SingleAsync(x =>
                x.Id == current.Id && x.AppId == current.AppId &&
                x.OrganizationId == current.OrganizationId && x.Hostname == current.Hostname, ct);
            tracked.TargetIp = address;
            tracked.DnsStatus = DomainBindingService.DnsVerified;
            tracked.UpdatedAt = clock.GetUtcNow();
        }, ct);
    }

    private async Task FinishWakeAsync(ClaimedOperation operation, CancellationToken ct)
    {
        await EnsureOwnedAsync(operation, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ChangeTracker.Clear();
        var settings = await db.EnvironmentSleepSettings.SingleAsync(
            x => x.EnvironmentId == operation.EnvironmentId, ct);
        var server = await db.ServerInstances.SingleAsync(x =>
            x.AppId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId &&
            x.Status != ServerInstance.RetiredStatus, ct);
        if (server.ProviderServerId is null || server.IpAddress is null)
            throw new InvalidOperationException("Wake cannot finish without a ready restored server.");
        var row = await GetOwnedOperationForUpdateAsync(operation, ct);
        var now = clock.GetUtcNow();
        settings.PowerState = EnvironmentPowerStates.Awake;
        settings.StateChangedAt = now;
        settings.LastActivityAt = now;
        settings.LastActivityKind = "wake";
        settings.LastErrorCode = null;
        settings.LastErrorMessage = null;
        if (settings.KeepAwakeUntil <= now)
            settings.KeepAwakeUntil = null;
        row.Status = EnvironmentPowerOperationStatuses.Completed;
        row.Step = "completed";
        row.ErrorCode = null;
        row.ErrorMessage = null;
        row.CompletedAt = now;
        row.OwnershipToken = null;
        row.LeaseExpiresAt = null;
        row.UpdatedAt = now;
        db.AuditEvents.Add(new AuditEvent
        {
            Id = Guid.NewGuid().ToString("N"),
            OrganizationId = operation.OrganizationId,
            AppId = operation.EnvironmentId,
            Actor = "worker",
            Action = "environment.woke",
            Details = operation.Id,
            CreatedAt = now
        });
        await authority.EnsureCommitAuthorityAsync(db, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task HandleFailureAsync(ClaimedOperation operation, Exception error, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var current = await db.EnvironmentPowerOperations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == operation.Id, ct);
        if (current is null || current.OwnershipToken != operation.OwnerToken ||
            current.LeaseExpiresAt is null || current.LeaseExpiresAt <= clock.GetUtcNow() ||
            current.Status != EnvironmentPowerOperationStatuses.Running)
            return;

        if (current.Step == RestorePending &&
            current.RestoreDispatchState == EnvironmentRestoreDispatchStates.Acknowledged)
        {
            await DeferRestoreReconciliationAsync(operation, ct, processingFailure: true);
            return;
        }

        var reconciliationPending = current.Step == RestorePending &&
            current.RestoreDispatchState is
                EnvironmentRestoreDispatchStates.Dispatching or
                EnvironmentRestoreDispatchStates.Ambiguous or
                EnvironmentRestoreDispatchStates.Acknowledged;
        var beyondDiscoveryPeriod = current.RestoreDispatchedAt is { } dispatchedAt &&
            clock.GetUtcNow() >= dispatchedAt + options.RestoreDiscoveryTimeout;
        var code = reconciliationPending
            ? beyondDiscoveryPeriod
                ? "provider_restore_reconciliation_required"
                : "provider_restore_outcome_ambiguous"
            : FailureCode(current.Step, error);
        var message = reconciliationPending
            ? $"The provider restore outcome is unresolved for wake operation {operation.Id}. Selfrun will only reconcile provider resources tagged selfrun-restore-{operation.Id}; it will never submit a second create. If unresolved, inspect that exact tag in the configured provider account and retain the current snapshot."
            : current.Step switch
        {
            Restore => "The environment could not be restored; the current snapshot was retained for retry.",
            StartServices => "The restored server could not start healthy services.",
            PublishDns => "Managed DNS could not be verified against the restored server address.",
            _ => $"Wake could not complete at step '{current.Step ?? "claim"}'."
        };
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ChangeTracker.Clear();
        var row = await GetOwnedOperationForUpdateAsync(operation, ct);
        var settings = await db.EnvironmentSleepSettings.SingleAsync(
            x => x.EnvironmentId == operation.EnvironmentId, ct);
        var now = clock.GetUtcNow();
        var terminal = row.RestoreDispatchState == EnvironmentRestoreDispatchStates.Rejected ||
            (!reconciliationPending && IsTerminalFailure(error));
        row.Status = terminal
            ? EnvironmentPowerOperationStatuses.Failed
            : EnvironmentPowerOperationStatuses.Queued;
        if (reconciliationPending)
        {
            row.Step = RestorePending;
            if (row.RestoreDispatchState == EnvironmentRestoreDispatchStates.Dispatching)
                row.RestoreDispatchState = EnvironmentRestoreDispatchStates.Ambiguous;
            row.RestoreReconcileAfter = now + options.PollInterval;
        }
        row.ErrorCode = code;
        row.ErrorMessage = message;
        row.CompletedAt = terminal ? now : null;
        row.OwnershipToken = null;
        row.LeaseExpiresAt = null;
        row.UpdatedAt = now;
        settings.PowerState = EnvironmentPowerStates.WakeFailed;
        settings.StateChangedAt = now;
        settings.LastErrorCode = code;
        settings.LastErrorMessage = message;
        if (terminal)
            await FailLinkedDeploymentAsync(row, now, message, ct);
        await authority.EnsureCommitAuthorityAsync(db, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        logger?.LogWarning("Wake operation {OperationId} {Disposition} at {Step} ({FailureType}, {ErrorCode}).",
            operation.Id, terminal ? "failed" : "remains queued", current.Step, error.GetType().Name, code);
    }

    private async Task FailLinkedDeploymentAsync(
        EnvironmentPowerOperation operation, DateTimeOffset now, string message, CancellationToken ct)
    {
        if (operation.DeploymentId is not { } deploymentId)
            return;
        var deployment = await db.Deployments.SingleOrDefaultAsync(x =>
            x.Id == deploymentId && x.AppId == operation.EnvironmentId &&
            x.OrganizationId == operation.OrganizationId, ct);
        if (deployment is null ||
            deployment.Status is not (DeploymentStatus.Queued or DeploymentStatus.WaitingForBuild) ||
            deployment.OwnershipToken is not null)
            return;
        deployment.Status = DeploymentStatus.Failed;
        deployment.FailureCode = "environment_wake_failed";
        deployment.FailureMessage = message;
        deployment.CompletedAt = now;
        deployment.UpdatedAt = now;
        await DeploymentMutation.RecordEnvironmentActivityAsync(db, operation.EnvironmentId, now, ct);
        db.DeploymentEvents.Add(new DeploymentEvent
        {
            Id = Guid.NewGuid().ToString("N"),
            DeploymentId = deployment.Id,
            Level = EventLevel.Error,
            Message = "Deployment failed because its environment could not be restored from the current snapshot.",
            MetadataJson = JsonSerializer.Serialize(new
            {
                phase = "environment_wake",
                outcome = "failed",
                power_operation_id = operation.Id,
                error_code = "environment_wake_failed"
            }),
            CreatedAt = now
        });
    }

    private static bool IsTerminalFailure(Exception error) =>
        error is InvalidOperationException or InvalidDataException or
            SshHostKeyTrustException or ProviderCatalogException ||
        error is ProviderApiException { StatusCode: { } status } &&
            (int)status is >= 400 and < 500 &&
            status is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);

    private async Task<WakeContext> LoadContextAsync(ClaimedOperation operation, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var app = await db.Apps.AsNoTracking().SingleAsync(x =>
            x.Id == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId, ct);
        var organization = await db.Organizations.AsNoTracking().SingleAsync(
            x => x.Id == operation.OrganizationId, ct);
        var settings = await db.EnvironmentSleepSettings.AsNoTracking().SingleAsync(
            x => x.EnvironmentId == operation.EnvironmentId, ct);
        var snapshot = await db.EnvironmentSnapshots.AsNoTracking().SingleAsync(x =>
            x.EnvironmentId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId &&
            x.Status == EnvironmentSnapshotStatuses.Current && x.ProviderImageId != null, ct);
        var activeServers = await db.ServerInstances.AsNoTracking().Where(x =>
            x.AppId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId &&
            x.Status != ServerInstance.RetiredStatus).ToListAsync(ct);
        if (activeServers.Count > 1)
            throw new InvalidOperationException("Wake found multiple active server registrations.");

        var placement = ParsePlacement(snapshot.PlacementJson);
        var source = placement.SnapshotSource;
        if (placement.BuildTarget is { } lineage)
        {
            if (lineage.Version != 1 ||
                string.IsNullOrWhiteSpace(lineage.ServerInstanceId) ||
                string.IsNullOrWhiteSpace(lineage.ProviderServerId) ||
                string.IsNullOrWhiteSpace(lineage.ProviderAccountId) ||
                string.IsNullOrWhiteSpace(lineage.Provider) ||
                string.IsNullOrWhiteSpace(lineage.Region) ||
                !ImagePublicationValidation.IsPlatform(lineage.Platform) ||
                lineage.ProviderAccountId != snapshot.ProviderAccountId ||
                !string.Equals(lineage.Provider, snapshot.Provider, StringComparison.OrdinalIgnoreCase) ||
                lineage.Region != snapshot.Region || lineage.Sku != snapshot.Sku)
                throw new InvalidDataException("Build-target lineage does not match the current snapshot placement.");
            if (source is not null &&
                (source.ServerInstanceId != lineage.SnapshotSourceServerInstanceId ||
                 source.ProviderServerId != lineage.SnapshotSourceProviderServerId ||
                 source.ProviderAccountId != lineage.ProviderAccountId ||
                 !string.Equals(source.Provider, lineage.Provider, StringComparison.OrdinalIgnoreCase) ||
                 source.Region != lineage.Region))
                throw new InvalidDataException("Snapshot source identity conflicts with build-target lineage.");
            source ??= new SnapshotSource(
                lineage.SnapshotSourceServerInstanceId,
                lineage.SnapshotSourceProviderServerId,
                lineage.ProviderAccountId,
                lineage.Provider,
                lineage.Region);
        }
        ServerInstance? snapshotSourceServer = null;
        if (source is not null)
        {
            if (string.IsNullOrWhiteSpace(source.ServerInstanceId) ||
                string.IsNullOrWhiteSpace(source.ProviderServerId) ||
                string.IsNullOrWhiteSpace(source.ProviderAccountId) ||
                string.IsNullOrWhiteSpace(source.Provider) ||
                string.IsNullOrWhiteSpace(source.Region) ||
                source.ProviderAccountId != snapshot.ProviderAccountId ||
                !string.Equals(source.Provider, snapshot.Provider, StringComparison.OrdinalIgnoreCase) ||
                source.Region != snapshot.Region)
                throw new InvalidDataException("Snapshot source identity is incomplete or does not match provider placement.");
            snapshotSourceServer = await db.ServerInstances.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Id == source.ServerInstanceId && x.AppId == operation.EnvironmentId &&
                x.OrganizationId == operation.OrganizationId && x.Status == ServerInstance.RetiredStatus, ct)
                ?? throw new InvalidOperationException("The exact retired snapshot source registration is missing.");
            if (snapshotSourceServer.ProviderServerId != source.ProviderServerId ||
                snapshotSourceServer.ProviderAccountId != source.ProviderAccountId ||
                !string.Equals(snapshotSourceServer.Provider, source.Provider, StringComparison.OrdinalIgnoreCase) ||
                snapshotSourceServer.Region != source.Region)
                throw new InvalidDataException("The retired server does not match the snapshot source identity.");
        }
        var server = activeServers.SingleOrDefault() ?? snapshotSourceServer
            ?? throw new InvalidOperationException("Wake requires an active registration or exact retired snapshot source.");
        var runtime = await db.RuntimeServers.AsNoTracking().SingleAsync(x =>
            x.AppId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId, ct);
        if (server.ProviderAccountId is null ||
            !Enum.TryParse<CloudProvider>(snapshot.Provider, true, out var providerType) ||
            !Enum.IsDefined(providerType) ||
            server.ProviderAccountId != snapshot.ProviderAccountId ||
            !string.Equals(server.Provider, snapshot.Provider, StringComparison.OrdinalIgnoreCase) ||
            runtime.ProviderAccountId != snapshot.ProviderAccountId ||
            !string.Equals(runtime.Provider, snapshot.Provider, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Snapshot, retired server, and runtime provider ownership do not match.");
        var account = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == snapshot.ProviderAccountId && x.OrganizationId == operation.OrganizationId, ct)
            ?? throw new InvalidOperationException("The snapshot provider account does not belong to the environment organization.");
        if (account.ProviderType != providerType)
            throw new InvalidOperationException("The snapshot provider account type does not match its provider.");
        var client = await providerClients.CreateAsync(
            operation.OrganizationId, account.Id, ct, allowDisabled: false);
        if (client.Provider != providerType || client is not IVpsProviderSnapshotClient snapshots)
            throw new InvalidOperationException("The registered provider does not expose snapshot restore operations.");
        var address = settings.AddressMode == EnvironmentAddressModes.Retained
            ? await db.EnvironmentRetainedAddresses.AsNoTracking().SingleOrDefaultAsync(x =>
                x.EnvironmentId == operation.EnvironmentId &&
                x.OrganizationId == operation.OrganizationId &&
                x.State != EnvironmentRetainedAddressStates.Released, ct)
            : null;
        if (settings.AddressMode == EnvironmentAddressModes.Retained &&
            (address is null || address.ProviderAccountId != account.Id ||
             !string.Equals(address.Provider, snapshot.Provider, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The retained address is not owned by the snapshot provider account.");
        if (address?.ProviderAddressId.StartsWith("pending:", StringComparison.Ordinal) == true)
            throw new InvalidOperationException("The retained-address allocation requires provider reconciliation.");
        if (settings.AddressMode is not (EnvironmentAddressModes.Dynamic or EnvironmentAddressModes.Retained) ||
            snapshot.AddressMode != settings.AddressMode ||
            snapshot.ServerName != ManagedServerName.ForApp(organization.Slug, app.Slug))
            throw new InvalidOperationException("Snapshot and environment placement metadata do not match.");
        var addressClient = client as IVpsProviderAddressClient;
        if (settings.AddressMode == EnvironmentAddressModes.Retained && addressClient is null)
            throw new InvalidOperationException("The registered provider does not expose retained-address operations.");

        return new WakeContext(app, organization, settings, snapshot, server, runtime, client,
            snapshots, addressClient, address, account, ManagedServerName.ForApp(organization.Slug, app.Slug),
            snapshotSourceServer);
    }

    private async Task<ServerInstance> LoadActiveServerAsync(ClaimedOperation operation, CancellationToken ct)
    {
        var server = await db.ServerInstances.AsNoTracking().SingleOrDefaultAsync(x =>
            x.AppId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId &&
            x.Status != ServerInstance.RetiredStatus, ct);
        return server ?? throw new InvalidOperationException("The restored server registration is missing.");
    }

    private async Task SaveStepAsync(ClaimedOperation operation, string step, CancellationToken ct)
    {
        await EnsureOwnedAsync(operation, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ChangeTracker.Clear();
        var row = await GetOwnedOperationForUpdateAsync(operation, ct);
        row.Step = step;
        row.UpdatedAt = clock.GetUtcNow();
        if (step == StartServices && row.ErrorCode == "provider_restore_processing_failed")
        {
            row.ErrorCode = null;
            row.ErrorMessage = null;
            var settings = await db.EnvironmentSleepSettings.SingleAsync(
                x => x.EnvironmentId == operation.EnvironmentId, ct);
            settings.PowerState = EnvironmentPowerStates.Waking;
            settings.StateChangedAt = row.UpdatedAt;
            settings.LastErrorCode = null;
            settings.LastErrorMessage = null;
        }
        await authority.EnsureCommitAuthorityAsync(db, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task EnsureOwnedAsync(ClaimedOperation operation, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var current = await db.EnvironmentPowerOperations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == operation.Id && x.OrganizationId == operation.OrganizationId &&
            x.EnvironmentId == operation.EnvironmentId && x.OwnershipToken == operation.OwnerToken &&
            x.Status == EnvironmentPowerOperationStatuses.Running, ct);
        if (current?.LeaseExpiresAt is not { } leaseExpiresAt || leaseExpiresAt <= now)
            throw new UnauthorizedAccessException("Wake operation ownership changed.");
        await authority.EnsureCommitAuthorityAsync(db, ct);
    }

    private async Task<EnvironmentPowerOperation> GetOwnedOperationForUpdateAsync(
        ClaimedOperation operation, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var row = db.Database.IsNpgsql()
            ? await db.EnvironmentPowerOperations.FromSqlInterpolated(
                $"SELECT * FROM environment_power_operations WHERE id = {operation.Id} FOR UPDATE").SingleOrDefaultAsync(ct)
            : await db.EnvironmentPowerOperations.SingleOrDefaultAsync(x => x.Id == operation.Id, ct);
        if (row is null || row.OrganizationId != operation.OrganizationId ||
            row.EnvironmentId != operation.EnvironmentId || row.OwnershipToken != operation.OwnerToken ||
            row.LeaseExpiresAt is null || row.LeaseExpiresAt <= now ||
            row.Status != EnvironmentPowerOperationStatuses.Running)
            throw new UnauthorizedAccessException("Wake operation ownership changed before persistence.");
        return row;
    }

    private async Task SaveOwnedAsync(ClaimedOperation operation, CancellationToken ct)
    {
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;
        _ = await GetOwnedOperationForUpdateAsync(operation, ct);
        await authority.EnsureCommitAuthorityAsync(db, ct);
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
    }

    private void CompleteRedundantWake(
        EnvironmentPowerOperation operation, EnvironmentSleepSettings settings, DateTimeOffset now)
    {
        operation.Status = EnvironmentPowerOperationStatuses.Completed;
        operation.Step = "completed";
        operation.ErrorCode = null;
        operation.ErrorMessage = null;
        operation.CompletedAt = now;
        operation.OwnershipToken = null;
        operation.LeaseExpiresAt = null;
        operation.UpdatedAt = now;
        settings.LastActivityAt = now;
        settings.LastActivityKind = "wake";
        db.AuditEvents.Add(new AuditEvent
        {
            Id = Guid.NewGuid().ToString("N"),
            OrganizationId = operation.OrganizationId,
            AppId = operation.EnvironmentId,
            Actor = "worker",
            Action = "environment.wake_skipped",
            Details = operation.Id,
            CreatedAt = now
        });
    }

    private void FailClaim(
        EnvironmentPowerOperation operation, EnvironmentSleepSettings? settings,
        DateTimeOffset now, string code, string message)
    {
        operation.Status = EnvironmentPowerOperationStatuses.Failed;
        operation.Step = "completed";
        operation.ErrorCode = code;
        operation.ErrorMessage = message;
        operation.CompletedAt = now;
        operation.OwnershipToken = null;
        operation.LeaseExpiresAt = null;
        operation.UpdatedAt = now;
        if (settings is not null)
        {
            settings.PowerState = EnvironmentPowerStates.WakeFailed;
            settings.StateChangedAt = now;
            settings.LastErrorCode = code;
            settings.LastErrorMessage = message;
        }
    }

    private static string FailureCode(string? step, Exception error)
    {
        if (error is SshHostKeyTrustException trust)
            return trust.FailureCode;
        if (error is ProviderCatalogException catalog)
            return catalog.Code;
        if (error is ProviderApiException { StatusCode: HttpStatusCode.NotFound })
            return "provider_resource_not_found";
        return step switch
        {
            Restore => "environment_restore_failed",
            StartServices => "environment_health_check_failed",
            PublishDns => "dns_publication_failed",
            _ => "environment_wake_failed"
        };
    }

    private static void VerifyServerOwnership(WakeContext context, ProviderServerInfo server)
    {
        var ownership = new ProviderOwnershipEvidence(
            context.Organization.Slug, context.App.Slug, "production",
            context.Organization.Id, context.Snapshot.ProviderAccountId, context.App.Id);
        var descriptor = BuiltInProviderDescriptors.ForBuiltIn(context.Provider.Provider);
        if (!ProviderOwnershipVerifier.VerifyDiscoveredServer(
                descriptor, server, context.ServerName, ownership))
            throw new InvalidOperationException("Restored server ownership could not be verified.");
    }

    private async Task<ProviderSnapshot> LoadVerifiedSnapshotAsync(WakeContext context, CancellationToken ct)
    {
        var imageId = Required(context.Snapshot.ProviderImageId, "Current snapshot image ID is missing.");
        var snapshot = await context.Snapshots.GetSnapshotAsync(imageId, ct)
            ?? throw new InvalidOperationException("The current provider snapshot is missing.");
        var labels = new Dictionary<string, string>
        {
            ["managed-by"] = "selfrun",
            ["organization-id"] = context.Snapshot.OrganizationId,
            ["environment-id"] = context.Snapshot.EnvironmentId,
            ["operation-id"] = context.Snapshot.Id
        };
        if (!snapshot.IsAvailable || labels.Any(x =>
                !snapshot.Labels.TryGetValue(x.Key, out var value) || value != x.Value))
            throw new InvalidOperationException("Current snapshot availability or ownership could not be verified.");
        return snapshot;
    }

    private static Placement ParsePlacement(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Placement>(json, JsonOptions)
                ?? throw new InvalidDataException("Snapshot placement metadata is empty.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Snapshot placement metadata is malformed.", error);
        }
    }

    private string GetPrivateKey()
    {
        var value = sshOptions.Value.PrivateKeyContent;
        if (!string.IsNullOrWhiteSpace(value))
            return value;
        if (!string.IsNullOrWhiteSpace(sshOptions.Value.PrivateKeyPath))
            return File.ReadAllText(sshOptions.Value.PrivateKeyPath);
        throw new InvalidOperationException("Worker SSH credentials are unavailable.");
    }

    private static string Required(string? value, string message) =>
        !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidOperationException(message);

    private sealed class RestoreReadinessTimeoutException(string message) : TimeoutException(message);

    private sealed record ClaimedOperation(string Id, string OrganizationId, string EnvironmentId, string OwnerToken);
    private sealed record Placement(
        string[]? VolumeIds,
        string[]? SshKeyReferences,
        SnapshotSource? SnapshotSource,
        ImageBuildTargetSnapshotLineage? BuildTarget);
    private sealed record SnapshotSource(
        string? ServerInstanceId,
        string? ProviderServerId,
        string? ProviderAccountId,
        string? Provider,
        string? Region);
    private sealed record WakeContext(
        SelfrunApp App,
        Organization Organization,
        EnvironmentSleepSettings Settings,
        EnvironmentSnapshot Snapshot,
        ServerInstance Server,
        RuntimeServer Runtime,
        IVpsProviderClient Provider,
        IVpsProviderSnapshotClient Snapshots,
        IVpsProviderAddressClient? AddressProvider,
        EnvironmentRetainedAddress? Address,
        ProviderAccount Account,
        string ServerName,
        ServerInstance? SnapshotSourceServer);
}
