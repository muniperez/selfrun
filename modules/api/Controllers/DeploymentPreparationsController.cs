using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Selfrun.Api.Auth;
using Selfrun.Api.Services;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using Selfrun.Common.Validation;
using static Selfrun.Api.Controllers.EndpointResults;

namespace Selfrun.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/deployments/preparations")]
public sealed class DeploymentPreparationsController : ControllerBase
{
    [HttpPost]
    public async Task<IResult> Start([FromBody] StartDeploymentPreparationRequest request,
        [FromServices] SelfrunDbContext db, [FromServices] ControlPlaneAuthorization authorization,
        [FromServices] DeploymentPreparationService preparations, [FromServices] ProviderCatalogService catalog,
        [FromServices] EnvironmentSleepPolicyService sleepPolicy, CancellationToken ct)
    {
        var ownershipError = await VerifyTargetOwnershipAsync(db, request.AppId, request.ApplicationId, request.EnvironmentId, ct);
        if (ownershipError is not null)
        { return ownershipError; }
        var targetAppId = !string.IsNullOrWhiteSpace(request.EnvironmentId) ? request.EnvironmentId! : request.AppId;
        if (!await authorization.CanAccessAppAsync(RequirePrincipal(HttpContext).ToActorIdentity(), targetAppId, OrganizationAction.CreateDeployments, ct))
        { return EndpointResults.Forbidden(); }
        var validation = ControlPlaneValidation.ValidateDeploymentPreparation(request);
        if (!validation.IsValid) { return EndpointResults.ValidationProblem("Local build preparation is invalid.", validation); }
        var key = Guid.Parse(request.IdempotencyKey);
        try
        {
            var result = await preparations.LockedAsync<IResult>(targetAppId, async () =>
            {
                var app = await db.Apps.SingleAsync(x => x.Id == targetAppId, ct);
                if (app.DeletionStatus is not null || await db.Applications.AnyAsync(x => x.Id == app.ApplicationId && x.DeletionStatus != null, ct)) { return EndpointResults.Conflict("app_deleting", "The app is being deleted."); }
                if (await RegionalPlacementService.IsConfiguredAsync(db, app.Id, ct))
                    return EndpointResults.Conflict(RegionalPlacementService.DeploymentUnavailable, RegionalPlacementService.DeploymentUnavailableMessage);
                var id = "dep_" + key.ToString("N");
                var existing = await db.Deployments.SingleOrDefaultAsync(x => x.Id == id, ct);
                Deployment deployment;
                bool replayed;
                if (existing is not null)
                {
                    if (existing.AppId != app.Id || !preparations.Matches(existing, request.ServiceNames))
                    { return EndpointResults.Conflict("preparation_conflict", "Preparation key is already bound to another request."); }
                    if (request.Plan is not null && existing.PlanId != (await catalog.ResolveAsync(app.OrganizationId, request.Plan, ct, requireEnabled: false)).Id)
                    { return EndpointResults.Conflict("preparation_conflict", "Preparation key is already bound to another plan."); }
                    if (existing.Status != DeploymentStatus.WaitingForBuild || preparations.IsExpired(existing))
                    { return EndpointResults.Conflict("preparation_closed", "Preparation has ended; use a new key."); }
                    deployment = existing;
                    replayed = true;
                }
                else
                {
                    if (await preparations.HasActiveAsync(app.Id, null, ct))
                    { return EndpointResults.Conflict("deployment_active", "This app already has an active deployment or local build."); }
                    if (request.Plan is not null) await catalog.BindAsync(app, request.Plan, ct);
                    deployment = preparations.Start(app, id, request.ServiceNames);
                    await catalog.ReserveAsync(app, deployment, ct);
                    db.Deployments.Add(deployment);
                    replayed = false;
                }
                await DeploymentMutation.RecordEnvironmentActivityAsync(db, app.Id, deployment.CreatedAt, ct);
                await sleepPolicy.EnsureWakeForDeploymentAsync(
                    app, RequirePrincipal(HttpContext).ToActorIdentity(), deployment.Id, ct);
                return new PreparationResult(deployment, app.ApplicationId, Replayed: replayed);
            }, ct);
            // Numbers are allocated with the insert; replays return the persisted number and CreatedAt.
            return result is PreparationResult prepared ? prepared.ToResult() : result;
        }
        catch (DeploymentNumberExhaustedException) { return EndpointResults.DeploymentNumberExhausted(); }
        catch (ProviderCatalogException ex)
        { return EndpointResults.Problem(ex.Code, ex.Message, StatusCodes.Status400BadRequest); }
        catch (SecretStoreUnavailableException)
        { return EndpointResults.Problem("secret_store_unavailable", "Provider credentials are temporarily unavailable.", StatusCodes.Status503ServiceUnavailable); }
        catch (EnvironmentSleepException ex)
        { return EndpointResults.Problem(ex.Code, ex.Message, ex.StatusCode); }
    }

    [HttpPost("{id}")]
    public async Task<IResult> Update(string id, [FromBody] UpdateDeploymentPreparationRequest request,
        [FromServices] SelfrunDbContext db, [FromServices] ControlPlaneAuthorization authorization,
        [FromServices] DeploymentPreparationService preparations, CancellationToken ct)
    {
        var ownershipError = await VerifyTargetOwnershipAsync(db, request.AppId, request.ApplicationId, request.EnvironmentId, ct);
        if (ownershipError is not null)
        { return ownershipError; }
        var targetAppId = !string.IsNullOrWhiteSpace(request.EnvironmentId) ? request.EnvironmentId! : request.AppId;
        if (!await authorization.CanAccessAppAsync(RequirePrincipal(HttpContext).ToActorIdentity(), targetAppId, OrganizationAction.CreateDeployments, ct))
        { return EndpointResults.Forbidden(); }
        if (request.Status is not ("heartbeat" or "failed" or "canceled") || request.Stage is not ("build" or "preparation" or "admission"))
        { return EndpointResults.Problem("invalid_preparation_status", "Expected heartbeat, failed or canceled.", 400); }
        return await preparations.LockedAsync(targetAppId, async () =>
        {
            var deployment = db.Database.IsNpgsql()
                ? await db.Deployments.FromSqlInterpolated($"SELECT * FROM deployments WHERE id = {id} AND app_id = {targetAppId} FOR UPDATE").SingleOrDefaultAsync(ct)
                : await db.Deployments.SingleOrDefaultAsync(x => x.Id == id && x.AppId == targetAppId, ct);
            if (deployment is null) { return EndpointResults.NotFound("deployment_not_found", "Deployment was not found."); }
            if (deployment.Status != DeploymentStatus.WaitingForBuild)
            { return EndpointResults.Conflict("preparation_closed", "Preparation is no longer waiting for a local build."); }
            if (preparations.IsExpired(deployment))
            {
                preparations.Finish(deployment, "expired");
                await DeploymentMutation.RecordEnvironmentActivityAsync(db, deployment.AppId, deployment.CompletedAt ?? DateTimeOffset.UtcNow, ct);
                return EndpointResults.Conflict("preparation_expired", "The local build heartbeat expired; run deploy again.");
            }
            if (request.Status == "heartbeat") { preparations.Heartbeat(deployment); }
            else
            {
                preparations.Finish(deployment, request.Status, request.Stage);
                if (DeploymentMutation.IsTerminal(deployment.Status))
                {
                    await DeploymentMutation.RecordEnvironmentActivityAsync(db, deployment.AppId, deployment.CompletedAt ?? DateTimeOffset.UtcNow, ct);
                }
            }
            return Results.NoContent();
        }, ct);
    }

    private sealed record PreparationResult(Deployment Deployment, string? ApplicationId, bool Replayed) : IResult
    {
        public IResult ToResult()
        {
            var location = DeploymentLinks.ApiPath(Deployment.OrganizationId, Deployment.Number);
            var response = new DeploymentCreateResponse(Deployment.Id, Deployment.Number, Deployment.AppId,
                ControlPlaneValidation.ToWireValue(Deployment.Status), location, null, Deployment.CreatedAt,
                ApplicationId: ApplicationId, EnvironmentId: Deployment.AppId);
            return Replayed ? Results.Ok(response) : Results.Created(location, response);
        }

        public Task ExecuteAsync(HttpContext httpContext) => throw new InvalidOperationException("Preparation must be mapped to its response.");
    }
}
