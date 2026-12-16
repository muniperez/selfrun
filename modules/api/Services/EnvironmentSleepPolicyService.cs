using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Auth;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Providers.Extensibility;
using Selfrun.Common.Registry;
using Selfrun.Common.Services;

namespace Selfrun.Api.Services;

public sealed class EnvironmentSleepException(string code, string message, int statusCode = StatusCodes.Status409Conflict)
    : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

public sealed class EnvironmentSleepPolicyService(
    SelfrunDbContext db,
    IIdGenerator ids,
    TimeProvider timeProvider,
    ProviderAccountClientFactory providerClients,
    ICloudflareDnsClient dns,
    ManagedDomainDnsOwnershipService dnsOwnership,
    DeploymentPreparationService preparations,
    ICustomDomainDnsResolver customDomainDns,
    IVpsProviderRegistry providers,
    IOptions<ManagedDomainOptions> managedDomains,
    IManagedDnsCredentialProvider managedDns)
{
    private const string AllocationNotDispatched = "allocation_not_dispatched";

    public const int DefaultSleepAfterMinutes = 120;
    public const int MinimumSleepAfterMinutes = 30;
    public const int MaximumSleepAfterMinutes = 43_200;
    public const int DefaultKeepAwakeMinutes = 240;

    private readonly ManagedDomainOptions _managedDomains = managedDomains.Value;

    public async Task<EnvironmentSleepResponse> BuildResponseAsync(string environmentId, CancellationToken ct)
    {
        var env = await LoadEnvironmentAsync(environmentId, ct);
        var settings = await db.EnvironmentSleepSettings.AsNoTracking()
            .SingleOrDefaultAsync(x => x.EnvironmentId == environmentId, ct);
        var domains = await ActiveDomainsAsync(environmentId, ct);
        var retainedAddress = await db.EnvironmentRetainedAddresses.AsNoTracking()
            .Where(x => x.EnvironmentId == environmentId && x.State != EnvironmentRetainedAddressStates.Released)
            .SingleOrDefaultAsync(ct);
        var mode = GetAddressMode(domains, retainedAddress);
        var policyEligibility = await GetEligibilityAsync(env, mode, checkSleepReadiness: false, ct);
        var manualSleepReadiness = await GetEligibilityAsync(env, mode, checkSleepReadiness: true, ct);
        var state = settings?.PowerState ?? EnvironmentPowerStates.Awake;
        var stateChangedAt = settings?.StateChangedAt ?? env.CreatedAt;
        var lastActivityAt = settings?.LastActivityAt;
        var sleepsAt = settings?.SleepAfterMinutes is { } minutes && lastActivityAt is { } activity
            ? Max(activity.AddMinutes(minutes), settings.KeepAwakeUntil)
            : null;

        var operation = await EnvironmentPowerOperationSelector.ReadAsync(db, env.OrganizationId, environmentId, ct);
        if (state == EnvironmentPowerStates.Awake &&
            settings?.KeepAwakeUntil is { } keepAwakeUntil &&
            keepAwakeUntil > timeProvider.GetUtcNow() &&
            operation?.Kind == "sleep" &&
            operation.Status == EnvironmentPowerOperationStatuses.Queued)
        {
            operation = null;
        }
        var snapshots = await db.EnvironmentSnapshots.AsNoTracking()
            .Where(x => x.EnvironmentId == environmentId &&
                (x.Status == EnvironmentSnapshotStatuses.Current || x.Status == EnvironmentSnapshotStatuses.Deleting))
            .ToListAsync(ct);
        var snapshot = snapshots.OrderByDescending(x => x.CreatedAt).FirstOrDefault();

        return new EnvironmentSleepResponse(
            new EnvironmentSleepPolicyResponse(settings?.SleepAfterMinutes, settings?.HttpTrafficIsActivity ?? true, settings?.Revision ?? 0),
            state,
            stateChangedAt,
            lastActivityAt,
            settings?.LastHttpRequestAt,
            settings?.KeepAwakeUntil,
            sleepsAt,
            policyEligibility.IsEligible,
            policyEligibility.IsEligible ? null : policyEligibility.Message ?? EligibilityMessage(policyEligibility.Reason ?? "environment_ineligible"),
            manualSleepReadiness.IsEligible,
            manualSleepReadiness.IsEligible ? null : manualSleepReadiness.Message ?? EligibilityMessage(manualSleepReadiness.Reason ?? "environment_ineligible"),
            mode,
            retainedAddress is null ? null : new EnvironmentRetainedAddressResponse(
                retainedAddress.Ipv4, retainedAddress.State, retainedAddress.PreviousIpv4),
            snapshot is null ? null : new EnvironmentSnapshotResponse(
                snapshot.CreatedAt, snapshot.SizeGb, snapshot.Status == EnvironmentSnapshotStatuses.Deleting),
            operation is null ? null : ToResponse(operation),
            settings?.LastErrorCode is null ? null : new EnvironmentSleepErrorResponse(
                settings.LastErrorCode, settings.LastErrorMessage ?? string.Empty));
    }

    public async Task ApplyPolicyPatchAsync(
        SelfrunApp env,
        EnvironmentSleepPatchRequest? request,
        CancellationToken ct)
    {
        if (request is null)
            return;

        var plan = await CreatePolicyPatchPlanAsync(env, request, ct);
        if (!plan.Changed)
            return;

        if (plan.SleepAfterMinutes is not null && plan.AddressMode == EnvironmentAddressModes.Retained)
        {
            var retainedAddress = await db.EnvironmentRetainedAddresses
                .SingleOrDefaultAsync(x => x.EnvironmentId == env.Id &&
                    x.State != EnvironmentRetainedAddressStates.Released, ct);
            if (retainedAddress?.State != EnvironmentRetainedAddressStates.Assigned &&
                !plan.ExistingSleepingAddress)
                throw ReservationFailed("The retained address is not assigned; retry enabling sleep after reservation recovery.");
        }

        var settings = await db.EnvironmentSleepSettings
            .SingleOrDefaultAsync(x => x.EnvironmentId == env.Id, ct);
        var now = timeProvider.GetUtcNow();
        if (settings is null)
        {
            settings = new EnvironmentSleepSettings
            {
                EnvironmentId = env.Id,
                Revision = 0,
                PowerState = EnvironmentPowerStates.Awake,
                StateChangedAt = now
            };
            db.EnvironmentSleepSettings.Add(settings);
        }

        if (plan.SleepAfterMinutes is not null)
        {
            var blockedServers = await db.ServerInstances
                .Where(x => x.AppId == env.Id && x.OrganizationId == env.OrganizationId &&
                    x.Status != ServerInstance.RetiredStatus &&
                    (x.ProviderIdentityStatus == ServerProviderIdentityStatuses.Mismatch ||
                     x.ProviderIdentityStatus == ServerProviderIdentityStatuses.AdoptionUnsupported))
                .ToListAsync(ct);
            foreach (var server in blockedServers)
            {
                server.ProviderIdentityStatus = null;
                server.ProviderIdentityCheckedAt = null;
            }
        }

        settings.SleepAfterMinutes = plan.SleepAfterMinutes;
        settings.HttpTrafficIsActivity = plan.HttpTrafficIsActivity;
        settings.AddressMode = plan.AddressMode;
        settings.Revision++;
        settings.LastActivityAt = now;
        settings.StateChangedAt = now;
        settings.LastErrorCode = null;
        settings.LastErrorMessage = null;
    }

    public async Task PreparePolicyPatchAsync(
        SelfrunApp env,
        EnvironmentSleepPatchRequest? request,
        CancellationToken ct,
        ProviderPlan? proposedPlan = null)
    {
        if (request is null)
            return;

        var plan = await CreatePolicyPatchPlanAsync(env, request, ct, proposedPlan);
        if (plan.Changed && plan.SleepAfterMinutes is not null &&
            plan.AddressMode == EnvironmentAddressModes.Retained)
        {
            if (!plan.ExistingReservation || (!plan.ExistingSleepingAddress && !plan.ExistingAssignedAddress))
                await EnsureRetainedAddressAsync(env, plan.Domains, ct, proposedPlan);
        }
    }

    private async Task<PolicyPatchPlan> CreatePolicyPatchPlanAsync(
        SelfrunApp env,
        EnvironmentSleepPatchRequest request,
        CancellationToken ct,
        ProviderPlan? proposedPlan = null)
    {
        if (request.Policy is not { } patch)
            throw InvalidPolicy("Sleep policy must be provided.");
        if (patch.Revision is null)
            throw InvalidPolicy("Sleep policy revision is required.");

        var settings = await db.EnvironmentSleepSettings.AsNoTracking()
            .SingleOrDefaultAsync(x => x.EnvironmentId == env.Id, ct);
        var revision = settings?.Revision ?? 0;
        if (patch.Revision != revision)
            throw new EnvironmentSleepException("sleep_policy_revision_conflict",
                "Sleep policy changed since it was read. Refresh the environment and retry.");

        int? requestedMinutes = settings?.SleepAfterMinutes;
        if (patch.SleepAfterMinutes.ValueKind != JsonValueKind.Undefined)
        {
            if (patch.SleepAfterMinutes.ValueKind == JsonValueKind.Null)
                requestedMinutes = null;
            else if (patch.SleepAfterMinutes.ValueKind == JsonValueKind.Number &&
                patch.SleepAfterMinutes.TryGetInt32(out var minutes))
                requestedMinutes = minutes;
            else
                throw InvalidPolicy("sleepAfterMinutes must be null or a whole number of minutes.");
        }

        if (patch.Enabled is false)
            requestedMinutes = null;
        else if (patch.Enabled is true && requestedMinutes is null &&
            patch.SleepAfterMinutes.ValueKind == JsonValueKind.Undefined)
            requestedMinutes = settings?.SleepAfterMinutes ?? DefaultSleepAfterMinutes;

        if (requestedMinutes is not null &&
            requestedMinutes is < MinimumSleepAfterMinutes or > MaximumSleepAfterMinutes)
            throw InvalidPolicy($"sleepAfterMinutes must be between {MinimumSleepAfterMinutes} and {MaximumSleepAfterMinutes}.");

        var httpTrafficIsActivity = patch.HttpTrafficIsActivity ?? settings?.HttpTrafficIsActivity ?? true;
        var changed = settings is null
            ? requestedMinutes is not null || !httpTrafficIsActivity
            : settings.SleepAfterMinutes != requestedMinutes ||
                settings.HttpTrafficIsActivity != httpTrafficIsActivity;
        if (!changed)
            return new(requestedMinutes, httpTrafficIsActivity, false, EnvironmentAddressModes.Dynamic, [], false, false, false);

        var domains = await ActiveDomainsAsync(env.Id, ct);
        var retainedAddress = await db.EnvironmentRetainedAddresses.AsNoTracking()
            .Where(x => x.EnvironmentId == env.Id && x.State != EnvironmentRetainedAddressStates.Released)
            .SingleOrDefaultAsync(ct);
        var addressMode = GetAddressMode(domains, retainedAddress);

        if (requestedMinutes is not null)
        {
            // Saving an enabled policy requests a fresh identity check, so it does not use the recorded result.
            var eligibility = await GetEligibilityAsync(env, addressMode, checkSleepReadiness: false, ct, proposedPlan,
                checkServerIdentity: false);
            if (!eligibility.IsEligible)
                throw new EnvironmentSleepException(eligibility.Reason!, EligibilityMessage(eligibility.Reason!));
        }

        var existingReservation = settings?.SleepAfterMinutes is not null;
        var existingAssignedAddress = retainedAddress?.State == EnvironmentRetainedAddressStates.Assigned;
        var existingSleepingAddress = existingReservation && settings!.PowerState == EnvironmentPowerStates.Asleep &&
            retainedAddress?.State == EnvironmentRetainedAddressStates.Unassigned &&
            !string.IsNullOrWhiteSpace(retainedAddress.ProviderAddressId) &&
            !retainedAddress.ProviderAddressId.StartsWith("pending:", StringComparison.Ordinal);
        return new(requestedMinutes, httpTrafficIsActivity, true, addressMode, domains,
            existingReservation, existingAssignedAddress, existingSleepingAddress);
    }

    public async Task PrepareRetainedAddressForCustomDomainAsync(SelfrunApp env, CancellationToken ct)
    {
        var settings = await db.EnvironmentSleepSettings.AsNoTracking()
            .SingleOrDefaultAsync(x => x.EnvironmentId == env.Id, ct);
        if (settings?.SleepAfterMinutes is null)
            return;

        var domains = await ActiveDomainsAsync(env.Id, ct);
        await EnsureRetainedAddressAsync(env, domains, ct);
    }

    public async Task ApplyRetainedAddressForCustomDomainAsync(string environmentId, CancellationToken ct)
    {
        var settings = await db.EnvironmentSleepSettings.SingleOrDefaultAsync(x =>
            x.EnvironmentId == environmentId, ct);
        if (settings?.SleepAfterMinutes is null)
            return;

        var hasAssignedAddress = await db.EnvironmentRetainedAddresses.AnyAsync(x =>
            x.EnvironmentId == environmentId && x.State == EnvironmentRetainedAddressStates.Assigned, ct);
        if (!hasAssignedAddress)
            throw ReservationFailed("The retained address is not assigned; retry connecting the custom domain after reservation recovery.");

        settings.AddressMode = EnvironmentAddressModes.Retained;
        settings.Revision++;
        settings.LastActivityAt = timeProvider.GetUtcNow();
    }

    public async Task EnsureAwakeAsync(string environmentId, CancellationToken ct)
    {
        var state = await db.EnvironmentSleepSettings.AsNoTracking()
            .Where(x => x.EnvironmentId == environmentId)
            .Select(x => x.PowerState)
            .SingleOrDefaultAsync(ct) ?? EnvironmentPowerStates.Awake;
        if (state == EnvironmentPowerStates.Asleep)
            throw new EnvironmentSleepException("environment_asleep",
                "This environment is asleep. Wake it before running this operation.");
        if (state == EnvironmentPowerStates.Waking)
            throw new EnvironmentSleepException("environment_waking",
                "This environment is waking. Retry the operation after it is awake.");
        if (state == EnvironmentPowerStates.Sleeping)
            throw new EnvironmentSleepException("environment_power_busy",
                "This environment is entering sleep. Retry the operation after it is awake.");
    }

    public async Task<EnvironmentPowerOperation?> RequestSleepAsync(
        SelfrunApp env, ActorIdentity actor, CancellationToken ct)
    {
        env = await LoadEnvironmentAsync(env.Id, ct);
        var settings = await db.EnvironmentSleepSettings.SingleOrDefaultAsync(x => x.EnvironmentId == env.Id, ct);
        var domains = await ActiveDomainsAsync(env.Id, ct);
        var retainedAddress = await db.EnvironmentRetainedAddresses.AsNoTracking()
            .Where(x => x.EnvironmentId == env.Id && x.State != EnvironmentRetainedAddressStates.Released)
            .SingleOrDefaultAsync(ct);
        var mode = GetAddressMode(domains, retainedAddress);
        var eligibility = await GetEligibilityAsync(env, mode, checkSleepReadiness: true, ct);
        if (!eligibility.IsEligible)
            throw SleepReadinessException(eligibility);

        if (settings is not null)
            settings.KeepAwakeUntil = null;

        return AddOperation(env, "sleep", actor);
    }

    public async Task<EnvironmentPowerOperation?> RequestWakeAsync(
        SelfrunApp env, ActorIdentity actor, int? keepAwakeMinutes, CancellationToken ct,
        string? activityKind = null)
    {
        var keepAwake = keepAwakeMinutes ?? DefaultKeepAwakeMinutes;
        if (keepAwake is < 30 or > 1_440)
            throw InvalidPolicy("keepAwakeMinutes must be between 30 and 1440.");
        var currentEnvironment = await db.Apps.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == env.Id, ct);
        if (currentEnvironment is null || currentEnvironment.DeletionStatus is not null ||
            (currentEnvironment.ApplicationId is not null && await db.Applications.AnyAsync(x =>
                x.Id == currentEnvironment.ApplicationId && x.DeletionStatus != null, ct)))
        {
            throw new EnvironmentSleepException("app_deleting",
                "The environment or application is being deleted.");
        }

        var settings = await db.EnvironmentSleepSettings.SingleOrDefaultAsync(x => x.EnvironmentId == env.Id, ct);
        var currentWake = await db.EnvironmentPowerOperations
            .Where(x => x.EnvironmentId == env.Id &&
                x.Kind == "wake" &&
                x.Status != EnvironmentPowerOperationStatuses.Completed &&
                x.Status != EnvironmentPowerOperationStatuses.Failed &&
                x.Status != EnvironmentPowerOperationStatuses.Cancelled)
            .SingleOrDefaultAsync(ct);
        if (currentWake is not null)
            return KeepAwakeAfterWake(currentWake, settings, keepAwake);

        var currentSleep = await db.EnvironmentPowerOperations
            .Where(x => x.EnvironmentId == env.Id &&
                x.Kind == "sleep" &&
                x.Status != EnvironmentPowerOperationStatuses.Completed &&
                x.Status != EnvironmentPowerOperationStatuses.Failed &&
                x.Status != EnvironmentPowerOperationStatuses.Cancelled)
            .SingleOrDefaultAsync(ct);
        if (settings is null || settings.PowerState == EnvironmentPowerStates.Awake)
        {
            var now = timeProvider.GetUtcNow();
            if (settings is null)
            {
                settings = new EnvironmentSleepSettings
                {
                    EnvironmentId = env.Id,
                    PowerState = EnvironmentPowerStates.Awake,
                    HttpTrafficIsActivity = true,
                    StateChangedAt = now
                };
                db.EnvironmentSleepSettings.Add(settings);
            }
            settings.LastActivityAt = now;
            if (activityKind is not null)
                settings.LastActivityKind = activityKind;
            settings.KeepAwakeUntil = now.AddMinutes(keepAwake);
            return null;
        }

        if (settings.PowerState == EnvironmentPowerStates.Sleeping && currentSleep is not null)
            return KeepAwakeAfterWake(AddOperation(env, "wake", actor), settings, keepAwake);

        if (settings.PowerState == EnvironmentPowerStates.SleepFailed && currentSleep is not null)
            return KeepAwakeAfterWake(AddOperation(env, "wake", actor), settings, keepAwake);

        if (settings.PowerState is EnvironmentPowerStates.Sleeping or EnvironmentPowerStates.Waking)
        {
            throw new EnvironmentSleepException("environment_power_busy",
                "The environment is changing power state without an active sleep operation.");
        }
        if (currentSleep is not null)
            throw new EnvironmentSleepException("environment_power_busy",
                "A power operation is already in progress for this environment.");

        if (settings?.PowerState is not (EnvironmentPowerStates.Asleep or EnvironmentPowerStates.SleepFailed or EnvironmentPowerStates.WakeFailed))
            throw new EnvironmentSleepException("environment_wake_failed", "The environment is not in a state that can be woken.");

        var snapshotExists = await db.EnvironmentSnapshots.AnyAsync(x => x.EnvironmentId == env.Id &&
            x.OrganizationId == currentEnvironment.OrganizationId &&
            x.Status == EnvironmentSnapshotStatuses.Current && x.ProviderImageId != null, ct);
        if (!snapshotExists)
            throw new EnvironmentSleepException("snapshot_failed", "The current environment snapshot is unavailable.");

        if (await HasActivePowerOperationAsync(env.Id, ct))
            throw new EnvironmentSleepException("environment_power_busy",
                "A power operation is already in progress for this environment.");

        if (settings.PowerState == EnvironmentPowerStates.WakeFailed &&
            await RequeueCommittedWakeAsync(currentEnvironment, settings, actor, ct) is { } retry)
            return KeepAwakeAfterWake(retry, settings, keepAwake);

        return KeepAwakeAfterWake(AddOperation(env, "wake", actor), settings, keepAwake);
    }

    // Wake completion keeps a future deadline, so the requested keep-awake window survives the wake.
    private EnvironmentPowerOperation KeepAwakeAfterWake(
        EnvironmentPowerOperation operation, EnvironmentSleepSettings? settings, int keepAwakeMinutes)
    {
        if (settings is not null)
            settings.KeepAwakeUntil = Max(timeProvider.GetUtcNow().AddMinutes(keepAwakeMinutes), settings.KeepAwakeUntil);
        return operation;
    }

    private async Task<EnvironmentPowerOperation?> RequeueCommittedWakeAsync(
        SelfrunApp env, EnvironmentSleepSettings settings, ActorIdentity actor, CancellationToken ct)
    {
        var snapshot = await db.EnvironmentSnapshots.SingleAsync(x =>
            x.EnvironmentId == env.Id && x.OrganizationId == env.OrganizationId &&
            x.Status == EnvironmentSnapshotStatuses.Current && x.ProviderImageId != null, ct);
        ImageBuildTargetSnapshotLineage? lineage;
        try
        {
            lineage = ImageBuildTargetSnapshotLineageJson.Read(snapshot.PlacementJson);
        }
        catch (JsonException)
        {
            throw UnsafeCommittedWake();
        }
        var history = (await db.EnvironmentPowerOperations.Where(x =>
            x.EnvironmentId == env.Id && x.OrganizationId == env.OrganizationId && x.Kind == "wake")
            .ToListAsync(ct)).Where(x => (x.RestoreDispatchedAt ?? x.CreatedAt) >= snapshot.CreatedAt).ToList();
        var committed = history.Where(x => x.Status == EnvironmentPowerOperationStatuses.Failed &&
            x.Step is "start_services" or "publish_dns" or "finish" &&
            x.RestoreDispatchState == EnvironmentRestoreDispatchStates.Acknowledged &&
            !string.IsNullOrWhiteSpace(x.RestoreProviderServerId)).ToList();
        if (committed.Count == 0 &&
            lineage?.RestoredServerInstanceId is null && lineage?.RestoredProviderServerId is null)
        {
            if (await db.ServerInstances.AnyAsync(x => x.AppId == env.Id &&
                x.OrganizationId == env.OrganizationId && x.Status == "active", ct))
                throw UnsafeCommittedWake();
            return null;
        }
        if (committed.Count != 1 || lineage is not { Version: 1, PendingRestore: null } ||
            string.IsNullOrWhiteSpace(lineage.RestoredServerInstanceId) ||
            string.IsNullOrWhiteSpace(lineage.RestoredProviderServerId))
            throw UnsafeCommittedWake();

        var operation = committed[0];
        var now = timeProvider.GetUtcNow();
        var registrations = await db.ServerInstances.AsNoTracking().Where(x =>
            x.AppId == env.Id && x.OrganizationId == env.OrganizationId &&
            x.Status != ServerInstance.RetiredStatus).ToListAsync(ct);
        var runtimes = await db.RuntimeServers.AsNoTracking().Where(x =>
            x.AppId == env.Id && x.OrganizationId == env.OrganizationId).ToListAsync(ct);
        if (registrations.Count != 1 || runtimes.Count != 1)
            throw UnsafeCommittedWake();
        var registration = registrations[0];
        var runtime = runtimes[0];
        if (operation.RestoreProviderServerId != lineage.RestoredProviderServerId ||
            operation.OwnershipToken is not null || operation.LeaseExpiresAt > now ||
            registration.Id != lineage.RestoredServerInstanceId ||
            registration.ProviderServerId != lineage.RestoredProviderServerId ||
            registration.Status != "active" || registration.BootstrapStatus != "ready" ||
            string.IsNullOrWhiteSpace(registration.HostKeyFingerprint) ||
            registration.HostKeyVerifiedAt is null || registration.HostKeyEnrollmentSecret is not null ||
            registration.ProviderAccountId != snapshot.ProviderAccountId ||
            !string.Equals(registration.Provider, snapshot.Provider, StringComparison.OrdinalIgnoreCase) ||
            registration.Region != snapshot.Region || registration.Sku != snapshot.Sku ||
            runtime.ProviderServerId != registration.ProviderServerId ||
            runtime.ProviderAccountId != snapshot.ProviderAccountId ||
            !string.Equals(runtime.Provider, snapshot.Provider, StringComparison.OrdinalIgnoreCase) ||
            !await db.ProviderAccounts.AnyAsync(x =>
                x.Id == snapshot.ProviderAccountId && x.OrganizationId == env.OrganizationId, ct) ||
            history.Any(x => x.Id != operation.Id &&
                (x.RestoreProviderServerId is not null ||
                 x.RestoreDispatchState is EnvironmentRestoreDispatchStates.Dispatching or
                     EnvironmentRestoreDispatchStates.Ambiguous or EnvironmentRestoreDispatchStates.Acknowledged)))
            throw UnsafeCommittedWake();

        if (operation.DeploymentId is { } deploymentId)
        {
            var deployment = await db.Deployments.SingleOrDefaultAsync(x =>
                x.Id == deploymentId && x.AppId == env.Id && x.OrganizationId == env.OrganizationId, ct);
            if (deployment is null || deployment.OwnershipToken is not null ||
                deployment.Status is not (DeploymentStatus.Failed or DeploymentStatus.Canceled))
                throw UnsafeCommittedWake();
        }

        db.AuditEvents.Add(new AuditEvent
        {
            Id = ids.NewId("audit"), OrganizationId = env.OrganizationId, AppId = env.Id,
            Actor = AuditEventService.ActorFor(actor), Action = "environment.wake_retried",
            Details = JsonSerializer.Serialize(new
            {
                operationId = operation.Id, operation.Step, operation.ErrorCode, operation.DeploymentId,
                operation.Trigger, operation.ActorJson
            }),
            CreatedAt = now
        });
        // Re-run the existing exact snapshot/provider/volume ownership checks, without a new create or enrollment.
        operation.Step = "restore_pending";
        operation.Status = EnvironmentPowerOperationStatuses.Queued;
        operation.OwnershipToken = null;
        operation.LeaseExpiresAt = null;
        operation.CompletedAt = null;
        operation.ErrorCode = null;
        operation.ErrorMessage = null;
        operation.RestoreReconcileAfter = null;
        operation.DeploymentId = null;
        operation.Trigger = actor.IsApiKey ? "manual_cli" : "manual_dashboard";
        operation.ActorJson = JsonSerializer.Serialize(new { actor.UserId, actor.ApiKeyId, actor.OrganizationId });
        operation.UpdatedAt = now;
        settings.LastErrorCode = null;
        settings.LastErrorMessage = null;
        return operation;
    }

    private static EnvironmentSleepException UnsafeCommittedWake() =>
        new("environment_wake_failed",
            "The failed wake cannot be safely resumed from the current acknowledged placement.");

    public async Task EnsureWakeForDeploymentAsync(
        SelfrunApp env, ActorIdentity actor, string deploymentId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deploymentId);
        var operation = await RequestWakeAsync(env, actor, DefaultKeepAwakeMinutes, ct, "deployment");
        await DeploymentMutation.RecordEnvironmentActivityAsync(
            db, env.Id, timeProvider.GetUtcNow(), ct);
        var settings = await db.EnvironmentSleepSettings
            .SingleOrDefaultAsync(x => x.EnvironmentId == env.Id, ct);
        if (settings is not null)
        {
            settings.LastActivityKind = "deployment";
        }
        if (operation is null)
            return;
        if (operation.DeploymentId is not null && operation.DeploymentId != deploymentId)
            throw new EnvironmentSleepException("environment_power_busy",
                "Another deployment already owns the environment wake operation.");
        operation.Trigger = "deployment";
        operation.DeploymentId = deploymentId;
    }

    public static EnvironmentPowerOperationResponse ToResponse(EnvironmentPowerOperation operation) =>
        new(operation.Id, operation.Kind, operation.Status, operation.Step, operation.Trigger);

    private async Task EnsureRetainedAddressAsync(
        SelfrunApp env, IReadOnlyList<Domain> domains, CancellationToken ct, ProviderPlan? proposedPlan = null)
    {
        await using var reservationLock = await RetainedAddressAdmissionLock.AcquireAsync(db, env.Id, ct);
        var admitted = await db.Apps.AsNoTracking().Where(x => x.Id == env.Id && x.OrganizationId == env.OrganizationId)
            .Select(x => new { x.DeletionStatus, ApplicationDeletionStatus = x.Application == null ? null : x.Application.DeletionStatus })
            .SingleOrDefaultAsync(ct);
        if (admitted is null || admitted.DeletionStatus is not null || admitted.ApplicationDeletionStatus is not null)
            throw ReservationFailed("The environment or application is being deleted; address reservation is unavailable.");
        var current = await db.EnvironmentRetainedAddresses
            .SingleOrDefaultAsync(x => x.EnvironmentId == env.Id &&
                x.State != EnvironmentRetainedAddressStates.Released, ct);
        var server = await db.ServerInstances
            .SingleOrDefaultAsync(x => x.AppId == env.Id && x.OrganizationId == env.OrganizationId && x.Status == "active", ct);

        if (server is null)
            throw ReservationFailed("An active server is required before Selfrun can reserve a retained address.");
        if (string.IsNullOrWhiteSpace(server.ProviderServerId))
            throw ReservationFailed("The environment's provider server ID is unavailable.");

        var providerAccountId = server.ProviderAccountId ?? (proposedPlan ?? env.SelectedPlan)?.ProviderAccountId;
        if (providerAccountId is null)
            throw ReservationFailed("The environment has no provider account for address reservation.");

        var hasProviderAddress = current is not null &&
            !string.IsNullOrWhiteSpace(current.ProviderAddressId) &&
            !current.ProviderAddressId.StartsWith("pending:", StringComparison.Ordinal);
        var needsAllocation = current is null ||
            (current.State is EnvironmentRetainedAddressStates.Unassigned or EnvironmentRetainedAddressStates.Failed &&
                !hasProviderAddress);
        var newAllocationIntent = current is null;

        if (current is null)
        {
            var intentId = ids.NewId("retained-intent");
            current = new EnvironmentRetainedAddress
            {
                Id = ids.NewId("retained"),
                EnvironmentId = env.Id,
                OrganizationId = env.OrganizationId,
                Provider = server.Provider,
                ProviderAccountId = providerAccountId,
                ProviderAddressId = $"pending:{intentId}",
                Ipv4 = $"pending:{intentId}",
                Region = server.Region,
                Datacenter = server.Region,
                State = EnvironmentRetainedAddressStates.Unassigned,
                AllocationIntentId = intentId,
                LastErrorCode = AllocationNotDispatched,
                CreatedAt = timeProvider.GetUtcNow()
            };
            db.EnvironmentRetainedAddresses.Add(current);
            await db.SaveChangesAsync(ct);
        }
        else if (needsAllocation && string.IsNullOrWhiteSpace(current.AllocationIntentId))
        {
            var intentId = ids.NewId("retained-intent");
            current.AllocationIntentId = intentId;
            current.ProviderAddressId = $"pending:{intentId}";
            current.Ipv4 = $"pending:{intentId}";
            await db.SaveChangesAsync(ct);
        }

        if (current.State == EnvironmentRetainedAddressStates.Assigned)
        {
            current.State = EnvironmentRetainedAddressStates.Unassigned;
            await db.SaveChangesAsync(ct);
        }

        if (needsAllocation && !newAllocationIntent && current.LastErrorCode != AllocationNotDispatched)
        {
            const string message = "A previous allocation may have succeeded without returning its address ID. " +
                "Inspect the provider account and reconcile the retained-address intent before retrying; " +
                "Selfrun will not create another address while ownership is uncertain.";
            await MarkRetainedAddressFailedAsync(current, "allocation_outcome_unknown", message, ct);
            throw ReservationFailed(message);
        }

        if (needsAllocation)
        {
            var dispatchStarted = false;
            try
            {
                var provider = await providerClients.CreateAsync(env.OrganizationId, providerAccountId, ct);
                if (provider is not IVpsProviderAddressClient addressClient)
                    throw ReservationFailed("The selected provider does not support retained addresses.");

                if (current.LastErrorCode == AllocationNotDispatched)
                {
                    current.State = EnvironmentRetainedAddressStates.Unassigned;
                    current.LastErrorCode = null;
                    current.LastErrorMessage = null;
                    await db.SaveChangesAsync(ct);
                }
                dispatchStarted = true;
                var address = await addressClient.RetainServerAddressAsync(server.ProviderServerId, ct);
                current.ProviderAddressId = address.Id;
                current.Ipv4 = address.Ipv4Address;
                current.Region = address.Region ?? server.Region;
                current.Datacenter = address.Datacenter;
                current.PreviousIpv4 = !string.Equals(server.IpAddress, address.Ipv4Address, StringComparison.Ordinal)
                    ? server.IpAddress : null;
                current.State = EnvironmentRetainedAddressStates.Unassigned;
                current.LastErrorCode = null;
                current.LastErrorMessage = null;
                server.IpAddress = address.Ipv4Address;
                await db.SaveChangesAsync(ct);
            }
            catch (SecretStoreUnavailableException ex)
            {
                await MarkRetainedAddressFailedAsync(current,
                    dispatchStarted ? "provider_credentials_unavailable" : AllocationNotDispatched, ex.Message, ct);
                throw new EnvironmentSleepException("address_reservation_failed",
                    "Provider credentials are temporarily unavailable; a recoverable retained-address allocation is persisted.",
                    StatusCodes.Status503ServiceUnavailable);
            }
            catch (EnvironmentSleepException ex)
            {
                await MarkRetainedAddressFailedAsync(current, dispatchStarted ? ex.Code : AllocationNotDispatched, ex.Message, ct);
                throw;
            }
            catch (ProviderCatalogException ex)
            {
                await MarkRetainedAddressFailedAsync(current, dispatchStarted ? ex.Code : AllocationNotDispatched, ex.Message, ct);
                throw new EnvironmentSleepException("address_reservation_failed", ex.Message,
                    ex.Code == "provider_disabled" ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest);
            }
            catch (HttpRequestException ex)
            {
                await MarkRetainedAddressFailedAsync(current, dispatchStarted ? "provider_http_error" : AllocationNotDispatched, ex.Message, ct);
                throw new EnvironmentSleepException("address_reservation_failed",
                    $"The provider could not reserve an address: {ex.Message}");
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                await MarkRetainedAddressFailedAsync(current, dispatchStarted ? "provider_timeout" : AllocationNotDispatched, ex.Message, ct);
                throw new EnvironmentSleepException("address_reservation_failed",
                    $"The provider address request timed out: {ex.Message}", StatusCodes.Status503ServiceUnavailable);
            }
            catch (InvalidOperationException ex)
            {
                await MarkRetainedAddressFailedAsync(current, dispatchStarted ? "provider_invalid_response" : AllocationNotDispatched, ex.Message, ct);
                throw new EnvironmentSleepException("address_reservation_failed",
                    $"The provider could not reserve an address: {ex.Message}");
            }
        }

        try
        {
            server.IpAddress = current.Ipv4;
            var provider = await providerClients.CreateAsync(env.OrganizationId, providerAccountId, ct);
            if (provider is IVpsProviderAddressClient addressClient &&
                !current.ProviderAddressId.StartsWith("pending:", StringComparison.Ordinal))
            {
                await addressClient.EnsureSurvivesServerDeletionAsync(current.ProviderAddressId, ct);
                await addressClient.AssignRetainedAddressAsync(current.ProviderAddressId, server.ProviderServerId, ct);
            }
            await db.SaveChangesAsync(ct);

            var managed = domains.Where(x => _managedDomains.ManageDnsRecords && _managedDomains.Contains(x.Hostname)).ToArray();
            if (managed.Length > 0)
            {
                if (!await managedDns.IsConfiguredAsync(ct))
                    throw ReservationFailed("Managed DNS is not configured, so managed hostnames could not be repointed.");
                try
                {
                    await preparations.LockedAsync(env.Id, async () =>
                    {
                        foreach (var domain in managed)
                        {
                            var currentBinding = await dnsOwnership.FindCurrentOwnedBindingAsync(
                                domain.Id, env.Id, env.OrganizationId, domain.Hostname, ct);
                            if (currentBinding is null ||
                                currentBinding.Status == DomainBindingService.StatusDisabled ||
                                !_managedDomains.Contains(currentBinding.Hostname) ||
                                await db.RegionalHostnameRoutes.AnyAsync(route => route.Hostname == currentBinding.Hostname, ct))
                                throw ReservationFailed("Managed DNS ownership changed before the retained address could be published.");
                            await dns.UpsertDnsRecordAsync(currentBinding.Hostname, current.Ipv4, ct);
                            await dns.WaitForPropagationAsync(currentBinding.Hostname, current.Ipv4, TimeSpan.FromMinutes(2), ct);
                        }

                        foreach (var domain in managed)
                        {
                            await db.Entry(domain).ReloadAsync(ct);
                            domain.TargetIp = current.Ipv4;
                            domain.UpdatedAt = timeProvider.GetUtcNow();
                        }
                        return true;
                    }, ct);
                }
                catch (HttpRequestException ex)
                {
                    throw ReservationFailed($"Managed DNS could not be repointed to the retained address: {ex.Message}");
                }
                catch (InvalidOperationException ex)
                {
                    throw ReservationFailed($"Managed DNS could not be repointed to the retained address: {ex.Message}");
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    throw new EnvironmentSleepException("address_reservation_failed",
                        $"Managed DNS did not propagate the retained address in time: {ex.Message}",
                        StatusCodes.Status503ServiceUnavailable);
                }
            }

            foreach (var domain in domains.Except(managed))
            {
                domain.TargetIp = current.Ipv4;
                domain.UpdatedAt = timeProvider.GetUtcNow();
            }
            current.State = EnvironmentRetainedAddressStates.Assigned;
            current.LastErrorCode = null;
            current.LastErrorMessage = null;
            await db.SaveChangesAsync(ct);
        }
        catch (EnvironmentSleepException ex)
        {
            await MarkRetainedAddressFailedAsync(current, ex.Code, ex.Message, ct);
            throw;
        }
        catch (SecretStoreUnavailableException ex)
        {
            await MarkRetainedAddressFailedAsync(current, "provider_credentials_unavailable", ex.Message, ct);
            throw new EnvironmentSleepException("address_reservation_failed",
                "Provider credentials are temporarily unavailable; retained-address ownership is persisted.",
                StatusCodes.Status503ServiceUnavailable);
        }
        catch (ProviderCatalogException ex)
        {
            await MarkRetainedAddressFailedAsync(current, ex.Code, ex.Message, ct);
            throw new EnvironmentSleepException("address_reservation_failed", ex.Message,
                ex.Code == "provider_disabled" ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest);
        }
        catch (HttpRequestException ex)
        {
            await MarkRetainedAddressFailedAsync(current, "provider_http_error", ex.Message, ct);
            throw ReservationFailed($"Managed DNS or retained-address provider operations failed: {ex.Message}");
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            await MarkRetainedAddressFailedAsync(current, "provider_timeout", ex.Message, ct);
            throw new EnvironmentSleepException("address_reservation_failed",
                $"Managed DNS or retained-address provider operations timed out: {ex.Message}",
                StatusCodes.Status503ServiceUnavailable);
        }
        catch (InvalidOperationException ex)
        {
            await MarkRetainedAddressFailedAsync(current, "provider_invalid_response", ex.Message, ct);
            throw ReservationFailed($"Managed DNS or retained-address provider operations failed: {ex.Message}");
        }
    }

    private async Task MarkRetainedAddressFailedAsync(
        EnvironmentRetainedAddress address,
        string code,
        string message,
        CancellationToken ct)
    {
        address.State = EnvironmentRetainedAddressStates.Failed;
        address.LastErrorCode = code;
        address.LastErrorMessage = message;
        await db.SaveChangesAsync(ct);
    }

    private async Task<Eligibility> GetEligibilityAsync(
        SelfrunApp env,
        string addressMode,
        bool checkSleepReadiness,
        CancellationToken ct,
        ProviderPlan? proposedPlan = null,
        bool checkServerIdentity = true)
    {
        if (await RegionalPlacementService.IsConfiguredAsync(db, env.Id, ct))
            return Eligibility.No("regional_sleep_unsupported");

        if (checkSleepReadiness)
        {
            var powerState = await db.EnvironmentSleepSettings.AsNoTracking()
                .Where(x => x.EnvironmentId == env.Id)
                .Select(x => x.PowerState)
                .SingleOrDefaultAsync(ct);
            if (powerState == EnvironmentPowerStates.Asleep)
                return Eligibility.No("environment_asleep");
            if (powerState is EnvironmentPowerStates.Sleeping or EnvironmentPowerStates.Waking)
                return Eligibility.No("environment_power_busy");
        }

        if (env.EnvironmentKind == EnvironmentKinds.Internal)
            return Eligibility.No("environment_internal");
        if (env.DeletionStatus is not null || env.Application?.DeletionStatus is not null)
            return Eligibility.No("app_deleting");
        var selectedPlan = proposedPlan ?? env.SelectedPlan;
        if (selectedPlan is null)
            return Eligibility.No("provider_plan_missing");
        var providerAccount = await db.ProviderAccounts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == selectedPlan.ProviderAccountId &&
                x.OrganizationId == env.OrganizationId, ct);
        if (providerAccount is null)
            return Eligibility.No("provider_plan_missing");
        if (!providers.TryGet(providerAccount.ProviderType, out var registration))
            return Eligibility.No("provider_type_unsupported");
        if (!registration.Descriptor.Capabilities.SupportsSnapshots)
            return Eligibility.No("provider_snapshots_unsupported");
        try
        {
            ProviderQualificationGate.EnsureQualified(providerAccount.ProviderType);
        }
        catch (ProviderCatalogException ex)
        {
            return Eligibility.No(ex.Code);
        }
        if (!providerAccount.Enabled)
            return Eligibility.No("provider_disabled");
        if (await db.ManagedDatabaseServers.AnyAsync(x => x.RuntimeAppId == env.Id, ct))
            return Eligibility.No("managed_database_host");
        var identityStatuses = await db.ServerInstances.AsNoTracking()
            .Where(x => x.AppId == env.Id && x.OrganizationId == env.OrganizationId &&
                x.Status != ServerInstance.RetiredStatus)
            .Select(x => x.ProviderIdentityStatus)
            .ToListAsync(ct);
        // The runtime layout is permanent for the server, unlike the identity results a policy save re-checks.
        if (identityStatuses.Contains(ServerProviderIdentityStatuses.MinicloudRuntime))
            return Eligibility.No("environment_runtime_layout_unsupported");
        if (checkServerIdentity)
        {
            if (identityStatuses.Contains(ServerProviderIdentityStatuses.AdoptionUnsupported))
                return Eligibility.No("provider_server_adoption_unsupported");
            if (identityStatuses.Contains(ServerProviderIdentityStatuses.Mismatch))
                return Eligibility.No("provider_server_identity_mismatch");
        }

        if (!checkSleepReadiness)
            return Eligibility.Yes;

        var currentServer = await db.ServerInstances.AsNoTracking().SingleOrDefaultAsync(x =>
            x.AppId == env.Id && x.OrganizationId == env.OrganizationId && x.Status == "active", ct);
        if (currentServer is null)
            return Eligibility.No("environment_server_unavailable");
        EnvironmentRetainedAddress? assignedAddress = null;
        if (addressMode == EnvironmentAddressModes.Retained)
        {
            assignedAddress = await db.EnvironmentRetainedAddresses.AsNoTracking().SingleOrDefaultAsync(x =>
                x.EnvironmentId == env.Id && x.State != EnvironmentRetainedAddressStates.Released, ct);
            if (assignedAddress is null || assignedAddress.State != EnvironmentRetainedAddressStates.Assigned)
                return Eligibility.No("retained_address_unavailable");
        }
        if (addressMode == EnvironmentAddressModes.Dynamic && !await managedDns.IsConfiguredAsync(ct))
        {
            var hostnames = await db.Domains.AsNoTracking()
                .Where(x => x.AppId == env.Id && x.Status != DomainBindingService.StatusDisabled)
                .Select(x => x.Hostname)
                .ToListAsync(ct);
            var managedDomainExists = hostnames.Any(_managedDomains.Contains);
            if (managedDomainExists)
                return Eligibility.No("managed_dns_unavailable");
        }

        if (addressMode == EnvironmentAddressModes.Retained &&
            Enum.TryParse<CloudProvider>(currentServer.Provider, true, out var provider) &&
            provider == CloudProvider.DigitalOcean)
        {
            var verifiedCustomDomains = await db.Domains.AsNoTracking()
                .Where(x => x.AppId == env.Id && x.Status != DomainBindingService.StatusDisabled &&
                    x.Kind == DomainBindingService.KindCustomDomain &&
                    x.DnsStatus == DomainBindingService.DnsVerified)
                .OrderBy(x => x.Hostname)
                .Select(x => x.Hostname)
                .ToListAsync(ct);
            foreach (var hostname in verifiedCustomDomains)
            {
                if (!await CustomDomainPointsToAsync(hostname, assignedAddress!.Ipv4, ct))
                    return Eligibility.No("custom_domain_not_repointed",
                        $"Point {hostname} to the retained address {assignedAddress.Ipv4} before sleeping.");
            }
        }

        var managedDatabaseIds = db.ManagedDatabases
            .Where(x => x.AppId == env.Id)
            .Select(x => x.Id);
        var managedDatabaseServerIds = db.ManagedDatabaseServers
            .Where(x => x.RuntimeAppId == env.Id)
            .Select(x => x.Id);
        if (await HasActivePowerOperationAsync(env.Id, ct) ||
            await db.Deployments.AnyAsync(x => x.AppId == env.Id &&
                (x.OwnershipToken != null || x.Status == DeploymentStatus.Queued ||
                 x.Status == DeploymentStatus.WaitingForBuild || x.Status == DeploymentStatus.Dispatching ||
                 x.Status == DeploymentStatus.Provisioning || x.Status == DeploymentStatus.Deploying ||
                 x.Status == DeploymentStatus.Verifying), ct) ||
            await db.DatabaseOperations.AnyAsync(x =>
                (x.Status == "queued" || x.Status == "running" || x.Status == "cancelling") &&
                ((x.DatabaseId != null && managedDatabaseIds.Contains(x.DatabaseId)) ||
                 (x.ServerId != null && managedDatabaseServerIds.Contains(x.ServerId))), ct))
            return Eligibility.No("environment_power_busy");

        return Eligibility.Yes;
    }

    private async Task<SelfrunApp> LoadEnvironmentAsync(string environmentId, CancellationToken ct) =>
        await db.Apps.Include(x => x.SelectedPlan).ThenInclude(x => x!.ProviderAccount)
            .Include(x => x.Application)
            .SingleAsync(x => x.Id == environmentId, ct);

    private Task<List<Domain>> ActiveDomainsAsync(string environmentId, CancellationToken ct) =>
        db.Domains.Where(x => x.AppId == environmentId && x.Status != DomainBindingService.StatusDisabled)
            .OrderBy(x => x.Hostname).ToListAsync(ct);

    private string GetAddressMode(IReadOnlyList<Domain> domains, EnvironmentRetainedAddress? retainedAddress)
    {
        if (retainedAddress is not null)
            return EnvironmentAddressModes.Retained;
        return !_managedDomains.ManageDnsRecords || domains.Any(x =>
            x.Kind == DomainBindingService.KindCustomDomain || !_managedDomains.Contains(x.Hostname))
            ? EnvironmentAddressModes.Retained
            : EnvironmentAddressModes.Dynamic;
    }

    private async Task<bool> HasActivePowerOperationAsync(string environmentId, CancellationToken ct) =>
        await db.EnvironmentPowerOperations.AnyAsync(x => x.EnvironmentId == environmentId &&
            x.Status != EnvironmentPowerOperationStatuses.Completed &&
            x.Status != EnvironmentPowerOperationStatuses.Failed &&
            x.Status != EnvironmentPowerOperationStatuses.Cancelled, ct);

    private async Task<bool> CustomDomainPointsToAsync(string hostname, string expectedIpv4, CancellationToken ct)
    {
        try
        {
            var aRecords = await customDomainDns.QueryAsync(hostname, 1, ct);
            var aaaaRecords = await customDomainDns.QueryAsync(hostname, 28, ct);
            if (!IPAddress.TryParse(expectedIpv4, out var expectedAddress))
                return false;
            return aRecords.Count > 0 && aRecords.All(record =>
                    IPAddress.TryParse(record, out var address) &&
                    address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                    address.Equals(expectedAddress)) &&
                aaaaRecords.Count == 0;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private EnvironmentPowerOperation AddOperation(SelfrunApp env, string kind, ActorIdentity actor)
    {
        var now = timeProvider.GetUtcNow();
        var operation = new EnvironmentPowerOperation
        {
            Id = ids.NewId("power"),
            OrganizationId = env.OrganizationId,
            EnvironmentId = env.Id,
            Kind = kind,
            Trigger = actor.IsApiKey ? "manual_cli" : "manual_dashboard",
            ActorJson = JsonSerializer.Serialize(new { actor.UserId, actor.ApiKeyId, actor.OrganizationId }),
            Status = EnvironmentPowerOperationStatuses.Queued,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.EnvironmentPowerOperations.Add(operation);
        return operation;
    }

    private static DateTimeOffset? Max(DateTimeOffset first, DateTimeOffset? second) =>
        second is { } value && value > first ? value : first;

    private static EnvironmentSleepException InvalidPolicy(string message) =>
        new("sleep_policy_invalid", message, StatusCodes.Status400BadRequest);

    private static EnvironmentSleepException ReservationFailed(string message) =>
        new("address_reservation_failed", message);

    private static EnvironmentSleepException SleepReadinessException(Eligibility eligibility)
    {
        var reason = eligibility.Reason ?? "environment_ineligible";
        var message = eligibility.Message ?? EligibilityMessage(reason);
        return reason switch
        {
            "environment_asleep" => new EnvironmentSleepException("environment_asleep", message),
            "environment_power_busy" => new EnvironmentSleepException("environment_power_busy", message),
            "custom_domain_not_repointed" => new EnvironmentSleepException("custom_domain_not_repointed", message),
            _ => new EnvironmentSleepException("environment_sleep_ineligible", message)
        };
    }

    private static string EligibilityMessage(string reason) => reason switch
    {
        "regional_sleep_unsupported" => "Regional environments do not support sleep.",
        "provider_plan_missing" => "Select a supported provider plan before enabling environment sleep.",
        "provider_disabled" => "Enable the environment's provider account before using environment sleep.",
        "provider_snapshots_unsupported" => "The selected provider does not support snapshots.",
        "provider_not_qualified" => "The selected provider is not qualified for environment sleep.",
        "managed_database_host" => "This environment hosts a managed database and cannot sleep.",
        "provider_server_identity_mismatch" =>
            "The environment's provider server does not match its registered Selfrun or Minicloud identity. Correct the server name and labels, then change the sleep policy (for example with `selfrun environments update`) to re-check it.",
        "provider_server_adoption_unsupported" =>
            "The environment's provider server uses a pre-Selfrun identity that this provider cannot rename and relabel. Redeploy the environment to a Selfrun-managed server to use sleep.",
        "environment_runtime_layout_unsupported" =>
            "This environment's server was provisioned by Minicloud and keeps the Minicloud runtime layout, which Selfrun cannot stop and restart safely. Reprovision the environment on a Selfrun-managed server to use sleep.",
        "retained_address_unavailable" => "Reserve and assign the retained address before sleeping this environment.",
        "managed_dns_unavailable" => "Managed DNS is unavailable, so the environment cannot safely sleep.",
        "environment_server_unavailable" => "The environment has no active server to sleep.",
        "environment_asleep" => "This environment is already asleep. Wake it before requesting sleep.",
        "environment_power_busy" => "Finish or cancel active environment work before requesting sleep.",
        "custom_domain_not_repointed" => "Point verified custom domains to the retained address before sleeping.",
        "app_deleting" => "The environment or application is being deleted.",
        "environment_internal" => "Internal environments cannot use sleep operations.",
        _ => "The environment is not eligible for this power operation."
    };

    private sealed record Eligibility(bool IsEligible, string? Reason, string? Message = null)
    {
        public static Eligibility Yes { get; } = new(true, null);
        public static Eligibility No(string reason, string? message = null) => new(false, reason, message);
    }

    private sealed record PolicyPatchPlan(
        int? SleepAfterMinutes,
        bool HttpTrafficIsActivity,
        bool Changed,
        string AddressMode,
        IReadOnlyList<Domain> Domains,
        bool ExistingReservation,
        bool ExistingAssignedAddress,
        bool ExistingSleepingAddress);
}
