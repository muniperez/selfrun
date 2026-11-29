using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Selfrun.Api.Auth;
using Selfrun.Api.Services;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Services;
using static Selfrun.Api.Controllers.EndpointResults;

namespace Selfrun.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/custom-domains")]
public sealed class CustomDomainsController(
    SelfrunDbContext db, ControlPlaneAuthorization authorization, CustomDomainRegistrationService registrations) : ControllerBase
{
    [HttpGet]
    public async Task<IResult> List([FromQuery] string appId, CancellationToken ct, [FromQuery] string? applicationId = null, [FromQuery] string? environmentId = null)
    {
        var ownershipError = await VerifyTargetOwnershipAsync(db, appId, applicationId, environmentId, ct);
        if (ownershipError is not null) { return ownershipError; }
        var targetAppId = !string.IsNullOrWhiteSpace(environmentId) ? environmentId : appId;
        if (!await authorization.CanAccessAppAsync(RequirePrincipal(HttpContext).ToActorIdentity(), targetAppId, OrganizationAction.ReadApps, ct))
        {
            return EndpointResults.Forbidden();
        }
        var rows = await db.CustomDomainRegistrations.AsNoTracking().Where(x => x.AppId == targetAppId).OrderBy(x => x.Hostname).ToListAsync(ct);
        return Results.Ok(rows.Select(CustomDomainRegistrationService.ToResponse));
    }

    [HttpPost]
    public async Task<IResult> Register([FromQuery] string appId, [FromBody] RegisterCustomDomainRequest request, CancellationToken ct, [FromQuery] string? applicationId = null, [FromQuery] string? environmentId = null)
    {
        var ownershipError = await VerifyTargetOwnershipAsync(db, appId, applicationId, environmentId, ct);
        if (ownershipError is not null) { return ownershipError; }
        var targetAppId = !string.IsNullOrWhiteSpace(environmentId) ? environmentId : appId;
        if (!await authorization.CanAccessAppAsync(RequirePrincipal(HttpContext).ToActorIdentity(), targetAppId, OrganizationAction.WriteApps, ct))
        {
            return EndpointResults.Forbidden();
        }
        try
        {
            var row = await registrations.RegisterAsync((await db.Apps.SingleAsync(x => x.Id == targetAppId, ct)).OrganizationId, targetAppId, request.Hostname, ct, AuditEventService.ActorFor(RequirePrincipal(HttpContext).ToActorIdentity()));
            return Results.Ok(CustomDomainRegistrationService.ToResponse(row));
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new ErrorResponse(new ErrorBody("validation_failed", ex.Message, [])));
        }
        catch (DomainBindingConflictException ex)
        {
            return EndpointResults.Conflict(ex.Code, ex.Message);
        }
        catch (DbUpdateException)
        {
            return EndpointResults.Conflict("domain_hostname_taken", "Domain is already registered.");
        }
    }

    [HttpPost("{id}/verify")]
    public async Task<IResult> Verify([FromQuery] string appId, string id,
        [FromServices] EnvironmentSleepPolicyService sleepPolicy,
        CancellationToken ct, [FromQuery] string? applicationId = null, [FromQuery] string? environmentId = null)
    {
        var ownershipError = await VerifyTargetOwnershipAsync(db, appId, applicationId, environmentId, ct);
        if (ownershipError is not null) { return ownershipError; }
        var targetAppId = !string.IsNullOrWhiteSpace(environmentId) ? environmentId : appId;
        if (!await authorization.CanAccessAppAsync(RequirePrincipal(HttpContext).ToActorIdentity(), targetAppId, OrganizationAction.WriteApps, ct))
        {
            return EndpointResults.Forbidden();
        }
        var row = await db.CustomDomainRegistrations.SingleOrDefaultAsync(x => x.Id == id && x.AppId == targetAppId, ct);
        if (row is null)
        {
            return EndpointResults.NotFound("domain_not_found", "Domain was not found.");
        }
        try
        {
            await sleepPolicy.EnsureAwakeAsync(targetAppId, ct);
        }
        catch (EnvironmentSleepException ex)
        {
            return EndpointResults.Problem(ex.Code, ex.Message, ex.StatusCode);
        }
        await registrations.VerifyAsync(row, ct, AuditEventService.ActorFor(RequirePrincipal(HttpContext).ToActorIdentity()));
        return Results.Ok(CustomDomainRegistrationService.ToResponse(row));
    }
    [HttpDelete("{id}")]
    public async Task<IResult> Remove([FromQuery] string appId, string id, CancellationToken ct, [FromQuery] string? applicationId = null, [FromQuery] string? environmentId = null)
    {
        var ownershipError = await VerifyTargetOwnershipAsync(db, appId, applicationId, environmentId, ct);
        if (ownershipError is not null) { return ownershipError; }
        var targetAppId = !string.IsNullOrWhiteSpace(environmentId) ? environmentId : appId;
        var actor = RequirePrincipal(HttpContext).ToActorIdentity();
        if (!await authorization.CanAccessAppAsync(actor, targetAppId, OrganizationAction.WriteApps, ct))
        {
            return EndpointResults.Forbidden();
        }
        try
        {
            return await registrations.RemoveAsync(targetAppId, id, AuditEventService.ActorFor(actor), ct)
                ? Results.NoContent()
                : EndpointResults.NotFound("domain_not_found", "Domain was not found.");
        }
        catch (DomainBindingConflictException ex)
        {
            return EndpointResults.Conflict(ex.Code, ex.Message);
        }
    }

}
