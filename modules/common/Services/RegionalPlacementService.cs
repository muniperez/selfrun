using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;

namespace Selfrun.Common.Services;

public sealed class RegionalPlacementException(string code, string message, int statusCode = 400) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

public sealed partial class RegionalPlacementService(
    SelfrunDbContext db, IIdGenerator ids, TimeProvider clock, ProviderCatalogService catalog, DeploymentPreparationService preparations)
{
    public const int MaxPlacements = 8;
    public const int MaxPerPlacement = 16;
    public const int MaxTargets = 32;
    public const string StatelessHttp = "stateless_http";
    public const string DeploymentUnavailable = "regional_deployment_unavailable";
    public const string DeploymentUnavailableMessage = "Regional deployment is not available until the regional worker and traffic integration are enabled.";

    public static Task<bool> IsConfiguredAsync(SelfrunDbContext db, string appId, CancellationToken ct) =>
        db.EnvironmentPlacements.AnyAsync(x => x.AppId == appId && x.Active, ct);

    public async Task<EnvironmentPlacementsResponse> ReadAsync(string appId, string organizationId, CancellationToken ct)
    {
        var config = await db.EnvironmentPlacementConfigurations.AsNoTracking()
            .Where(x => x.AppId == appId && x.OrganizationId == organizationId)
            .Select(x => new
            {
                x.Revision,
                Placements = db.EnvironmentPlacements.Where(p => p.AppId == x.AppId && p.OrganizationId == x.OrganizationId && p.Active)
                    .OrderBy(p => p.Position)
                    .Select(p => new EnvironmentPlacementResponse(p.Id, p.Name, p.PlanId, p.PlanRevision, p.DesiredCount,
                        p.ProviderAccountId, p.ProviderType, p.Region, p.Sku, p.Image, p.BuildPlatform)).ToList()
            }).SingleOrDefaultAsync(ct);
        return config is null ? new(0, []) : new(config.Revision, config.Placements);
    }

    // Call under the environment admission lock; this operation never contacts a provider or writes secrets.
    public async Task<EnvironmentPlacementsResponse> ReplaceAsync(SelfrunApp app, SetEnvironmentPlacementsRequest request,
        string? managedZone, CancellationToken ct)
    {
        if (request.Revision is null or < 0 || request.Placements is null ||
            request.Placements.Count > MaxPlacements || request.Placements.Any(x => x is null ||
                x.DesiredCount is < 1 or > MaxPerPlacement || x.PlanRevision < 1 || string.IsNullOrWhiteSpace(x.PlanId)) ||
            request.Placements.Sum(x => x.DesiredCount) > MaxTargets)
            throw Invalid("Supply a revision and at most eight placements, each with 1–16 desired servers and no more than 32 total.");
        var names = request.Placements.Select(x => NormalizeName(x.Name)).ToArray();
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw Invalid("Placement names must be unique, ignoring case.");
        if (request.Placements.Select(x => x.PlanId).Distinct(StringComparer.Ordinal).Count() != names.Length)
            throw Invalid("Use each provider plan at most once. Adjust its desired count for additional servers.");
        if (app.DeletionStatus is not null || await db.Applications.AnyAsync(x => x.Id == app.ApplicationId && x.DeletionStatus != null, ct))
            throw new RegionalPlacementException("app_deleting", "The application or environment is being deleted.", 409);
        var config = await db.EnvironmentPlacementConfigurations.SingleOrDefaultAsync(x => x.AppId == app.Id, ct);
        if (config is not null && config.OrganizationId != app.OrganizationId)
            throw new RegionalPlacementException("region_scope_mismatch", "The saved placement does not belong to this organization.", 409);
        if ((config?.Revision ?? 0) != request.Revision)
            throw new RegionalPlacementException("revision_conflict", "Placements changed. Reload before saving.", 409);
        if (await preparations.HasActiveAsync(app.Id, null, ct))
            throw new RegionalPlacementException("deployment_active", "Wait for the current deployment before editing placements.", 409);

        var saved = await db.EnvironmentPlacements.Where(x => x.AppId == app.Id && x.OrganizationId == app.OrganizationId).ToListAsync(ct);
        var targets = await db.EnvironmentTargets.Where(x => x.AppId == app.Id && x.OrganizationId == app.OrganizationId).ToListAsync(ct);
        if (names.Length == 0 && targets.Count > 0)
            throw new RegionalPlacementException("regional_disable_requires_cutover", "Disabling regions requires a verified traffic cutover.", 409);

        if (names.Length > 0)
        {
            var services = await new DeploymentServiceSetService().BuildActiveServicesAsync(db, app.Id, ct);
            await ValidateEnvironmentAsync(app, app.Database, services, managedZone, requireWorkloadDeclaration: false, ct);
        }

        var plans = await LockPlansAsync(app.OrganizationId, request.Placements.Select(x => x.PlanId), ct);
        var selected = new List<(EnvironmentPlacement? Existing, ProviderPlan Plan)>(names.Length);
        for (var i = 0; i < names.Length; i++)
        {
            var input = request.Placements[i];
            var plan = plans[input.PlanId];
            if (plan.Revision != input.PlanRevision)
                throw new RegionalPlacementException("revision_conflict", "A selected provider plan changed. Reload before saving.", 409);
            var existing = saved.SingleOrDefault(x => x.NormalizedName == names[i].ToUpperInvariant());
            if (existing is not null && !MatchesMapping(existing, plan) && targets.Any(x => x.PlacementId == existing.Id))
                throw new RegionalPlacementException("placement_plan_change_requires_migration",
                    "A placement with target history cannot change provider mapping. Add a placement with a new name instead.", 409);
            selected.Add((existing, plan));
        }
        if (config is null && names.Length == 0)
            return new(0, []);
        if (config is null)
        {
            config = new EnvironmentPlacementConfiguration { AppId = app.Id, OrganizationId = app.OrganizationId };
            db.EnvironmentPlacementConfigurations.Add(config);
        }
        config.Revision++;
        var active = new List<EnvironmentPlacementResponse>(names.Length);
        for (var i = 0; i < names.Length; i++)
        {
            var (existing, plan) = selected[i];
            var row = existing ?? new EnvironmentPlacement
            {
                Id = ids.NewId("placement"), AppId = app.Id, OrganizationId = app.OrganizationId,
                NormalizedName = names[i].ToUpperInvariant()
            };
            if (existing is null) db.EnvironmentPlacements.Add(row);
            row.Active = true;
            row.Name = names[i];
            row.Position = i;
            row.DesiredCount = request.Placements[i].DesiredCount;
            row.PlanId = plan.Id;
            row.PlanRevision = plan.Revision;
            row.ProviderAccountId = plan.ProviderAccountId;
            row.ProviderType = plan.ProviderAccount.ProviderType.ToString();
            row.Region = plan.Region;
            row.Sku = plan.Sku;
            row.Image = plan.Image;
            row.BuildPlatform = plan.BuildPlatform;
            active.Add(ToResponse(row));
        }
        foreach (var removed in saved.Where(x => !names.Contains(x.Name, StringComparer.OrdinalIgnoreCase)))
            removed.Active = false;
        return new(config.Revision, active);
    }

    // Worker integration calls this under the same lock as configuration, before enqueuing a regional release.
    // Retrying a release returns the original snapshot; superseded targets remain until drained by the worker.
    public async Task<IReadOnlyList<DeploymentTarget>> MaterializeReleaseAsync(SelfrunApp app, Deployment deployment,
        long expectedRevision, IReadOnlyList<DeploymentServiceRequest> services, string managedZone, CancellationToken ct)
    {
        var persistedOwner = await db.Deployments.AsNoTracking().Where(x => x.Id == deployment.Id)
            .Select(x => new { x.AppId, x.OrganizationId }).SingleOrDefaultAsync(ct);
        if (deployment.AppId != app.Id || deployment.OrganizationId != app.OrganizationId ||
            (persistedOwner is not null && (persistedOwner.AppId != app.Id || persistedOwner.OrganizationId != app.OrganizationId)))
            throw new RegionalPlacementException("region_scope_mismatch", "Deployment does not belong to this environment.", 409);
        var revision = await db.EnvironmentPlacementConfigurations.Where(x => x.AppId == app.Id && x.OrganizationId == app.OrganizationId)
            .Select(x => x.Revision).SingleOrDefaultAsync(ct);
        if (revision != expectedRevision || revision == 0)
            throw new RegionalPlacementException("revision_conflict", "Placements changed after release selection.", 409);
        var pending = db.DeploymentTargets.Local.Where(x => x.DeploymentId == deployment.Id && x.AppId == app.Id &&
            x.OrganizationId == app.OrganizationId && db.Entry(x).State == EntityState.Added).ToArray();
        if (pending.Length > 0) return pending;
        var existing = await db.DeploymentTargets.Where(x => x.DeploymentId == deployment.Id && x.AppId == app.Id &&
            x.OrganizationId == app.OrganizationId).OrderBy(x => x.PlacementPosition).ThenBy(x => x.TargetOrdinal).ToListAsync(ct);
        if (existing.Count > 0)
        {
            if (existing.Any(x => x.PlacementRevision != revision))
                throw new RegionalPlacementException("revision_conflict", "The release targets belong to an earlier placement revision.", 409);
            return existing;
        }
        var placements = await db.EnvironmentPlacements.Where(x => x.AppId == app.Id && x.OrganizationId == app.OrganizationId && x.Active)
            .OrderBy(x => x.Position).ToListAsync(ct);
        if (placements.Count == 0)
            throw Invalid("No regional placements are configured.");
        await ValidateEnvironmentAsync(app, deployment.Database, services, managedZone, requireWorkloadDeclaration: true, ct);
        var plans = await LockPlansAsync(app.OrganizationId, placements.Select(x => x.PlanId), ct);
        foreach (var placement in placements)
            if (!MatchesMapping(placement, plans[placement.PlanId]))
                throw new RegionalPlacementException("revision_conflict", "A provider mapping changed. Review and save placements again.", 409);

        var targets = await db.EnvironmentTargets.Where(x => x.AppId == app.Id && x.OrganizationId == app.OrganizationId)
            .OrderBy(x => x.Ordinal).ToListAsync(ct);
        var registered = targets.Where(x => x.ServerInstanceId != null).Select(x => x.ServerInstanceId!).ToArray();
        if (await db.ServerInstances.AnyAsync(x => x.AppId == app.Id && x.Status != ServerInstance.RetiredStatus &&
            (x.OrganizationId != app.OrganizationId || !registered.Contains(x.Id)), ct))
            throw new RegionalPlacementException("regional_legacy_cutover_required", "An unmanaged incumbent server requires an explicit regional cutover.", 409);

        var now = clock.GetUtcNow();
        foreach (var plan in plans.Values.Where(x => x.ProvisioningLockedAt is null))
        {
            plan.ProvisioningLockedAt = now;
            plan.Revision++;
            plan.UpdatedAt = now;
        }
        var result = new List<DeploymentTarget>();
        foreach (var placement in placements)
        {
            var slots = targets.Where(x => x.PlacementId == placement.Id).ToArray();
            var wanted = slots.Where(x => x.Desired && x.Status != RegionalTargetStatuses.Retired)
                .Take(placement.DesiredCount).ToList();
            var ordinal = slots.LastOrDefault()?.Ordinal ?? 0;
            while (wanted.Count < placement.DesiredCount)
            {
                var target = new EnvironmentTarget
                {
                    Id = ids.NewId("target"), AppId = app.Id, OrganizationId = app.OrganizationId,
                    PlacementId = placement.Id, Ordinal = ++ordinal, Desired = true, UpdatedAt = now
                };
                db.EnvironmentTargets.Add(target);
                wanted.Add(target);
            }
            foreach (var target in wanted)
                result.Add(new DeploymentTarget
                {
                    DeploymentId = deployment.Id, TargetId = target.Id, AppId = app.Id, OrganizationId = app.OrganizationId,
                    PlacementId = placement.Id, PlacementName = placement.Name, PlacementRevision = revision,
                    PlacementPosition = placement.Position, DesiredCount = placement.DesiredCount, TargetOrdinal = target.Ordinal,
                    PlanId = placement.PlanId, PlanRevision = plans[placement.PlanId].Revision, ProviderAccountId = placement.ProviderAccountId,
                    ProviderType = placement.ProviderType, Region = placement.Region, Sku = placement.Sku, Image = placement.Image,
                    BuildPlatform = placement.BuildPlatform, UpdatedAt = now
                });
        }
        var desiredIds = result.Select(x => x.TargetId).ToHashSet(StringComparer.Ordinal);
        foreach (var target in targets.Where(x => x.Desired && !desiredIds.Contains(x.Id)))
        {
            target.Desired = false;
            target.UpdatedAt = now;
        }
        db.DeploymentTargets.AddRange(result);
        return result;
    }

    public async Task<IReadOnlyList<DeploymentTargetResponse>> ReadReleaseAsync(Deployment deployment, CancellationToken ct) =>
        await (from release in db.DeploymentTargets.AsNoTracking()
               join target in db.EnvironmentTargets.AsNoTracking() on release.TargetId equals target.Id
               where release.DeploymentId == deployment.Id && release.AppId == deployment.AppId && release.OrganizationId == deployment.OrganizationId
               orderby release.PlacementPosition, release.TargetOrdinal
               select new DeploymentTargetResponse(release.TargetId, release.PlacementId, release.PlacementName,
                   release.PlacementRevision, release.TargetOrdinal, release.PlanId, release.PlanRevision,
                   release.ProviderAccountId, release.ProviderType, release.Region, release.Sku, release.Image,
                   release.BuildPlatform, release.Status, release.FailureCode, release.UpdatedAt, target.ServerInstanceId,
                   target.ServingDeploymentId, target.Health)).ToListAsync(ct);

    private async Task ValidateEnvironmentAsync(SelfrunApp app, DatabaseMode database, IReadOnlyList<DeploymentServiceRequest> services,
        string? managedZone, bool requireWorkloadDeclaration, CancellationToken ct)
    {
        if (database != DatabaseMode.None || app.Database != DatabaseMode.None ||
            await db.AppStorageVolumes.AnyAsync(x => x.AppId == app.Id, ct))
            throw Invalid("Regional deployments cannot use colocated databases, SQLite, or writable storage volumes.");
        if (await db.EnvironmentSleepSettings.AnyAsync(x => x.EnvironmentId == app.Id &&
                (x.SleepAfterMinutes != null || x.PowerState != EnvironmentPowerStates.Awake), ct) ||
            await db.EnvironmentPowerOperations.AnyAsync(x => x.EnvironmentId == app.Id &&
                (x.Status == EnvironmentPowerOperationStatuses.Queued || x.Status == EnvironmentPowerOperationStatuses.Running ||
                 x.Status == EnvironmentPowerOperationStatuses.Cancelling), ct))
            throw Invalid("Regional deployments cannot use scheduled sleep or active power operations.");
        if (app.EnvironmentKind != EnvironmentKinds.Persistent || app.SshAccessMode != "none")
            throw Invalid("Regional deployments require a persistent environment without custom provider SSH selection.");
        if (services.Any(x => x.Storage is { Count: > 0 } || !string.IsNullOrWhiteSpace(x.ArtifactId) ||
            (string.IsNullOrWhiteSpace(x.Image) && string.IsNullOrWhiteSpace(x.ImagePublicationId))))
            throw Invalid("Regional services must use registry-backed images and cannot use source artifacts or writable storage.");
        if (requireWorkloadDeclaration && (!services.Any(x => x.Public) || services.Any(x => x.Workload != StatelessHttp)))
            throw Invalid("Declare every regional service as stateless_http and include a public HTTP service. Do not duplicate background workers.");
        if (string.IsNullOrWhiteSpace(managedZone))
            throw Invalid("Configure a validated instance-managed DNS zone before selecting regional placements.");
        var hostnames = await db.Domains.Where(x => x.AppId == app.Id && x.Status != DomainBindingService.StatusDisabled)
            .Select(x => x.Hostname).ToListAsync(ct);
        if (hostnames.Any(x => !IsManagedHostname(x, managedZone)))
            throw Invalid("Regional service hostnames must be non-wildcard hostnames within the instance-managed DNS zone.");
    }

    private async Task<Dictionary<string, ProviderPlan>> LockPlansAsync(string organizationId, IEnumerable<string> planIds, CancellationToken ct)
    {
        var keys = planIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var owners = await db.ProviderPlans.AsNoTracking().Where(x => keys.Contains(x.Id) && x.OrganizationId == organizationId)
            .Select(x => x.ProviderAccountId).ToListAsync(ct);
        if (owners.Count != keys.Length)
            throw new RegionalPlacementException("plan_not_found", "A selected plan was not found in this organization.");
        foreach (var account in owners.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            await ProviderCatalogService.LockAccountAsync(db, organizationId, account, ct);
        var plans = new Dictionary<string, ProviderPlan>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var plan = await catalog.LockedPlanAsync(organizationId, key, ct);
            if (plan.ProviderAccount.OrganizationId != organizationId)
                throw new RegionalPlacementException("plan_not_found", "A selected plan was not found in this organization.");
            ProviderCatalogService.EnsureEnabled(plan);
            if (plan.BuildPlatform is not ("linux/amd64" or "linux/arm64"))
                throw Invalid("Regional placements support only linux/amd64 and linux/arm64.");
            plans.Add(key, plan);
        }
        return plans;
    }

    private static bool MatchesMapping(EnvironmentPlacement x, ProviderPlan p) =>
        x.PlanId == p.Id && x.ProviderAccountId == p.ProviderAccountId && x.ProviderType == p.ProviderAccount.ProviderType.ToString() &&
        x.Region == p.Region && x.Sku == p.Sku && x.Image == p.Image && x.BuildPlatform == p.BuildPlatform;

    private static EnvironmentPlacementResponse ToResponse(EnvironmentPlacement x) =>
        new(x.Id, x.Name, x.PlanId, x.PlanRevision, x.DesiredCount, x.ProviderAccountId, x.ProviderType, x.Region, x.Sku, x.Image, x.BuildPlatform);

    private static bool IsManagedHostname(string name, string zone) =>
        Uri.CheckHostName(name) == UriHostNameType.Dns && !name.Contains('*') &&
        (name.Equals(zone, StringComparison.OrdinalIgnoreCase) || name.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase));

    private static string NormalizeName(string? name)
    {
        name = name?.Trim();
        return name is not null && PlacementName().IsMatch(name) ? name :
            throw Invalid("Use placement names of 1–63 ASCII letters, digits, or internal hyphens.");
    }

    private static RegionalPlacementException Invalid(string message) => new("invalid_regional_placement", message);

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z")]
    private static partial Regex PlacementName();
}
