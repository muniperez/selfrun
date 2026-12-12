// SPDX-License-Identifier: MPL-2.0
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Selfrun.Cli;
using Selfrun.Cli.Api;
using Selfrun.Cli.Auth;
using Selfrun.Cli.Commands;

namespace Selfrun.Tests;

public sealed class CliManagedDnsTests : IDisposable
{
    private const string Token = "synthetic-cloudflare-token-602";
    private const string ZoneId = "0123456789abcdef0123456789abcdef";
    private readonly string directory = Path.GetFullPath(Path.Combine(".local", "artifacts", "managed-dns-tests-" + Guid.NewGuid().ToString("N")));

    public CliManagedDnsTests()
    {
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose() => Directory.Delete(directory, true);

    [Fact]
    public async Task Set_reads_hidden_prompt_and_passes_current_revision_without_printing_token()
    {
        var handler = new Handler(Stored(revision: 7));
        var console = new FakeConsole { Keys = new Queue<char>(Token + "\r") };
        Assert.Equal(CliExitCodes.Success, await Run(handler, console, "instance", "dns", "set", "--zone-id", ZoneId));

        Assert.Equal(["GET /api/instance/managed-dns", "PUT /api/instance/managed-dns"], handler.Requests);
        var body = handler.PutBody!.RootElement;
        Assert.Equal(ZoneId, body.GetProperty("zoneId").GetString());
        Assert.Equal(Token, body.GetProperty("apiToken").GetString());
        Assert.Equal(7, body.GetProperty("revision").GetInt64());
        Assert.Contains("Managed DNS credential rotated.", console.Output);
        Assert.Contains("Cloudflare API token (hidden)", console.Output);
        Assert.DoesNotContain(Token, console.Output);
    }

    [Fact]
    public async Task Set_reads_protected_token_file_and_sends_null_revision_when_nothing_is_stored()
    {
        var path = Path.Combine(directory, "token");
        await File.WriteAllTextAsync(path, Token + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var handler = new Handler(NotConfigured());
        var console = new FakeConsole();
        Assert.Equal(CliExitCodes.Success, await Run(handler, console, "instance", "dns", "set", "--zone-id", ZoneId, "--token-file", path, "--json"));

        var body = handler.PutBody!.RootElement;
        Assert.Equal(Token, body.GetProperty("apiToken").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("revision").ValueKind);
        using var output = JsonDocument.Parse(console.Lines.Single());
        Assert.Equal("stored", output.RootElement.GetProperty("source").GetString());
        Assert.DoesNotContain(Token, console.Output);
    }

    [Fact]
    public async Task Set_reads_one_line_of_stdin()
    {
        var handler = new Handler(NotConfigured());
        var console = new FakeConsole { Redirected = true, Input = new Queue<string?>([Token]) };
        Assert.Equal(CliExitCodes.Success, await Run(handler, console, "instance", "dns", "set", "--zone-id", ZoneId, "--token-stdin"));

        Assert.Equal(Token, handler.PutBody!.RootElement.GetProperty("apiToken").GetString());
        Assert.Contains("Managed DNS credential saved.", console.Output);
        Assert.DoesNotContain(Token, console.Output);
    }

    [Theory]
    [InlineData("--token")]
    [InlineData("--token=")]
    [InlineData("--api-token")]
    public async Task Set_rejects_token_arguments_without_echoing_them(string option)
    {
        var handler = new Handler(NotConfigured());
        var console = new FakeConsole();
        string[] args = option.EndsWith('=')
            ? ["instance", "dns", "set", "--zone-id", ZoneId, option + Token]
            : ["instance", "dns", "set", "--zone-id", ZoneId, option, Token];
        Assert.Equal(CliExitCodes.ValidationError, await Run(handler, console, args));
        Assert.Empty(handler.Requests);
        Assert.DoesNotContain(Token, console.Output);
    }

    [Theory]
    [InlineData(400, "managed_dns_invalid", CliExitCodes.ValidationError)]
    [InlineData(409, "revision_conflict", CliExitCodes.ValidationError)]
    [InlineData(503, "managed_dns_validation_unavailable", CliExitCodes.NetworkOrApiUnavailable)]
    [InlineData(503, "managed_dns_credentials_unavailable", CliExitCodes.NetworkOrApiUnavailable)]
    public async Task Set_renders_api_error_codes_and_redacts_token(int status, string code, int exitCode)
    {
        var handler = new Handler(Stored(revision: 3)) { PutError = (status, code, $"Rejected {Token}.") };
        var console = new FakeConsole { Redirected = true, Input = new Queue<string?>([Token]) };
        Assert.Equal(exitCode, await Run(handler, console, "instance", "dns", "set", "--zone-id", ZoneId));
        Assert.Contains($"API error ({code})", console.Output);
        Assert.Contains("[redacted]", console.Output);
        Assert.DoesNotContain(Token, console.Output);
    }

    [Fact]
    public async Task Status_and_validate_render_metadata()
    {
        var handler = new Handler(Stored(revision: 2));
        var console = new FakeConsole();
        Assert.Equal(CliExitCodes.Success, await Run(handler, console, "instance", "dns", "status"));
        Assert.Equal(CliExitCodes.Success, await Run(handler, console, "instance", "dns", "validate"));
        Assert.Equal(["GET /api/instance/managed-dns", "POST /api/instance/managed-dns/validate"], handler.Requests);
        Assert.Contains("Zone: example.com (" + ZoneId + ")", console.Output);
        Assert.Contains("Revision: 2", console.Output);
        Assert.Contains("Managed DNS credential is valid.", console.Output);
    }

    [Fact]
    public async Task Remove_requires_confirmation_or_yes()
    {
        var handler = new Handler(Stored(revision: 1));
        var redirected = new FakeConsole { Redirected = true };
        Assert.Equal(CliExitCodes.ValidationError, await Run(handler, redirected, "instance", "dns", "remove"));
        var declined = new FakeConsole { Input = new Queue<string?>(["n"]) };
        Assert.Equal(CliExitCodes.Success, await Run(handler, declined, "instance", "dns", "remove"));
        Assert.Contains("removal canceled", declined.Output);
        Assert.Empty(handler.Requests);

        var confirmed = new FakeConsole { Input = new Queue<string?>(["yes"]) };
        Assert.Equal(CliExitCodes.Success, await Run(handler, confirmed, "instance", "dns", "remove"));
        Assert.Equal(CliExitCodes.Success, await Run(handler, new FakeConsole { Redirected = true }, "instance", "dns", "remove", "--yes"));
        Assert.Equal(["DELETE /api/instance/managed-dns", "DELETE /api/instance/managed-dns"], handler.Requests);
    }

    [Fact]
    public async Task Remove_reports_in_use_code()
    {
        var handler = new Handler(Stored(revision: 1)) { DeleteError = (409, "managed_dns_in_use", "Sleep-enabled environments depend on managed DNS.") };
        var console = new FakeConsole();
        Assert.Equal(CliExitCodes.ValidationError, await Run(handler, console, "instance", "dns", "remove", "--yes"));
        Assert.Contains("API error (managed_dns_in_use)", console.Output);
    }

    private async Task<int> Run(Handler handler, FakeConsole console, params string[] args)
    {
        var environment = CliEnvironment.ForTests("https://api.example", directory);
        var tokens = new TokenStore(environment);
        tokens.SaveToken("synthetic-api-token");
        var application = new CliApplication(console, environment, tokens, new SelfrunApiClient(environment, tokens, new HttpClient(handler)));
        return await application.RunAsync(args, default);
    }

    private static object Stored(long revision) => new
    {
        configured = true, provider = "cloudflare", zoneId = ZoneId, zoneName = "example.com", source = "stored",
        validationStatus = "valid", lastValidatedAt = DateTimeOffset.Parse("2026-12-01T00:00:00Z"), revision
    };

    private static object NotConfigured() => new
    {
        configured = false, provider = "cloudflare", zoneId = (string?)null, zoneName = (string?)null, source = "none",
        validationStatus = (string?)null, lastValidatedAt = (DateTimeOffset?)null, revision = (long?)null
    };

    private sealed class Handler(object status) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public JsonDocument? PutBody { get; private set; }
        public (int Status, string Code, string Message)? PutError { get; init; }
        public (int Status, string Code, string Message)? DeleteError { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            if (request.Method == HttpMethod.Put)
            {
                PutBody = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                if (PutError is { } put) return Error(put);
                return Ok(new
                {
                    configured = true, provider = "cloudflare", zoneId = ZoneId, zoneName = "example.com", source = "stored",
                    validationStatus = "valid", lastValidatedAt = DateTimeOffset.Parse("2026-12-02T00:00:00Z"), revision = 8
                });
            }
            if (request.Method == HttpMethod.Delete)
                return DeleteError is { } delete ? Error(delete) : new HttpResponseMessage(HttpStatusCode.NoContent);
            return Ok(status);
        }

        private static HttpResponseMessage Ok(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

        private static HttpResponseMessage Error((int Status, string Code, string Message) error) =>
            new((HttpStatusCode)error.Status) { Content = JsonContent.Create(new { error = new { code = error.Code, message = error.Message } }) };
    }

    private sealed class FakeConsole : IConsole
    {
        public List<string> Lines { get; } = [];
        public Queue<char> Keys { get; init; } = new();
        public Queue<string?> Input { get; init; } = new();
        public bool Redirected { get; init; }
        public string Output => string.Join('\n', Lines);
        public bool SupportsAnsi => false;
        public bool IsInputRedirected => Redirected;
        public void Write(string message) => Lines.Add(message);
        public void WriteLine(string message = "") => Lines.Add(message);
        public void WriteError(string message) => Lines.Add(message);
        public string? ReadLine() => Input.Count > 0 ? Input.Dequeue() : null;

        public ConsoleKeyInfo ReadKey(bool intercept)
        {
            var c = Keys.Dequeue();
            return c == '\r' ? new ConsoleKeyInfo(c, ConsoleKey.Enter, false, false, false) : new ConsoleKeyInfo(c, ConsoleKey.A, false, false, false);
        }
    }
}
