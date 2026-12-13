// SPDX-License-Identifier: MPL-2.0
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Selfrun.Cli;
using Selfrun.Cli.Api;
using Selfrun.Cli.Auth;
using Selfrun.Cli.Commands;
using Selfrun.Cli.Seed;

namespace Selfrun.Tests;

[CollectionDefinition("SeedSimulatorEnvironment", DisableParallelization = true)]
public sealed class SeedSimulatorEnvironmentCollection;

[Collection("SeedSimulatorEnvironment")]
public sealed class SeedProviderSimulatorTests : IDisposable
{
    private const string Token = "vps-sim-test-only";
    private const string OtherCredential = "synthetic-credential-not-for-the-simulator";
    private const string Operation = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private readonly string? previousEndpoint = Environment.GetEnvironmentVariable(SeedProvider.SimulatorEndpointVariable);
    private string? home;

#if SELFRUN_VPS_SIMULATOR
    private static bool SimulatorBuild => true;
#else
    private static bool SimulatorBuild => false;
#endif

    public void Dispose()
    {
        SetEndpoint(previousEndpoint);
        if (home is not null && Directory.Exists(home)) Directory.Delete(home, true);
    }

    private static void SetEndpoint(string? endpoint) =>
        Environment.SetEnvironmentVariable(SeedProvider.SimulatorEndpointVariable, endpoint);

    [Theory]
    [InlineData("hetzner", "api.hetzner.cloud", "/v1/servers")]
    [InlineData("digitalocean", "api.digitalocean.com", "/v2/account")]
    [InlineData("vultr", "api.vultr.com", "/v2/account")]
    public async Task Without_override_normal_providers_keep_their_HTTPS_origins(string providerName, string host, string path)
    {
        SetEndpoint(null);
        var handler = new CaptureHandler();
        using var provider = new SeedProvider(providerName, OtherCredential, handler);

        await provider.GetAccountIdentityAsync(default);

        Assert.False(provider.IsSimulator);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(Uri.UriSchemeHttps, request.Uri.Scheme);
        Assert.Equal(host, request.Uri.Host);
        Assert.Equal(443, request.Uri.Port);
        Assert.Equal(path, request.Uri.AbsolutePath);
        Assert.Equal("Bearer", request.Scheme);
        Assert.Equal(OtherCredential, request.Credential);
        Assert.Equal(SeedGuard.Scope(OtherCredential, Operation), provider.CredentialScope(Operation));
    }

    [Theory]
    [InlineData("http://127.0.0.1:80/v1/", 80)]
    [InlineData("http://127.1.2.3:65535/v1/", 65535)]
    [InlineData("http://[::1]:24680/v1/", 24680)]
    [InlineData("http://[0:0:0:0:0:0:0:1]:24680/v1/", 24680)]
    public async Task Valid_literal_loopback_override_requires_an_opted_in_build(string endpoint, int port)
    {
        SetEndpoint(endpoint);
        var handler = new CaptureHandler();
        if (!SimulatorBuild)
        {
            var error = Assert.Throws<CliCommandException>(() => new SeedProvider("hetzner", Token, handler));
            Assert.Contains("disabled in this CLI build", error.Message);
            Assert.Contains("-p:EnableVpsSimulator=true", error.Message);
            Assert.Empty(handler.Requests);
            return;
        }

        using var provider = new SeedProvider("hetzner", Token, handler);
        await provider.GetAccountIdentityAsync(default);
        Assert.True(provider.IsSimulator);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(Uri.UriSchemeHttp, request.Uri.Scheme);
        Assert.Equal(port, request.Uri.Port);
        Assert.Equal("/v1/servers", request.Uri.AbsolutePath);
        Assert.Equal("Bearer", request.Scheme);
        Assert.Equal(Token, request.Credential);
    }

    [Theory]
    [InlineData("http://localhost:24680/v1/")]
    [InlineData("http://127.1:24680/v1/")]
    [InlineData("http://0177.0.0.1:24680/v1/")]
    [InlineData("http://2130706433:24680/v1/")]
    [InlineData("http://0x7f000001:24680/v1/")]
    [InlineData("http://192.0.2.1:24680/v1/")]
    [InlineData("http://[::2]:24680/v1/")]
    [InlineData("http://[::ffff:127.0.0.1]:24680/v1/")]
    [InlineData("https://127.0.0.1:24680/v1/")]
    [InlineData("http://127.0.0.1/v1/")]
    [InlineData("http://127.0.0.1:0/v1/")]
    [InlineData("http://127.0.0.1:65536/v1/")]
    [InlineData("http://127.0.0.1:24680/")]
    [InlineData("http://127.0.0.1:24680/v1")]
    [InlineData("http://127.0.0.1:24680/v1/extra")]
    [InlineData("http://127.0.0.1:24680/V1/")]
    [InlineData("http://127.0.0.1:24680/v2/")]
    [InlineData("http://127.0.0.1:24680/v1/?query=value")]
    [InlineData("http://127.0.0.1:24680/v1/?")]
    [InlineData("http://127.0.0.1:24680/v1/#fragment")]
    [InlineData("http://127.0.0.1:24680/v1/#")]
    [InlineData("http://user:password@127.0.0.1:24680/v1/")]
    [InlineData("http://@127.0.0.1:24680/v1/")]
    [InlineData(" http://127.0.0.1:24680/v1/")]
    [InlineData("http://127.0.0.1:24680/v1/\n")]
    public void Invalid_simulator_endpoints_fail_before_a_request(string endpoint)
    {
        SetEndpoint(endpoint);
        var handler = new CaptureHandler();
        var error = Assert.Throws<CliCommandException>(() => new SeedProvider("hetzner", Token, handler));
        Assert.Contains(SimulatorBuild ? "literal loopback" : "disabled in this CLI build", error.Message);
        Assert.DoesNotContain(endpoint, error.Message);
        if (endpoint.Contains("password", StringComparison.Ordinal)) Assert.DoesNotContain("password", error.Message);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(OtherCredential)]
    [InlineData("vps-sim-test-only ")]
    [InlineData("VPS-SIM-TEST-ONLY")]
    [InlineData("")]
    public void Other_credentials_fail_before_a_request(string credential)
    {
        SetEndpoint("http://127.0.0.1:24680/v1/");
        var handler = new CaptureHandler();
        var error = Assert.Throws<CliCommandException>(() => new SeedProvider("hetzner", credential, handler));
        Assert.Contains(SimulatorBuild ? "exact synthetic credential" : "disabled in this CLI build", error.Message);
        if (credential.Length > 0) Assert.DoesNotContain(credential, error.Message);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("digitalocean")]
    [InlineData("vultr")]
    public void Override_never_redirects_or_contacts_other_providers(string providerName)
    {
        SetEndpoint("http://127.0.0.1:24680/v1/");
        var handler = new CaptureHandler();
        var error = Assert.Throws<CliCommandException>(() => new SeedProvider(providerName, Token, handler));
        Assert.Contains(SimulatorBuild ? "only for Hetzner" : "disabled in this CLI build", error.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Simulator_credential_without_override_cannot_accidentally_contact_Hetzner_in_opted_in_build()
    {
        SetEndpoint(null);
        var handler = new CaptureHandler();
        if (SimulatorBuild)
        {
            var error = Assert.Throws<CliCommandException>(() => new SeedProvider("hetzner", Token, handler));
            Assert.Contains("Set SELFRUN_VPS_SIM_HETZNER_API", error.Message);
            Assert.Empty(handler.Requests);
            return;
        }

        using var provider = new SeedProvider("hetzner", Token, handler);
        await provider.GetAccountIdentityAsync(default);
        Assert.Equal("api.hetzner.cloud", Assert.Single(handler.Requests).Uri.Host);
        Assert.False(provider.IsSimulator);
    }

    [Fact]
    public async Task Simulator_credential_scope_binds_the_complete_approved_origin()
    {
        SetEndpoint("http://127.0.0.1:24680/v1/");
        var firstHandler = new SeedProviderTests.Fixture("hetzner") { ExpectedCredential = Token };
        if (!SimulatorBuild)
        {
            Assert.Throws<CliCommandException>(() => firstHandler.CreateProvider());
            Assert.Empty(firstHandler.Requests);
            return;
        }

        using var first = firstHandler.CreateProvider();
        var selection = new SeedSelection("hetzner", "region", "size", "cloud.example.com", "apps.example.com", "server-v1.2.3");
        var quote = await first.QuoteAsync(selection, Operation, default);
        Assert.Equal(first.CredentialScope(Operation), quote.CredentialScope);
        Assert.NotEqual(SeedGuard.Scope(Token, Operation), quote.CredentialScope);

        SetEndpoint("http://127.0.0.1:24681/v1/");
        using var otherPort = new SeedProvider("hetzner", Token, new CaptureHandler());
        Assert.NotEqual(first.CredentialScope(Operation), otherPort.CredentialScope(Operation));
        SetEndpoint("http://127.0.0.2:24680/v1/");
        using var otherAddress = new SeedProvider("hetzner", Token, new CaptureHandler());
        Assert.NotEqual(first.CredentialScope(Operation), otherAddress.CredentialScope(Operation));
    }

    [Fact]
    public void Guided_simulator_continuation_uses_the_original_scope_and_host_only_export_drops_the_credential()
    {
        if (!SimulatorBuild) return;
        SetEndpoint("http://127.0.0.1:24680/v1/");
        var handler = new CaptureHandler();
        using var original = new SeedProvider("hetzner", Token, handler);
        var scope = original.CredentialScope(Operation);
        var config = new SeedPortableConfig
        {
            SchemaVersion = 1, SeedId = Operation, Provider = "hetzner", ProviderAccount = "hetzner-project:simulator",
            Region = "region", Size = "size", Domain = "cloud.example.com", AppDomain = "apps.example.com", ServerVersion = "server-v1.2.3"
        };
        var environment = CliEnvironment.ForTests("", Path.GetTempPath());
        var tokens = new TokenStore(environment);
        using var instanceHttp = new HttpClient(handler, disposeHandler: false);
        var console = new CaptureConsole(Token);
        var application = new CliApplication(console, environment, tokens, new SelfrunApiClient(environment, tokens, instanceHttp));

        var resumed = application.GuidedStepCredential("plan", initial: false, simulator: true, credential: null);
        Assert.Equal(Token, resumed);
        Assert.Equal(Token, application.GuidedStepCredential("apply", initial: false, simulator: true, credential: resumed));
        Assert.Null(application.GuidedStepCredential("export", initial: false, simulator: true, credential: resumed));
        Assert.Null(application.GuidedStepCredential("plan", initial: false, simulator: false, credential: null));
        Assert.Null(config.ProviderCredential);
        using var provider = new SeedProvider("hetzner", resumed!, handler);
        CliApplication.RequireGuidedCredentialScope(config, provider, scope);

        SetEndpoint("http://127.0.0.1:24681/v1/");
        using var replacement = new SeedProvider("hetzner", resumed!, handler);
        Assert.Throws<CliCommandException>(() => CliApplication.RequireGuidedCredentialScope(config, replacement, scope));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Normal_provider_accepts_same_origin_absolute_pagination_and_query()
    {
        SetEndpoint(null);
        var handler = new CaptureHandler();
        using var provider = new SeedProvider("digitalocean", OtherCredential, handler);

        await provider.SendAsync(HttpMethod.Get, "https://api.digitalocean.com:443/v2/droplets?page=2", null, default);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("/v2/droplets", request.Uri.AbsolutePath);
        Assert.Equal("?page=2", request.Uri.Query);
        Assert.Equal(OtherCredential, request.Credential);
    }

    [Theory]
    [InlineData("https://api.digitalocean.com:444/v2/droplets")]
    [InlineData("http://api.digitalocean.com/v2/droplets")]
    [InlineData("https://unrelated.invalid/v2/droplets")]
    [InlineData("https://api.digitalocean.com.evil.invalid/v2/droplets")]
    [InlineData("https://user@api.digitalocean.com/v2/droplets")]
    [InlineData("https://@api.digitalocean.com/v2/droplets")]
    [InlineData("https://api.digitalocean.com/v2/droplets#fragment")]
    [InlineData("/v20/droplets")]
    [InlineData("../droplets")]
    [InlineData("/v2/%2e%2e/private")]
    [InlineData("/v2/..%2fprivate")]
    [InlineData("/v2/%5c..%5cprivate")]
    [InlineData("/v2/%252e%252e%252fprivate")]
    public async Task Normal_provider_origin_port_and_path_escapes_fail_before_a_request(string path)
    {
        SetEndpoint(null);
        var handler = new CaptureHandler();
        using var provider = new SeedProvider("digitalocean", OtherCredential, handler);

        var error = await Assert.ThrowsAsync<CliCommandException>(() => provider.SendAsync(HttpMethod.Get, path, null, default));
        Assert.Contains("authenticated API origin", error.Message);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("http://127.0.0.1:24681/v1/servers")]
    [InlineData("//127.0.0.1:24681/v1/servers")]
    [InlineData("http://127.0.0.2:24680/v1/servers")]
    [InlineData("http://[::1]:24680/v1/servers")]
    [InlineData("https://127.0.0.1:24680/v1/servers")]
    [InlineData("http://user@127.0.0.1:24680/v1/servers")]
    [InlineData("http://@127.0.0.1:24680/v1/servers")]
    [InlineData("http://127.0.0.1:24680/v1/servers#fragment")]
    [InlineData("/v2/servers")]
    [InlineData("/v1evil/servers")]
    [InlineData("../private")]
    [InlineData("/v1/%2e%2e/private")]
    [InlineData("/v1/..%2fprivate")]
    [InlineData("/v1/%5c..%5cprivate")]
    [InlineData("/v1/%252e%252e%252fprivate")]
    public async Task Simulator_origin_port_and_path_escapes_fail_before_a_request(string path)
    {
        SetEndpoint("http://127.0.0.1:24680/v1/");
        var handler = new CaptureHandler();
        if (!SimulatorBuild)
        {
            Assert.Throws<CliCommandException>(() => new SeedProvider("hetzner", Token, handler));
            Assert.Empty(handler.Requests);
            return;
        }

        using var provider = new SeedProvider("hetzner", Token, handler);
        var error = await Assert.ThrowsAsync<CliCommandException>(() => provider.SendAsync(HttpMethod.Get, path, null, default));
        Assert.Contains("authenticated API origin", error.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Real_loopback_request_uses_only_the_synthetic_token_and_bypasses_proxies()
    {
        using var endpoint = new LocalEndpoint();
        using var proxy = new LocalEndpoint();
        SetEndpoint(endpoint.BaseAddress);
        if (!SimulatorBuild)
        {
            Assert.Throws<CliCommandException>(() => new SeedProvider("hetzner", Token));
            Assert.False(endpoint.HasPendingRequest);
            Assert.False(proxy.HasPendingRequest);
            return;
        }

        var oldProxy = HttpClient.DefaultProxy;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            HttpClient.DefaultProxy = new WebProxy(new Uri(proxy.BaseAddress).GetLeftPart(UriPartial.Authority));
            var proxyResponse = proxy.RespondAsync(HttpStatusCode.OK, null, timeout.Token);
            using (var control = new HttpClient(new SocketsHttpHandler { UseProxy = true }))
            using (var controlResponse = await control.GetAsync(endpoint.BaseAddress + "control", timeout.Token))
                Assert.Equal(HttpStatusCode.OK, controlResponse.StatusCode);
            Assert.StartsWith("GET " + endpoint.BaseAddress + "control ", (await proxyResponse)[0]);

            var response = endpoint.RespondAsync(HttpStatusCode.OK, null, timeout.Token);
            using var provider = new SeedProvider("hetzner", Token);
            await provider.GetAccountIdentityAsync(timeout.Token);
            var request = await response;
            Assert.Equal("GET /v1/servers?per_page=1 HTTP/1.1", request[0]);
            Assert.Contains(request, line => line.Equals("Authorization: Bearer " + Token, StringComparison.OrdinalIgnoreCase));
            Assert.False(proxy.HasPendingRequest);
        }
        finally
        {
            timeout.Cancel();
            HttpClient.DefaultProxy = oldProxy;
        }
    }

    [Fact]
    public async Task Wrong_credential_never_reaches_a_real_loopback_listener()
    {
        using var endpoint = new LocalEndpoint();
        SetEndpoint(endpoint.BaseAddress);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var response = endpoint.RespondAsync(HttpStatusCode.OK, null, timeout.Token);
        try
        {
            await Assert.ThrowsAsync<CliCommandException>(async () =>
            {
                using var provider = new SeedProvider("hetzner", OtherCredential);
                await provider.GetAccountIdentityAsync(timeout.Token);
            });
            Assert.False(response.IsCompleted);
        }
        finally
        {
            timeout.Cancel();
            try { await response; }
            catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task Loopback_redirect_is_not_followed_even_to_another_loopback_port()
    {
        using var endpoint = new LocalEndpoint();
        using var redirectTarget = new LocalEndpoint();
        SetEndpoint(endpoint.BaseAddress);
        if (!SimulatorBuild)
        {
            Assert.Throws<CliCommandException>(() => new SeedProvider("hetzner", Token));
            Assert.False(endpoint.HasPendingRequest);
            Assert.False(redirectTarget.HasPendingRequest);
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var redirect = endpoint.RespondAsync(HttpStatusCode.Redirect, redirectTarget.BaseAddress + "servers", timeout.Token);
        var target = redirectTarget.RespondAsync(HttpStatusCode.OK, null, timeout.Token);
        try
        {
            using var provider = new SeedProvider("hetzner", Token);
            var error = await Assert.ThrowsAsync<CliCommandException>(() => provider.GetAccountIdentityAsync(timeout.Token));
            Assert.Contains("HTTP 302", error.Message);
            Assert.Contains(await redirect, line => line.Equals("Authorization: Bearer " + Token, StringComparison.OrdinalIgnoreCase));
            Assert.False(target.IsCompleted);
        }
        finally
        {
            timeout.Cancel();
            try { await target; }
            catch (OperationCanceledException) { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Portable_seed_displays_actionable_override_errors_without_sending_or_printing_credentials(bool wrongCredential)
    {
        using var endpoint = new LocalEndpoint();
        SetEndpoint(SimulatorBuild && !wrongCredential ? endpoint.BaseAddress + "?bad=value" : endpoint.BaseAddress);
        home = Path.GetFullPath(Path.Combine(".local", "artifacts", "cli-468-tests", Guid.NewGuid().ToString("N")));
        SeedFiles.Directory(home);
        var configPath = Path.Combine(home, "config.json");
        var reportPath = Path.Combine(home, "report.json");
        var config = new SeedPortableConfig
        {
            SchemaVersion = 1, SeedId = Operation, Provider = "hetzner", ProviderAccount = "hetzner-project:simulator",
            ProviderCredential = wrongCredential ? OtherCredential : Token, Region = "region", Size = "size", Domain = "cloud.example.com",
            AppDomain = "apps.example.com", ServerVersion = "server-v1.2.3"
        };
        SeedFiles.WriteNew(configPath, JsonSerializer.SerializeToUtf8Bytes(config, SeedJournal.Json));
        var environment = CliEnvironment.ForTests("", home);
        var tokens = new TokenStore(environment);
        var console = new CaptureConsole();
        using var instanceHttp = new HttpClient(new CaptureHandler());
        var application = new CliApplication(console, environment, tokens, new SelfrunApiClient(environment, tokens, instanceHttp));

        var exit = await application.RunAsync(["seed", "check", "--config", configPath, "--report", reportPath], default);

        Assert.Equal(12, exit);
        var expected = !SimulatorBuild ? "disabled in this CLI build"
            : wrongCredential ? "exact synthetic credential" : "literal loopback";
        Assert.Contains(console.Errors, message => message.Contains(expected, StringComparison.Ordinal));
        Assert.DoesNotContain(config.ProviderCredential!, string.Join("\n", console.Errors));
        Assert.DoesNotContain(config.ProviderCredential!, File.ReadAllText(reportPath));
        Assert.False(endpoint.HasPendingRequest);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public readonly List<(Uri Uri, string? Scheme, string? Credential)> Requests = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.Scheme, request.Headers.Authorization?.Parameter));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { servers = Array.Empty<object>(), account = new { uuid = "user", email = "synthetic@example.invalid" } })
            });
        }
    }

    private sealed class CaptureConsole(string? hiddenCredential = null) : IConsole
    {
        private int credentialOffset;
        public readonly List<string> Errors = [];
        public bool SupportsAnsi => false;
        public void Write(string message) { }
        public void WriteLine(string message = "") { }
        public void WriteError(string message) => Errors.Add(message);
        public string? ReadLine() => throw new InvalidOperationException("No prompts.");
        public ConsoleKeyInfo ReadKey(bool intercept)
        {
            Assert.True(intercept);
            if (hiddenCredential is null || credentialOffset > hiddenCredential.Length)
                throw new InvalidOperationException("No prompts.");
            if (credentialOffset == hiddenCredential.Length)
            {
                credentialOffset++;
                return new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
            }
            return new ConsoleKeyInfo(hiddenCredential[credentialOffset++], ConsoleKey.A, false, false, false);
        }
    }

    private sealed class LocalEndpoint : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);

        public LocalEndpoint() => listener.Start();
        public string BaseAddress => $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/v1/";
        public bool HasPendingRequest => listener.Pending();
        public void Dispose() => listener.Stop();

        public async Task<string[]> RespondAsync(HttpStatusCode status, string? location, CancellationToken ct)
        {
            using var connection = await listener.AcceptTcpClientAsync(ct);
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var lines = new List<string>();
            while (await reader.ReadLineAsync(ct) is { Length: > 0 } line) lines.Add(line);
            var body = status == HttpStatusCode.OK ? """{"servers":[]}""" : "";
            var response = $"HTTP/1.1 {(int)status} {status}\r\nContent-Type: application/json\r\n"
                + $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n"
                + (location is null ? "" : $"Location: {location}\r\n") + "\r\n" + body;
            await stream.WriteAsync(Encoding.UTF8.GetBytes(response), ct);
            return lines.ToArray();
        }
    }
}
