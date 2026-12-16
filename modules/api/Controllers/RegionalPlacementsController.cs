using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Api.Auth;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using static Selfrun.Api.Controllers.EndpointResults;

namespace Selfrun.Api.Controllers;

[ApiController]
[Authorize]
public sealed class RegionalPlacementsController(SelfrunDbContext db, ControlPlaneAuthorization authorization,
    RegionalPlacementService placements, DeploymentPreparationService preparations, IOptions<ManagedDomainOptions> domains) : ControllerBase
{
    [HttpGet("api/environments/{appId}/placements")]
    public async Task<IResult> Get(string appId, CancellationToken ct)
    {
        if (!await authorization.CanAccessAppAsync(RequirePrincipal(HttpContext).ToActorIdentity(), appId, OrganizationAction.ReadApps, ct))
            return EndpointResults.Forbidden();
        var organizationId = await db.Apps.Where(x => x.Id == appId).Select(x => x.OrganizationId).SingleOrDefaultAsync(ct);
        return organizationId is null ? EndpointResults.NotFound("environment_not_found", "Environment was not found.")
            : Results.Ok(await placements.ReadAsync(appId, organizationId, ct));
    }

    [HttpPut("api/environments/{appId}/placements")]
    public async Task<IResult> Set(string appId, SetEnvironmentPlacementsRequest request, CancellationToken ct)
    {
        var actor = RequirePrincipal(HttpContext).ToActorIdentity();
        if (!await authorization.CanAccessAppAsync(actor, appId, OrganizationAction.WriteApps, ct))
            return EndpointResults.Forbidden();
        try
        {
            return await preparations.LockedAsync<IResult>(appId, async () =>
            {
                var app = await db.Apps.SingleAsync(x => x.Id == appId, ct);
                // Only instance operators may opt an environment into the managed Cloudflare zone.
                if (!await authorization.CanAccessOrganizationAsync(actor, app.OrganizationId, OrganizationAction.ManageProviders, ct) ||
                    !await db.BootstrapRecords.AnyAsync(x => x.State == "ready" && x.OrganizationId == app.OrganizationId, ct))
                    return EndpointResults.Forbidden();
                var zone = await db.ManagedDnsCredentials.Where(x => x.Id == ManagedDnsCredential.SingletonId &&
                        x.Provider == ManagedDnsCredential.CloudflareProvider && x.ValidationStatus == ManagedDnsValidationStatuses.Valid)
                    .Select(x => x.ZoneName).SingleOrDefaultAsync(ct);
                var suffix = domains.Value.Suffix;
                if (!domains.Value.ManageDnsRecords || string.IsNullOrWhiteSpace(suffix) || zone is not null &&
                    !suffix.Equals(zone, StringComparison.OrdinalIgnoreCase) && !suffix.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase))
                    zone = null;
                return Results.Ok(await placements.ReplaceAsync(app, request, zone, ct));
            }, ct);
        }
        catch (RegionalPlacementException ex) { return EndpointResults.Problem(ex.Code, ex.Message, ex.StatusCode); }
        catch (ProviderCatalogException ex) { return EndpointResults.Problem(ex.Code, ex.Message, 400); }
        catch (DbUpdateConcurrencyException) { return EndpointResults.Conflict("revision_conflict", "Placements changed. Reload before saving."); }
    }

    [HttpGet("api/deployments/{deploymentNumber}/targets")]
    public async Task<IResult> GetTargets(string deploymentNumber, [FromQuery] string? organizationId, CancellationToken ct)
    {
        var lookup = await DeploymentNumberResolver.ResolveAsync(HttpContext, authorization, db.Deployments.AsNoTracking(),
            organizationId, deploymentNumber, OrganizationAction.ReadDeployments, ct, hideUnauthorized: true);
        if (lookup.Error is not null)
            return lookup.Error;
        return Results.Ok(await placements.ReadReleaseAsync(lookup.Deployment!, ct));
    }
}
