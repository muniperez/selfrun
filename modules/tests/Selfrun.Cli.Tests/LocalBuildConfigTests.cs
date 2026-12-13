// SPDX-License-Identifier: MPL-2.0

using System.Diagnostics;
using Selfrun.Cli;
using Selfrun.Cli.Api;
using Selfrun.Cli.Auth;
using Selfrun.Cli.Commands;
using Selfrun.Cli.Config;
using Selfrun.Common.Contracts;

namespace Selfrun.Tests;

public sealed class LocalBuildConfigTests
{
    [Theory]
    [InlineData(null, "source")]
    [InlineData("source", "source")]
    [InlineData("local", "local")]
    public void External_image_mode_roundtrips_without_building(string? value, string expected)
    {
        var result = Parse(value);
        Assert.True(result.IsValid);
        Assert.Equal(expected, result.Config!.Services["api"].BuildMode);
        var yaml = SelfrunConfigWriter.Write(result.Config);
        var roundtrip = SelfrunConfigLoader.Parse(yaml.Split('\n'));
        Assert.True(roundtrip.IsValid);
        Assert.Equal(expected, roundtrip.Config!.Services["api"].BuildMode);
        if (expected == ServiceBuildModes.Source) { Assert.DoesNotContain("buildMode:", yaml); }
    }

    [Theory]
    [InlineData(null, "local")]
    [InlineData("local", "local")]
    [InlineData("source", "source")]
    public void Source_services_default_to_local_and_preserve_explicit_source(string? mode, string expected)
    {
        var lines = new List<string>
        {
            "app: demo", "appId: app_demo", "services:", "  api:",
            "    sourcePath: .", "    port: 8080", "    public: true", "    path: /", "    healthPath: /health"
        };
        if (mode is not null) { lines.Add($"    buildMode: {mode}"); }
        var result = SelfrunConfigLoader.Parse(lines);
        Assert.True(result.IsValid);
        Assert.Equal(expected, result.Config!.Services["api"].BuildMode);
        var yaml = SelfrunConfigWriter.Write(result.Config);
        Assert.Equal(expected, SelfrunConfigLoader.Parse(yaml.Split('\n')).Config!.Services["api"].BuildMode);
        if (expected == "local") { Assert.DoesNotContain("buildMode:", yaml); }
        else { Assert.Contains("buildMode: source", yaml); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("LOCAL")]
    [InlineData("remote")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void Invalid_modes_are_rejected_instead_of_defaulting(string value)
    {
        var result = Parse(value);
        Assert.False(result.IsValid);
        Assert.Contains(result.Diagnostics, x => x.Field == "services.api.buildMode");
    }

    [Fact]
    public void Configured_build_jobs_round_trip()
    {
        var yaml = "buildJobs: 5\n" + SelfrunConfigWriter.Write(Parse(null).Config!);
        var parsed = SelfrunConfigLoader.Parse(yaml.Split('\n'));
        Assert.True(parsed.IsValid);
        Assert.Equal(5, parsed.Config!.BuildJobs);
        Assert.Contains("buildJobs: 5", SelfrunConfigWriter.Write(parsed.Config));
    }

    [Theory]
    [InlineData(null, "auto")]
    [InlineData("direct", "direct")]
    [InlineData("relay", "relay")]
    public void Image_transport_round_trips_with_auto_default(string? value, string expected)
    {
        var lines = new List<string>
        {
            "app: demo", "appId: app_demo", "services:", "  api:",
            "    sourcePath: .", "    port: 8080", "    public: true", "    path: /", "    healthPath: /health"
        };
        if (value is not null) { lines.Add($"    imageTransport: {value}"); }
        var parsed = SelfrunConfigLoader.Parse(lines);
        Assert.True(parsed.IsValid, string.Join(';', parsed.Diagnostics));
        Assert.Equal(expected, parsed.Config!.Services["api"].ImageTransport);
        var yaml = SelfrunConfigWriter.Write(parsed.Config);
        Assert.Equal(expected, SelfrunConfigLoader.Parse(yaml.Split('\n')).Config!.Services["api"].ImageTransport);
        if (expected == "auto") { Assert.DoesNotContain("imageTransport:", yaml); }
        else { Assert.Contains($"imageTransport: {expected}", yaml); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("AUTO")]
    [InlineData("remote")]
    [InlineData("[]")]
    public void Invalid_image_transport_is_rejected(string value)
    {
        var lines = new List<string>
        {
            "app: demo", "appId: app_demo", "services:", "  api:",
            "    image: example:1", "    port: 8080", "    public: true", "    path: /", "    healthPath: /health",
            $"    imageTransport: {value}"
        };
        var parsed = SelfrunConfigLoader.Parse(lines);
        Assert.False(parsed.IsValid);
        Assert.Contains(parsed.Diagnostics, item => item.Field == "services.api.imageTransport");
    }

    [Fact]
    public void Auto_transport_uses_advertisement_and_defaults_to_direct_for_legacy_servers()
    {
        Assert.Equal(ImageTransportModes.Direct, ImageTransportModes.Resolve(ImageTransportModes.Auto, null));
        Assert.Equal(ImageTransportModes.Direct, ImageTransportModes.Resolve(ImageTransportModes.Auto, ["direct"]));
        Assert.Equal(ImageTransportModes.Relay, ImageTransportModes.Resolve(ImageTransportModes.Auto, ["direct", "relay"]));
        Assert.Equal(ImageTransportModes.Direct, ImageTransportModes.Resolve(ImageTransportModes.Direct, ["direct", "relay"]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("11")]
    [InlineData("many")]
    public void Invalid_build_jobs_are_rejected(string value)
    {
        var yaml = $"buildJobs: {value}\n" + SelfrunConfigWriter.Write(Parse(null).Config!);
        var parsed = SelfrunConfigLoader.Parse(yaml.Split('\n'));
        Assert.False(parsed.IsValid);
        Assert.Contains(parsed.Diagnostics, diagnostic => diagnostic.Field == "buildJobs");
    }

    [Fact]
    public void Override_values_are_never_interpreted_as_service_names()
    {
        Assert.Equal(["api"], CliApplication.DeployServiceNamesFromArgs(["api", "--build-mode", "local"]));
        Assert.Equal(["api"], CliApplication.DeployServiceNamesFromArgs(["--build-mode=local", "api"]));
        Assert.Equal(["api"], CliApplication.DeployServiceNamesFromArgs(["api", "--build-jobs", "5"]));
        Assert.Equal(["api"], CliApplication.DeployServiceNamesFromArgs(["--build-jobs=5", "api"]));
        Assert.Equal(["api"], CliApplication.DeployServiceNamesFromArgs(["api", "--image-transport", "relay"]));
        Assert.Equal(["api"], CliApplication.DeployServiceNamesFromArgs(["--upload-concurrency=8", "api"]));
    }

    [Theory]
    [InlineData(null, "--build-mode remote")]
    [InlineData(null, "--build-mode")]
    [InlineData(null, "--no-publish --build-mode local")]
    [InlineData(null, "--build-jobs")]
    [InlineData(null, "--build-jobs 0")]
    [InlineData(null, "--build-jobs 11")]
    [InlineData(null, "--no-publish --build-jobs 2")]
    [InlineData(null, "--build-mode source --build-jobs 2")]
    [InlineData(null, "--image-transport remote")]
    [InlineData(null, "--image-transport")]
    [InlineData(null, "--upload-concurrency 0")]
    [InlineData(null, "--upload-concurrency 33")]
    public async Task Invalid_override_never_contacts_api(string? configuredMode, string options)
    {
        var directory = Directory.CreateTempSubdirectory("selfrun-local-build-");
        try
        {
            var config = Parse(configuredMode).Config!;
            var path = Path.Combine(directory.FullName, "selfrun.yml");
            await File.WriteAllTextAsync(path, SelfrunConfigWriter.Write(config));
            var environment = CliEnvironment.ForTests("https://example.invalid", directory.FullName);
            var tokens = new TokenStore(environment);
            tokens.SaveToken("test");
            var handler = new NoNetwork();
            using var http = new HttpClient(handler);
            var console = new TestConsole();
            var application = new CliApplication(console, environment, tokens, new SelfrunApiClient(environment, tokens, http));
            var args = new[] { "deploy", "--config", path }.Concat(options.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray();
            Assert.Equal(CliExitCodes.ValidationError, await application.RunAsync(args, default));
            Assert.Equal(0, handler.Calls);
            Assert.True(console.Output.Contains(ImagePublicationErrors.Unavailable) || console.Output.Contains("Usage error"), console.Output);
            Assert.False(File.Exists(Path.Combine(directory.FullName, "Dockerfile")));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task Default_local_mode_refuses_unsupported_api_without_uploading_source()
    {
        var directory = Directory.CreateTempSubdirectory("selfrun-default-local-");
        try
        {
            var path = Path.Combine(directory.FullName, "selfrun.yml");
            await File.WriteAllTextAsync(path, """
                app: demo
                appId: app_demo
                services:
                  api:
                    sourcePath: .
                    port: 8080
                    public: true
                    path: /
                    healthPath: /health
                """);
            var environment = CliEnvironment.ForTests("https://example.invalid", directory.FullName);
            var tokens = new TokenStore(environment);
            tokens.SaveToken("test");
            var handler = new UnsupportedRegistryApi();
            using var http = new HttpClient(handler);
            var console = new TestConsole();
            var application = new CliApplication(console, environment, tokens, new SelfrunApiClient(environment, tokens, http));
            Assert.Equal(CliExitCodes.ValidationError, await application.RunAsync(["deploy", "--config", path], default));
            Assert.Contains("local_build_unavailable", console.Output);
            Assert.Contains("--build-mode source", console.Output);
            Assert.Contains("buildMode: source", console.Output);
            Assert.Contains("Nothing has been uploaded", console.Output);
            Assert.Equal(["GET /api/me", "GET /api/apps/app_demo", "GET /api/environments/app_demo", "GET /api/environments/app_demo/image-build-target"], handler.Requests);
            Assert.False(File.Exists(Path.Combine(directory.FullName, "Dockerfile")));
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("config")]
    [InlineData("flag")]
    public async Task Explicit_relay_without_advertisement_fails_before_preflight_or_admission(string selection)
    {
        var directory = Directory.CreateTempSubdirectory("selfrun-relay-preflight-");
        try
        {
            RunGit(directory.FullName, "init", "--quiet");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "Dockerfile"), "FROM scratch");
            var yaml = $$"""
                app: demo
                appId: app_demo
                services:
                  api:
                    sourcePath: {{directory.FullName}}
                    port: 8080
                    public: true
                    path: /
                    healthPath: /health
                """;
            if (selection == "config") { yaml = yaml.Replace($"sourcePath: {directory.FullName}", $"sourcePath: {directory.FullName}\n    imageTransport: relay", StringComparison.Ordinal); }
            var path = Path.Combine(directory.FullName, "selfrun.yml");
            await File.WriteAllTextAsync(path, yaml);
            var environment = CliEnvironment.ForTests("https://example.invalid", directory.FullName);
            var tokens = new TokenStore(environment);
            tokens.SaveToken("test");
            var handler = new LegacyImageTargetApi();
            using var http = new HttpClient(handler);
            var console = new TestConsole();
            var application = new CliApplication(console, environment, tokens, new SelfrunApiClient(environment, tokens, http));
            var args = new List<string> { "deploy", "--config", path };
            if (selection == "flag") { args.AddRange(["--image-transport", "relay"]); }

            Assert.Equal(CliExitCodes.ValidationError, await application.RunAsync(args.ToArray(), default));
            Assert.Contains("--image-transport direct", console.Output);
            Assert.Equal([
                "GET /api/me",
                "GET /api/apps/app_demo",
                "GET /api/environments/app_demo",
                "GET /api/environments/app_demo/image-build-target",
                "GET /api/domains/services"
            ], handler.Requests);
            Assert.Equal("FROM scratch", await File.ReadAllTextAsync(Path.Combine(directory.FullName, "Dockerfile")));
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(@"C:\apps\demo")]
    [InlineData(@"C:\work spaces\demo")]
    [InlineData("/apps/a\"quoted\" folder")]
    public void Config_writer_preserves_paths_requiring_yaml_escaping(string sourcePath)
    {
        var config = Parse(null).Config! with
        {
            Assets = new Dictionary<string, SelfrunAssetConfig>
            { ["cli"] = new(sourcePath, "Dockerfile", "/cli-releases") }
        };
        var parsed = SelfrunConfigLoader.Parse(SelfrunConfigWriter.Write(config).Split('\n'));
        Assert.True(parsed.IsValid, string.Join(';', parsed.Diagnostics));
        Assert.Equal(sourcePath, parsed.Config!.Assets["cli"].SourcePath);
    }

    [Fact]
    public async Task Asset_publication_still_packages_source_without_local_image_preflight()
    {
        var directory = Directory.CreateTempSubdirectory("selfrun-asset-source-");
        try
        {
            var config = Parse(null).Config! with
            {
                Assets = new Dictionary<string, SelfrunAssetConfig>
                { ["cli"] = new(directory.FullName, "Dockerfile", "/cli-releases") }
            };
            var path = Path.Combine(directory.FullName, "selfrun.yml");
            await File.WriteAllTextAsync(path, SelfrunConfigWriter.Write(config));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "Dockerfile"), "FROM scratch");
            var environment = CliEnvironment.ForTests("https://example.invalid", directory.FullName);
            var tokens = new TokenStore(environment);
            tokens.SaveToken("test");
            var handler = new UnsupportedRegistryApi();
            using var http = new HttpClient(handler);
            var console = new TestConsole();
            var application = new CliApplication(console, environment, tokens, new SelfrunApiClient(environment, tokens, http));
            Assert.NotEqual(CliExitCodes.Success, await application.RunAsync(["assets", "publish", "cli", "--config", path], default));
            Assert.True(handler.Requests.SequenceEqual(["GET /api/apps/app_demo", "GET /api/environments/app_demo", "POST /api/artifacts"]), console.Output);
            Assert.DoesNotContain("Local build requires", console.Output);
        }
        finally { directory.Delete(true); }
    }

    private sealed class UnsupportedRegistryApi : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add($"{request.Method} {path}");
            var json = path switch
            {
                "/api/me" => """{"id":"user","organizations":[{"id":"org","name":"Org","slug":"org","role":"owner"}]}""",
                "/api/apps/app_demo" => System.Text.Json.JsonSerializer.Serialize(CliApiFixtures.Application("app_demo", "org", "app_demo")),
                "/api/environments/app_demo" => """{"id":"app_demo","applicationId":"app_demo","organizationId":"org","name":"Demo","slug":"demo","plan":"p0","branches":[]}""",
                "/api/environments/app_demo/image-build-target" => null,
                "/api/artifacts" => null,
                _ => throw new InvalidOperationException($"Unexpected request: {request.Method} {path}")
            };
            return Task.FromResult(new HttpResponseMessage(json is null ? System.Net.HttpStatusCode.NotFound : System.Net.HttpStatusCode.OK)
            { Content = new StringContent(json ?? """{"error":{"code":"not_found","message":"Not found"}}""", System.Text.Encoding.UTF8, "application/json") });
        }
    }

    private sealed class LegacyImageTargetApi : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add($"{request.Method} {path}");
            var json = path switch
            {
                "/api/me" => """{"id":"user","organizations":[{"id":"org","name":"Org","slug":"org","role":"owner"}]}""",
                "/api/apps/app_demo" => System.Text.Json.JsonSerializer.Serialize(CliApiFixtures.Application("app_demo", "org", "app_demo")),
                "/api/environments/app_demo" => """{"id":"app_demo","applicationId":"app_demo","organizationId":"org","name":"Demo","slug":"demo","plan":"p0","branches":[]}""",
                "/api/environments/app_demo/image-build-target" => """{"version":"target-v1","platform":"linux/amd64"}""",
                "/api/domains/services" => "[]",
                _ => throw new InvalidOperationException($"Unexpected request: {request.Method} {path}")
            };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    private static ConfigLoadResult Parse(string? value)
    {
        var lines = new List<string>
        {
            "app: demo", "appId: app_demo", "services:", "  api:",
            "    image: example:1", "    port: 8080", "    public: true", "    path: /", "    healthPath: /health"
        };
        if (value is not null) { lines.Add($"    buildMode: {value}"); }
        return SelfrunConfigLoader.Parse(lines);
    }

    private static void RunGit(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) { start.ArgumentList.Add(argument); }
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("Local build gate must run before network activity.");
        }
    }

    private sealed class TestConsole : IConsole
    {
        public bool SupportsAnsi => false;
        public string Output { get; private set; } = "";
        public void Write(string message) => Output += message;
        public void WriteLine(string message = "") => Output += message + "\n";
        public void WriteError(string message) => Output += message + "\n";
        public string? ReadLine() => throw new InvalidOperationException();
        public ConsoleKeyInfo ReadKey(bool intercept) => throw new InvalidOperationException();
    }
}
