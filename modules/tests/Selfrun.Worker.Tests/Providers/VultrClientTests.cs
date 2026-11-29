using System.Net;
using System.Text;
using Selfrun.Common.Providers.Common;
using Selfrun.Common.Providers.Models;
using Selfrun.Common.Providers.Vultr;
using Xunit;

namespace Selfrun.Worker.Tests.Providers;

public class VultrClientTests
{
    private readonly TestHttpMessageHandler _handler = new();
    private readonly VultrOptions _options = new()
    {
        ApiKey = "fixture",
        BaseUrl = "https://api.vultr.com/v2/",
        DefaultOsId = 2284
    };

    private VultrClient CreateClient()
    {
        var httpClient = new HttpClient(_handler)
        {
            BaseAddress = new Uri(_options.BaseUrl)
        };
        return new VultrClient(httpClient, _options);
    }

    [Fact]
    public async Task FindServerAsync_WhenInstanceExists_ReturnsServerInfo()
    {
        // Arrange
        const string json = """
        {
            "instances": [
                {
                    "id": "vultr-uuid-1",
                    "label": "selfrun-vultr-web",
                    "status": "active",
                    "power_status": "running",
                    "main_ip": "45.76.1.2",
                    "v6_main_ip": "2001:19f0:5:21c3::1",
                    "tags": ["selfrun"]
                }
            ]
        }
        """;
        _handler.QueueJsonResponse(json);
        var client = CreateClient();

        // Act
        var result = await client.FindServerAsync("selfrun-vultr-web");

        // Assert
        Assert.NotNull(result);
        Assert.Equal("vultr-uuid-1", result.Id);
        Assert.Equal("selfrun-vultr-web", result.Name);
        Assert.Equal("45.76.1.2", result.Ipv4Address);
        Assert.Equal("active", result.Status);
        Assert.Equal("2001:19f0:5:21c3::1", result.Ipv6Address);

        var req = Assert.Single(_handler.RecordedRequests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Contains("instances?label=selfrun-vultr-web", req.Uri);
        Assert.Equal("Bearer fixture", req.AuthorizationHeader);
    }

    [Fact]
    public async Task FindServerAsync_WhenOnlyUnrelatedInstancesAreReturned_ReturnsNull()
    {
        _handler.QueueJsonResponse("""{"instances":[{"id":"unrelated-id","label":"another-app","status":"active","main_ip":"192.0.2.1"}]}""");

        var result = await CreateClient().FindServerAsync("requested-app");

        Assert.Null(result);
        Assert.Single(_handler.RecordedRequests);
    }

    [Fact]
    public async Task FindServerAsync_WhenUnrelatedInstancePrecedesMatchingLabel_ReturnsOnlyMatch()
    {
        _handler.QueueJsonResponse("""{"instances":[{"id":"unrelated-id","label":"another-app","status":"active"},{"id":"matching-id","label":"Requested-App","status":"active","main_ip":"192.0.2.2"}]}""");

        var result = await CreateClient().FindServerAsync("requested-app");

        Assert.NotNull(result);
        Assert.Equal("matching-id", result.Id);
        Assert.Equal("Requested-App", result.Name);
    }

    [Fact]
    public async Task CreateServerAsync_Base64EncodesUserData_AndParsesResponse()
    {
        // Arrange
        const string createResponse = """
        {
            "instance": {
                "id": "vultr-new-uuid-2",
                "label": "selfrun-vultr-srv",
                "main_ip": "45.76.5.6",
                "status": "pending",
                "power_status": "running"
            }
        }
        """;
        _handler.QueueJsonResponse(createResponse, HttpStatusCode.Accepted);
        var client = CreateClient();

        const string rawUserData = "#cloud-config\npackage_update: true";
        var expectedBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(rawUserData));

        var request = new CreateServerRequest(
            Name: "selfrun-vultr-srv",
            Plan: "vc2-1c-1gb",
            Region: "ewr",
            SshKeyReferences: ["vultr-ssh-key", "second-key"],
            UserDataCloudInit: rawUserData,
            Hostname: "vultr.app.muni.dev");

        // Act
        var result = await client.CreateServerAsync(request);

        // Assert
        Assert.NotNull(result);
        Assert.Equal("vultr-new-uuid-2", result.Id);
        Assert.Equal("selfrun-vultr-srv", result.Name);
        Assert.Equal("45.76.5.6", result.Ipv4Address);
        Assert.Equal("pending", result.Status);

        var req = Assert.Single(_handler.RecordedRequests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Contains("instances", req.Uri);
        Assert.Contains($"\"user_data\":\"{expectedBase64}\"", req.Body);
        Assert.Contains("\"os_id\":2284", req.Body);
        Assert.Contains("\"hostname\":\"vultr.app.muni.dev\"", req.Body);
        Assert.Contains("\"sshkey_id\":[\"vultr-ssh-key\",\"second-key\"]", req.Body);
    }

    [Fact]
    public async Task SshKeyInventoryAndRegistrationUseVultrApiShapes()
    {
        _handler.QueueJsonResponse("""{"ssh_keys":[{"id":"key-1","name":"work","ssh_key":"ssh-ed25519 fixture"}],"meta":{"links":{"next":null}}}""");
        _handler.QueueJsonResponse("""{"ssh_key":{"id":"key-2","name":"new","ssh_key":"ssh-ed25519 fixture"}}""", HttpStatusCode.Created);
        var client = CreateClient();

        var listed = await client.ListSshKeysAsync();
        var registered = await client.RegisterSshKeyAsync("new", "ssh-ed25519 AAAA");

        Assert.Equal(new ProviderSshKeyInfo("key-1", "work", "ssh-ed25519 fixture"), Assert.Single(listed));
        Assert.Equal(new ProviderSshKeyInfo("key-2", "new", "ssh-ed25519 fixture"), registered);
        Assert.Contains("/v2/ssh-keys?per_page=500&page=1", _handler.RecordedRequests[0].Uri);
        Assert.Contains("\"ssh_key\":\"ssh-ed25519 AAAA\"", _handler.RecordedRequests[1].Body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(2284)]
    public async Task CreateServerAsync_UsesPerRequestOsIdWithoutCatalogLookupOrChangingAccountDefault(int? defaultOsId)
    {
        _handler.QueueJsonResponse("""{"instance":{"id":"mapped-os","label":"mapped-os","status":"pending"}}""", HttpStatusCode.Accepted);
        _options.DefaultOsId = defaultOsId;
        var request = new CreateServerRequest("mapped-os", "vc2-1c-1gb", "ewr", [], "", Image: "1743");

        await CreateClient().CreateServerAsync(request);

        var sent = Assert.Single(_handler.RecordedRequests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Contains("\"os_id\":1743", sent.Body);
        Assert.Equal(defaultOsId, _options.DefaultOsId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("ubuntu-24.04")]
    [InlineData("2147483648")]
    [InlineData(" 2284")]
    [InlineData("2284.0")]
    public async Task CreateServerAsync_InvalidPerRequestOsIdFailsBeforeAnyNetworkCall(string image)
    {
        _options.DefaultOsId = null;
        var request = new CreateServerRequest("invalid-os", "vc2-1c-1gb", "ewr", [], "", Image: image);

        await Assert.ThrowsAsync<ArgumentException>(() => CreateClient().CreateServerAsync(request));

        Assert.Empty(_handler.RecordedRequests);
    }

    [Fact]
    public async Task GetServerStatusAsync_WhenActiveAndRunning_ReturnsIsRunningTrue()
    {
        // Arrange
        const string json = """
        {
            "instance": {
                "id": "vultr-uuid-3",
                "label": "vultr-active",
                "status": "active",
                "power_status": "running",
                "main_ip": "45.76.10.11"
            }
        }
        """;
        _handler.QueueJsonResponse(json);
        var client = CreateClient();

        // Act
        var status = await client.GetServerStatusAsync("vultr-uuid-3");

        // Assert
        Assert.Equal("vultr-uuid-3", status.Id);
        Assert.Equal("active", status.Status);
        Assert.Equal("45.76.10.11", status.Ipv4Address);
        Assert.True(status.IsRunning);
    }

    [Fact]
    public async Task GetServerStatusAsync_WhenPendingOr0Ip_ReturnsIsRunningFalseAndNullIp()
    {
        // Arrange
        const string json = """
        {
            "instance": {
                "id": "vultr-uuid-4",
                "status": "pending",
                "power_status": "running",
                "main_ip": "0.0.0.0"
            }
        }
        """;
        _handler.QueueJsonResponse(json);
        var client = CreateClient();

        // Act
        var status = await client.GetServerStatusAsync("vultr-uuid-4");

        // Assert
        Assert.Equal("vultr-uuid-4", status.Id);
        Assert.False(status.IsRunning);
        Assert.Null(status.Ipv4Address);
    }

    [Theory]
    [InlineData("""{"instance":{"id":"999","status":"active","power_status":"running","main_ip":"192.0.2.99"}}""")]
    [InlineData("""{"instance":{"status":"active","power_status":"running"}}""")]
    [InlineData("""{"instance":{"id":"","status":"active","power_status":"running"}}""")]
    public async Task GetServerStatusAsync_RejectsWrongOrMissingInstanceId(string json)
    {
        _handler.QueueJsonResponse(json);

        var error = await Assert.ThrowsAsync<ProviderApiException>(() => CreateClient().GetServerStatusAsync("600"));

        Assert.Equal(Selfrun.Common.Providers.CloudProvider.Vultr, error.Provider);
        Assert.EndsWith("/instances/600", Assert.Single(_handler.RecordedRequests).Uri);
    }

    [Fact]
    public async Task GetServerStatusAsync_EmptyInstanceRemainsNotFound()
    {
        _handler.QueueJsonResponse("""{"instance":null}""");

        var status = await CreateClient().GetServerStatusAsync("600");

        Assert.Equal("not_found", status.Status);
        Assert.False(status.IsRunning);
        Assert.Equal("empty", status.RawStatus);
    }

    [Fact]
    public async Task GetServerStatusAsync_When404_ReturnsNotFoundCleanly()
    {
        // Arrange
        _handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NotFound));
        var client = CreateClient();

        // Act
        var status = await client.GetServerStatusAsync("missing-id");

        // Assert
        Assert.Equal("missing-id", status.Id);
        Assert.Equal("not_found", status.Status);
        Assert.False(status.IsRunning);
    }

    [Fact]
    public async Task DeleteServerAsync_When404_CompletesWithoutError()
    {
        // Arrange
        _handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NotFound));
        var client = CreateClient();

        // Act & Assert (should not throw)
        await client.DeleteServerAsync("missing-id");
    }

    [Fact]
    public async Task ApiError_ThrowsProviderApiException_WithRedactedApiKey()
    {
        // Arrange
        _handler.QueueJsonResponse("""{"error": "Unauthorized key fixture"}""", HttpStatusCode.Unauthorized);
        var client = CreateClient();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ProviderApiException>(() => client.FindServerAsync("test"));
        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.DoesNotContain("fixture", ex.Message);
        Assert.Equal("Vultr API request failed with HTTP 401.", ex.Message);
        Assert.DoesNotContain("Unauthorized key", ex.Message);
        Assert.NotNull(ex.ResponseBody);
        Assert.DoesNotContain("fixture", ex.ResponseBody);
        Assert.Contains("[REDACTED]", ex.ResponseBody);
    }
}
