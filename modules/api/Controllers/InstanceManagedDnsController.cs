using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Selfrun.Api.Auth;
using Selfrun.Api.Services;
using Selfrun.Common.Contracts;
using Selfrun.Common.Services;

namespace Selfrun.Api.Controllers;

[ApiController, Authorize, Route("api/instance/managed-dns")]
public sealed class InstanceManagedDnsController(ManagedDnsCredentialService managedDns, ControlPlaneAuthorization authorization)
    : ControllerBase
{
    [HttpGet]
    public async Task<IResult> Get(CancellationToken ct) =>
        await RunAsync(OrganizationAction.ReadProviders, async owner => Results.Ok(await managedDns.GetStatusAsync(ct) with { OwnerOrganizationId = owner }), ct);

    [HttpPut]
    public async Task<IResult> Put(SetManagedDnsRequest request, CancellationToken ct) =>
        await RunAsync(OrganizationAction.ManageProviders, async owner =>
            Results.Ok((await managedDns.SetAsync(request, Actor(), skipIfUnchanged: false, ct)).Status with { OwnerOrganizationId = owner }), ct);

    [HttpPost("validate")]
    public async Task<IResult> Validate(CancellationToken ct) =>
        await RunAsync(OrganizationAction.ManageProviders, async owner => Results.Ok(await managedDns.ValidateAsync(Actor(), ct) with { OwnerOrganizationId = owner }), ct);

    [HttpDelete]
    public async Task<IResult> Delete(CancellationToken ct) =>
        await RunAsync(OrganizationAction.ManageProviders, async _ =>
        {
            await managedDns.RemoveAsync(Actor(), ct);
            return Results.NoContent();
        }, ct);

    private async Task<IResult> RunAsync(OrganizationAction action, Func<string, Task<IResult>> operation, CancellationToken ct)
    {
        var owner = await managedDns.GetOwnerOrganizationIdAsync(ct);
        if (owner is null || !await authorization.CanAccessOrganizationAsync(
                EndpointResults.RequirePrincipal(HttpContext).ToActorIdentity(), owner, action, ct))
            return EndpointResults.Forbidden();
        try
        {
            return await operation(owner);
        }
        catch (ManagedDnsException error)
        {
            return EndpointResults.Problem(error.Code, error.Message, error.StatusCode);
        }
        catch (SecretStoreUnavailableException)
        {
            return EndpointResults.Problem("managed_dns_credentials_unavailable",
                "Managed DNS credential storage is unavailable. Retry when OpenBao is available.", StatusCodes.Status503ServiceUnavailable);
        }
    }

    private string Actor() => AuditEventService.ActorFor(EndpointResults.RequirePrincipal(HttpContext).ToActorIdentity());
}
