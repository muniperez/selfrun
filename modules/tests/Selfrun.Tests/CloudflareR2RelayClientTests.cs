using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Selfrun.Common.Providers.Cloudflare;
using Selfrun.Common.Providers.Dns;

namespace Selfrun.Tests;

public sealed class CloudflareR2RelayClientTests
{
    private const string Account = "0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task AccountOwnedTokensVerifyThroughTheAccountEndpoint()
    {
        var handler = new Handler(request => request.RequestUri!.AbsolutePath switch
        {
            var p when p.EndsWith("user/tokens/verify") => Json(HttpStatusCode.Unauthorized, new { success = false }),
            var p when p.EndsWith($"accounts/{Account}/tokens/verify") =>
                Json(HttpStatusCode.OK, new { success = true, result = new { id = "account-token-id", status = "active" } }),
            _ => Json(HttpStatusCode.NotFound, new { success = false })
        });
        var client = Client(handler);

        Assert.Equal("account-token-id", await client.VerifyTokenAsync("synthetic", [Account], default));
        var error = await Assert.ThrowsAsync<CloudflareRelayValidationException>(() => client.VerifyTokenAsync("synthetic", [], default));
        Assert.Equal(CloudflareRelayErrors.TokenInvalid, error.Code);
        Assert.DoesNotContain("synthetic", error.Message);
    }

    [Fact]
    public async Task LifecycleReplacesOnlyTheSelfrunRuleAndOutagesAreUnavailable()
    {
        JsonObject? put = null;
        var handler = new Handler(request =>
        {
            if (request.Method == HttpMethod.Get)
                return Json(HttpStatusCode.OK, new
                {
                    success = true,
                    result = new
                    {
                        rules = new object[]
                        {
                            new { id = "operator-rule", enabled = true, conditions = new { prefix = "logs/" } },
                            new { id = CloudflareR2RelayClient.LifecycleRuleId, enabled = true, conditions = new { prefix = "old/" } }
                        }
                    }
                });
            put = request.Content!.ReadFromJsonAsync<JsonObject>().GetAwaiter().GetResult();
            return Json(HttpStatusCode.OK, new { success = true, result = new { } });
        });

        await Client(handler).ApplyLifecycleAsync("synthetic", Account, "bucket", "selfrun-relay/", TimeSpan.FromHours(30), default);

        var rules = put!["rules"]!.AsArray();
        Assert.Equal(["operator-rule", CloudflareR2RelayClient.LifecycleRuleId], rules.Select(x => x!["id"]!.GetValue<string>()));
        Assert.Equal("selfrun-relay/", rules[1]!["conditions"]!["prefix"]!.GetValue<string>());
        Assert.Equal(2 * 86400, rules[1]!["deleteObjectsTransition"]!["condition"]!["maxAge"]!.GetValue<long>());
        Assert.Equal(2 * 86400, rules[1]!["abortMultipartUploadsTransition"]!["condition"]!["maxAge"]!.GetValue<long>());

        var down = Client(new Handler(_ => Json(HttpStatusCode.ServiceUnavailable, new { success = false })));
        await Assert.ThrowsAsync<CloudflareRelayUnavailableException>(() => down.EnsureBucketAsync("synthetic", Account, "bucket", default));
    }

    private static CloudflareR2RelayClient Client(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://cloudflare.invalid/client/v4/") }, Options.Create(new CloudflareOptions()));

    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status) { Content = JsonContent.Create(body) };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
