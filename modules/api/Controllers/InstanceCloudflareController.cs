using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Selfrun.Api.Auth;
using Selfrun.Api.Services;
using Selfrun.Common.Contracts;
using Selfrun.Common.Services;

namespace Selfrun.Api.Controllers;

/// <summary>
/// The shared Cloudflare connection for the dashboard: one token plus on/off switches for managed DNS and the R2
/// image relay. <c>/api/instance/managed-dns</c> remains for the installer and CLI import path.
/// </summary>
[ApiController, Authorize, Route("api/instance/cloudflare")]
public sealed class InstanceCloudflareController(
    CloudflareConnectionService cloudflare,
    ManagedDnsCredentialService managedDns,
    ControlPlaneAuthorization authorization) : ControllerBase
{
    [HttpGet]
    public Task<IResult> Get(CancellationToken ct) =>
        RunAsync(OrganizationAction.ReadProviders, _ => Task.CompletedTask, ct);

    [HttpPut("token")]
    public Task<IResult> PutToken(SetCloudflareTokenRequest request, CancellationToken ct) =>
        RunAsync(OrganizationAction.ManageProviders, actor => cloudflare.SaveTokenAsync(request, actor, ct), ct);

    [HttpDelete("token")]
    public Task<IResult> DeleteToken([FromQuery] long? revision, CancellationToken ct) =>
        RunAsync(OrganizationAction.ManageProviders, actor => cloudflare.RemoveTokenAsync(revision, actor, ct), ct);

    [HttpPut("dns")]
    public Task<IResult> PutDns(SetCloudflareDnsRequest request, CancellationToken ct) =>
        RunAsync(OrganizationAction.ManageProviders, actor => cloudflare.SetDnsAsync(request, actor, ct), ct);

    [HttpPut("relay")]
    public Task<IResult> PutRelay(SetCloudflareRelayRequest request, CancellationToken ct) =>
        RunAsync(OrganizationAction.ManageProviders, actor => cloudflare.SetRelayAsync(request, actor, ct), ct);

    [HttpPost("check")]
    public Task<IResult> Check(CancellationToken ct) =>
        RunAsync(OrganizationAction.ManageProviders, actor => cloudflare.CheckAsync(actor, ct), ct);

    private async Task<IResult> RunAsync(OrganizationAction action, Func<string, Task> operation, CancellationToken ct)
    {
        var owner = await managedDns.GetOwnerOrganizationIdAsync(ct);
        var principal = EndpointResults.RequirePrincipal(HttpContext).ToActorIdentity();
        if (owner is null || !await authorization.CanAccessOrganizationAsync(principal, owner, action, ct))
            return EndpointResults.Forbidden();
        try
        {
            await operation(AuditEventService.ActorFor(principal));
            return Results.Ok(await cloudflare.GetAsync(owner, ct));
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
}
