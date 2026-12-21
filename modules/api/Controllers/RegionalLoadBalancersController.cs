using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Selfrun.Api.Auth;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers.LoadBalancing;
using Selfrun.Common.Services;
using static Selfrun.Api.Controllers.EndpointResults;

namespace Selfrun.Api.Controllers;

[ApiController]
[Authorize]
public sealed class RegionalLoadBalancersController(SelfrunDbContext db, ControlPlaneAuthorization authorization,
    DeploymentPreparationService preparations, ManagedDomainDnsOwnershipService ownership,
    ILoadBalancingProvider provider, AuditEventService audit, TimeProvider timeProvider) : ControllerBase
{
    [HttpGet("api/environments/{appId}/load-balancers")]
    public async Task<IResult> Get(string appId, CancellationToken ct)
    {
        if (!await authorization.CanAccessAppAsync(RequirePrincipal(HttpContext).ToActorIdentity(), appId, OrganizationAction.ReadApps, ct))
            return EndpointResults.Forbidden();
        return Results.Ok(await db.RegionalHostnameRoutes.Where(x => x.AppId == appId)
            .OrderBy(x => x.Hostname).Select(x => x.Hostname).ToArrayAsync(ct));
    }

    [HttpDelete("api/environments/{appId}/load-balancers")]
    public async Task<IResult> Delete(string appId, CancellationToken ct)
    {
        var actor = RequirePrincipal(HttpContext).ToActorIdentity();
        if (!await authorization.CanAccessAppAsync(actor, appId, OrganizationAction.WriteApps, ct))
            return EndpointResults.Forbidden();
        try
        {
            await using var routing = await RetainedAddressAdmissionLock.TryAcquireAsync(db, $"regional-routing:{appId}", ct);
            if (routing is null)
                return EndpointResults.Conflict("regional_routing_busy", "Wait for regional routing work to finish.");
            return await preparations.LockedAsync<IResult>(appId, async () =>
            {
                var app = await db.Apps.AsNoTracking().SingleAsync(x => x.Id == appId, ct);
                if (app.DeletionStatus == "queued" || await preparations.HasActiveAsync(appId, null, ct))
                    return EndpointResults.Conflict("regional_routing_busy", "Wait for environment deployment or deletion work to finish.");

                var routes = await db.RegionalHostnameRoutes.Where(x => x.AppId == appId).OrderBy(x => x.Hostname).ToListAsync(ct);
                if (routes.Count == 0)
                    return Results.NoContent();
                var bindings = new List<Domain>();
                var cleanup = new List<Func<CancellationToken, Task>>();
                foreach (var route in routes)
                {
                    if (route.OrganizationId != app.OrganizationId ||
                        await ownership.FindCurrentOwnedBindingAsync(route.BindingId, appId, app.OrganizationId, route.Hostname, ct) is null)
                        return EndpointResults.Conflict("regional_route_conflict", "Regional hostname ownership could not be verified.");
                    bindings.Add(await db.Domains.SingleAsync(x => x.Id == route.BindingId && x.AppId == appId, ct));
                    cleanup.Add(await StagedRegionalRouteCleanup.PrepareAsync(provider, route, ct, allowPublishedRetirement: true));
                }
                foreach (var retire in cleanup)
                    await retire(ct);

                foreach (var binding in bindings)
                {
                    binding.Status = DomainBindingService.StatusDisabled;
                    binding.DnsStatus = DomainBindingService.DnsPending;
                    binding.ApplyStatus = DomainBindingService.ApplyPending;
                    binding.SslStatus = DomainBindingService.SslPending;
                    binding.TargetIp = null;
                    binding.LastCheckedAt = null;
                    binding.UpdatedAt = timeProvider.GetUtcNow();
                }
                db.RegionalHostnameRoutes.RemoveRange(routes);
                await audit.AppendAsync(app.OrganizationId, appId, AuditEventService.ActorFor(actor),
                    "regional_load_balancers.deleted", string.Join(", ", routes.Select(x => x.Hostname)), ct);
                return Results.NoContent();
            }, ct);
        }
        catch (LoadBalancingException ex) when (ex.Error == LoadBalancingError.Conflict)
        {
            return EndpointResults.Conflict("regional_route_conflict", "Regional route ownership or configuration differs from saved state.");
        }
        catch (LoadBalancingException)
        {
            return EndpointResults.Problem("regional_cleanup_failed", "Cloudflare cleanup could not be confirmed. Retry removal.", 503);
        }
    }
}
