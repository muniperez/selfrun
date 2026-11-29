using System.Data;
using System.Net;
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
    CustomDomainVerificationService? customDomainVerification = null)
{
    private const string Restore = "restore_server";
    private const string RestorePending = "restore_pending";
    private const string StartServices = "start_services";
    private const string PublishDns = "publish_dns";
    private const string Finish = "finish";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly EnvironmentPowerOptions options = powerOptions.Value;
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
            await ExecuteAsync(claim, ownerCancellation.Token);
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
            if (app is null || app.DeletionStatus is not null || settings is null ||
                settings.PowerState is not (EnvironmentPowerStates.Asleep or
                    EnvironmentPowerStates.SleepFailed or EnvironmentPowerStates.WakeFailed) ||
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
                    x.Status == DeploymentStatus.Queued && x.OwnershipToken == null, ct))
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
            settings.PowerState = EnvironmentPowerStates.Waking;
            settings.StateChangedAt = now;
            settings.LastErrorCode = null;
            settings.LastErrorMessage = null;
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
                await RestoreServerAsync(operation, allowCreate: true, ct);
                await SaveStepAsync(operation, StartServices, ct);
                goto case StartServices;
            case RestorePending:
                await RestoreServerAsync(operation, allowCreate: false, ct);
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

    private async Task RestoreServerAsync(
        ClaimedOperation operation, bool allowCreate, CancellationToken ct)
    {
        var context = await LoadContextAsync(operation, ct);
        _ = await LoadVerifiedSnapshotAsync(context, ct);
        var existing = await context.Provider.FindServerAsync(context.Snapshot.ServerName, ct);
        ProviderServerInfo server;
        if (existing is not null)
        {
            VerifyServerOwnership(context, existing);
            server = existing;
        }
        else
        {
            if (!allowCreate)
            {
                var deadline = clock.GetUtcNow() + TimeSpan.FromMinutes(10);
                while (existing is null && clock.GetUtcNow() < deadline)
                {
                    await Task.Delay(options.PollInterval, clock, ct);
                    existing = await context.Provider.FindServerAsync(context.Snapshot.ServerName, ct);
                }
                if (existing is null)
                    throw new TimeoutException("The provider has not exposed the server from the unresolved restore request.");
                VerifyServerOwnership(context, existing);
                server = existing;
                goto ServerDiscovered;
            }

            var placement = ParsePlacement(context.Snapshot.PlacementJson);
            var sshReferences = placement.SshKeyReferences
                ?? throw new InvalidDataException("Snapshot SSH key placement metadata is missing.");
            var retainedAddressId = context.Settings.AddressMode == EnvironmentAddressModes.Retained
                ? context.Address?.ProviderAddressId
                    ?? throw new InvalidOperationException("The retained address is missing.")
                : null;
            var request = new CreateServerRequest(
                context.Snapshot.ServerName,
                context.Snapshot.Sku,
                context.Snapshot.Region,
                sshReferences,
                string.Empty,
                new Dictionary<string, string>
                {
                    ["managed-by"] = "selfrun",
                    ["customer"] = context.Organization.Slug,
                    ["app"] = context.App.Slug,
                    ["env"] = "production"
                },
                [$"selfrun-customer-{context.Organization.Slug}",
                 $"selfrun-app-{context.App.Slug}", "selfrun-env-production"],
                Image: context.Snapshot.ProviderImageId,
                RetainedAddressId: retainedAddressId);
            await SaveStepAsync(operation, RestorePending, ct);
            await EnsureOwnedAsync(operation, ct);
            server = await context.Snapshots.CreateServerFromSnapshotAsync(
                request, context.Snapshot.ProviderImageId!, retainedAddressId, ct);
            VerifyServerOwnership(context, server);
        }

    ServerDiscovered:
        var status = await WaitForServerReadyAsync(context, server, ct);
        if (context.Settings.AddressMode == EnvironmentAddressModes.Retained)
        {
            var address = context.Address
                ?? throw new InvalidOperationException("The retained address is missing.");
            var addressClient = context.AddressProvider
                ?? throw new InvalidOperationException("The provider does not support retained addresses.");
            await EnsureOwnedAsync(operation, ct);
            await addressClient.AssignRetainedAddressAsync(address.ProviderAddressId, status.Id, ct);
            var observed = await addressClient.GetRetainedAddressAsync(address.ProviderAddressId, ct);
            if (observed is null || observed.Id != address.ProviderAddressId ||
                observed.Ipv4Address != address.Ipv4)
                throw new InvalidOperationException("The retained address could not be verified after server restore.");
        }

        await AttachVolumesAsync(operation, context, status.Id, ct);
        await SaveRestoredServerAsync(operation, context, status, ct);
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

    private async Task<ProviderServerStatus> WaitForServerReadyAsync(
        WakeContext context, ProviderServerInfo server, CancellationToken ct)
    {
        var deadline = clock.GetUtcNow() + TimeSpan.FromMinutes(10);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var status = await context.Provider.GetServerStatusAsync(server.Id, ct);
            if (status.Id != server.Id)
                throw new InvalidOperationException("The provider returned a different server identity during restore.");
            if (status.IsRunning && !string.IsNullOrWhiteSpace(status.Ipv4Address))
                return status;
            if (clock.GetUtcNow() >= deadline)
                throw new TimeoutException("The restored provider server did not become ready.");
            await Task.Delay(options.PollInterval, clock, ct);
        }
    }

    private async Task SaveRestoredServerAsync(
        ClaimedOperation operation, WakeContext context, ProviderServerStatus status, CancellationToken ct)
    {
        await EnsureOwnedAsync(operation, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ChangeTracker.Clear();
        var servers = await db.ServerInstances.Where(x =>
            x.AppId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId &&
            x.Status != ServerInstance.RetiredStatus).ToListAsync(ct);
        if (servers.Count == 0)
        {
            servers = await db.ServerInstances.Where(x =>
                x.AppId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId &&
                x.Status == ServerInstance.RetiredStatus).ToListAsync(ct);
        }
        if (servers.Count != 1)
            throw new InvalidOperationException("Wake requires exactly one server registration.");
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
        if (server.ProviderAccountId != context.Account.Id ||
            !string.Equals(server.Provider, context.Snapshot.Provider, StringComparison.OrdinalIgnoreCase) ||
            runtime.ProviderAccountId != context.Account.Id ||
            !string.Equals(runtime.Provider, context.Snapshot.Provider, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The retired server and runtime ownership do not match the snapshot.");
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
        server.BootstrapStatus = "ready";
        server.UpdatedAt = now;
        if (lineage is not null)
            snapshot.PlacementJson = ImageBuildTargetSnapshotLineageJson.SetRestoredServer(
                snapshot.PlacementJson, server.Id, status.Id);
        runtime.ProviderServerId = status.Id;
        runtime.UpdatedAt = now;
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

    private async Task StartServicesAsync(ClaimedOperation operation, CancellationToken ct)
    {
        var context = await LoadContextAsync(operation, ct);
        var server = await LoadActiveServerAsync(operation, ct);
        if (string.IsNullOrWhiteSpace(server.HostKeyFingerprint))
            throw new InvalidOperationException("The restored server has no previously verified SSH host key.");
        await EnsureOwnedAsync(operation, ct);
        var result = await ssh.ExecuteCommandAsync(
            new SshTarget(server.Id, Required(server.IpAddress, "Restored server address is missing."),
                server.HostKeyFingerprint),
            sshOptions.Value.Username,
            GetPrivateKey(),
            StartServicesCommand(context.App.Slug),
            (_, _) => Task.CompletedTask,
            ct);
        if (result != 0)
            throw new InvalidOperationException("The restored environment services did not become healthy.");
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
                if (managedDomains.Value.ManageDnsRecords)
                {
                    await EnsureOwnedAsync(operation, ct);
                    await dns.UpsertDnsRecordAsync(domain.Hostname, address, ct);
                }
                await dns.WaitForPropagationAsync(domain.Hostname, address, TimeSpan.FromSeconds(30), ct);
                await SaveDomainTargetAsync(operation, domain.Id, address, ct);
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
            await EnsureOwnedAsync(operation, ct);
            await dns.UpsertDnsRecordAsync(domain.Hostname, address, ct);
            await dns.WaitForPropagationAsync(domain.Hostname, address, TimeSpan.FromSeconds(30), ct);
            await EnsureOwnedAsync(operation, ct);
            db.ChangeTracker.Clear();
            var current = await db.Domains.SingleAsync(x =>
                x.Id == domain.Id && x.AppId == operation.EnvironmentId &&
                x.OrganizationId == operation.OrganizationId, ct);
            current.TargetIp = address;
            current.DnsStatus = DomainBindingService.DnsVerified;
            current.UpdatedAt = clock.GetUtcNow();
            await SaveOwnedAsync(operation, ct);
        }
    }

    private async Task SaveDomainTargetAsync(
        ClaimedOperation operation, string domainId, string address, CancellationToken ct)
    {
        await EnsureOwnedAsync(operation, ct);
        db.ChangeTracker.Clear();
        var current = await db.Domains.SingleAsync(x =>
            x.Id == domainId && x.AppId == operation.EnvironmentId &&
            x.OrganizationId == operation.OrganizationId, ct);
        current.TargetIp = address;
        current.DnsStatus = DomainBindingService.DnsVerified;
        current.UpdatedAt = clock.GetUtcNow();
        await SaveOwnedAsync(operation, ct);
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

        var code = FailureCode(current.Step, error);
        var message = current.Step switch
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
        var terminal = IsTerminalFailure(error);
        row.Status = terminal
            ? EnvironmentPowerOperationStatuses.Failed
            : EnvironmentPowerOperationStatuses.Queued;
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
        if (deployment is null || deployment.Status != DeploymentStatus.Queued ||
            deployment.OwnershipToken is not null)
            return;
        deployment.Status = DeploymentStatus.Failed;
        deployment.FailureCode = "environment_wake_failed";
        deployment.FailureMessage = message;
        deployment.CompletedAt = now;
        deployment.UpdatedAt = now;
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
        var servers = await db.ServerInstances.AsNoTracking().Where(x =>
            x.AppId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId &&
            x.Status != ServerInstance.RetiredStatus).ToListAsync(ct);
        if (servers.Count == 0)
        {
            servers = await db.ServerInstances.AsNoTracking().Where(x =>
                x.AppId == operation.EnvironmentId && x.OrganizationId == operation.OrganizationId &&
                x.Status == ServerInstance.RetiredStatus).ToListAsync(ct);
        }
        if (servers.Count != 1)
            throw new InvalidOperationException("Wake requires exactly one server registration.");
        var server = servers[0];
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
        if (settings.AddressMode is not (EnvironmentAddressModes.Dynamic or EnvironmentAddressModes.Retained) ||
            snapshot.AddressMode != settings.AddressMode ||
            snapshot.ServerName != ManagedServerName.ForApp(organization.Slug, app.Slug))
            throw new InvalidOperationException("Snapshot and environment placement metadata do not match.");
        var addressClient = client as IVpsProviderAddressClient;
        if (settings.AddressMode == EnvironmentAddressModes.Retained && addressClient is null)
            throw new InvalidOperationException("The registered provider does not expose retained-address operations.");

        return new WakeContext(app, organization, settings, snapshot, server, runtime, client,
            snapshots, addressClient, address, account, ManagedServerName.ForApp(organization.Slug, app.Slug));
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

    private static string StartServicesCommand(string appSlug)
    {
        var project = $"selfrun-{appSlug}";
        var compose = $"/opt/selfrun/apps/{appSlug}/app.compose.json";
        return $"docker compose -p '{project}' -f '{compose}' up -d && " +
            $"docker compose -p '{project}' -f '{compose}' ps --format json | " +
            "jq -e 'all(.[]; .State == \"running\")' >/dev/null && " +
            "sudo systemctl start selfrun-agent.service";
    }

    private static string Required(string? value, string message) =>
        !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidOperationException(message);

    private sealed record ClaimedOperation(string Id, string OrganizationId, string EnvironmentId, string OwnerToken);
    private sealed record Placement(string[]? VolumeIds, string[]? SshKeyReferences);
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
        string ServerName);
}
