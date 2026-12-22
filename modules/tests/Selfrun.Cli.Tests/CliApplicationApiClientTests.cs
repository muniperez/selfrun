// SPDX-License-Identifier: MPL-2.0
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Selfrun.Cli;
using Selfrun.Cli.Api;
using Selfrun.Cli.Auth;
using Selfrun.Common.Contracts;

namespace Selfrun.Tests;

public sealed class CliApplicationApiClientTests
{
    [Fact]
    public async Task Application_and_environment_use_distinct_canonical_endpoints()
    {
        await using var fixture = new Fixture();
        await fixture.Client.GetApplicationAsync("application_one", default);
        await fixture.Client.GetEnvironmentAsync("environment_one", default);
        Assert.Equal(new[] { "GET /api/apps/application_one", "GET /api/environments/environment_one" }, fixture.Handler.Requests);
    }

    [Fact]
    public async Task Application_creation_nests_initial_environment_configuration()
    {
        await using var fixture = new Fixture();
        await fixture.Client.CreateAppAsync(new CreateApplicationRequest("org", "Project", "project",
            new CreateInitialEnvironmentRequest("production", "Small", "postgres")), default);

        Assert.Equal(new[] { "POST /api/apps" }, fixture.Handler.Requests);
        using var json = JsonDocument.Parse(Assert.Single(fixture.Handler.Bodies));
        Assert.Equal("org", json.RootElement.GetProperty("organizationId").GetString());
        var initial = json.RootElement.GetProperty("initialEnvironment");
        Assert.Equal("production", initial.GetProperty("name").GetString());
        Assert.Equal("Small", initial.GetProperty("plan").GetString());
        Assert.Equal("postgres", initial.GetProperty("database").GetString());
        Assert.False(json.RootElement.TryGetProperty("plan", out _));
        Assert.False(json.RootElement.TryGetProperty("database", out _));
    }

    [Fact]
    public async Task Missing_application_is_returned_without_identity_or_route_fallback()
    {
        await using var fixture = new Fixture(HttpStatusCode.NotFound);
        await Assert.ThrowsAsync<ApiException>(() => fixture.Client.GetApplicationAsync("missing", default));
        Assert.Equal(new[] { "GET /api/apps/missing" }, fixture.Handler.Requests);
    }

    [Fact]
    public async Task Validation_errors_preserve_field_details()
    {
        await using var fixture = new Fixture(HttpStatusCode.BadRequest, """
            {"error":{"code":"validation_failed","message":"Deployment request is invalid.","details":[{"field":"services[0].port","message":"Port must be between 1 and 65535."}]}}
            """);

        var error = await Assert.ThrowsAsync<ApiException>(() => fixture.Client.CreateDeploymentAsync(
            new CreateDeploymentRequest("app", "none", null, []), default));

        Assert.Equal("validation_failed", error.Code);
        var detail = Assert.Single(error.Details);
        Assert.Equal("services[0].port", detail.Field);
        Assert.Equal("Port must be between 1 and 65535.", detail.Message);
    }

    [Fact]
    public async Task Relay_api_methods_use_committed_routes_and_contract_fields()
    {
        await using var fixture = new RelayFixture();
        var target = await fixture.Client.GetImageBuildTargetAsync("app", default);
        Assert.Equal(["direct", "relay"], target.Transports);
        await fixture.Client.CreateImagePublicationAsync("app",
            new CreateImagePublicationRequest("web", new string('a', 64), new ImageBuildTarget("v1", "linux/amd64"), "key", "relay"), default);
        await fixture.Client.PlanImageRelayAsync("app", "pub",
            new PlanImageRelayRequest([1, 2], [3], [new ImageRelayBlobDescriptor("sha256:" + new string('b', 64), 2, "application/vnd.oci.image.layer.v1.tar")]), default);
        await fixture.Client.RefreshImageRelayUrlsAsync("app", "pub",
            new RefreshImageRelayUrlsRequest([new RefreshImageRelayBlobUrlsRequest("sha256:" + new string('b', 64), [2])]), default);
        await fixture.Client.CompleteImageRelayAsync("app", "pub",
            new CompleteImageRelayRequest([new CompleteImageRelayUploadRequest("sha256:" + new string('b', 64), "upload", [new ImageRelayCompletedPart(2, "\"etag\"")])]), default);
        var publication = await fixture.Client.GetImagePublicationAsync("app", "pub", default);
        Assert.Equal("ready", publication.Status);

        Assert.Equal([
            "GET /api/environments/app/image-build-target",
            "POST /api/environments/app/image-publications",
            "POST /api/environments/app/image-publications/pub/relay",
            "POST /api/environments/app/image-publications/pub/relay/urls",
            "POST /api/environments/app/image-publications/pub/relay/complete",
            "GET /api/environments/app/image-publications/pub"
        ], fixture.Handler.Requests);
        using var create = JsonDocument.Parse(fixture.Handler.Bodies[0]);
        Assert.Equal("relay", create.RootElement.GetProperty("transport").GetString());
        using var plan = JsonDocument.Parse(fixture.Handler.Bodies[1]);
        Assert.Equal("AQI=", plan.RootElement.GetProperty("manifest").GetString());
        Assert.Equal("Aw==", plan.RootElement.GetProperty("config").GetString());
        Assert.Equal("sha256:" + new string('b', 64), plan.RootElement.GetProperty("layers")[0].GetProperty("digest").GetString());
        using var refresh = JsonDocument.Parse(fixture.Handler.Bodies[2]);
        Assert.Equal(2, refresh.RootElement.GetProperty("blobs")[0].GetProperty("partNumbers")[0].GetInt32());
        using var complete = JsonDocument.Parse(fixture.Handler.Bodies[3]);
        Assert.Equal("upload", complete.RootElement.GetProperty("uploads")[0].GetProperty("uploadId").GetString());
        var etag = complete.RootElement.GetProperty("uploads")[0].GetProperty("parts")[0].EnumerateObject()
            .Single(property => property.Name.Equals("etag", StringComparison.OrdinalIgnoreCase)).Value;
        Assert.Equal("\"etag\"", etag.GetString());
    }

    [Fact]
    public async Task Deployment_sends_declared_workload_alongside_managed_publication()
    {
        await using var fixture = new Fixture();
        await fixture.Client.CreateDeploymentAsync(new CreateDeploymentRequest("app", "none", null,
        [
            new("web", null, 3000, true, "/", "/ready", ImagePublicationId: "img_test", Workload: "stateless_http")
        ]), default);

        using var json = JsonDocument.Parse(Assert.Single(fixture.Handler.Bodies));
        var service = Assert.Single(json.RootElement.GetProperty("services").EnumerateArray());
        Assert.Equal("img_test", service.GetProperty("imagePublicationId").GetString());
        Assert.Equal("stateless_http", service.GetProperty("workload").GetString());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("canonical-api-");
        private readonly HttpClient _http;
        public Handler Handler { get; }
        public SelfrunApiClient Client { get; }
        public Fixture(HttpStatusCode status = HttpStatusCode.OK, string? responseBody = null)
        {
            var environment = CliEnvironment.ForTests("https://api.example", _directory.FullName);
            var tokens = new TokenStore(environment);
            tokens.SaveToken("test");
            Handler = new Handler(status, responseBody);
            _http = new HttpClient(Handler);
            Client = new SelfrunApiClient(environment, tokens, _http);
        }
        public ValueTask DisposeAsync() { _http.Dispose(); _directory.Delete(true); return ValueTask.CompletedTask; }
    }

    private sealed class Handler(HttpStatusCode status, string? responseBody) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            if (request.Content is not null) Bodies.Add(await request.Content.ReadAsStringAsync(ct));
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responseBody ?? (status == HttpStatusCode.OK
                    ? """{"id":"canonical","organizationId":"org","name":"Project","slug":"project","domains":[],"branches":[],"environments":[]}"""
                    : """{"error":{"code":"app_not_found","message":"Not found"}}"""))
            };
        }
    }

    private sealed class RelayFixture : IAsyncDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("relay-api-client-");
        private readonly HttpClient _http;
        public RelayContractHandler Handler { get; } = new();
        public SelfrunApiClient Client { get; }
        public RelayFixture()
        {
            var environment = CliEnvironment.ForTests("https://api.example", _directory.FullName);
            var tokens = new TokenStore(environment);
            tokens.SaveToken("test");
            _http = new HttpClient(Handler);
            Client = new SelfrunApiClient(environment, tokens, _http);
        }
        public ValueTask DisposeAsync() { _http.Dispose(); _directory.Delete(true); return ValueTask.CompletedTask; }
    }

    private sealed class RelayContractHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            Requests.Add($"{request.Method} {path}");
            if (request.Content is not null) { Bodies.Add(await request.Content.ReadAsStringAsync(ct)); }
            object body = path switch
            {
                "/api/environments/app/image-build-target" =>
                    new ImageBuildTargetResponse("v1", "linux/amd64", ["direct", "relay"]),
                "/api/environments/app/image-publications" =>
                    Publication("uploading"),
                "/api/environments/app/image-publications/pub/relay" =>
                    new ImageRelayPlanResponse("sha256:" + new string('c', 64), 1, 5, DateTimeOffset.UtcNow.AddMinutes(20), []),
                "/api/environments/app/image-publications/pub/relay/urls" =>
                    new RefreshImageRelayUrlsResponse(DateTimeOffset.UtcNow.AddMinutes(20), []),
                "/api/environments/app/image-publications/pub/relay/complete" =>
                    new CompleteImageRelayResponse("sha256:" + new string('c', 64), "importing"),
                "/api/environments/app/image-publications/pub" =>
                    Publication("ready"),
                _ => throw new InvalidOperationException($"Unexpected request: {request.Method} {path}")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
        }

        private static ImagePublicationResponse Publication(string status) =>
            new("pub", "app", "web", status, "repo", "tag", new ImageBuildTarget("v1", "linux/amd64"),
                new string('a', 64), "sha256:" + new string('c', 64), 1, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddHours(1), null, ImagePublicationTransports.Relay);
    }
}
