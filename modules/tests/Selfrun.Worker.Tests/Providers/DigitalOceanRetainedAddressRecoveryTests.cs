using System.Net;
using System.Text.Json;
using Selfrun.Common.Providers.Common;
using Selfrun.Common.Providers;
using Selfrun.Common.Providers.DigitalOcean;
using Selfrun.Common.Providers.Models;

namespace Selfrun.Worker.Tests.Providers;

public sealed class DigitalOceanRetainedAddressRecoveryTests
{
    private const string BaseUrl = "https://api.digitalocean.com/v2/";

    [Fact]
    public async Task RetentionCreatesReservedIpAlreadyAssignedToDroplet()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse("""{"reserved_ips":[],"meta":{"total":0}}""");
        handler.QueueJsonResponse("""{"droplet":{"id":600,"region":{"slug":"nyc1"}}}""");
        handler.QueueJsonResponse("""{"reserved_ip":{"ip":"203.0.113.60","region":{"slug":"nyc1"},"droplet":{"id":600}}}""", HttpStatusCode.Created);

        var address = await CreateClient(handler).RetainServerAddressAsync("600");

        Assert.Equal(new ProviderRetainedAddress("203.0.113.60", "203.0.113.60", "nyc1"), address);
        Assert.Equal(["GET", "GET", "POST"], handler.RecordedRequests.Select(x => x.Method.Method));
        using var create = JsonDocument.Parse(handler.RecordedRequests[2].Body!);
        Assert.Equal(600, create.RootElement.GetProperty("droplet_id").GetInt64());
    }

    [Fact]
    public async Task AmbiguousCreateResponseIsRecoveredByAssignedDropletWithoutSecondAllocation()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse("""{"reserved_ips":[],"meta":{"total":0}}""");
        handler.QueueJsonResponse("""{"droplet":{"id":600,"region":{"slug":"nyc1"}}}""");
        handler.QueueJsonResponse("""{"reserved_ip":null}""", HttpStatusCode.Created);
        handler.QueueJsonResponse("""{"reserved_ips":[{"ip":"203.0.113.60","region":{"slug":"nyc1"},"droplet":{"id":600}}],"meta":{"total":1}}""");

        var client = CreateClient(handler);
        await Assert.ThrowsAsync<ProviderApiException>(() => client.RetainServerAddressAsync("600"));
        var recovered = await client.RetainServerAddressAsync("600");

        Assert.Equal(new ProviderRetainedAddress("203.0.113.60", "203.0.113.60", "nyc1"), recovered);
        Assert.Equal(1, handler.RecordedRequests.Count(x => x.Method == HttpMethod.Post));
        using var create = JsonDocument.Parse(handler.RecordedRequests[2].Body!);
        Assert.Equal(600, create.RootElement.GetProperty("droplet_id").GetInt64());
    }

    private static DigitalOceanClient CreateClient(TestHttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri(BaseUrl) },
            new DigitalOceanOptions { ApiToken = "fixture" });
}
