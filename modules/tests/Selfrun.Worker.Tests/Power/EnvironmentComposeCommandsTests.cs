using System.Diagnostics;
using System.Text.Json;
using Selfrun.Worker.Tests.Pipeline;
using Selfrun.Worker.Power;

namespace Selfrun.Worker.Tests.Power;

public sealed class EnvironmentComposeCommandsTests
{
    [Fact]
    public async Task ComposeConfigMergesAppDatabaseDependencyFromInfrastructureFile()
    {
        var directory = ServerHostKeyEnrollmentTests.CreateFixtureDirectory("compose-topology-");
        try
        {
            var appRoot = Path.Combine(directory.FullName, "apps");
            var appDirectory = Path.Combine(appRoot, "demo");
            Directory.CreateDirectory(appDirectory);
            await File.WriteAllTextAsync(Path.Combine(appDirectory, "infra.compose.json"), """
                {
                  "services": {
                    "db": { "image": "postgres:16" }
                  }
                }
                """);
            await File.WriteAllTextAsync(Path.Combine(appDirectory, "app.compose.json"), """
                {
                  "services": {
                    "web": {
                      "image": "nginx:alpine",
                      "depends_on": ["db"]
                    }
                  }
                }
                """);
            await File.WriteAllTextAsync(Path.Combine(appDirectory, "compose.database-access.json"), """
                {
                  "services": {
                    "web": {
                      "environment": {
                        "DATABASE_URL": "postgres://db:5432/app"
                      }
                    }
                  }
                }
                """);

            var command = EnvironmentComposeCommands.Build("demo", "compose config --format json", appRoot);
            var result = await ExecuteComposeAsync(command);

            Assert.True(result.ExitCode == 0, result.StandardError);
            using var config = JsonDocument.Parse(result.StandardOutput);
            var root = config.RootElement;
            Assert.Equal("selfrun-demo", root.GetProperty("name").GetString());
            var services = root.GetProperty("services");
            Assert.True(services.TryGetProperty("db", out _));
            var web = services.GetProperty("web");
            Assert.True(web.GetProperty("depends_on").TryGetProperty("db", out _));
            Assert.Equal("postgres://db:5432/app",
                web.GetProperty("environment").GetProperty("DATABASE_URL").GetString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MountFailureStopsComposeStartup()
    {
        var (result, trace) = await ExecuteAsync(
            EnvironmentComposeCommands.StartServices("demo", [], ["123456"]),
            new Dictionary<string, string> { ["MOUNT_EXIT"] = "7" });

        Assert.True(result.ExitCode == 7, result.StandardError);
        Assert.Contains("sudo:mount -a", trace);
        Assert.DoesNotContain("docker:", trace);
        Assert.DoesNotContain("agent-start", trace);
    }

    [Theory]
    [InlineData("/var/lib/selfrun/customer-storage/123456", "systemd-1")]
    [InlineData("/", "/dev/sda1")]
    [InlineData("/var/lib/selfrun/customer-storage/123456", "/dev/other")]
    [InlineData("/var/lib/selfrun/customer-storage/123456", "")]
    [InlineData("/var/lib/selfrun/customer-storage/123456", "/dev/sdb\n/dev/sdb")]
    [InlineData("/var/lib/selfrun/customer-storage", "/dev/disk/by-id/scsi-0HC_Volume_123456")]
    [InlineData("", "")]
    public async Task SuccessfulMountCommandWithoutExactVolumeStopsServices(string target, string source)
    {
        var (result, trace) = await ExecuteAsync(
            EnvironmentComposeCommands.StartServices("demo", [], ["123456"]),
            new Dictionary<string, string>
            {
                ["EXPECTED_MOUNT_PATH"] = target,
                ["EXPECTED_DEVICE"] = source
            });

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("sudo:mount -a", trace);
        Assert.DoesNotContain("docker:", trace);
        Assert.DoesNotContain("agent-start", trace);
    }

    [Theory]
    [InlineData("ext4", "/dev/sdb", true)]
    [InlineData("ext4", "/dev/other", false)]
    [InlineData("autofs", "systemd-1", false)]
    [InlineData("xfs", "/dev/sdb", false)]
    public async Task VisibleFilesystemControlsStartupAboveAutomount(
        string filesystem, string source, bool succeeds)
    {
        var directory = ServerHostKeyEnrollmentTests.CreateFixtureDirectory("compose-mountinfo-");
        try
        {
            var mountinfo = Path.Combine(directory.FullName, "mountinfo");
            const string target = "/var/lib/selfrun/customer-storage/123456";
            await File.WriteAllTextAsync(mountinfo,
                "10 1 0:1 / / rw - ext4 /dev/root rw\n" +
                $"11 10 0:2 / {target} rw - autofs systemd-1 rw\n" +
                $"12 11 8:16 / {target} rw - ext4 /dev/sdb rw\n" +
                $"13 12 8:17 / {target} rw - {filesystem} {source} rw\n");

            var (result, trace) = await ExecuteAsync(
                EnvironmentComposeCommands.StartServices("demo", [], ["123456"]),
                new Dictionary<string, string> { ["MOUNTINFO"] = mountinfo });

            Assert.True(succeeds == (result.ExitCode == 0), result.StandardError + "\n" + trace);
            Assert.Equal(succeeds, trace.Contains("docker:", StringComparison.Ordinal));
            Assert.Equal(succeeds, trace.Contains("agent-start", StringComparison.Ordinal));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("autofs")]
    [InlineData("xfs")]
    [InlineData("")]
    [InlineData("ext4\next4")]
    public async Task MissingOrUnexpectedFilesystemStopsServices(string filesystem)
    {
        var (result, trace) = await ExecuteAsync(
            EnvironmentComposeCommands.StartServices("demo", [], ["123456"]),
            new Dictionary<string, string> { ["EXPECTED_FSTYPE"] = filesystem });

        Assert.NotEqual(0, result.ExitCode);
        Assert.DoesNotContain("docker:", trace);
        Assert.DoesNotContain("agent-start", trace);
    }

    [Theory]
    [InlineData("stream")]
    [InlineData("array")]
    [InlineData("orphan")]
    public async Task SuccessfulStorageMountPrecedesComposeHealthAndAgentStartup(string composePsOutput)
    {
        var (result, trace) = await ExecuteAsync(
            EnvironmentComposeCommands.StartServices("demo", [(18080, "/ready")], ["123456"]),
            new Dictionary<string, string> { ["DOCKER_PS_OUTPUT"] = composePsOutput });

        Assert.True(result.ExitCode == 0, result.StandardError);
        Assert.Contains(" config --services", trace);
        Assert.Contains(" ps --all --format json", trace);
        Assert.True(trace.IndexOf("sudo:mount -a", StringComparison.Ordinal) <
            trace.IndexOf("docker:compose -p selfrun-demo", StringComparison.Ordinal), trace);
        Assert.True(trace.IndexOf("docker:compose -p selfrun-demo", StringComparison.Ordinal) <
            trace.IndexOf("curl:http://127.0.0.1:18080/ready", StringComparison.Ordinal), trace);
        Assert.True(trace.IndexOf("curl:http://127.0.0.1:18080/ready", StringComparison.Ordinal) <
            trace.IndexOf("agent-start", StringComparison.Ordinal), trace);
    }

    [Fact]
    public async Task ComposeUpFailureStopsHealthChecksAndAgentStartup()
    {
        var (result, trace) = await ExecuteAsync(
            EnvironmentComposeCommands.StartServices("demo", [(18080, "/ready")], []),
            new Dictionary<string, string> { ["DOCKER_UP_EXIT"] = "9" });

        Assert.True(result.ExitCode == 9, result.StandardError);
        Assert.Contains("docker:compose -p selfrun-demo", trace);
        Assert.DoesNotContain("curl:", trace);
        Assert.DoesNotContain("agent-start", trace);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("unhealthy")]
    [InlineData("exited")]
    [InlineData("invalid")]
    public async Task InvalidOrUnhealthyComposeStatusStopsStartup(string composePsOutput)
    {
        var (result, trace) = await ExecuteAsync(
            EnvironmentComposeCommands.StartServices("demo", [(18080, "/ready")], []),
            new Dictionary<string, string>
            {
                ["COMPOSE_SERVICES"] = "web",
                ["DOCKER_PS_OUTPUT"] = composePsOutput
            });

        Assert.NotEqual(0, result.ExitCode);
        Assert.DoesNotContain("curl:", trace);
        Assert.DoesNotContain("agent-start", trace);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("stopped-service")]
    public async Task MissingOrStoppedCurrentComposeServiceStopsStartup(string composePsOutput)
    {
        var (result, trace) = await ExecuteAsync(
            EnvironmentComposeCommands.StartServices("demo", [(18080, "/ready")], []),
            new Dictionary<string, string>
            {
                ["COMPOSE_SERVICES"] = "web\ndb\nworker",
                ["DOCKER_PS_OUTPUT"] = composePsOutput
            });

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(" ps --all --format json", trace);
        Assert.DoesNotContain("curl:", trace);
        Assert.DoesNotContain("agent-start", trace);
    }

    [Fact]
    public async Task ComposeHealthPipelineFailureIsNotMaskedBySuccessfulJq()
    {
        var (result, trace) = await ExecuteAsync(
            EnvironmentComposeCommands.StartServices("demo", [(18080, "/ready")], []),
            new Dictionary<string, string> { ["DOCKER_PS_EXIT"] = "8" });

        Assert.True(result.ExitCode == 8, result.StandardError);
        Assert.Contains("docker:compose -p selfrun-demo", trace);
        Assert.DoesNotContain("curl:", trace);
        Assert.DoesNotContain("agent-start", trace);
    }

    [Fact]
    public async Task EarlierHealthFailureIsNotOverwrittenByLaterSuccessfulEndpoint()
    {
        var (result, trace) = await ExecuteAsync(
            EnvironmentComposeCommands.StartServices(
                "demo", [(18080, "/first"), (18081, "/second")], []),
            new Dictionary<string, string> { ["FIRST_HEALTH_EXIT"] = "1" });

        Assert.True(result.ExitCode != 0, result.StandardError);
        Assert.True(trace.Contains("curl:http://127.0.0.1:18080/first", StringComparison.Ordinal),
            $"{result.StandardError}\n{trace}");
        Assert.DoesNotContain("curl:http://127.0.0.1:18081/second", trace);
        Assert.DoesNotContain("agent-start", trace);
    }

    [Fact]
    public async Task AgentStartFailurePropagatesAfterComposeHealthSucceeds()
    {
        var (result, trace) = await ExecuteAsync(
            EnvironmentComposeCommands.StartServices("demo", [], []),
            new Dictionary<string, string> { ["AGENT_EXIT"] = "6" });

        Assert.True(result.ExitCode == 6, result.StandardError);
        Assert.Contains("agent-start", trace);
    }

    private static async Task<(CommandResult Result, string Trace)> ExecuteAsync(
        string command, IReadOnlyDictionary<string, string> environment)
    {
        var directory = ServerHostKeyEnrollmentTests.CreateFixtureDirectory("compose-command-");
        try
        {
            var tracePath = Path.Combine(directory.FullName, "trace.log");
            var script = $$"""
                docker() {
                  printf 'docker:%s\n' "$*" >> "$TRACE_PATH"
                  case " $* " in
                    *" config --services "*)
                      if [ -n "${COMPOSE_SERVICES:-}" ]; then
                        printf '%s\n' "$COMPOSE_SERVICES"
                      else
                        printf 'web\ndb\n'
                      fi
                      return "${DOCKER_CONFIG_EXIT:-0}"
                      ;;
                    *" up "*) return "${DOCKER_UP_EXIT:-0}" ;;
                    *" ps "*)
                      case "${DOCKER_PS_OUTPUT:-stream}" in
                        stream)
                          # Captured from Docker Compose 2.40.3 against a synthetic Engine API response.
                          cat <<'COMPOSE_PS'
                {"Command":"\"docker-entrypoint.s…\"","CreatedAt":"2025-11-28 22:46:40 +0000 UTC","ExitCode":0,"Health":"healthy","ID":"bbbbbbbbbbbb","Image":"postgres:16","Labels":"com.docker.compose.project=selfrun-demo,com.docker.compose.service=db,com.docker.compose.container-number=1,com.docker.compose.oneoff=False","LocalVolumes":"0","Mounts":"","Name":"selfrun-demo-db-1","Names":"selfrun-demo-db-1","Networks":"","Ports":"","Project":"selfrun-demo","Publishers":[],"RunningFor":"12 months ago","Service":"db","Size":"0B","State":"running","Status":"Up 4 minutes (healthy)"}
                {"Command":"\"nginx -g 'daemon of…\"","CreatedAt":"2025-11-28 22:46:40 +0000 UTC","ExitCode":0,"Health":"healthy","ID":"aaaaaaaaaaaa","Image":"nginx:alpine","Labels":"com.docker.compose.project=selfrun-demo,com.docker.compose.service=web,com.docker.compose.container-number=1,com.docker.compose.oneoff=False","LocalVolumes":"0","Mounts":"","Name":"selfrun-demo-web-1","Names":"selfrun-demo-web-1","Networks":"","Ports":"","Project":"selfrun-demo","Publishers":[],"RunningFor":"12 months ago","Service":"web","Size":"0B","State":"running","Status":"Up 4 minutes (healthy)"}
                COMPOSE_PS
                          ;;
                        array)
                          printf '%s\n' '[{"ID":"a1","Name":"selfrun-demo-web-1","Service":"web","State":"running","Health":"healthy"},{"ID":"b2","Name":"selfrun-demo-db-1","Service":"db","State":"running","Health":"healthy"}]'
                          ;;
                        orphan)
                          printf '%s\n' '[{"Service":"web","State":"running","Health":"healthy"},{"Service":"db","State":"running","Health":""},{"Service":"old-api","State":"exited","Health":""}]'
                          ;;
                        missing)
                          printf '%s\n' '[{"Service":"web","State":"running","Health":"healthy"},{"Service":"db","State":"running","Health":""}]'
                          ;;
                        stopped-service)
                          printf '%s\n' '[{"Service":"web","State":"running","Health":"healthy"},{"Service":"db","State":"running","Health":""},{"Service":"worker","State":"exited","Health":""}]'
                          ;;
                        empty) printf '%s\n' '[]' ;;
                        unhealthy) printf '%s\n' '{"ID":"a1","Name":"selfrun-demo-web-1","Service":"web","State":"running","Health":"unhealthy"}' ;;
                        exited) printf '%s\n' '{"ID":"a1","Name":"selfrun-demo-web-1","Service":"web","State":"exited","Health":""}' ;;
                        invalid) printf '%s\n' '{"ID":' ;;
                      esac
                      return "${DOCKER_PS_EXIT:-0}"
                      ;;
                    *) return 0 ;;
                  esac
                }
                sudo() {
                  printf 'sudo:%s\n' "$*" >> "$TRACE_PATH"
                  case "$*" in
                    "mount -a") return "${MOUNT_EXIT:-0}" ;;
                    "systemctl start selfrun-agent.service") echo agent-start >> "$TRACE_PATH"; return "${AGENT_EXIT:-0}" ;;
                    *) return 0 ;;
                  esac
                }
                findmnt() {
                  printf 'findmnt:%s\n' "$*" >> "$TRACE_PATH"
                  if [ -n "${MOUNTINFO:-}" ]; then
                    command findmnt --tab-file "$MOUNTINFO" "$@"
                    return $?
                  fi
                  case " $* " in
                    *" TARGET "*) printf '%s\n' "${EXPECTED_MOUNT_PATH-/var/lib/selfrun/customer-storage/123456}" ;;
                    *" SOURCE "*) printf '%s\n' "${EXPECTED_DEVICE-/dev/disk/by-id/scsi-0HC_Volume_123456}" ;;
                    *" FSTYPE "*) printf '%s\n' "${EXPECTED_FSTYPE-ext4}" ;;
                    *) return 1 ;;
                  esac
                }
                readlink() {
                  case "$2" in
                    /dev/disk/by-id/scsi-0HC_Volume_123456) printf '/dev/sdb\n' ;;
                    "") return 1 ;;
                    *) printf '%s\n' "$2" ;;
                  esac
                }
                curl() {
                  url="${@: -1}"
                  printf 'curl:%s\n' "$url" >> "$TRACE_PATH"
                  case "$url" in
                    */first) return "${FIRST_HEALTH_EXIT:-0}" ;;
                    */second) return "${SECOND_HEALTH_EXIT:-0}" ;;
                    *) return "${HEALTH_EXIT:-0}" ;;
                  esac
                }
                sleep() { return 0; }
                TRACE_PATH='{{tracePath}}'
                {{command}}
                """;
            var start = new ProcessStartInfo("/bin/bash")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(script);
            start.Environment["TRACE_PATH"] = tracePath;
            foreach (var (key, value) in environment)
                start.Environment[key] = value;
            using var process = Process.Start(start)
                ?? throw new InvalidOperationException("Could not start Bash for the generated Compose command.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var result = new CommandResult(process.ExitCode, await stdout, await stderr);
            var trace = File.Exists(tracePath) ? await File.ReadAllTextAsync(tracePath) : string.Empty;
            return (result, trace);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<CommandResult> ExecuteComposeAsync(string command)
    {
        var start = new ProcessStartInfo("/bin/bash")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(command);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start Bash for the Compose topology regression.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return new CommandResult(process.ExitCode, await stdout, await stderr);
    }

    private sealed record CommandResult(int ExitCode, string StandardOutput, string StandardError);
}
