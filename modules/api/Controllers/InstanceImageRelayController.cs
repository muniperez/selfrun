using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Selfrun.Api.Auth;
using Selfrun.Api.Services;
using Selfrun.Common.Contracts;
using Selfrun.Common.Services;

namespace Selfrun.Api.Controllers;

[ApiController, Authorize, Route("api/instance/image-relay")]
public sealed class InstanceImageRelayController(
    ImageRelaySettingsService relay,
    ManagedDnsCredentialService managedDns,
    ControlPlaneAuthorization authorization) : ControllerBase
{
    [HttpGet]
    public async Task<IResult> Get(CancellationToken ct) =>
        await RunAsync(OrganizationAction.ReadProviders, async owner => Results.Ok(await relay.GetStatusAsync(ct) with { OwnerOrganizationId = owner }), ct);

    [HttpPut]
    public async Task<IResult> Put(SetImageRelayRequest request, CancellationToken ct) =>
        await RunAsync(OrganizationAction.ManageProviders, async owner => Results.Ok(await relay.EnableAsync(request, Actor(), ct) with { OwnerOrganizationId = owner }), ct);

    [HttpPost("validate")]
    public async Task<IResult> Validate(CancellationToken ct) =>
        await RunAsync(OrganizationAction.ManageProviders, async owner => Results.Ok(await relay.ValidateAsync(Actor(), ct) with { OwnerOrganizationId = owner }), ct);

    [HttpDelete]
    public async Task<IResult> Delete([FromQuery] long? revision, CancellationToken ct) =>
        await RunAsync(OrganizationAction.ManageProviders, async owner => Results.Ok(await relay.DisableAsync(revision, Actor(), ct) with { OwnerOrganizationId = owner }), ct);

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
            return EndpointResults.Problem("cloudflare_credentials_unavailable",
                "Cloudflare credential storage is unavailable. Retry when OpenBao is available.", StatusCodes.Status503ServiceUnavailable);
        }
    }

    private string Actor() => AuditEventService.ActorFor(EndpointResults.RequirePrincipal(HttpContext).ToActorIdentity());
}
