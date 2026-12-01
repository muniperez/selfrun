// SPDX-License-Identifier: MPL-2.0
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Selfrun.Cli;
using Selfrun.Cli.Api;
using Selfrun.Cli.Auth;
using Selfrun.Cli.Commands;

namespace Selfrun.Tests;

public sealed class CliSleepingEnvironmentTests
{
    [Theory]
    [InlineData("30m", 30)]
    [InlineData("72h", 4_320)]
    [InlineData("30d", 43_200)]
    public void Sleep_duration_parser_accepts_inclusive_bounds_and_units(string duration, int expectedMinutes) =>
        Assert.Equal(expectedMinutes, CliApplication.ParseSleepDurationMinutes(duration, 30, 43_200, "--sleep-after"));

    [Theory]
    [InlineData("29m")]
    [InlineData("31d")]
    [InlineData("0h")]
    [InlineData("2w")]
    [InlineData("1.5h")]
    public void Sleep_duration_parser_rejects_out_of_range_or_unknown_units(string duration) =>
        Assert.Throws<CliCommandException>(() =>
            CliApplication.ParseSleepDurationMinutes(duration, 30, 43_200, "--sleep-after"));

    [Theory]
    [InlineData("30m", 30)]
    [InlineData("24h", 1_440)]
    public void Keep_awake_duration_parser_accepts_inclusive_bounds(string duration, int expectedMinutes) =>
        Assert.Equal(expectedMinutes, CliApplication.ParseSleepDurationMinutes(duration, 30, 1_440, "--keep-awake"));

    [Theory]
    [InlineData("29m")]
    [InlineData("25h")]
    public void Keep_awake_duration_parser_rejects_values_outside_the_api_range(string duration) =>
        Assert.Throws<CliCommandException>(() =>
            CliApplication.ParseSleepDurationMinutes(duration, 30, 1_440, "--keep-awake"));

    [Fact]
    public async Task Sleep_only_update_enables_default_without_ssh_options()
    {
        await using var fixture = await Fixture.CreateAsync();

        var exitCode = await fixture.Cli.RunAsync(
            ["environments", "update", "staging", "--sleep-after", "on", "--config", fixture.Config],
            default);

        Assert.True(exitCode == CliExitCodes.Success, fixture.Console.Output + fixture.Console.Errors);
        Assert.Equal(HttpMethod.Patch, fixture.Handler.PatchMethod);
        Assert.Equal("/api/apps/application_demo/environments/environment_staging", fixture.Handler.PatchPath);
        var policy = fixture.Handler.PatchBody!.RootElement.GetProperty("sleep").GetProperty("policy");
        Assert.True(policy.GetProperty("enabled").GetBoolean());
        Assert.False(policy.TryGetProperty("sleepAfterMinutes", out _));
        Assert.Equal(5, policy.GetProperty("revision").GetInt64());
        Assert.Contains("Address mode: dynamic", fixture.Console.Output);
    }

    [Fact]
    public async Task Combined_sleep_and_ssh_update_preserves_both_revisions_and_settings()
    {
        await using var fixture = await Fixture.CreateAsync();

        var exitCode = await fixture.Cli.RunAsync(
            ["environments", "update", "staging", "--sleep-after", "4h", "--traffic-activity", "off", "--ssh-key", "key_new", "--config", fixture.Config],
            default);

        Assert.Equal(CliExitCodes.Success, exitCode);
        var body = fixture.Handler.PatchBody!.RootElement;
        var policy = body.GetProperty("sleep").GetProperty("policy");
        Assert.True(policy.GetProperty("enabled").GetBoolean());
        Assert.Equal(240, policy.GetProperty("sleepAfterMinutes").GetInt32());
        Assert.False(policy.GetProperty("httpTrafficIsActivity").GetBoolean());
        Assert.Equal(5, policy.GetProperty("revision").GetInt64());
        Assert.Equal("key_new", body.GetProperty("sshAccess").GetProperty("keyId").GetString());
        Assert.Equal(7, body.GetProperty("sshAccess").GetProperty("expectedRevision").GetInt64());
    }

    [Fact]
    public async Task Manual_sleep_waits_and_reports_progress()
    {
        await using var fixture = await Fixture.CreateAsync();

        var exitCode = await fixture.Cli.RunAsync(
            ["environments", "sleep", "staging", "--config", fixture.Config],
            default);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains("Sleep operation queued: operation-1", fixture.Console.Output);
        Assert.Contains("Sleep: Stop Services", fixture.Console.Output);
        Assert.Contains("Sleep: Create Snapshot", fixture.Console.Output);
        Assert.Contains("Environment 'staging' is asleep", fixture.Console.Output);
        Assert.Equal(3, fixture.Handler.PowerPollCount);
    }

    [Fact]
    public async Task Manual_wake_no_wait_returns_operation_and_keep_awake_minutes()
    {
        await using var fixture = await Fixture.CreateAsync();

        var exitCode = await fixture.Cli.RunAsync(
            ["environments", "wake", "staging", "--keep-awake", "4h", "--no-wait", "--config", fixture.Config],
            default);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains("Wake operation queued: operation-1", fixture.Console.Output);
        Assert.Equal(0, fixture.Handler.PowerPollCount);
        Assert.Equal(240, fixture.Handler.WakeBody!.RootElement.GetProperty("keepAwakeMinutes").GetInt32());
    }

    [Fact]
    public async Task Manual_wake_waits_until_the_environment_is_awake()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.ListState = "awake";

        var exitCode = await fixture.Cli.RunAsync(
            ["environments", "wake", "staging", "--keep-awake", "30m", "--config", fixture.Config],
            default);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains("Wake: Restore Server", fixture.Console.Output);
        Assert.Contains("Environment 'staging' is awake", fixture.Console.Output);
        Assert.Equal(3, fixture.Handler.PowerPollCount);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("completed")]
    [InlineData(null)]
    public async Task WakeRetryIgnoresStaleTerminalStateUntilRequestedOperationFails(string? priorStatus)
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.StaleWakeRetry = true;
        fixture.Handler.PriorOperationStatus = priorStatus;
        var exitCode = await fixture.Cli.RunAsync(
            ["environments", "wake", "staging", "--config", fixture.Config], default);

        Assert.Equal(CliExitCodes.DeploymentFailed, exitCode);
        Assert.Equal(4, fixture.Handler.PowerPollCount);
        Assert.Contains("environment_restore_failed", fixture.Console.Errors);
        Assert.DoesNotContain("environment_health_check_failed", fixture.Console.Errors);
    }

    [Theory]
    [InlineData("provider_restore_reconciliation_required")]
    [InlineData("provider_restore_server_unavailable")]
    [InlineData("provider_restore_processing_failed")]
    public async Task WakeReportsPendingProviderReconciliationWithoutWaitingIndefinitely(string code)
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.PendingWakeReconciliation = code;

        var exitCode = await fixture.Cli.RunAsync(
            ["environments", "wake", "staging", "--config", fixture.Config], default);

        Assert.Equal(CliExitCodes.DeploymentFailed, exitCode);
        Assert.Equal(1, fixture.Handler.PowerPollCount);
        Assert.Contains(code, fixture.Console.Errors);
        Assert.Contains("inspect server", fixture.Console.Errors);
    }

    [Fact]
    public async Task WakeContinuesWaitingThroughTransientAmbiguousProviderObservation()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.TransientWakeReconciliation = true;

        var exitCode = await fixture.Cli.RunAsync(
            ["environments", "wake", "staging", "--config", fixture.Config], default);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(3, fixture.Handler.PowerPollCount);
        Assert.Contains("is awake", fixture.Console.Output);
    }

    [Fact]
    public async Task WakeIgnoresReconciliationErrorFromAnotherOperation()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.StaleWakeRetry = true;
        fixture.Handler.StaleReconciliationError = true;

        var exitCode = await fixture.Cli.RunAsync(
            ["environments", "wake", "staging", "--config", fixture.Config], default);

        Assert.Equal(CliExitCodes.DeploymentFailed, exitCode);
        Assert.Equal(4, fixture.Handler.PowerPollCount);
        Assert.Contains("environment_restore_failed", fixture.Console.Errors);
        Assert.DoesNotContain("provider_restore_reconciliation_required", fixture.Console.Errors);
    }

    [Fact]
    public async Task Failed_sleep_reports_api_error_and_returns_deployment_failure()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.FailPowerOperation = true;

        var exitCode = await fixture.Cli.RunAsync(
            ["environments", "sleep", "staging", "--config", fixture.Config],
            default);

        Assert.Equal(CliExitCodes.DeploymentFailed, exitCode);
        Assert.Contains("snapshot_failed", fixture.Console.Errors);
        Assert.Contains("snapshot creation failed", fixture.Console.Errors);
    }

    [Fact]
    public async Task Cancelled_sleep_reports_the_terminal_operation_instead_of_polling_forever()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.CancelPowerOperation = true;

        var exitCode = await fixture.Cli.RunAsync(
            ["environments", "sleep", "staging", "--config", fixture.Config],
            default);

        Assert.Equal(CliExitCodes.DeploymentFailed, exitCode);
        Assert.Contains("operation_cancelled", fixture.Console.Errors);
        Assert.Equal(1, fixture.Handler.PowerPollCount);
    }

    [Fact]
    public async Task Retained_address_change_warns_to_repoint_custom_domains()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.AddressMode = "retained";
        fixture.Handler.PreviousIpv4 = "203.0.113.10";
        fixture.Handler.Ipv4 = "203.0.113.20";

        var exitCode = await fixture.Cli.RunAsync(
            ["environments", "update", "staging", "--sleep-after", "2h", "--config", fixture.Config],
            default);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains("Address mode: retained", fixture.Console.Output);
        Assert.Contains("203.0.113.10 to 203.0.113.20", fixture.Console.Errors);
        Assert.Contains("custom.example.com", fixture.Console.Errors);
        Assert.Contains("follow the server automatically", fixture.Console.Errors);
    }

    [Fact]
    public async Task Environment_list_includes_state_and_scheduled_sleep_time()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.ListState = "awake";

        var exitCode = await fixture.Cli.RunAsync(
            ["environments", "list", "--config", fixture.Config],
            default);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains("STATE\tSLEEPS AT", fixture.Console.Output);
        Assert.Contains("staging\tp0\tsqlite\tawake\t2026-11-28 18:00 UTC", fixture.Console.Output);
    }

    [Fact]
    public async Task Environment_list_keeps_working_with_an_api_without_sleep_support()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.IncludeSleepSummary = false;

        var exitCode = await fixture.Cli.RunAsync(
            ["environments", "list", "--config", fixture.Config],
            default);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains("staging\tp0\tsqlite\t-\t-", fixture.Console.Output);
        Assert.Equal(0, fixture.Handler.PowerPollCount);
    }

    [Fact]
    public async Task Apps_inspect_shows_sleep_details_for_the_selected_environment()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.IncludeProduction = true;
        fixture.Handler.AddressMode = "retained";
        fixture.Handler.Ipv4 = "203.0.113.20";
        fixture.Handler.IncludeRetainedAddress = true;
        fixture.Handler.SnapshotCreatedAt = new DateTimeOffset(2026, 11, 28, 20, 15, 0, TimeSpan.FromHours(2));
        fixture.Handler.HttpTrafficIsActivity = false;

        var exitCode = await fixture.Cli.RunAsync(
            ["apps", "inspect", "application_demo", "--environment", "staging"], default);

        Assert.True(exitCode == CliExitCodes.Success, fixture.Console.Output + fixture.Console.Errors);
        Assert.Contains("Environment: staging (environment_staging)", fixture.Console.Output);
        Assert.Contains("Sleep policy: after 120 minutes idle; HTTP traffic activity: off", fixture.Console.Output);
        Assert.Contains("Power state: asleep", fixture.Console.Output);
        Assert.Contains("Address mode: retained", fixture.Console.Output);
        Assert.Contains("Retained address: 203.0.113.20 (assigned)", fixture.Console.Output);
        Assert.Contains("Snapshot time: 2026-11-28 18:15 UTC", fixture.Console.Output);
        Assert.Equal(1, fixture.Handler.PowerPollCount);
    }

    [Theory]
    [InlineData("dynamic")]
    [InlineData("retained")]
    public async Task Apps_inspect_shows_disabled_policy_and_no_unallocated_address_or_snapshot(string addressMode)
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.SleepAfterMinutes = null;
        fixture.Handler.ListState = "awake";
        fixture.Handler.AddressMode = addressMode;

        var exitCode = await fixture.Cli.RunAsync(
            ["apps", "inspect", "demo", "--environment", "staging"], default);

        Assert.True(exitCode == CliExitCodes.Success, fixture.Console.Output + fixture.Console.Errors);
        Assert.Contains("Sleep policy: disabled; HTTP traffic activity: on", fixture.Console.Output);
        Assert.Contains("Power state: awake", fixture.Console.Output);
        Assert.Contains($"Address mode: {addressMode}", fixture.Console.Output);
        Assert.Contains("Retained address: none", fixture.Console.Output);
        Assert.Contains("Snapshot time: none", fixture.Console.Output);
        Assert.DoesNotContain("203.0.113.", fixture.Console.Output);
    }

    [Fact]
    public async Task Apps_inspect_keeps_working_with_an_api_without_sleep_support()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.IncludeSleepSummary = false;

        var exitCode = await fixture.Cli.RunAsync(["apps", "inspect", "demo"], default);

        Assert.True(exitCode == CliExitCodes.Success, fixture.Console.Output + fixture.Console.Errors);
        Assert.Contains("Sleep policy: unavailable", fixture.Console.Output);
        Assert.Contains("Power state: unavailable", fixture.Console.Output);
        Assert.Contains("Address mode: unavailable", fixture.Console.Output);
        Assert.Contains("Retained address: none", fixture.Console.Output);
        Assert.Contains("Snapshot time: none", fixture.Console.Output);
        Assert.Equal(0, fixture.Handler.PowerPollCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Apps_inspect_does_not_hide_sleep_detail_authorization_errors(HttpStatusCode status)
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.SleepReadError = status;

        var exitCode = await fixture.Cli.RunAsync(["apps", "inspect", "demo"], default);

        Assert.Equal(CliExitCodes.AuthError, exitCode);
        Assert.DoesNotContain("Sleep policy:", fixture.Console.Output);
        Assert.Contains("Auth error:", fixture.Console.Errors);
    }

    [Fact]
    public async Task Apps_inspect_rejects_sleep_details_from_another_environment()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.SleepEnvironmentId = "environment_production";

        var exitCode = await fixture.Cli.RunAsync(["apps", "inspect", "demo"], default);

        Assert.Equal(CliExitCodes.ValidationError, exitCode);
        Assert.Contains("does not belong to this application", fixture.Console.Errors);
        Assert.DoesNotContain("Sleep policy:", fixture.Console.Output);
    }

    [Fact]
    public async Task Apps_inspect_still_requires_a_selector_for_multiple_environments()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.IncludeProduction = true;

        var exitCode = await fixture.Cli.RunAsync(["apps", "inspect", "demo"], default);

        Assert.Equal(CliExitCodes.ValidationError, exitCode);
        Assert.Contains("Choose an environment with --environment", fixture.Console.Errors);
        Assert.Equal(0, fixture.Handler.PowerPollCount);
    }

    private sealed class Fixture(DirectoryInfo directory, string config, Handler handler, TestConsole console, CliApplication cli) : IAsyncDisposable
    {
        public string Config { get; } = config;
        public Handler Handler { get; } = handler;
        public TestConsole Console { get; } = console;
        public CliApplication Cli { get; } = cli;

        public static async Task<Fixture> CreateAsync()
        {
            var directory = Directory.CreateDirectory(Path.Combine(".local", "artifacts", $"sleeping-environment-{Guid.NewGuid():N}"));
            var config = Path.Combine(directory.FullName, "selfrun.yml");
            await File.WriteAllTextAsync(config, "app: demo\nappId: application_demo\ndatabase: sqlite\nservices:\n  web:\n    image: example/web:latest\n    port: 8080\n    public: true\n    path: /\n    healthPath: /health\n");
            var handler = new Handler();
            var console = new TestConsole();
            var environment = CliEnvironment.ForTests("https://api.example", directory.FullName);
            var tokens = new TokenStore(environment);
            tokens.SaveToken("test-token");
            return new Fixture(directory, config, handler, console,
                new CliApplication(console, environment, tokens, new SelfrunApiClient(environment, tokens, new HttpClient(handler))));
        }

        public ValueTask DisposeAsync()
        {
            directory.Delete(true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        private readonly object _sshAccess = new
        {
            mode = "existing",
            providerAccountId = "provider_1",
            keyId = "key_old",
            name = "Old key",
            fingerprint = "SHA256:fixture",
            keyType = "ed25519",
            revision = 7,
            registrationState = "ready",
            selectionLocked = false
        };
        private readonly DateTimeOffset _sleepTime = new(2026, 11, 28, 18, 0, 0, TimeSpan.Zero);
        private int _powerPollCount;
        private string? _powerKind;

        public JsonDocument? PatchBody { get; private set; }
        public string? PatchPath { get; private set; }
        public HttpMethod? PatchMethod { get; private set; }
        public JsonDocument? WakeBody { get; private set; }
        public int PowerPollCount => _powerPollCount;
        public bool FailPowerOperation { get; set; }
        public bool CancelPowerOperation { get; set; }
        public bool StaleWakeRetry { get; set; }
        public bool StaleReconciliationError { get; set; }
        public string? PendingWakeReconciliation { get; set; }
        public bool TransientWakeReconciliation { get; set; }
        public string? PriorOperationStatus { get; set; } = "failed";
        public bool IncludeSleepSummary { get; set; } = true;
        public string AddressMode { get; set; } = "dynamic";
        public string Ipv4 { get; set; } = "203.0.113.10";
        public string? PreviousIpv4 { get; set; }
        public string ListState { get; set; } = "asleep";
        public bool IncludeProduction { get; set; }
        public bool IncludeRetainedAddress { get; set; }
        public int? SleepAfterMinutes { get; set; } = 120;
        public bool HttpTrafficIsActivity { get; set; } = true;
        public DateTimeOffset? SnapshotCreatedAt { get; set; }
        public HttpStatusCode? SleepReadError { get; set; }
        public string SleepEnvironmentId { get; set; } = "environment_staging";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            object response;
            if (path == "/api/me")
            {
                response = CliApiFixtures.Me("org");
            }
            else if (path == "/api/apps")
            {
                response = new[] { Application() };
            }
            else if (path == "/api/apps/application_demo")
            {
                response = Application();
            }
            else if (path == "/api/environments/environment_staging" && request.Method == HttpMethod.Get)
            {
                response = new
                {
                    id = "environment_staging",
                    applicationId = "application_demo",
                    organizationId = "org",
                    name = "staging",
                    slug = "staging",
                    plan = "p0",
                    database = "sqlite",
                    environmentName = "staging",
                    branches = Array.Empty<object>(),
                    domains = Array.Empty<object>(),
                    sshAccess = _sshAccess
                };
            }
            else if (path == "/api/apps/application_demo/environments/environment_staging" && request.Method == HttpMethod.Patch)
            {
                PatchMethod = request.Method;
                PatchPath = path;
                PatchBody = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                response = EnvironmentSleepResponse("awake", retainedAddress: AddressMode == "retained");
            }
            else if (path == "/api/apps/application_demo/environments/environment_staging" && request.Method == HttpMethod.Get)
            {
                _powerPollCount++;
                if (SleepReadError is { } status)
                    return Json(status, new { error = new { code = "forbidden", message = "Access denied." } });
                if (PendingWakeReconciliation is { } reconciliationCode)
                    return Json(HttpStatusCode.OK, EnvironmentSleepResponse("wake_failed", operationStatus: "queued",
                        error: new { code = reconciliationCode, message = "inspect server" }));
                if (TransientWakeReconciliation && _powerPollCount == 1)
                    return Json(HttpStatusCode.OK, EnvironmentSleepResponse("wake_failed", operationStatus: "queued",
                        error: new { code = "provider_restore_outcome_ambiguous", message = "retrying" }));
                if (StaleWakeRetry)
                    return Json(HttpStatusCode.OK, EnvironmentSleepResponse(
                        _powerPollCount <= 2 && PriorOperationStatus == "completed" ? "awake" : "wake_failed",
                        operationStatus: _powerPollCount <= 2 ? PriorOperationStatus : _powerPollCount == 3 ? "queued" : "failed",
                        operationId: _powerPollCount <= 2 ? "previous-operation" : "operation-1",
                        error: new
                        {
                            code = _powerPollCount < 4
                                ? StaleReconciliationError && _powerPollCount <= 2
                                    ? "provider_restore_reconciliation_required" : "environment_health_check_failed"
                                : "environment_restore_failed",
                            message = _powerPollCount < 4 ? "old service health failure" : "current restore failure"
                        }));
                if (FailPowerOperation)
                    return Json(HttpStatusCode.OK, EnvironmentSleepResponse("sleep_failed", operationStatus: "failed",
                        error: new { code = "snapshot_failed", message = "snapshot creation failed" }));
                if (CancelPowerOperation)
                    return Json(HttpStatusCode.OK, EnvironmentSleepResponse("awake", operationStatus: "cancelled"));

                var listState = ListState;
                if (_powerKind == "sleep" && _powerPollCount <= 2)
                    listState = "sleeping";
                else if (_powerKind == "sleep" && _powerPollCount > 2)
                    listState = "asleep";
                else if (_powerKind == "wake" && _powerPollCount <= 2)
                    listState = "waking";
                else if (_powerKind == "wake" && _powerPollCount > 2)
                    listState = "awake";
                response = EnvironmentSleepResponse(listState);
            }
            else if (path == "/api/apps/application_demo/environments/environment_staging/sleep" && request.Method == HttpMethod.Post)
            {
                _powerKind = "sleep";
                return Json(HttpStatusCode.Accepted, new { operation = Operation("sleep", "queued", "stop_services") });
            }
            else if (path == "/api/apps/application_demo/environments/environment_staging/wake" && request.Method == HttpMethod.Post)
            {
                _powerKind = "wake";
                if (request.Content is not null)
                    WakeBody = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                return Json(HttpStatusCode.Accepted, new { operation = Operation("wake", "queued", "restore_server") });
            }
            else if (path == "/api/domains" && request.Method == HttpMethod.Get)
            {
                response = new[]
                {
                    new
                    {
                        id = "domain_custom",
                        appId = "environment_staging",
                        serviceName = "web",
                        hostname = "custom.example.com",
                        kind = "custom_domain",
                        pathPrefix = "/",
                        dnsStatus = "verified",
                        applyStatus = "applied",
                        sslStatus = "ready",
                        status = "active",
                        isPrimary = false,
                        failureCode = (string?)null,
                        failureMessage = (string?)null,
                        lastAppliedAt = _sleepTime,
                        createdAt = _sleepTime,
                        updatedAt = _sleepTime
                    }
                };
            }
            else if (path == "/api/domains/services" && request.Method == HttpMethod.Get)
            {
                response = Array.Empty<object>();
            }
            else
            {
                throw new InvalidOperationException(request.Method + " " + path);
            }

            return Json(HttpStatusCode.OK, response);
        }

        private object EnvironmentSleepResponse(
            string state,
            bool retainedAddress = false,
            object? error = null,
            string? operationStatus = null,
            string operationId = "operation-1")
        {
            var isPolling = _powerPollCount > 0;
            if (isPolling && state == "sleeping" && _powerPollCount > 2)
                state = "asleep";
            var operation = operationStatus is not null
                ? new { id = operationId, kind = _powerKind ?? "sleep", status = operationStatus, step = "completed", trigger = "manual_cli" }
                : isPolling && state is "sleeping" or "waking"
                ? Operation(_powerKind ?? "sleep", "running", _powerKind == "wake" ? "restore_server" : _powerPollCount == 1 ? "stop_services" : "create_snapshot")
                : null;
            return new
            {
                id = SleepEnvironmentId,
                applicationId = "application_demo",
                name = "staging",
                sleep = new
                {
                    policy = new { sleepAfterMinutes = SleepAfterMinutes, httpTrafficIsActivity = HttpTrafficIsActivity, revision = 5 },
                    state,
                    stateChangedAt = _sleepTime,
                    lastActivityAt = _sleepTime,
                    lastHttpRequestAt = _sleepTime,
                    keepAwakeUntil = (DateTimeOffset?)null,
                    sleepsAt = state == "awake" ? _sleepTime : (DateTimeOffset?)null,
                    eligible = true,
                    ineligibleReason = (string?)null,
                    addressMode = AddressMode,
                    retainedAddress = retainedAddress || IncludeRetainedAddress
                        ? new { ipv4 = Ipv4, state = "assigned", previousIpv4 = PreviousIpv4 }
                        : null,
                    snapshot = SnapshotCreatedAt is { } createdAt
                        ? new { createdAt, sizeGb = 9, pendingPurge = false }
                        : null,
                    operation,
                    lastError = error
                },
                sshAccess = _sshAccess
            };
        }

        private static object Operation(string kind, string status, string step) =>
            new { id = "operation-1", kind, status, step, trigger = "manual_cli" };

        private object Application() => new
        {
            id = "application_demo",
            organizationId = "org",
            name = "Demo",
            slug = "demo",
            environments = IncludeProduction
                ? new[] { EnvironmentSummary("environment_production", "production", IncludeSleepSummary), EnvironmentSummary("environment_staging", "staging", IncludeSleepSummary) }
                : new[] { EnvironmentSummary("environment_staging", "staging", IncludeSleepSummary) }
        };

        private static object EnvironmentSummary(string id, string name, bool includeSleep) =>
            includeSleep
                ? new
                {
                    id, name, kind = "persistent", plan = "p0", database = "sqlite",
                    deletionStatus = (string?)null, sleep = (object?)null
                }
                : new
                {
                    id, name, kind = "persistent", plan = "p0", database = "sqlite",
                    deletionStatus = (string?)null
                };

        private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
            new(status) { Content = JsonContent.Create(body) };
    }

    private sealed class TestConsole : IConsole
    {
        public bool SupportsAnsi => false;
        public string Output { get; private set; } = "";
        public string Errors { get; private set; } = "";
        public void Write(string message) => Output += message;
        public void WriteLine(string message = "") => Output += message + Environment.NewLine;
        public void WriteError(string message) => Errors += message + Environment.NewLine;
        public string? ReadLine() => null;
        public ConsoleKeyInfo ReadKey(bool intercept) => throw new InvalidOperationException();
    }
}
