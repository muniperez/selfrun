using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Auth;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using Selfrun.Common.Validation;

namespace Selfrun.Api.Services;

public sealed class RegionalDeploymentAdmissionOptions
{
    public const string SectionName = "RegionalDeploymentAdmission";
    public bool Enabled { get; set; }
}

public sealed partial class RegionalDeploymentAdmission(
    SelfrunDbContext db,
    IOptions<RegionalDeploymentAdmissionOptions> options,
    IOptions<ManagedDomainOptions> domains,
    ControlPlaneAuthorization authorization,
    RegionalPlacementService placements,
    DeploymentLifecycleService lifecycle,
    AppServiceSecretService secrets,
    DomainBindingService domainBindings,
    DeploymentOrchestrator orchestrator)
{
    // Call under the environment admission lock. The caller commits the release and its targets together.
    public async Task<Deployment> EnqueueAsync(SelfrunApp app, ActorIdentity actor, CreateDeploymentRequest request, CancellationToken ct)
    {
        if (!options.Value.Enabled)
            throw new RegionalPlacementException(RegionalPlacementService.DeploymentUnavailable, RegionalPlacementService.DeploymentUnavailableMessage, 409);
        if (!await CanOperateAsync(db, authorization, actor, app.OrganizationId, ct))
            throw new RegionalPlacementException("forbidden", "Only the installation operator can admit regional deployments.", 403);
        if (request.PlacementRevision is not > 0)
            throw new RegionalPlacementException("revision_conflict", "Select the current placement revision before deploying.", 409);
        if (await db.EnvironmentPlacementConfigurations.AnyAsync(x => x.AppId == app.Id && x.OrganizationId != app.OrganizationId, ct) ||
            await db.EnvironmentPlacements.AnyAsync(x => x.AppId == app.Id && x.Active && x.OrganizationId != app.OrganizationId, ct))
            throw new RegionalPlacementException("region_scope_mismatch", "The saved placement does not belong to this organization.", 409);
        if (request.PreparationId is not null || request.Plan is not null || request.PostgresPassword is not null ||
            request.Services.Any(x => x.ImagePublicationId is not null || x.ArtifactId is not null || x.AssetMounts is { Count: > 0 }))
            throw new RegionalPlacementException("regional_workload_unsupported",
                "Regional admission supports only direct stateless image releases without build preparation, publications, a single-host plan override, or asset mounts.");
        if (request.Services.Any(x => x.Image is null || !PinnedImage().IsMatch(x.Image)))
            throw new RegionalPlacementException("regional_image_not_pinned", "Use registry image references pinned to immutable SHA-256 digests.");

        await RequireReleasableAsync(app, request.Services, null, ct);

        var zone = await ReadManagedZoneAsync(db, domains.Value, ct);
        if (zone is null)
            throw new RegionalPlacementException("invalid_regional_placement", "Configure a validated instance-managed DNS zone before deploying regionally.");
        await secrets.ValidateReferencesAsync(app.Id, request.Services.Select(x => new DeploymentSecretServiceRequest(x.Name, x.SecretEnv)).ToArray(), ct);

        var deployment = lifecycle.CreateQueued(app, request);
        await placements.MaterializeReleaseAsync(app, deployment, request.PlacementRevision.Value, request.Services, zone, ct);
        // This only persists default names; the worker owns regional traffic.
        var bindings = await domainBindings.EnsureDefaultBindingsAsync(app.Organization, app, request.Services, ct, reactivateDisabled: true);
        await DeploymentMutation.RecordEnvironmentActivityAsync(db, app.Id, deployment.CreatedAt, ct);
        await orchestrator.EnqueueAsync(app.Organization, app, deployment, null, request.Services, bindings, ct);
        db.Deployments.Add(deployment);
        return deployment;
    }

    // Retries an existing regional release in place. The worker resumes interrupted targets first
    // and updates the remaining targets one at a time.
    public async Task<IReadOnlyList<Domain>> RedispatchAsync(Deployment deployment, ActorIdentity actor, CancellationToken ct)
    {
        var app = deployment.App;
        if (!options.Value.Enabled)
            throw new RegionalPlacementException(RegionalPlacementService.DeploymentUnavailable, RegionalPlacementService.DeploymentUnavailableMessage, 409);
        if (!await CanOperateAsync(db, authorization, actor, app.OrganizationId, ct))
            throw new RegionalPlacementException("forbidden", "Only the installation operator can admit regional deployments.", 403);
        var release = await db.DeploymentTargets.Where(x => x.DeploymentId == deployment.Id && x.AppId == app.Id &&
            x.OrganizationId == app.OrganizationId).ToListAsync(ct);
        if (release.Count == 0)
            throw new RegionalPlacementException("regional_legacy_cutover_required",
                "This release was not a regional release. Start a new regional deployment instead.", 409);
        var revision = await db.EnvironmentPlacementConfigurations.Where(x => x.AppId == app.Id && x.OrganizationId == app.OrganizationId)
            .Select(x => x.Revision).SingleOrDefaultAsync(ct);
        var desired = await db.EnvironmentTargets.Where(x => x.AppId == app.Id && x.OrganizationId == app.OrganizationId && x.Desired)
            .Select(x => x.Id).ToListAsync(ct);
        if (release.Any(x => x.PlacementRevision != revision) ||
            !desired.ToHashSet(StringComparer.Ordinal).SetEquals(release.Select(x => x.TargetId)))
            throw new RegionalPlacementException("revision_conflict",
                "Placements changed after this release. Start a new deployment for the current placements.", 409);
        var services = deployment.Services.Select(DeploymentServiceSetService.ToRequest).ToArray();
        await RequireReleasableAsync(app, services, deployment.Id, ct);
        if (await ReadManagedZoneAsync(db, domains.Value, ct) is null)
            throw new RegionalPlacementException("invalid_regional_placement", "Configure a validated instance-managed DNS zone before deploying regionally.");
        return await domainBindings.EnsureDefaultBindingsAsync(app.Organization, app, services, ct, reactivateDisabled: true);
    }

    private async Task RequireReleasableAsync(SelfrunApp app, IReadOnlyList<DeploymentServiceRequest> services,
        string? retriedDeploymentId, CancellationToken ct)
    {
        if (await db.Deployments.AnyAsync(x => x.AppId == app.Id && !db.DeploymentTargets.Any(t => t.DeploymentId == x.Id), ct))
            throw new RegionalPlacementException("regional_legacy_cutover_required",
                "This environment has single-server releases. Move it to regions by creating a new environment.", 409);
        if (await db.Deployments.AnyAsync(x => x.AppId == app.Id && x.Id != retriedDeploymentId &&
                x.Status != DeploymentStatus.Succeeded && x.Status != DeploymentStatus.Failed && x.Status != DeploymentStatus.Canceled, ct))
            throw new RegionalPlacementException("deployment_active", "Wait for the active regional deployment to finish or cancel it first.", 409);
        var publicNames = services.Where(x => x.Public).Select(x => x.Name).ToArray();
        if (await db.Domains.AnyAsync(x => x.AppId == app.Id && x.Status != DomainBindingService.StatusDisabled &&
                !publicNames.Contains(x.ServiceName), ct))
            throw new RegionalPlacementException("regional_hostname_change_unsupported",
                "This release removes a load-balanced public service. Remove load balancing before removing public services.", 409);
    }

    internal static async Task<bool> CanOperateAsync(SelfrunDbContext db, ControlPlaneAuthorization authorization,
        ActorIdentity actor, string organizationId, CancellationToken ct) =>
        await authorization.CanAccessOrganizationAsync(actor, organizationId, OrganizationAction.ManageProviders, ct) &&
        await db.BootstrapRecords.AnyAsync(x => x.State == "ready" && x.OrganizationId == organizationId, ct);

    internal static async Task<string?> ReadManagedZoneAsync(SelfrunDbContext db, ManagedDomainOptions domains, CancellationToken ct)
    {
        if (!domains.ManageDnsRecords || string.IsNullOrWhiteSpace(domains.Suffix))
            return null;
        var zone = await db.ManagedDnsCredentials.Where(x => x.Id == ManagedDnsCredential.SingletonId &&
                x.Provider == ManagedDnsCredential.CloudflareProvider && x.ValidationStatus == ManagedDnsValidationStatuses.Valid)
            .Select(x => x.ZoneName).SingleOrDefaultAsync(ct);
        return zone is not null && (domains.Suffix.Equals(zone, StringComparison.OrdinalIgnoreCase) ||
            domains.Suffix.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase)) ? zone : null;
    }

    [GeneratedRegex(@"\A(?:(?:[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*)(?::[0-9]+)?/)?[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)*(?::[A-Za-z0-9_][A-Za-z0-9_.-]{0,127})?@sha256:[0-9a-f]{64}\z",
        RegexOptions.NonBacktracking)]
    private static partial Regex PinnedImage();
}
