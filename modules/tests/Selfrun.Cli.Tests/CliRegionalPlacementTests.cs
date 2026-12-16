// SPDX-License-Identifier: MPL-2.0
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Selfrun.Cli;
using Selfrun.Cli.Api;
using Selfrun.Cli.Auth;
using Selfrun.Cli.Commands;

namespace Selfrun.Tests;

public sealed class CliRegionalPlacementTests
{
    [Fact]
    public async Task Preview_and_save_resolve_plans_in_selected_environment_order()
    {
        using var fixture = new Fixture();
        Assert.Equal(0, await fixture.Regions("staging"));
        Assert.Contains("Single-server mode", fixture.Console.Output);
        string[] placements = ["production", "--placement", "east=US East=2", "--placement", "eu=Europe=2"];
        Assert.Equal(0, await fixture.Regions(placements));
        Assert.Contains("Desired regional servers: 2 → 4", fixture.Console.Output);
        Assert.Contains("nyc1", fixture.Console.Output);
        Assert.Contains("linux/arm64", fixture.Console.Output);
        Assert.Null(fixture.Handler.Put);

        Assert.Equal(0, await fixture.Regions([.. placements, "--apply", "--confirm-cost"]));
        var put = fixture.Handler.Put!.Value;
        Assert.Equal(7, put.GetProperty("revision").GetInt64());
        Assert.Collection(put.GetProperty("placements").EnumerateArray(),
            row =>
            {
                Assert.Equal("east", row.GetProperty("name").GetString());
                Assert.Equal("plan_east", row.GetProperty("planId").GetString());
                Assert.Equal(19, row.GetProperty("planRevision").GetInt64());
                Assert.Equal(2, row.GetProperty("desiredCount").GetInt32());
            },
            row => Assert.Equal("eu", row.GetProperty("name").GetString()));
        Assert.DoesNotContain("confirmCost", put.GetRawText());
    }

    [Theory]
    [InlineData("eu=Europe=0", true)]
    [InlineData("eu=Europe=1", false)]
    public async Task Invalid_or_unconfirmed_scale_in_is_not_sent(string placement, bool invalid)
    {
        using var fixture = new Fixture();
        Assert.Equal(CliExitCodes.ValidationError, await fixture.Regions("production", "--placement", placement, "--apply", "--confirm-cost"));
        Assert.Null(fixture.Handler.Put);
        Assert.Contains(invalid ? "count of 1–16" : "--confirm-removal", fixture.Console.Errors);
    }

    [Fact]
    public async Task Reports_stale_write_without_retrying()
    {
        using var fixture = new Fixture();
        fixture.Handler.Reject = true;
        Assert.NotEqual(0, await fixture.Regions("production", "--clear", "--apply", "--confirm-cost", "--confirm-removal"));
        Assert.Equal(1, fixture.Handler.Writes);
        Assert.Contains("Placements changed. Reload before saving.", fixture.Console.Errors);
        Assert.Empty(fixture.Handler.Put!.Value.GetProperty("placements").EnumerateArray());
    }

    [Fact]
    public async Task Target_status_is_opt_in_and_keeps_failed_rollout_exit_code()
    {
        using var fixture = new Fixture();
        Assert.Equal(CliExitCodes.DeploymentFailed, await fixture.Cli.RunAsync(["status", "20261216.1"], default));
        Assert.Null(fixture.Handler.TargetsQuery);
        Assert.Equal(CliExitCodes.DeploymentFailed, await fixture.Cli.RunAsync(["status", "20261216.1", "--targets"], default));
        Assert.Equal("?organizationId=org_test", fixture.Handler.TargetsQuery);
        Assert.Contains("Partial rollout", fixture.Console.Output);
        Assert.Contains("health unknown", fixture.Console.Output);
        Assert.Contains("health unhealthy", fixture.Console.Output);
        Assert.Contains("serving dep_old · failure readiness_failed", fixture.Console.Output);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateDirectory(Path.Combine(".local/artifacts", $"cli-regions-{Guid.NewGuid():N}"));
        public RecordingConsole Console { get; } = new();
        public Handler Handler { get; } = new();
        public CliApplication Cli { get; }
        private readonly string _config;
        private readonly HttpClient _client;

        public Fixture()
        {
            _config = Path.Combine(_directory.FullName, "selfrun.yml");
            File.WriteAllText(_config, """
                app: demo
                appId: application_demo
                services:
                  web:
                    image: registry.example/web:stable
                    port: 8080
                    public: true
                    path: /
                    healthPath: /ready
                """);
            var environment = CliEnvironment.ForTests("https://api.example", _directory.FullName);
            var tokens = new TokenStore(environment);
            tokens.SaveToken("mc_test");
            _client = new HttpClient(Handler);
            Cli = new CliApplication(Console, environment, tokens, new SelfrunApiClient(environment, tokens, _client));
        }

        public Task<int> Regions(params string[] args) =>
            Cli.RunAsync(["environments", "regions", .. args, "--config", _config], default);

        public void Dispose()
        {
            _client.Dispose();
            _directory.Delete(true);
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        public JsonElement? Put;
        public bool Reject;
        public int Writes;
        public string? TargetsQuery;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (CliApiFixtures.TryMe(request, "org_test") is { } me) return me;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/apps/application_demo":
                    return Ok(new
                    {
                        id = "application_demo", organizationId = "org_test", name = "Demo", slug = "demo", defaultEnvironmentId = "app_prod",
                        environments = new[] { CliApiFixtures.EnvironmentSummary("app_prod", "production"), CliApiFixtures.EnvironmentSummary("app_staging", "staging") }
                    });
                case "/api/plans":
                    Assert.Equal("?organizationId=org_test", request.RequestUri.Query);
                    return Ok(new[]
                    {
                        Plan("plan_eu", "Europe", 13, "account_eu", "Hetzner", "fsn1", "cax21", "linux/arm64"),
                        Plan("plan_east", "US East", 19, "account_east", "DigitalOcean", "nyc1", "s-1vcpu", "linux/amd64")
                    });
                case "/api/environments/app_staging/placements":
                    Assert.Equal(HttpMethod.Get, request.Method);
                    return Ok(new { revision = 0, placements = Array.Empty<object>() });
                case "/api/environments/app_prod/placements":
                    if (request.Method == HttpMethod.Put)
                    {
                        Writes++;
                        Put = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
                        if (Reject)
                            return new(HttpStatusCode.Conflict) { Content = JsonContent.Create(new { error = new { code = "revision_conflict", message = "Placements changed. Reload before saving." } }) };
                        return Ok(new { revision = 8, placements = Array.Empty<object>() });
                    }
                    return Ok(new { revision = 7, placements = new[]
                    {
                        new { id = "placement_eu", name = "eu", planId = "plan_eu", planRevision = 13, providerAccountId = "account_eu",
                            providerType = "Hetzner", region = "fsn1", sku = "cax21", image = "ubuntu", buildPlatform = "linux/arm64", desiredCount = 2 }
                    } });
                case "/api/deployments/20261216.1":
                    return Ok(new { id = "dep_new", number = "20261216.1", organizationId = "org_test", appId = "app_prod", status = "failed", services = Array.Empty<object>() });
                case "/api/deployments/20261216.1/targets":
                    TargetsQuery = request.RequestUri.Query;
                    return Ok(new[]
                    {
                        Target(1, "healthy", "ready", "dep_new", null),
                        Target(2, "unhealthy", "failed", "dep_old", "readiness_failed"),
                        Target(3, "unknown", "pending", null, null)
                    });
                default:
                    throw new InvalidOperationException($"Unexpected {request.Method} {request.RequestUri}");
            }
        }

        private static object Plan(string id, string name, long revision, string providerAccountId, string providerName, string region, string sku, string buildPlatform) =>
            new { id, organizationId = "org_test", name, revision, providerAccountId, providerName, providerType = providerName, region, sku, buildPlatform,
                enabled = true, accountEnabled = true, image = "ubuntu" };

        private static object Target(int ordinal, string health, string status, string? servingDeploymentId, string? failureCode) =>
            new { targetId = $"target_{ordinal}", placementId = "placement_eu", placementName = "eu", ordinal, providerType = "Hetzner",
                region = "fsn1", health, status, servingDeploymentId, failureCode, serverInstanceId = $"server_{ordinal}" };

        private static HttpResponseMessage Ok(object payload) => new(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };
    }

    private sealed class RecordingConsole : IConsole
    {
        public string Output { get; private set; } = "";
        public string Errors { get; private set; } = "";
        public bool SupportsAnsi => false;
        public void Write(string value) => Output += value;
        public void WriteLine(string value = "") => Output += value + "\n";
        public void WriteError(string value) => Errors += value;
        public string? ReadLine() => null;
        public ConsoleKeyInfo ReadKey(bool intercept) => throw new InvalidOperationException();
    }
}
