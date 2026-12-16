using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Selfrun.Api.Auth;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Services;
using Selfrun.Api.Services;
using static Selfrun.Api.Controllers.EndpointResults;

namespace Selfrun.Api.Controllers;

[ApiController, Authorize, Route("api/assets")]
public sealed class AssetsController : ControllerBase
{
    [HttpPost]
    public async Task<IResult> Publish(PublishAssetRequest request, [FromServices] SelfrunDbContext db,
        [FromServices] ControlPlaneAuthorization authorization, [FromServices] AssetReleaseService releases,
        [FromServices] DeploymentPreparationService preparations, [FromServices] EnvironmentSleepPolicyService sleepPolicy,
        CancellationToken ct)
    {
        var ownershipError = await VerifyTargetOwnershipAsync(db, request.AppId, request.ApplicationId, request.EnvironmentId, ct);
        if (ownershipError is not null) { return ownershipError; }
        var targetAppId = !string.IsNullOrWhiteSpace(request.EnvironmentId) ? request.EnvironmentId! : request.AppId;
        var app = await db.Apps.SingleOrDefaultAsync(x => x.Id == targetAppId, ct);
        if (app is null) { return EndpointResults.NotFound("app_not_found", "App was not found."); }
        if (!await authorization.CanAccessAppAsync(RequirePrincipal(HttpContext).ToActorIdentity(), app.Id, OrganizationAction.CreateDeployments, ct))
        { return EndpointResults.Forbidden(); }
        try
        {
            return await preparations.LockedAsync(app.Id, async () =>
            {
                await db.Entry(app).ReloadAsync(ct);
                if (app.DeletionStatus is not null) return EndpointResults.Conflict("app_deleting", "The app is being deleted.");
                if (await RegionalPlacementService.IsConfiguredAsync(db, app.Id, ct))
                    return EndpointResults.Conflict(RegionalPlacementService.DeploymentUnavailable, RegionalPlacementService.DeploymentUnavailableMessage);
                if (await preparations.HasActiveAsync(app.Id, null, ct))
                    return EndpointResults.Conflict("deployment_active", "This app already has an active deployment or local build.");
                var (release, deployment) = await releases.PublishAsync(app, request, ct);
                await sleepPolicy.EnsureWakeForDeploymentAsync(app, RequirePrincipal(HttpContext).ToActorIdentity(), deployment.Id, ct);
                return Results.Created($"/api/assets/{release.Id}", AssetReleaseService.Response(release, deployment));
            }, ct);
        }
        catch (ProviderCatalogException ex) { return EndpointResults.Problem(ex.Code, ex.Message, StatusCodes.Status400BadRequest); }
        catch (SecretStoreUnavailableException) { return EndpointResults.Problem("secret_store_unavailable", "Provider credentials are temporarily unavailable.", StatusCodes.Status503ServiceUnavailable); }
        catch (DeploymentNumberExhaustedException) { return EndpointResults.DeploymentNumberExhausted(); }
        catch (ArgumentException ex) { return Results.BadRequest(new { code = "invalid_asset_release", message = ex.Message }); }
    }

    [HttpGet("{releaseId}")]
    public async Task<IResult> Get(string releaseId, [FromServices] SelfrunDbContext db,
        [FromServices] ControlPlaneAuthorization authorization, CancellationToken ct)
    {
        var release = await db.AssetReleases.SingleOrDefaultAsync(x => x.Id == releaseId, ct);
        if (release is null) { return EndpointResults.NotFound("asset_not_found", "Asset release was not found."); }
        if (!await authorization.CanAccessAppAsync(RequirePrincipal(HttpContext).ToActorIdentity(), release.AppId, OrganizationAction.ReadDeployments, ct))
        { return EndpointResults.Forbidden(); }
        var deployment = await db.Deployments.SingleOrDefaultAsync(x => x.AssetReleaseId == release.Id, ct);
        return Results.Ok(AssetReleaseService.Response(release, deployment));
    }
}
