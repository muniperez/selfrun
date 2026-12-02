// SPDX-License-Identifier: MPL-2.0
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Selfrun.Cli.Commands;
using Selfrun.Cli.Seed;
using YamlDotNet.RepresentationModel;

namespace Selfrun.Cli.Tests;

public sealed partial class ReusableSeedWorkflowTests : IDisposable
{
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string OtherDigest = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
    private const string ProviderSecret = "synthetic-provider-token-7f3c9a";
    private const string SeedId = "0123456789abcdef0123456789abcdef";
    private static readonly string Root = FindRoot();
    private static readonly YamlMappingNode Workflow = Load();
    private readonly string home = Path.GetFullPath(Path.Combine(".local", "artifacts", "seed-workflow-tests-" + Guid.NewGuid().ToString("N")));

    public ReusableSeedWorkflowTests()
    {
        Directory.CreateDirectory(home);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose() => Directory.Delete(home, true);

    [Fact]
    public void Workflow_is_call_only_with_minimal_permissions_and_pinned_actions()
    {
        var on = Map(Workflow, "on");
        Assert.Equal(["workflow_call"], on.Children.Keys.Select(Text));
        var permissions = Map(Workflow, "permissions");
        Assert.Equal("contents=read", string.Join(",", permissions.Children.Select(entry => $"{Text(entry.Key)}={Text(entry.Value)}")));
        Assert.False(Job.Children.ContainsKey(new YamlScalarNode("permissions")));
        var uses = Steps.Where(step => step.Children.ContainsKey(new YamlScalarNode("uses"))).Select(step => Text(step["uses"])).ToList();
        Assert.NotEmpty(uses);
        Assert.All(uses, value => Assert.Matches("^[a-z0-9-]+/[a-z0-9-]+@[0-9a-f]{40}$", value));
        Assert.DoesNotContain(Steps, step => step.Children.ContainsKey(new YamlScalarNode("uses"))
            && Text(step["uses"]).StartsWith("actions/checkout@", StringComparison.Ordinal));
    }

    [Fact]
    public void Environment_concurrency_and_secrets_are_bound_inside_the_reusable_job()
    {
        Assert.Equal("${{ inputs.environment }}", Text(Job["environment"]));
        var inputs = Map(Map(Map(Workflow, "on"), "workflow_call"), "inputs");
        foreach (var name in new[] { "operation", "environment", "selfrun_version" })
            Assert.Equal("true", Text(Map(inputs, name)["required"]));
        Assert.Equal("boolean", Text(Map(inputs, "new_seed")["type"]));
        Assert.Equal("false", Text(Map(inputs, "new_seed")["default"]));
        Assert.False(Map(inputs, "selfrun_version").Children.ContainsKey(new YamlScalarNode("default")));

        var secrets = Map(Map(Map(Workflow, "on"), "workflow_call"), "secrets");
        Assert.Equal(["SELFRUN_SEED_CONFIG", "SELFRUN_SEED_SSH_KEY", "SELFRUN_SEED_PROVIDER_CREDENTIAL"], secrets.Children.Keys.Select(Text));
        Assert.Equal("false", Text(Map(secrets, "SELFRUN_SEED_CONFIG")["required"]));

        var concurrency = Map(Job, "concurrency");
        Assert.Equal("selfrun-seed-${{ inputs.operation == 'apply' && 'apply' || format('{0}-{1}', github.run_id, inputs.environment) }}",
            Text(concurrency["group"]));
        Assert.Equal("false", Text(concurrency["cancel-in-progress"]));

        var text = File.ReadAllText(WorkflowPath);
        Assert.DoesNotContain("inherit", text);
        var secretSteps = Steps.Where(step => Yaml(step).Contains("${{ secrets.", StringComparison.Ordinal)).Select(Name).ToList();
        Assert.Equal(["Write protected seed inputs"], secretSteps);
    }

    [Fact]
    public void Scripts_take_inputs_from_env_and_never_trace_or_dump_secrets()
    {
        foreach (var step in Steps.Where(step => step.Children.ContainsKey(new YamlScalarNode("run"))))
        {
            var script = Text(step["run"]);
            Assert.DoesNotContain("${{", script);
            Assert.DoesNotMatch(@"set\s+-[a-z]*x|xtrace|\benv\b\s*$|printenv|SEED_CONFIG\s*\|", script);
            if (!OperatingSystem.IsWindows())
            {
                var path = Path.Combine(home, "syntax.sh");
                File.WriteAllText(path, script);
                Assert.Equal(0, Execute("bash", ["-n", path], new Dictionary<string, string>()).ExitCode);
            }
        }
        var cleanup = Step("Remove protected inputs");
        Assert.Equal("always()", Text(cleanup["if"]));
    }

    [Fact]
    public void Documentation_caller_resolves_environment_settings_in_executing_job_and_dispatches_apply()
    {
        var docs = File.ReadAllText(Path.Combine(Root, "docs", "github-actions.md"));
        var section = docs[docs.IndexOf("## Seed a control plane", StringComparison.Ordinal)..];
        var yaml = Regex.Match(section, "```yaml\n(.*?)```", RegexOptions.Singleline).Groups[1].Value;
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        var caller = (YamlMappingNode)stream.Documents[0].RootNode;
        Assert.Equal(["workflow_dispatch"], Map(caller, "on").Children.Keys.Select(Text));
        var job = Map(Map(caller, "jobs"), "seed");
        Assert.StartsWith("muniperez/selfrun/.github/workflows/seed.yml@", Text(job["uses"]));
        Assert.False(job.Children.ContainsKey(new YamlScalarNode("environment")));
        Assert.False(job.Children.ContainsKey(new YamlScalarNode("secrets")));
        Assert.False(Map(job, "with").Children.ContainsKey(new YamlScalarNode("connection_string")));
        var declared = Map(Map(Map(Workflow, "on"), "workflow_call"), "secrets");
        var references = Map(Step("Write protected seed inputs"), "env").Children.Values.Select(Text).ToList();
        foreach (var name in declared.Children.Keys.Select(Text))
        {
            var reference = "${{ secrets." + name + " }}";
            Assert.Contains(reference, references);
            Assert.Equal("false", Text(Map(declared, name)["required"]));
            if (name != "SELFRUN_SEED_CONFIG") Assert.Contains("| `" + name + "` |", section);
        }
        Assert.Equal("${{ inputs.approve }}", Text(Map(job, "with")["approve"]));
        Assert.DoesNotContain("inherit", yaml);
        Assert.Contains("**`providerAccount`**", section);
        Assert.Contains($"\"initialCreationIntent\": \"{SeedPortableConfig.CreationIntent}\"", section);
        Assert.Contains("report `target.id` to", section);
        Assert.Contains("`target.address` to `target.ipv4`", section);
        Assert.Contains("`target.image` to", section);
        Assert.Contains("set `new_seed: false`", section);
    }

    [Theory]
    [InlineData("check")]
    [InlineData("plan")]
    [InlineData("apply")]
    public void Synthetic_environment_secret_names_feed_the_protected_input_step(string operation)
    {
        if (OperatingSystem.IsWindows()) return;
        // Resolve only the declared secret references locally, not GitHub's hosted Environment behavior.
        var selectedEnvironment = new Dictionary<string, string>
        {
            ["SELFRUN_SEED_CONFIG"] = Config(),
            ["SELFRUN_SEED_SSH_KEY"] = operation == "check" ? "" : NewKey(),
            ["SELFRUN_SEED_PROVIDER_CREDENTIAL"] = "synthetic-separate-provider-token",
        };
        var environment = new Dictionary<string, string> { ["OPERATION"] = operation, ["SAFE_BASE"] = home };
        foreach (var (name, value) in Map(Step("Write protected seed inputs"), "env").Children)
        {
            var match = Regex.Match(Text(value), @"^\$\{\{ secrets\.([A-Za-z0-9_]+) \}\}$");
            if (match.Success)
            {
                Assert.True(selectedEnvironment.TryGetValue(match.Groups[1].Value, out var secret),
                    "Secret reference must match the documented Environment secret name.");
                environment[Text(name)] = secret!;
            }
        }
        var result = RunStep("Write protected seed inputs", environment);
        Assert.True(result.ExitCode == 0, result.Output);
        var directory = result.Outputs["dir"];
        Assert.Equal(Config(), File.ReadAllText(Path.Combine(directory, "seed-config.json")));
        Assert.Equal(selectedEnvironment["SELFRUN_SEED_PROVIDER_CREDENTIAL"],
            File.ReadAllText(Path.Combine(directory, "provider-credential")));
        Assert.Equal(operation != "check", File.Exists(Path.Combine(directory, "ssh-key")));
    }

    [Theory]
    [InlineData("apply", "", "false", "workflow_dispatch", "v1.2.3", "requires approve")]
    [InlineData("apply", "ABC", "false", "workflow_dispatch", "v1.2.3", "requires approve")]
    [InlineData("plan", Digest, "false", "workflow_dispatch", "v1.2.3", "only accepted with operation apply")]
    [InlineData("check", "", "true", "workflow_dispatch", "v1.2.3", "new_seed is only accepted")]
    [InlineData("apply", Digest, "false", "push", "v1.2.3", "not allowed from 'push'")]
    [InlineData("plan", "", "false", "pull_request_target", "v1.2.3", "not allowed")]
    [InlineData("plan", "", "false", "schedule", "v1.2.3", "not allowed")]
    [InlineData("destroy", "", "false", "workflow_dispatch", "v1.2.3", "must be check, plan or apply")]
    [InlineData("check", "", "false", "workflow_dispatch", "latest", "exact signed CLI tag")]
    [InlineData("check", "", "false", "workflow_dispatch", "server-v1.0.0", "exact signed CLI tag")]
    [InlineData("check", "", "false", "workflow_dispatch", "main", "exact signed CLI tag")]
    public void Input_validation_rejects_unsafe_requests(string operation, string approve, string newSeed, string eventName, string version, string message)
    {
        if (OperatingSystem.IsWindows()) return;
        var result = RunStep("Validate inputs", ValidateEnv(operation, approve, newSeed, eventName, version));
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(message, result.Output);
    }

    [Theory]
    [InlineData("check", "", "schedule", "v1.2.3", "binary")]
    [InlineData("plan", "", "workflow_dispatch", "v0.4.0-rc.1", "binary")]
    [InlineData("apply", Digest, "workflow_dispatch", "0123456789abcdef0123456789abcdef01234567", "source")]
    public void Input_validation_selects_exact_install_mode_and_a_protected_base(string operation, string approve, string eventName, string version, string mode)
    {
        if (OperatingSystem.IsWindows()) return;
        var result = RunStep("Validate inputs", ValidateEnv(operation, approve, "false", eventName, version));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(mode, result.Outputs["install_mode"]);
        Assert.Equal(Path.Combine(home, "runner-temp"), result.Outputs["safe_base"]);
    }

    [Fact]
    public void Input_validation_avoids_group_writable_runner_temp()
    {
        if (OperatingSystem.IsWindows()) return;
        var environment = ValidateEnv("check", "", "false", "workflow_dispatch", "v1.2.3");
        File.SetUnixFileMode(environment["RUNNER_TEMP"], (UnixFileMode)0b111_111_111);
        var result = RunStep("Validate inputs", environment);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(environment["HOME"], result.Outputs["safe_base"]);

        File.SetUnixFileMode(environment["HOME"], (UnixFileMode)0b111_111_111);
        result = RunStep("Validate inputs", environment);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("group/world-writable", result.Output);
    }

    [Theory]
    [InlineData("source", false)]
    [InlineData("binary", false)]
    [InlineData("source", true)]
    [InlineData("binary", true)]
    public void Installer_requires_canonical_payload_and_verifies_independently_pinned_installer(string mode, bool canonical)
    {
        if (OperatingSystem.IsWindows()) return;
        var bin = Path.Combine(home, "bin");
        Directory.CreateDirectory(bin);
        var git = Path.Combine(bin, "git");
        File.WriteAllText(git, """
            #!/usr/bin/env bash
            printf '%s\n' "$*" >> "$GIT_CALLS"
            if [[ "$1" == -C ]]; then shift 2; fi
            case "$1" in
              clone|fetch) ;;
              ls-remote) printf '%s\t%s\n' "$PAYLOAD_SHA" refs/tags/v1.2.3 ;;
              rev-parse) printf '%s\n' "$PAYLOAD_SHA" ;;
              merge-base) [[ "$4" == refs/remotes/origin/main && "$CANONICAL_PAYLOAD" == true ]] ;;
              cat-file) printf '%s\n' 'synthetic installer bytes' ;;
              *) exit 99 ;;
            esac
            """);
        File.SetUnixFileMode(git, (UnixFileMode)0b111_000_000);
        var payload = new string('b', 40);
        var calls = Path.Combine(home, "git-calls");
        var result = RunStep("Install the pinned Selfrun CLI and Cosign", new()
        {
            ["SAFE_BASE"] = home, ["INSTALL_MODE"] = mode, ["PAYLOAD_SHA"] = payload,
            ["SELFRUN_VERSION"] = mode == "source" ? payload : "v1.2.3",
            ["CANONICAL_PAYLOAD"] = canonical ? "true" : "false", ["GIT_CALLS"] = calls,
        }, bin);
        Assert.NotEqual(0, result.ExitCode);
        var trace = File.ReadAllText(calls);
        Assert.Contains($"merge-base --is-ancestor {payload} refs/remotes/origin/main", trace);
        if (canonical)
        {
            var script = Text(Step("Install the pinned Selfrun CLI and Cosign")["run"]);
            var installerBlob = Regex.Match(script, @"installer_blob=([0-9a-f]{40})").Groups[1].Value;
            Assert.NotEmpty(installerBlob);
            Assert.Contains($"cat-file blob {installerBlob}", trace);
            Assert.DoesNotContain($"cat-file blob {payload}", trace);
            var expectedDigest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(Root, "install.sh"))));
            Assert.Contains($"installer_sha256={expectedDigest}", script);
            Assert.Contains("Reviewed Selfrun installer checksum failed", result.Output);
        }
        else
        {
            Assert.DoesNotContain(" cat-file ", trace);
            Assert.Contains("is not in canonical main", result.Output);
        }
    }

    [Theory]
    [InlineData("plan", "", "KEY", "SELFRUN_SEED_CONFIG")]
    [InlineData("plan", "CONFIG", "  \n", "SELFRUN_SEED_SSH_KEY")]
    [InlineData("apply", " ", "", "SELFRUN_SEED_CONFIG, SELFRUN_SEED_SSH_KEY")]
    public void Empty_or_unpassed_required_secrets_fail_before_any_cli_run(string operation, string config, string key, string missing)
    {
        if (OperatingSystem.IsWindows()) return;
        var environment = PrepareEnv(operation, config == "CONFIG" ? Config() : config, key == "KEY" ? NewKey() : key);
        var result = RunStep("Write protected seed inputs", environment);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Required secret(s) are empty or were not passed: " + missing, result.Output);
    }

    [Theory]
    [InlineData("{\"schemaVersion\": 1, \"seedId\": \"x\"", "not valid JSON")]
    [InlineData("[1]", "schemaVersion 1")]
    [InlineData("{\"schemaVersion\": 2}", "schemaVersion 1")]
    public void Malformed_config_fails_without_echoing_contents(string config, string message)
    {
        if (OperatingSystem.IsWindows()) return;
        var result = RunStep("Write protected seed inputs", PrepareEnv("check", config, ""));
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(message, result.Output);
        Assert.DoesNotContain("seedId", result.Output);
    }

    [Fact]
    public void Encrypted_ssh_keys_are_rejected_for_unattended_runs()
    {
        if (OperatingSystem.IsWindows()) return;
        var result = RunStep("Write protected seed inputs", PrepareEnv("plan", Config(), NewKey("synthetic-passphrase")));
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("must be an unencrypted OpenSSH private key", result.Output);
    }

    [Fact]
    public void Protected_inputs_are_owner_only_normalized_and_masked()
    {
        if (OperatingSystem.IsWindows()) return;
        var key = NewKey().Replace("\n", "\r\n").TrimEnd();
        var environment = PrepareEnv("plan", Config(), key);
        environment["PROVIDER_CREDENTIAL"] = "separate-credential-value\n";
        var result = RunStep("Write protected seed inputs", environment);
        Assert.Equal(0, result.ExitCode);
        var directory = result.Outputs["dir"];
        Assert.StartsWith(environment["SAFE_BASE"], directory);
        Assert.Equal((UnixFileMode)0b111_000_000, File.GetUnixFileMode(directory));
        foreach (var name in new[] { "seed-config.json", "ssh-key", "provider-credential" })
            Assert.Equal((UnixFileMode)0b110_000_000, File.GetUnixFileMode(Path.Combine(directory, name)));
        Assert.Equal(Config(), File.ReadAllText(Path.Combine(directory, "seed-config.json")));
        Assert.Equal("separate-credential-value", File.ReadAllText(Path.Combine(directory, "provider-credential")));
        Assert.DoesNotContain("\r", File.ReadAllText(Path.Combine(directory, "ssh-key")));
        Assert.EndsWith("\n", File.ReadAllText(Path.Combine(directory, "ssh-key")));
        Assert.Contains("::add-mask::" + ProviderSecret, result.Output);
        Assert.Contains("::add-mask::separate-credential-value", result.Output);
        Assert.DoesNotContain("::add-mask::-----", result.Output);
        Assert.DoesNotContain("seed.example.net", result.Output);
    }

    [Fact]
    public void Apply_passes_exact_approval_and_files_without_secret_arguments()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Prepared("apply", credential: "separate-credential-value");
        var run = RunCli("apply", directory, 10, Report("continue_partial"), newSeed: "true");
        Assert.Equal("10", run.Outputs["exit_code"]);
        var arguments = File.ReadAllLines(Path.Combine(home, "cli-args"));
        Assert.Equal(["seed", "apply", "--config", Path.Combine(directory, "seed-config.json"),
            "--report", Path.Combine(directory, "report", "seed-report.json"),
            "--ssh-key", Path.Combine(directory, "ssh-key"),
            "--credential-file", Path.Combine(directory, "provider-credential"),
            "--new-seed", "--approve", Digest], arguments);
        Assert.DoesNotContain(arguments, argument => argument.Contains(ProviderSecret) || argument.Contains("separate-credential-value"));
        Assert.DoesNotContain("::add-mask::injected", run.Output);
        Assert.DoesNotContain(Digest, run.Output);
    }

    [Fact]
    public void Check_is_read_only_and_omits_unsupplied_key_and_new_seed()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Prepared("check", key: "");
        var run = RunCli("check", directory, 0, Report("current"));
        Assert.Equal("0", run.Outputs["exit_code"]);
        Assert.Equal(["seed", "check", "--config", Path.Combine(directory, "seed-config.json"),
            "--report", Path.Combine(directory, "report", "seed-report.json")], File.ReadAllLines(Path.Combine(home, "cli-args")));
    }

    [Fact]
    public void Plan_summary_stages_report_and_digest_for_review()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Prepared("plan");
        RunCli("plan", directory, 0, Report("new_seed", Digest), cliDigest: OtherDigest);
        var result = RunStep("Summarize and stage the non-secret report", ReportEnv("plan", directory, "0"));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("success", result.Outputs["result"]);
        Assert.Equal("new_seed", result.Outputs["classification"]);
        Assert.Equal(Digest, result.Outputs["approval_digest"]);
        var staged = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.Outputs["path"], "seed-report.json")));
        Assert.Equal("new_seed", staged.RootElement.GetProperty("classification").GetString());
        Assert.Equal(Digest, staged.RootElement.GetProperty("approval").GetString());
        Assert.Contains("| Approval digest | `" + Digest + "` |", result.Summary);
        Assert.DoesNotContain(OtherDigest, result.Summary);
        Assert.Contains("dispatch `apply` with this digest", result.Summary);
        Assert.Contains("### Plan", result.Summary);
        Assert.Contains("\"monthly\": 12.5", result.Summary);
        Assert.Contains("### Reasons", result.Summary);
        Assert.Contains("No provider resource matches seedId", result.Summary);
        Assert.Contains("Rerun with the same target to continue", result.Summary);
    }

    [Fact]
    public void Plan_without_report_approval_cannot_fall_back_to_cli_text()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Prepared("plan");
        RunCli("plan", directory, 0, Report("new_seed"));
        var result = RunStep("Summarize and stage the non-secret report", ReportEnv("plan", directory, "0"));
        AssertReportRejected(result);
        Assert.Contains("successful plan report has no plan or approval", result.Summary);
    }

    [Fact]
    public void Reports_from_the_minimum_supported_v1_contract_need_no_later_local_source_fields()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Prepared("plan");
        var report = JsonNode.Parse(Report("new_seed", Digest))!.AsObject();
        foreach (var name in new[] { "artifactTrust", "previousLocalSourceDigest", "previousLocalSourceRevision" })
            Assert.True(report["plan"]!.AsObject().Remove(name));
        foreach (var name in new[] { "artifactTrust", "sourceArchiveSha256" })
            Assert.True(report["observation"]!.AsObject().Remove(name));
        RunCli("plan", directory, 0, report.ToJsonString());
        var result = RunStep("Summarize and stage the non-secret report", ReportEnv("plan", directory, "0"));
        Assert.True(result.ExitCode == 0, result.Output + result.Summary);
        Assert.Equal(Digest, result.Outputs["approval_digest"]);
    }

    [Theory]
    [InlineData("10", "handoff_pending", 0)]
    [InlineData("11", "upgrade_required", 1)]
    [InlineData("12", "reconciliation_required", 1)]
    [InlineData("3", "error", 1)]
    public void Exit_codes_map_to_summary_results_and_job_status(string code, string expected, int jobExit)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Prepared("apply");
        RunCli("apply", directory, int.Parse(code), Report("current"));
        var result = RunStep("Summarize and stage the non-secret report", ReportEnv("apply", directory, code));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.Outputs["result"]);
        Assert.Contains("| Result | `" + expected + "` |", result.Summary);
        if (expected == "upgrade_required") Assert.Contains("never upgrades", result.Summary);
        var outcome = RunStep("Report seed outcome", new Dictionary<string, string> { ["EXIT_CODE"] = code });
        Assert.Equal(jobExit, outcome.ExitCode);
    }

    [Theory]
    [InlineData(10, "handoff_pending", 0)]
    [InlineData(3, "error", 1)]
    public void Artifact_transport_failure_warns_without_changing_cli_outcome(int code, string expected, int jobExit)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Prepared("apply");
        var run = RunCli("apply", directory, code, Report("continue_partial", target: true));
        var report = RunStep("Summarize and stage the non-secret report",
            ReportEnv("apply", directory, run.Outputs["exit_code"]));
        Assert.Equal(0, report.ExitCode);
        Assert.Equal(expected, report.Outputs["result"]);
        Assert.True(File.Exists(Path.Combine(report.Outputs["path"], "seed-report.json")));

        var upload = Step("Upload non-secret report");
        Assert.Equal("upload", Text(upload["id"]));
        Assert.Equal("always() && steps.report.outputs.path != ''", Text(upload["if"]));
        Assert.Equal("true", Text(upload["continue-on-error"]));
        Assert.Equal("error", Text(Map(upload, "with")["if-no-files-found"]));
        Assert.Equal(["Upload non-secret report"], Steps.Where(step =>
            step.Children.TryGetValue(new YamlScalarNode("continue-on-error"), out var value)
            && Text(value) == "true").Select(Name));
        Assert.False(Job.Children.ContainsKey(new YamlScalarNode("continue-on-error")));

        // Substitute only the remote action; run the real warning and outcome scripts locally.
        Assert.NotEqual(0, Execute("bash", ["-c", "echo 'Synthetic artifact service failure' >&2; exit 1"], new()).ExitCode);
        Assert.Equal("always() && steps.upload.outcome == 'failure'", Text(Step("Warn if report upload failed")["if"]));
        var warning = RunStep("Warn if report upload failed", new());
        Assert.Equal(0, warning.ExitCode);
        Assert.Contains("::warning::Non-secret report upload failed", warning.Output);
        Assert.Contains("Do not retry apply", warning.Summary);
        Assert.Contains("| Server ID | <code>12345</code> |", report.Summary);
        Assert.Contains("| IPv4 | <code>203.0.113.10</code> |", report.Summary);
        Assert.Contains("| Image | <code>42</code> |", report.Summary);
        Assert.Contains("| Primary IP ID | <code>6789</code> |", report.Summary);
        var outcome = RunStep("Report seed outcome", new() { ["EXIT_CODE"] = run.Outputs["exit_code"] });
        Assert.Equal("always() && steps.run.outcome == 'success'", Text(Step("Report seed outcome")["if"]));
        Assert.Equal(jobExit, outcome.ExitCode);
    }

    [Theory]
    [InlineData("{invalid-json", "not valid JSON")]
    [InlineData("[]", "not a JSON object")]
    [InlineData("{\"kind\":\"untrusted\",\"kind\":\"selfrun-seed-report\"}", "not valid JSON")]
    [InlineData("{\"schemaVersion\":NaN}", "not valid JSON")]
    [InlineData("secret", "contained supplied secret material")]
    public void Invalid_apply_reports_fail_before_artifact_transport(string content, string message)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Prepared("apply");
        RunCli("apply", directory, 0, content == "secret" ? Report("current", note: ProviderSecret) : content);
        var report = RunStep("Summarize and stage the non-secret report", ReportEnv("apply", directory, "0"));
        AssertReportRejected(report);
        Assert.Contains("::error::", report.Output);
        Assert.Contains(message, report.Output);
        Assert.DoesNotContain(ProviderSecret, report.Output + report.Summary);
        Assert.False(Step("Summarize and stage the non-secret report").Children.ContainsKey(new YamlScalarNode("continue-on-error")));
    }

    [Fact]
    public void Reports_containing_supplied_secrets_are_not_staged_and_inputs_are_removed()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Prepared("plan");
        var keyLine = File.ReadAllLines(Path.Combine(directory, "ssh-key"))[1];
        RunCli("plan", directory, 0, Report("new_seed", Digest, note: keyLine));
        var result = RunStep("Summarize and stage the non-secret report", ReportEnv("plan", directory, "0"));
        AssertReportRejected(result);
        Assert.DoesNotContain(keyLine, result.Summary);
        Assert.Contains("was not uploaded", result.Summary);

        var cleanup = RunStep("Remove protected inputs", new Dictionary<string, string> { ["SEED_DIR"] = directory, ["CLI_DIR"] = "" });
        Assert.Equal(0, cleanup.ExitCode);
        Assert.False(Directory.Exists(directory));
    }

    private string Prepared(string operation, string key = "KEY", string credential = "", string? config = null)
    {
        var environment = PrepareEnv(operation, config ?? Config(), key == "KEY" ? NewKey() : key);
        environment["PROVIDER_CREDENTIAL"] = credential;
        var result = RunStep("Write protected seed inputs", environment);
        Assert.True(result.ExitCode == 0, result.Output);
        return result.Outputs["dir"];
    }

    [UnsupportedOSPlatform("windows")]
    private StepResult RunCli(string operation, string directory, int exitCode, string report, string newSeed = "false", string cliDigest = Digest)
    {
        var bin = Path.Combine(home, "bin");
        Directory.CreateDirectory(bin);
        var fake = Path.Combine(bin, "selfrun");
        File.WriteAllText(fake, """
            #!/usr/bin/env bash
            printf '%s\n' "$@" > "$FAKE_ARGS"
            while [[ $# -gt 0 ]]; do
              if [[ "$1" == --report ]]; then printf '%s' "$FAKE_REPORT" > "$2"; fi
              shift
            done
            echo "::add-mask::injected"
            echo "Approval digest: $FAKE_DIGEST"
            exit "$FAKE_EXIT"
            """);
        File.SetUnixFileMode(fake, (UnixFileMode)0b111_000_000);
        var result = RunStep("Run selfrun seed", new Dictionary<string, string>
        {
            ["OPERATION"] = operation, ["APPROVE"] = operation == "apply" ? Digest : "", ["NEW_SEED"] = newSeed,
            ["SEED_DIR"] = directory, ["FAKE_ARGS"] = Path.Combine(home, "cli-args"), ["FAKE_REPORT"] = report,
            ["FAKE_DIGEST"] = cliDigest, ["FAKE_EXIT"] = exitCode.ToString(),
        }, bin);
        Assert.True(result.ExitCode == 0, result.Output);
        return result;
    }

    private static string Report(string classification, string? approval = null, string note = "Rerun apply", bool target = false) =>
        JsonSerializer.Serialize(new SeedPortableReport
        {
            SeedId = SeedId, Provider = "hetzner", ProviderAccount = "hetzner-project:synthetic",
            Region = "nbg1", Size = "cx32", Architecture = "linux/amd64", Domain = "seed.example.net",
            AppDomain = "apps.example.net", RequestedRelease = "server-v0.0.1", Classification = classification,
            Result = "pending", Approval = approval,
            Plan = approval is null ? null : new(new("hetzner", "nbg1", "cx32", "seed.example.net", "apps.example.net", "server-v0.0.1"),
                new("hetzner-project:synthetic", "authorized-account-access", "42", "linux/amd64", "root", 2, 4096, 40,
                    [new("server", 12.5m, 0.02m, "USD", "monthly", "synthetic", "test fixture")],
                    DateTimeOffset.UnixEpoch, "synthetic"), Digest, new string('a', 40)),
            Target = target ? new("12345", SeedId, "nbg1", "cx32", "42", "203.0.113.10", "6789") : null,
            Reasons = ["No provider resource matches seedId."],
            NextActions = ["Rerun with the same target to continue", note],
        }, SeedJournal.Json);

    [Theory]
    [InlineData(2, "selfrun-seed-report")]
    [InlineData(1, "other-report")]
    public void Unsupported_report_schema_is_not_trusted_or_staged(int schemaVersion, string kind)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Prepared("plan");
        var report = JsonNode.Parse(Report("new_seed", Digest))!.AsObject();
        report["schemaVersion"] = schemaVersion;
        report["kind"] = kind;
        RunCli("plan", directory, 0, report.ToJsonString(), cliDigest: OtherDigest);
        var result = RunStep("Summarize and stage the non-secret report", ReportEnv("plan", directory, "0"));
        AssertReportRejected(result);
        Assert.Contains("not a supported selfrun-seed-report", result.Summary);
    }

    [Theory]
    [InlineData("target", "unexpected", "true")]
    [InlineData("target", "id", "12345")]
    [InlineData("observation", "prepared", "0")]
    [InlineData("plan.quote.costs.0", "monthly", "true")]
    [InlineData("plan.quote", "cpus", "2.0")]
    [InlineData("", "approval", "\"not-a-digest\"")]
    [InlineData("", "nextActions", "[null]")]
    [InlineData("", "providerAccount", null)]
    public void V1_report_structure_is_checked_recursively(string path, string field, string? value)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Prepared("plan");
        var report = JsonNode.Parse(Report("new_seed", Digest, target: true))!;
        var node = path.Split('.', StringSplitOptions.RemoveEmptyEntries).Aggregate(report,
            (parent, part) => int.TryParse(part, out var index) ? parent[index]! : parent[part]!);
        if (value is null)
            node.AsObject().Remove(field);
        else
            node[field] = JsonNode.Parse(value);
        RunCli("plan", directory, 0, report.ToJsonString());
        var result = RunStep("Summarize and stage the non-secret report", ReportEnv("plan", directory, "0"));
        AssertReportRejected(result);
        Assert.Contains("v1 CLI report structure", result.Summary);
    }

    [Theory]
    [InlineData(false, "x!")]
    [InlineData(true, "q\u00e9!")]
    public void Short_supplied_credentials_are_rejected_even_when_json_escaped(bool embedded, string credential)
    {
        if (OperatingSystem.IsWindows()) return;
        var config = Config().Replace("providerCredential", "ProviderCredential", StringComparison.Ordinal)
            .Replace(ProviderSecret, embedded ? credential : "", StringComparison.Ordinal);
        var directory = Prepared("plan", credential: embedded ? "" : credential, config: config);
        RunCli("plan", directory, 0, Report("new_seed", Digest, note: credential));
        var result = RunStep("Summarize and stage the non-secret report", ReportEnv("plan", directory, "0"));
        AssertReportRejected(result);
        Assert.Contains("contained supplied secret material", result.Summary);
        Assert.DoesNotContain(credential, result.Output + result.Summary);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("apply", "0")]
    public void Absent_report_produces_error_instead_of_success(string operation, string exitCode)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = operation.Length == 0 ? "" : Prepared(operation);
        var result = RunStep("Summarize and stage the non-secret report",
            ReportEnv(operation.Length == 0 ? "apply" : operation, directory, exitCode));
        AssertReportRejected(result);
        Assert.Contains("No report artifact", result.Summary);
    }

    [Theory]
    [InlineData("check", false, "12", "reconciliation_required")]
    [InlineData("apply", true, "10", "handoff_pending")]
    public void Workflow_accepts_reports_from_real_cli_without_network(string operation, bool target, string exitCode, string outcome)
    {
        if (OperatingSystem.IsWindows()) return;
        var config = JsonNode.Parse(Config())!.AsObject();
        config.Remove("providerCredential");
        if (target)
            config["target"] = JsonNode.Parse("""{"serverId":"12345","ipv4":"203.0.113.10","image":"42","primaryIpId":"6789"}""");
        var directory = Prepared(operation, key: target ? "KEY" : "", config: config.ToJsonString());
        var bin = Path.Combine(home, "bin");
        Directory.CreateDirectory(bin);
        var cli = Path.Combine(bin, "selfrun");
        File.WriteAllText(cli, "#!/usr/bin/env bash\nexec \"$CLI_TEST_HOST\" \"$CLI_TEST_DLL\" \"$@\"\n");
        File.SetUnixFileMode(cli, (UnixFileMode)0b111_000_000);
        var keyscan = Path.Combine(bin, "ssh-keyscan");
        File.WriteAllText(keyscan, "#!/bin/sh\nexit 1\n");
        File.SetUnixFileMode(keyscan, (UnixFileMode)0b111_000_000);
        var run = RunStep("Run selfrun seed", new()
        {
            ["OPERATION"] = operation, ["APPROVE"] = target ? Digest : "", ["NEW_SEED"] = "false",
            ["SEED_DIR"] = directory, ["CLI_TEST_DLL"] = typeof(CliApplication).Assembly.Location,
            ["CLI_TEST_HOST"] = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
        }, bin);
        Assert.Equal(exitCode, run.Outputs["exit_code"]);
        var result = RunStep("Summarize and stage the non-secret report", ReportEnv(operation, directory, exitCode));
        Assert.True(result.ExitCode == 0, result.Output + result.Summary);
        Assert.Equal(outcome, result.Outputs["result"]);
        Assert.Equal(File.ReadAllText(Path.Combine(directory, "report", "seed-report.json")),
            File.ReadAllText(Path.Combine(result.Outputs["path"], "seed-report.json")));
        if (target)
        {
            Assert.Contains("| Server ID | <code>12345</code> |", result.Summary);
            Assert.Contains("| IPv4 | <code>203.0.113.10</code> |", result.Summary);
            Assert.Contains("| Image | <code>42</code> |", result.Summary);
            Assert.Matches(@"\| SSH key \| `SHA256:[A-Za-z0-9+/]{43}` \|", result.Summary);
            Assert.Contains("pins its first SSH host key automatically", result.Summary);
        }
    }

    private static void AssertReportRejected(StepResult result)
    {
        Assert.NotEqual(0, result.ExitCode);
        Assert.False(result.Outputs.ContainsKey("path"));
        Assert.Equal("error", result.Outputs["result"]);
        Assert.Equal("", result.Outputs["classification"]);
        Assert.Equal("", result.Outputs["approval_digest"]);
    }

    [UnsupportedOSPlatform("windows")]
    private Dictionary<string, string> ValidateEnv(string operation, string approve, string newSeed, string eventName, string version)
    {
        var temp = Path.Combine(home, "runner-temp");
        var user = Path.Combine(home, "runner-home");
        foreach (var path in new[] { temp, user })
        {
            Directory.CreateDirectory(path);
            File.SetUnixFileMode(path, (UnixFileMode)0b111_000_000);
        }
        return new Dictionary<string, string>
        {
            ["OPERATION"] = operation, ["ENVIRONMENT_NAME"] = "selfrun-seed", ["SELFRUN_VERSION"] = version,
            ["APPROVE"] = approve, ["NEW_SEED"] = newSeed, ["REPORT_ARTIFACT_NAME"] = "selfrun-seed-report",
            ["EVENT_NAME"] = eventName, ["RUNNER_TEMP"] = temp, ["HOME"] = user,
        };
    }

    private Dictionary<string, string> PrepareEnv(string operation, string config, string key) => new()
    {
        ["OPERATION"] = operation, ["SAFE_BASE"] = home, ["SEED_CONFIG"] = config, ["SSH_PRIVATE_KEY"] = key, ["PROVIDER_CREDENTIAL"] = "",
    };

    private Dictionary<string, string> ReportEnv(string operation, string directory, string exitCode) => new()
    {
        ["OPERATION"] = operation, ["ENVIRONMENT_NAME"] = "selfrun-seed", ["SELFRUN_VERSION"] = "v1.2.3", ["NEW_SEED"] = "false",
        ["REPORT_ARTIFACT_NAME"] = "selfrun-seed-report", ["EXIT_CODE"] = exitCode, ["SEED_DIR"] = directory,
    };

    private static string Config() => $$"""
        {"schemaVersion": 1, "seedId": "{{SeedId}}", "provider": "hetzner", "providerAccount": "hetzner-project:synthetic", "region": "nbg1", "size": "cx32",
         "domain": "seed.example.net", "appDomain": "apps.example.net", "serverVersion": "server-v0.0.1",
         "providerCredential": "{{ProviderSecret}}"}
        """;

    private string NewKey(string passphrase = "")
    {
        var path = Path.Combine(home, "key-" + Guid.NewGuid().ToString("N"));
        var result = Execute("ssh-keygen", ["-q", "-t", "ed25519", "-N", passphrase, "-C", "synthetic", "-f", path], new Dictionary<string, string>());
        Assert.True(result.ExitCode == 0, result.Output);
        return File.ReadAllText(path);
    }

    private StepResult RunStep(string name, Dictionary<string, string> environment, string? extraPath = null)
    {
        var script = Path.Combine(home, "step-" + Guid.NewGuid().ToString("N") + ".sh");
        File.WriteAllText(script, Text(Step(name)["run"]));
        var output = Path.Combine(home, "output-" + Guid.NewGuid().ToString("N"));
        var summary = Path.Combine(home, "summary-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(output, "");
        File.WriteAllText(summary, "");
        var variables = new Dictionary<string, string>(environment)
        {
            ["GITHUB_OUTPUT"] = output, ["GITHUB_STEP_SUMMARY"] = summary,
            ["PATH"] = (extraPath is null ? "" : extraPath + ":") + Environment.GetEnvironmentVariable("PATH"),
        };
        variables.TryAdd("HOME", home);
        var result = Execute("bash", ["--noprofile", "--norc", "-eo", "pipefail", script], variables);
        var outputs = File.ReadAllLines(output).Where(line => line.Contains('='))
            .Select(line => line.Split('=', 2)).ToDictionary(parts => parts[0], parts => parts[1]);
        return new StepResult(result.ExitCode, result.Output, outputs, File.ReadAllText(summary));
    }

    private static (int ExitCode, string Output) Execute(string file, string[] arguments, Dictionary<string, string> environment)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment.Clear();
        start.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH");
        foreach (var (key, value) in environment) start.Environment[key] = value;
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    private sealed record StepResult(int ExitCode, string Output, Dictionary<string, string> Outputs, string Summary);

    private static string WorkflowPath => Path.Combine(Root, ".github", "workflows", "seed.yml");
    private static YamlMappingNode Job => Map(Map(Workflow, "jobs"), "seed");
    private static IEnumerable<YamlMappingNode> Steps => ((YamlSequenceNode)Job["steps"]).Children.Cast<YamlMappingNode>();
    private static YamlMappingNode Step(string name) => Steps.Single(step => Name(step) == name);
    private static string Name(YamlMappingNode step) => step.Children.TryGetValue(new YamlScalarNode("name"), out var name) ? Text(name) : "";
    private static YamlMappingNode Map(YamlMappingNode node, string key) => (YamlMappingNode)node[key];
    private static string Text(YamlNode node) => ((YamlScalarNode)node).Value ?? "";

    private static string Yaml(YamlNode node)
    {
        var stream = new YamlStream(new YamlDocument(node));
        using var writer = new StringWriter();
        stream.Save(writer, false);
        return writer.ToString();
    }

    private static YamlMappingNode Load()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(WorkflowPath)));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Selfrun.slnx"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
