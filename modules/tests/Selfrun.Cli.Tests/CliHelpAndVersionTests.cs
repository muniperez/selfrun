// SPDX-License-Identifier: MPL-2.0

using Selfrun.Cli;
using Selfrun.Cli.Api;
using Selfrun.Cli.Auth;
using Selfrun.Cli.Commands;

namespace Selfrun.Tests;

public sealed class CliHelpAndVersionTests
{
    private static (CliApplication app, TestConsole console) CreateApp()
    {
        var directory = Directory.CreateTempSubdirectory("selfrun-cli-help-test-");
        var console = new TestConsole();
        var environment = CliEnvironment.ForTests("https://api.example", directory.FullName);
        var tokens = new TokenStore(environment);
        var client = new SelfrunApiClient(environment, tokens);
        var app = new CliApplication(console, environment, tokens, client);
        return (app, console);
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("-v")]
    [InlineData("version")]
    public async Task Version_flags_and_command_show_version_straight_away(string arg)
    {
        var (app, console) = CreateApp();

        var exitCode = await app.RunAsync([arg], CancellationToken.None);

        Assert.Equal(CliExitCodes.Success, exitCode);
        var lines = console.Output.Trim().Split('\n', StringSplitOptions.TrimEntries);
        Assert.Equal($"selfrun version {CliApplication.GetVersion()}", lines[0]);
        Assert.InRange(lines.Length, 1, 2);
        if (lines.Length == 2)
        {
            Assert.Matches("^source [0-9a-f]{40}$", lines[1]);
        }
    }

    [Theory]
    [InlineData("help")]
    [InlineData("--help")]
    [InlineData("-h")]
    public async Task Help_shows_version_and_commands(string arg)
    {
        var (app, console) = CreateApp();

        var exitCode = await app.RunAsync([arg], CancellationToken.None);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains($"Selfrun CLI version {CliApplication.GetVersion()}", console.Output);
        Assert.Contains("Usage:", console.Output);
        Assert.Contains("deploy", console.Output);
        Assert.Contains("status", console.Output);
        Assert.Contains("logs", console.Output);
        Assert.Contains("-v, --version", console.Output);
        Assert.Contains("-h, --help", console.Output);
    }

    [Fact]
    public async Task Empty_args_shows_general_help()
    {
        var (app, console) = CreateApp();

        var exitCode = await app.RunAsync([], CancellationToken.None);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains($"Selfrun CLI version {CliApplication.GetVersion()}", console.Output);
        Assert.Contains("Usage:", console.Output);
    }

    [Theory]
    [InlineData("help", "deploy")]
    [InlineData("deploy", "--help")]
    [InlineData("deploy", "-h")]
    public async Task Deploy_help_shows_deploy_details(params string[] args)
    {
        var (app, console) = CreateApp();

        var exitCode = await app.RunAsync(args, CancellationToken.None);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains("Deploy services to Selfrun", console.Output);
        Assert.Contains("selfrun deploy [service ...]", console.Output);
        Assert.Contains("selfrun deploy all", console.Output);
        Assert.Contains("selfrun deploy branch", console.Output);
        Assert.Contains("--no-publish", console.Output);
    }

    [Theory]
    [InlineData("help", "status")]
    [InlineData("status", "--help")]
    public async Task Status_help_shows_status_details(params string[] args)
    {
        var (app, console) = CreateApp();

        var exitCode = await app.RunAsync(args, CancellationToken.None);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains("Show deployment status and service URLs", console.Output);
        Assert.Contains("--watch", console.Output);
    }

    [Theory]
    [InlineData("help", "logs")]
    [InlineData("logs", "--help")]
    public async Task Logs_help_shows_logs_details(params string[] args)
    {
        var (app, console) = CreateApp();

        var exitCode = await app.RunAsync(args, CancellationToken.None);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains("View and tail logs for an application or deployment", console.Output);
        Assert.Contains("--tail", console.Output);
        Assert.Contains("--since", console.Output);
    }

    [Fact]
    public async Task Help_unknown_command_returns_validation_error()
    {
        var (app, console) = CreateApp();

        var exitCode = await app.RunAsync(["help", "invalid-cmd"], CancellationToken.None);

        Assert.Equal(CliExitCodes.ValidationError, exitCode);
        Assert.Contains("Unknown command 'invalid-cmd'.", console.Error);
    }

    [Fact]
    public async Task Seed_help_explains_that_the_standard_build_does_not_carry_local_test_source()
    {
        var (app, console) = CreateApp();

        Assert.Equal(CliExitCodes.Success, await app.RunAsync(["help", "seed"], CancellationToken.None));
        Assert.Contains("No embedded TEST source in this build.", console.Output);
    }

    [Fact]
    public async Task Seed_help_lists_simulator_options_only_in_simulator_builds()
    {
        var (app, console) = CreateApp();

        Assert.Equal(CliExitCodes.Success, await app.RunAsync(["help", "seed"], CancellationToken.None));
#if SELFRUN_VPS_SIMULATOR
        Assert.Contains("VPS SIMULATOR build only", console.Output);
        Assert.Contains("--test-hetzner-api", console.Output);
#else
        Assert.DoesNotContain("SIMULATOR", console.Output);
        Assert.DoesNotContain("--test-", console.Output);
        Assert.DoesNotContain("--vps-simulator-ipv4", console.Output);
#endif
    }

    [Fact]
    public void GetVersion_returns_valid_version_string()
    {
        var version = CliApplication.GetVersion();

        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.NotEqual("0.0.0", version);
    }

    [Fact]
    public async Task General_help_excludes_extracted_workspaces_command_and_preserves_app_hosting_commands()
    {
        var (app, console) = CreateApp();

        var exitCode = await app.RunAsync(["--help"], CancellationToken.None);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.DoesNotContain("workspaces", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("init", console.Output);
        Assert.Contains("deploy", console.Output);
        Assert.Contains("apps", console.Output);
        Assert.Contains("plans", console.Output);
        Assert.Contains("providers", console.Output);
        Assert.Contains("github", console.Output);
        Assert.Contains("seed", console.Output);
    }

    [Theory]
    [InlineData("workspaces")]
    [InlineData("workspaces", "list")]
    [InlineData("help", "workspaces")]
    public async Task Extracted_workspaces_commands_return_unknown_command_validation_error(params string[] args)
    {
        var (app, console) = CreateApp();

        var exitCode = await app.RunAsync(args, CancellationToken.None);

        Assert.Equal(CliExitCodes.ValidationError, exitCode);
        Assert.Contains("Unknown command 'workspaces'", console.Error);
    }

    private sealed class TestConsole : IConsole
    {
        public bool SupportsAnsi => false;
        public string Output { get; private set; } = "";
        public string Error { get; private set; } = "";
        public void Write(string message) => Output += message;
        public void WriteLine(string message = "") => Output += message + Environment.NewLine;
        public void WriteError(string message) => Error += message + Environment.NewLine;
        public string? ReadLine() => throw new InvalidOperationException();
        public ConsoleKeyInfo ReadKey(bool intercept) => throw new InvalidOperationException();
    }
}
