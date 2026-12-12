using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Selfrun.Api.Auth;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using static Selfrun.Api.Controllers.EndpointResults;

namespace Selfrun.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/search")]
public sealed class SearchController : ControllerBase
{
    [HttpGet]
    public async Task<IResult> Search(
        [FromQuery] string organizationId,
        [FromQuery] string q,
        [FromServices] SelfrunDbContext db,
        [FromServices] ControlPlaneAuthorization authorization,
        CancellationToken cancellationToken,
        [FromQuery] int limit = 20)
    {
        var principal = RequirePrincipal(HttpContext);
        if (!await authorization.CanAccessOrganizationAsync(principal.ToActorIdentity(),
                organizationId, OrganizationAction.ReadApps, cancellationToken))
        {
            return EndpointResults.Forbidden();
        }

        var query = q?.Trim() ?? "";
        if (query.Length is < 1 or > 100 || limit is < 1 or > 50)
        {
            return EndpointResults.Problem("search_query_invalid",
                "Search requires 1 to 100 characters and a limit between 1 and 50.",
                StatusCodes.Status400BadRequest);
        }

        var term = query.ToLowerInvariant();
        var applications = db.Applications.AsNoTracking().Where(x => x.OrganizationId == organizationId);
        var environments = from environment in db.Apps.AsNoTracking()
                           join application in applications on environment.ApplicationId equals application.Id
                           where environment.OrganizationId == organizationId &&
                                 environment.EnvironmentKind != EnvironmentKinds.Internal
                           select new
                           {
                               environment.Id,
                               Name = environment.EnvironmentName ?? environment.Name,
                               ApplicationId = application.Id,
                               ApplicationName = application.Name
                           };

        var apps = await applications.Where(x => x.Name.ToLower().Contains(term))
            .Select(x => new { x.Id, x.Name, Rank = x.Name.ToLower() == term ? 0 : x.Name.ToLower().StartsWith(term) ? 1 : 2 })
            .OrderBy(x => x.Rank).ThenBy(x => x.Name).ThenBy(x => x.Id)
            .Take(limit).ToListAsync(cancellationToken);
        var envs = await environments.Where(x => x.Name.ToLower().Contains(term))
            .Select(x => new { x.Id, x.Name, x.ApplicationId, x.ApplicationName,
                Rank = x.Name.ToLower() == term ? 0 : x.Name.ToLower().StartsWith(term) ? 1 : 2 })
            .OrderBy(x => x.Rank).ThenBy(x => x.Name).ThenBy(x => x.ApplicationId).ThenBy(x => x.Id)
            .Take(limit).ToListAsync(cancellationToken);

        // Inventory retains each service name seen in a successful, non-asset deployment.
        // Only identity/context is needed: never materialize service configuration or history.
        var serviceNames = (from service in db.DeploymentServices.AsNoTracking()
                            join deployment in db.Deployments.AsNoTracking() on service.DeploymentId equals deployment.Id
                            join environment in environments on deployment.AppId equals environment.Id
                            where deployment.OrganizationId == organizationId &&
                                  deployment.Status == DeploymentStatus.Succeeded &&
                                  deployment.AssetReleaseId == null && service.Name.ToLower().Contains(term)
                            select new
                            {
                                service.Name,
                                EnvironmentId = environment.Id,
                                EnvironmentName = environment.Name,
                                environment.ApplicationId,
                                environment.ApplicationName
                            }).Distinct();
        var services = await serviceNames.Select(x => new
            {
                x.Name, x.EnvironmentId, x.EnvironmentName, x.ApplicationId, x.ApplicationName,
                Rank = x.Name.ToLower() == term ? 0 : x.Name.ToLower().StartsWith(term) ? 1 : 2
            })
            .OrderBy(x => x.Rank).ThenBy(x => x.Name).ThenBy(x => x.ApplicationId).ThenBy(x => x.EnvironmentId)
            .Take(limit).ToListAsync(cancellationToken);

        var candidates = apps.Select(x => (x.Rank, Result: new ResourceSearchResult(
                "app", x.Id, x.Name, x.Id, x.Name, null, null, null)))
            .Concat(envs.Select(x => (x.Rank, Result: new ResourceSearchResult(
                "environment", x.Id, x.Name, x.ApplicationId, x.ApplicationName, x.Id, x.Name, null))))
            .Concat(services.Select(x => (x.Rank, Result: new ResourceSearchResult(
                "service", x.EnvironmentId + "/" + x.Name, x.Name, x.ApplicationId, x.ApplicationName,
                x.EnvironmentId, x.EnvironmentName, x.Name))));
        return Results.Ok(candidates.OrderBy(x => x.Rank)
            .ThenBy(x => x.Result.Name, StringComparer.Ordinal)
            .ThenBy(x => x.Result.Type, StringComparer.Ordinal)
            .ThenBy(x => x.Result.ApplicationId, StringComparer.Ordinal)
            .ThenBy(x => x.Result.Id, StringComparer.Ordinal)
            .Take(limit).Select(x => x.Result).ToArray());
    }
}

public sealed record ResourceSearchResult(
    string Type, string Id, string Name, string ApplicationId, string ApplicationName,
    string? EnvironmentId, string? EnvironmentName, string? ServiceName);
