using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Selfrun.Api.Auth;
using Selfrun.Api.Services;
using Selfrun.Common.Data;
using Selfrun.Common.Services;
using static Selfrun.Api.Controllers.EndpointResults;

namespace Selfrun.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/apps/{applicationId}/environment-power-summary")]
public sealed class EnvironmentPowerSummaryController : ControllerBase
{
    [HttpGet]
    public async Task<IResult> Get(
        [FromRoute] string applicationId,
        [FromServices] SelfrunDbContext db,
        [FromServices] ControlPlaneAuthorization authorization,
        CancellationToken cancellationToken)
    {
        var principal = RequirePrincipal(HttpContext);
        var organizationId = await db.Applications.AsNoTracking()
            .Where(x => x.Id == applicationId)
            .Select(x => x.OrganizationId)
            .SingleOrDefaultAsync(cancellationToken);
        if (organizationId is null)
            return EndpointResults.NotFound("app_not_found", "Application was not found.");

        // For ReadApps, both application and environment access reduce to the same organization check.
        // The reader constrains environments to the authorized organization as well as the application.
        if (!await authorization.CanAccessOrganizationAsync(
                principal.ToActorIdentity(), organizationId, OrganizationAction.ReadApps, cancellationToken))
            return EndpointResults.Forbidden();

        var summary = await new EnvironmentPowerSummaryReader(db)
            .ReadAsync(applicationId, organizationId, cancellationToken);
        return Results.Ok(summary);
    }
}
