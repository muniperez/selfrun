using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using Selfrun.Common.Providers;
using Selfrun.Common.Providers.Common;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Providers.LoadBalancing;
using Selfrun.Common.Providers.Models;
using Selfrun.Common.Providers.Regional;
using Selfrun.Worker.Pipeline.Regional;
using static Selfrun.Common.Providers.ProviderServiceCollectionExtensions;

namespace Selfrun.Worker.Deletion;

public sealed class AppDeletionProcessor(
    SelfrunDbContext db, VpsProviderClientResolver providers,
    ICloudflareDnsClient dns, ILogger<AppDeletionProcessor> logger, IOptions<ManagedDomainOptions>? managedDomains = null,
    ProviderAccountClientFactory? accountClients = null, MaintenanceParticipant? maintenance = null,
    TimeProvider? timeProvider = null, ManagedDomainDnsOwnershipService? dnsOwnership = null,
    ILoadBalancingProvider? regionalProvider = null)
{
    private static readonly TimeSpan DeferredRetryDelay = TimeSpan.FromMinutes(1);
    private readonly ManagedDomainOptions _managedDomains = managedDomains?.Value ?? new();
    private readonly ManagedDomainDnsOwnershipService _dnsOwnership = dnsOwnership ?? new(db);
    private readonly MaintenanceParticipant _maintenance = maintenance ?? MaintenanceParticipant.CreateLocal("worker", TimeProvider.System);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            // Queued deletions are accepted work and continue while fenced. This transaction spans remote
            // deletes, so the authority row is checked without a share lock to avoid blocking fence/transfer.
            if (!await _maintenance.CanClaimAsync(db, ct, lockRow: false))
            {
                return false;
            }
            var now = _timeProvider.GetUtcNow();
            var query = db.Apps.Where(x => x.DeletionStatus == "queued" &&
                !db.Apps.Any(child => child.ParentAppId == x.Id && child.DeletionStatus == "queued"));
            List<SelfrunApp> candidates;
            if (db.Database.IsNpgsql())
            {
                candidates = await db.Apps.FromSqlInterpolated($"""
                    SELECT * FROM apps
                    WHERE deletion_status = 'queued'
                      AND (deletion_next_attempt_at IS NULL OR deletion_next_attempt_at <= {now})
                      AND NOT EXISTS (
                          SELECT 1 FROM apps child
                          WHERE child.parent_app_id = apps.id AND child.deletion_status = 'queued')
                    ORDER BY parent_app_id NULLS LAST, id
                    FOR UPDATE SKIP LOCKED
                    LIMIT 1
                    """).ToListAsync(ct);
            }
            else
            {
                candidates = await query.ToListAsync(ct);
            }
            var app = candidates
                .Where(x => x.DeletionNextAttemptAt is null || x.DeletionNextAttemptAt <= now)
                .OrderBy(x => x.ParentAppId is null)
                .ThenBy(x => x.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            if (app is null)
            {
                return false;
            }
            // Do not wait while holding the app row: admission may need that row to publish DNS.
            await using var reservationLock = await RetainedAddressAdmissionLock.TryAcquireAsync(db, app.Id, ct);
            try
            {
                if (reservationLock is null)
                    throw new DeletionDeferredException("Deletion is waiting for retained-address admission to finish; retrying.");
                if (await db.Apps.AnyAsync(x => x.ParentAppId == app.Id, ct))
                {
                    throw new InvalidOperationException("Branch cleanup is incomplete. Retry deletion after resolving branch failures.");
                }
                if (await db.Deployments.AnyAsync(x => x.AppId == app.Id &&
                    x.Status != DeploymentStatus.Queued && x.Status != DeploymentStatus.Canceled &&
                    x.Status != DeploymentStatus.Succeeded && x.Status != DeploymentStatus.Failed, ct))
                {
                    throw new InvalidOperationException("An active deployment must finish before deletion.");
                }
                if (await db.EnvironmentPowerOperations.AnyAsync(x => x.EnvironmentId == app.Id &&
                    (x.Status == EnvironmentPowerOperationStatuses.Queued ||
                     x.Status == EnvironmentPowerOperationStatuses.Running ||
                     x.Status == EnvironmentPowerOperationStatuses.Cancelling), ct))
                {
                    throw new DeletionDeferredException(
                        "Deletion is waiting for active environment power work to finish; retrying.");
                }
                var databaseBlocker = await DatabaseLifecycleGuards.AppDeletionBlockerAsync(db, app.Id, ct, allowManagedServerDeletion: true);
                if (databaseBlocker is not null) { throw new InvalidOperationException(databaseBlocker); }
                var sourceDatabases = await db.ManagedDatabases.Where(x => x.AppId == app.Id).ToListAsync(ct);
                foreach (var source in sourceDatabases)
                {
                    source.Status = "deleted";
                    source.Revision++;
                    foreach (var policy in await db.DatabaseBackupPolicies.Where(x => x.DatabaseId == source.Id).ToListAsync(ct))
                    {
                        policy.Enabled = false;
                        policy.Status = "source-deleted";
                        policy.NextDueAt = null;
                    }
                }
                await DeleteInfrastructureAsync(app, ct);
                if (db.Database.IsNpgsql()) { await db.Database.ExecuteSqlRawAsync($"SELECT pg_advisory_xact_lock({Selfrun.Common.Registry.ImagePublicationService.LockKey})", ct); }
                var audits = await db.AuditEvents.Where(x => x.AppId == app.Id).ToListAsync(ct);
                foreach (var audit in audits)
                {
                    audit.AppId = null;
                    audit.App = null;
                }
                db.AuditEvents.Add(new AuditEvent
                {
                    Id = Guid.NewGuid().ToString("N"),
                    OrganizationId = app.OrganizationId,
                    Actor = "worker",
                    Action = "app.deleted",
                    Details = app.Id,
                    CreatedAt = DateTimeOffset.UtcNow
                });
                db.RuntimeLogRecords.RemoveRange(await db.RuntimeLogRecords.Where(x => x.AppId == app.Id).ToListAsync(ct));
                db.RuntimeStatusSnapshots.RemoveRange(await db.RuntimeStatusSnapshots.Where(x => x.AppId == app.Id).ToListAsync(ct));
                var publications = await db.ImagePublications.Where(x => x.AppId == app.Id).ToListAsync(ct);
                foreach (var publication in publications.Where(x => x.ManifestDigest != null))
                {
                    db.RegistryGarbageCandidates.Add(new RegistryGarbageCandidate
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Repository = publication.Repository,
                        ManifestDigest = publication.ManifestDigest!,
                        CreatedAt = DateTimeOffset.UtcNow
                    });
                }
                db.RegistrySessions.RemoveRange(await db.RegistrySessions.Where(x => x.AppId == app.Id).ToListAsync(ct));
                db.DeploymentServices.RemoveRange(await db.DeploymentServices.Where(x => x.Deployment.AppId == app.Id).ToListAsync(ct));
                db.ImagePublications.RemoveRange(publications);
                db.ManagedDatabaseBindings.RemoveRange(await db.ManagedDatabaseBindings.Where(x => x.AppId == app.Id && x.OrganizationId == app.OrganizationId && x.Status == "revoked").ToListAsync(ct));
                if (app.ApplicationId is not null)
                {
                    var application = await db.Applications.SingleOrDefaultAsync(x => x.Id == app.ApplicationId, ct);
                    if (application is not null)
                    {
                        var remainingEnvironments = await db.Apps
                            .Where(x => x.ApplicationId == application.Id && x.Id != app.Id)
                            .ToListAsync(ct);
                        if (application.DefaultEnvironmentId == app.Id)
                        {
                            application.DefaultEnvironmentId = ApplicationEnvironmentMigrationService.SelectNextDefaultEnvironmentId(remainingEnvironments);
                        }
                        if (application.DeletionStatus is not null)
                        {
                            if (remainingEnvironments.Count == 0)
                            {
                                db.Applications.Remove(application);
                            }
                            else if (remainingEnvironments.Any(x => x.DeletionStatus == "failed") && remainingEnvironments.All(x => x.DeletionStatus != "queued"))
                            {
                                application.DeletionStatus = "failed";
                                application.DeletionError = remainingEnvironments.First(x => x.DeletionStatus == "failed").DeletionError
                                    ?? "Application cleanup failed. Retry deletion; contact support if it continues.";
                            }
                        }
                    }
                }
                db.Apps.Remove(app);
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not DeletionDeferredException)
            {
                logger.LogError(ex, "Deletion failed for application {AppId}", app.Id);
                // Roll back local deletes while retaining all resource identities for retry.
                await transaction.RollbackAsync(ct);
                await transaction.DisposeAsync();
                db.ChangeTracker.Clear();
                var failed = await db.Apps.SingleAsync(x => x.Id == app.Id, ct);
                failed.DeletionStatus = "failed";
                failed.DeletionError = ex switch
                {
                    ProviderCatalogException { Code: AppDeletionErrors.ImportRequired } =>
                        $"{AppDeletionErrors.ImportRequired}: {AppDeletionErrors.ImportRequiredMessage(failed)}",
                    OutstandingBillableResourcesException outstanding =>
                        $"Application cleanup failed with outstanding billable resources: {string.Join(", ", outstanding.Resources)}. Retry deletion.",
                    _ => "Application cleanup failed. Retry deletion; contact support if it continues."
                };
                failed.DeletionNextAttemptAt = null;
                if (failed.ApplicationId is not null)
                {
                    var failedApplication = await db.Applications.SingleOrDefaultAsync(x => x.Id == failed.ApplicationId, ct);
                    if (failedApplication is not null && failedApplication.DeletionStatus is not null)
                    {
                        failedApplication.DeletionStatus = "failed";
                        failedApplication.DeletionError = failed.DeletionError;
                    }
                }
                await db.SaveChangesAsync(ct);
                return true;
            }
            catch (DeletionDeferredException ex)
            {
                logger.LogInformation("Application deletion for {AppId} is deferred: {Reason}", app.Id, ex.Message);
                db.ChangeTracker.Clear();
                var deferred = await db.Apps.SingleAsync(x => x.Id == app.Id, ct);
                deferred.DeletionStatus = "queued";
                deferred.DeletionError = ex.Message;
                deferred.DeletionNextAttemptAt = _timeProvider.GetUtcNow().Add(DeferredRetryDelay);
                if (deferred.ApplicationId is not null)
                {
                    var parent = await db.Applications.SingleOrDefaultAsync(x => x.Id == deferred.ApplicationId, ct);
                    if (parent?.DeletionStatus is not null)
                    {
                        parent.DeletionStatus = "queued";
                        parent.DeletionError = ex.Message;
                    }
                }
                logger.LogInformation(
                    "Application deletion retry schedule for {AppId} is ready to persist at {NextAttemptAt}.",
                    deferred.Id, deferred.DeletionNextAttemptAt);
                await db.SaveChangesAsync(ct);
                // Keep the claim transaction open through retry persistence so another worker cannot reclaim this row.
                await transaction.CommitAsync(ct);
                return true;
            }
            await transaction.CommitAsync(ct);
            return true;
        });
    }

    public async Task DeleteInfrastructureAsync(SelfrunApp app, CancellationToken ct)
    {
        var targets = await FindOwnedServerTargetsAsync(app, ct);
        var regionalRoutes = await db.RegionalHostnameRoutes.Where(x => x.AppId == app.Id).ToListAsync(ct);
        var domains = await db.Domains.Where(x => x.AppId == app.Id).ToListAsync(ct);
        foreach (var domain in domains)
        {
            if (domain.OrganizationId != app.OrganizationId || (domain.Kind != DomainBindingService.KindCustomDomain && !_managedDomains.Contains(domain.Hostname)) ||
                await db.Domains.AnyAsync(x => x.AppId != app.Id && x.Hostname == domain.Hostname, ct))
            {
                throw new InvalidOperationException("Domain ownership does not match.");
            }
        }

        var serverCleanup = new List<(string Id, IVpsProviderClient Client, ProviderServerStatus? Status)>();
        foreach (var (target, regionalLabel) in targets)
        {
            if (app.PlanId is not null && target.AccountId is null)
                throw new ProviderCatalogException(AppDeletionErrors.ImportRequired, AppDeletionErrors.ImportRequiredMessage(app));
            var client = target.AccountId is null ? providers(target.Provider) :
                await ResolveProviderClientAsync(app.OrganizationId, target.AccountId, target.Provider, ct);
            if (client.Provider != target.Provider)
                throw new InvalidOperationException("Registered provider type does not match its account.");
            var status = regionalLabel is null ? null : await VerifyRegionalServerAsync(client, target.Id, regionalLabel, ct);
            serverCleanup.Add((target.Id, client, status));
        }

        if (regionalRoutes.Count > 0)
            await DeleteStagedRoutesAsync(app, regionalRoutes, ct);
        foreach (var domain in domains)
        {
            if (regionalRoutes.Any(route => route.Hostname == domain.Hostname))
                continue; // Never delete address records by hostname for a regional route.
            if (domain.Kind == DomainBindingService.KindSelfrunSubdomain && _managedDomains.ManageDnsRecords)
            {
                var resource = $"managed DNS record {domain.Hostname}";
                var cleaned = await RetryBillableCleanupAsync(
                    resource,
                    async () =>
                    {
                        var currentBinding = await _dnsOwnership.FindCurrentOwnedBindingAsync(
                            domain.Id, app.Id, app.OrganizationId, domain.Hostname, ct);
                        if (currentBinding is null || !_managedDomains.Contains(currentBinding.Hostname) ||
                            await db.RegionalHostnameRoutes.AnyAsync(route => route.Hostname == currentBinding.Hostname, ct))
                            throw new OutstandingBillableResourcesException([resource]);
                        await dns.DeleteDnsRecordsAsync(currentBinding.Hostname, ct);
                    },
                    ct,
                    throwOnFailure: false);
                if (!cleaned)
                    throw new OutstandingBillableResourcesException([resource]);
            }
        }
        foreach (var (id, client, status) in serverCleanup)
            await DeleteServerAndConfirmAbsentAsync(client, id, status, ct);

        var outstandingSnapshots = await DeleteOwnedSnapshotsAsync(app, ct);
        if (outstandingSnapshots.Count > 0)
            throw new OutstandingBillableResourcesException(outstandingSnapshots);

        var outstandingAddresses = await DeleteOwnedRetainedAddressesAsync(app, ct);
        if (outstandingAddresses.Count > 0)
            throw new OutstandingBillableResourcesException(outstandingAddresses);
    }

    private readonly record struct ServerIdentity(string? AccountId, CloudProvider Provider, string Id);

    private async Task<Dictionary<ServerIdentity, string?>> FindOwnedServerTargetsAsync(SelfrunApp app, CancellationToken ct)
    {
        var servers = await db.ServerInstances.AsNoTracking().Where(x => x.AppId == app.Id).ToDictionaryAsync(x => x.Id, ct);
        var runtimes = await db.RuntimeServers.AsNoTracking().Where(x => x.AppId == app.Id).ToListAsync(ct);
        var regionalTargets = await db.EnvironmentTargets.AsNoTracking().Where(x => x.AppId == app.Id)
            .OrderBy(x => x.Id).ToListAsync(ct);
        var serverIds = servers.Keys.ToArray();
        if (await db.EnvironmentTargets.AnyAsync(x => x.ServerInstanceId != null && serverIds.Contains(x.ServerInstanceId) &&
            (x.AppId != app.Id || x.OrganizationId != app.OrganizationId), ct))
            throw new InvalidOperationException("Server is assigned to another environment's target.");

        var cleanup = new Dictionary<ServerIdentity, string?>();
        var runtimeIdentities = runtimes
            .Select(x => ReadServerIdentity(app, x.OrganizationId, x.ProviderAccountId, x.Provider, x.ProviderServerId))
            .OfType<ServerIdentity>().ToHashSet();
        if (regionalTargets.Count == 0)
        {
            foreach (var identity in servers.Values.Where(x => x.Status != ServerInstance.RetiredStatus)
                .Select(x => ReadServerIdentity(app, x.OrganizationId, x.ProviderAccountId, x.Provider, x.ProviderServerId))
                .OfType<ServerIdentity>().Concat(runtimeIdentities))
                cleanup.TryAdd(identity, null);
            if (cleanup.Count > 1)
                throw new InvalidOperationException("Conflicting server registrations require reconciliation.");
        }
        else
        {
            var placements = await db.EnvironmentPlacements.AsNoTracking()
                .Where(x => x.AppId == app.Id && x.OrganizationId == app.OrganizationId)
                .ToDictionaryAsync(x => x.Id, ct);
            var linkedServers = new HashSet<string>();
            var regionalIdentities = new HashSet<ServerIdentity>();
            foreach (var target in regionalTargets)
            {
                if (target.OrganizationId != app.OrganizationId || !placements.TryGetValue(target.PlacementId, out var placement))
                    throw new InvalidOperationException("Regional target ownership does not match.");
                if (target.ServerInstanceId is null)
                    continue;
                if (!servers.TryGetValue(target.ServerInstanceId, out var server) || !linkedServers.Add(server.Id) ||
                    string.IsNullOrWhiteSpace(server.ProviderAccountId) || server.ProviderAccountId != placement.ProviderAccountId ||
                    !string.Equals(server.Provider, placement.ProviderType, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Regional target server ownership does not match.");
                var identity = ReadServerIdentity(app, server.OrganizationId, server.ProviderAccountId, server.Provider, server.ProviderServerId);
                if (identity is null || !regionalIdentities.Add(identity.Value))
                    throw new InvalidOperationException("Regional target server identity is missing or conflicting.");

                var retired = target.Status == RegionalTargetStatuses.Retired;
                if (retired != (server.Status == ServerInstance.RetiredStatus) ||
                    (retired && (target.Desired || target.ServingDeploymentId is not null)))
                    throw new InvalidOperationException("Regional target retirement is inconsistent.");
                // Scale-in already confirmed absence. An exact runtime alias is safe to forget, not to delete again.
                if (!retired)
                    cleanup.Add(identity.Value, RegionalServerIdentity.NameFor(app.OrganizationId, app.Id, target.Id));
            }
            if (!runtimeIdentities.IsSubsetOf(regionalIdentities) ||
                servers.Values.Any(x => x.Status != ServerInstance.RetiredStatus && !linkedServers.Contains(x.Id)))
                throw new InvalidOperationException("Unmatched regional server registrations require reconciliation.");
        }

        foreach (var target in cleanup.Keys)
        {
            var provider = target.Provider.ToString().ToLowerInvariant();
            if (await db.ServerInstances.AnyAsync(x => (x.AppId != app.Id || x.OrganizationId != app.OrganizationId) &&
                    x.ProviderAccountId == target.AccountId && x.Provider.ToLower() == provider && x.ProviderServerId == target.Id, ct) ||
                await db.RuntimeServers.AnyAsync(x => (x.AppId != app.Id || x.OrganizationId != app.OrganizationId) &&
                    x.ProviderAccountId == target.AccountId && x.Provider.ToLower() == provider && x.ProviderServerId == target.Id, ct))
                throw new InvalidOperationException("Server is registered to another application.");
        }
        return cleanup;
    }

    private static ServerIdentity? ReadServerIdentity(SelfrunApp app, string organizationId, string? accountId,
        string providerName, string? serverId)
    {
        if (organizationId != app.OrganizationId)
            throw new InvalidOperationException("Invalid server ownership.");
        if (string.IsNullOrWhiteSpace(serverId))
            return null;
        if (!Enum.TryParse<CloudProvider>(providerName, true, out var provider) ||
            !string.Equals(provider.ToString(), providerName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid server provider identity.");
        return new(accountId, provider, serverId);
    }

    private async Task DeleteStagedRoutesAsync(SelfrunApp app, IReadOnlyList<RegionalHostnameRoute> rows, CancellationToken ct)
    {
        foreach (var row in rows)
        {
            try
            {
                if (regionalProvider is null || row.OrganizationId != app.OrganizationId ||
                    !_managedDomains.Contains(row.Hostname) ||
                    await _dnsOwnership.FindCurrentOwnedBindingAsync(row.BindingId, app.Id, app.OrganizationId, row.Hostname, ct) is null)
                    throw new OutstandingBillableResourcesException([$"regional route {row.Hostname}"]);
                _ = await StagedRegionalRouteCleanup.PrepareAsync(regionalProvider, row, ct);
            }
            catch (LoadBalancingException)
            {
                throw new OutstandingBillableResourcesException([$"regional route {row.Hostname}"]);
            }
        }
        foreach (var row in rows)
        {
            if (!await RetryBillableCleanupAsync($"regional route {row.Hostname}", async () =>
            {
                var clean = await StagedRegionalRouteCleanup.PrepareAsync(regionalProvider!, row, ct);
                await clean(ct);
            }, ct, throwOnFailure: false))
                throw new OutstandingBillableResourcesException([$"regional route {row.Hostname}"]);
            db.RegionalHostnameRoutes.Remove(row);
        }
    }

    private async Task<IReadOnlyList<string>> DeleteOwnedSnapshotsAsync(SelfrunApp app, CancellationToken ct)
    {
        var outstanding = new List<string>();
        var snapshots = await db.EnvironmentSnapshots
            .Where(x => x.EnvironmentId == app.Id && x.OrganizationId == app.OrganizationId)
            .ToListAsync(ct);
        foreach (var snapshot in snapshots)
        {
            if (!Enum.TryParse<CloudProvider>(snapshot.Provider, true, out var provider) || !Enum.IsDefined(provider))
            {
                outstanding.Add($"provider snapshot {snapshot.ProviderImageId ?? snapshot.Id}");
                continue;
            }
            IVpsProviderClient client;
            try
            {
                client = await ResolveProviderClientAsync(app.OrganizationId, snapshot.ProviderAccountId, provider, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Outstanding billable resource remains: {Resource}", $"provider snapshot {snapshot.ProviderImageId ?? snapshot.Id}");
                outstanding.Add($"provider snapshot {snapshot.ProviderImageId ?? snapshot.Id}");
                continue;
            }
            if (client is not IVpsProviderSnapshotClient snapshotClient)
            {
                outstanding.Add($"provider snapshot {snapshot.ProviderImageId ?? snapshot.Id}");
                continue;
            }

            var labels = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["managed-by"] = "selfrun",
                ["organization-id"] = snapshot.OrganizationId,
                ["environment-id"] = snapshot.EnvironmentId,
                ["operation-id"] = snapshot.Id
            };
            var cleaned = await RetryBillableCleanupAsync(
                $"provider snapshot {snapshot.ProviderImageId ?? snapshot.Id}",
                async () =>
                {
                    if (!string.IsNullOrWhiteSpace(snapshot.ProviderImageId))
                    {
                        var image = await snapshotClient.GetSnapshotAsync(snapshot.ProviderImageId, ct);
                        if (image is not null)
                        {
                            VerifySnapshotOwnership(image, labels, provider);
                            await snapshotClient.DeleteSnapshotAsync(image.Id, ct);
                        }
                        return;
                    }
                    var matches = await snapshotClient.ListSnapshotsAsync(labels, ct);
                    foreach (var image in matches)
                    {
                        VerifySnapshotOwnership(image, labels, provider);
                        await snapshotClient.DeleteSnapshotAsync(image.Id, ct);
                    }
                },
                ct,
                throwOnFailure: false);
            if (cleaned)
            {
                db.EnvironmentSnapshots.Remove(snapshot);
            }
            else
            {
                outstanding.Add($"provider snapshot {snapshot.ProviderImageId ?? snapshot.Id}");
            }
        }
        await db.SaveChangesAsync(ct);
        return outstanding;
    }

    private async Task<IReadOnlyList<string>> DeleteOwnedRetainedAddressesAsync(SelfrunApp app, CancellationToken ct)
    {
        var outstanding = new List<string>();
        var addresses = await db.EnvironmentRetainedAddresses
            .Where(x => x.EnvironmentId == app.Id && x.OrganizationId == app.OrganizationId &&
                x.State != EnvironmentRetainedAddressStates.Released)
            .ToListAsync(ct);
        foreach (var address in addresses)
        {
            if (address.ProviderAddressId.StartsWith("pending:", StringComparison.Ordinal))
            {
                if (address.LastErrorCode == "allocation_not_dispatched")
                    db.EnvironmentRetainedAddresses.Remove(address);
                else
                    outstanding.Add($"retained address allocation intent {address.AllocationIntentId ?? address.Id} (provider identity unknown; reconcile provider account before retrying)");
                continue;
            }
            if (!Enum.TryParse<CloudProvider>(address.Provider, true, out var provider) || !Enum.IsDefined(provider))
            {
                outstanding.Add($"retained address {address.Ipv4}");
                continue;
            }
            IVpsProviderClient client;
            try
            {
                client = await ResolveProviderClientAsync(app.OrganizationId, address.ProviderAccountId, provider, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Outstanding billable resource remains: {Resource}", $"retained address {address.Ipv4}");
                outstanding.Add($"retained address {address.Ipv4}");
                continue;
            }
            if (client is not IVpsProviderAddressClient addressClient)
            {
                outstanding.Add($"retained address {address.Ipv4}");
                continue;
            }

            var cleaned = await RetryBillableCleanupAsync(
                $"retained address {address.Ipv4}",
                async () =>
                {
                    var current = await addressClient.GetRetainedAddressAsync(address.ProviderAddressId, ct);
                    if (current is not null)
                    {
                        if (current.Id != address.ProviderAddressId || current.Ipv4Address != address.Ipv4)
                            throw new InvalidOperationException("Retained-address identity or IP does not match the ownership record.");
                        await addressClient.ReleaseRetainedAddressAsync(address.ProviderAddressId, ct);
                    }
                },
                ct,
                throwOnFailure: false);
            if (cleaned)
            {
                db.EnvironmentRetainedAddresses.Remove(address);
            }
            else
            {
                outstanding.Add($"retained address {address.Ipv4}");
            }
        }
        await db.SaveChangesAsync(ct);
        return outstanding;
    }

    private async Task<IVpsProviderClient> ResolveProviderClientAsync(
        string organizationId, string providerAccountId, CloudProvider provider, CancellationToken ct)
    {
        var client = await (accountClients ?? throw new InvalidOperationException("Account client resolution is unavailable."))
            .CreateAsync(organizationId, providerAccountId, ct);
        if (client.Provider != provider)
            throw new InvalidOperationException("Registered provider type does not match its account.");
        return client;
    }

    private async Task<ProviderServerStatus> VerifyRegionalServerAsync(
        IVpsProviderClient client, string serverId, string label, CancellationToken ct)
    {
        var status = await ReadServerStatusForDeletionAsync(client, serverId, ct);
        if (IsConfirmedServerAbsence(status, serverId))
            return status;

        ProviderServerInfo? found;
        try { found = await client.FindServerAsync(label, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            logger.LogWarning(error, "Regional provider identity for server {ServerId} could not be verified.", serverId);
            throw new DeletionDeferredException(
                $"Deletion is waiting for provider server {serverId} ownership verification; recovery resources are retained.");
        }
        if (found?.Id != serverId || found.Name != label ||
            (found.Labels?.GetValueOrDefault("selfrun-target") != label && found.Tags?.Contains(label, StringComparer.Ordinal) != true))
        {
            status = await ReadServerStatusForDeletionAsync(client, serverId, ct);
            if (!IsConfirmedServerAbsence(status, serverId))
                throw new InvalidOperationException("Regional server failed provider ownership verification.");
        }
        return status;
    }

    private async Task<ProviderServerStatus> ReadServerStatusForDeletionAsync(
        IVpsProviderClient client, string serverId, CancellationToken ct)
    {
        ProviderServerStatus status;
        try
        {
            status = await client.GetServerStatusAsync(serverId, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            logger.LogWarning(error, "Provider status for server {ServerId} could not be verified.", serverId);
            throw new DeletionDeferredException(
                $"Deletion is waiting for provider server {serverId} status verification; recovery resources are retained.");
        }

        if (status.Id != serverId || string.IsNullOrWhiteSpace(status.Status))
        {
            throw new DeletionDeferredException(
                $"Deletion is waiting for provider server {serverId} status verification; recovery resources are retained.");
        }
        return status;
    }

    private async Task DeleteServerAndConfirmAbsentAsync(
        IVpsProviderClient client, string serverId, ProviderServerStatus? preflightStatus, CancellationToken ct)
    {
        var status = preflightStatus ?? await ReadServerStatusForDeletionAsync(client, serverId, ct);
        if (IsConfirmedServerAbsence(status, serverId))
            return;
        try
        {
            await client.DeleteServerAsync(serverId, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            logger.LogWarning(error, "Provider server {ServerId} deletion is pending confirmation.", serverId);
        }

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                status = await client.GetServerStatusAsync(serverId, ct);
                if (IsConfirmedServerAbsence(status, serverId))
                    return;
                if (status.Id != serverId || string.IsNullOrWhiteSpace(status.Status))
                {
                    throw new DeletionDeferredException(
                        $"Deletion is waiting for provider server {serverId} absence confirmation; recovery resources are retained.");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (DeletionDeferredException) { throw; }
            catch (Exception error)
            {
                logger.LogWarning(error, "Provider status for server {ServerId} remains unconfirmed.", serverId);
            }

            if (attempt < 5)
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct);
        }

        throw new DeletionDeferredException(
            $"Deletion is waiting for provider server {serverId} absence confirmation; recovery resources are retained.");
    }

    private static bool IsConfirmedServerAbsence(ProviderServerStatus status, string serverId) =>
        status.Id == serverId &&
        string.Equals(status.Status, "not_found", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(status.RawStatus, "404", StringComparison.Ordinal);

    private static void VerifySnapshotOwnership(
        ProviderSnapshot snapshot, IReadOnlyDictionary<string, string> labels, CloudProvider provider)
    {
        foreach (var (key, value) in labels)
        {
            if (!snapshot.Labels.TryGetValue(key, out var actual) ||
                !string.Equals(actual, value, StringComparison.Ordinal))
                throw new ProviderApiException(
                    $"Snapshot {snapshot.Id} did not preserve the environment ownership labels.",
                    provider: provider);
        }
    }

    private async Task<bool> RetryBillableCleanupAsync(
        string resource, Func<Task> cleanup, CancellationToken ct, bool throwOnFailure = true)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await cleanup();
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (UnauthorizedAccessException) { throw; }
            catch (OutstandingBillableResourcesException) { throw; }
            catch (Exception ex)
            {
                if (attempt < 3)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct);
                    continue;
                }
                logger.LogWarning(ex, "Outstanding billable resource remains: {Resource}", resource);
                if (throwOnFailure)
                    throw new OutstandingBillableResourcesException([resource]);
            }
        }
        return false;
    }

    private sealed class OutstandingBillableResourcesException(IReadOnlyList<string> resources)
        : Exception("Outstanding billable resources remain.")
    {
        public IReadOnlyList<string> Resources { get; } = resources;
    }

    private sealed class DeletionDeferredException(string message) : Exception(message) { }
}
