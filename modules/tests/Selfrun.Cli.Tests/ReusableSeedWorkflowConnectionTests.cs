// SPDX-License-Identifier: MPL-2.0
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Selfrun.Cli.Commands;
using Selfrun.Cli.Seed;

namespace Selfrun.Cli.Tests;

public sealed partial class ReusableSeedWorkflowTests
{
    private static string Connection(string provider = "hetzner", string? account = null)
    {
        var config = JsonNode.Parse(Config())!.AsObject();
        config.Remove("schemaVersion");
        config.Remove("providerCredential");
        config["provider"] = provider;
        if (account is not null) config["providerAccount"] = account;
        return "selfrun://seed?" + string.Join("&", config.Select(field =>
            Uri.EscapeDataString(field.Key) + "=" + Uri.EscapeDataString(field.Value!.GetValue<string>())));
    }

    [Fact]
    public void Connection_resolves_in_selected_job_with_explicit_override_and_signed_default()
    {
        var prepare = Map(Step("Write protected seed inputs"), "env");
        Assert.Equal("${{ inputs.connection_string || vars.SELFRUN_SEED_CONNECTION }}", Text(prepare["CONNECTION_STRING"]));
        var inputs = Map(Map(Map(Workflow, "on"), "workflow_call"), "inputs");
        Assert.Equal("signed", Text(Map(inputs, "artifact_source")["default"]));
        Assert.Equal("false", Text(Map(inputs, "connection_string")["required"]));
        Assert.Equal("${{ inputs.environment }}", Text(Job["environment"]));
        Assert.Equal("inputs.artifact_source == 'local-source' && inputs.operation != 'check'",
            Text(Step("Package exact TEST local source")["if"]));
        Assert.Contains("source $expected_sha", Text(Step("Install the pinned Selfrun CLI and Cosign")["run"]));
    }

    [Theory]
    [InlineData("hetzner")]
    [InlineData("digitalocean")]
    [InlineData("vultr")]
    public void Connection_decodes_reserved_characters_unicode_and_flat_target_without_changing_identity(string provider)
    {
        if (OperatingSystem.IsWindows()) return;
        const string account = "account: café 東京 + & / ? = # %";
        var environment = PrepareEnv("check", "", "");
        environment["CONNECTION_STRING"] = Connection(provider, account)
            + "&architecture=linux%2Farm64&serverId=12345&ipv4=203.0.113.10"
            + "&hostFingerprint=SHA256%3A" + new string('A', 43) + "&image=ubuntu-24.04&primaryIpId=678";
        var result = RunStep("Write protected seed inputs", environment);
        Assert.True(result.ExitCode == 0, result.Output);
        var text = File.ReadAllText(Path.Combine(result.Outputs["dir"], "seed-config.json"));
        var config = SeedPortableConfig.Parse(text);
        Assert.Equal(SeedId, config.SeedId);
        Assert.Equal(provider, config.Provider);
        Assert.Equal(account, config.ProviderAccount);
        Assert.Equal("linux/arm64", config.Architecture);
        Assert.Equal(new SeedPortableTarget("12345", "203.0.113.10", "SHA256:" + new string('A', 43),
            "ubuntu-24.04", "678"), config.Target);
        Assert.Null(config.ProviderCredential);
        Assert.DoesNotContain("café", result.Output);
        Assert.Equal((UnixFileMode)0b110_000_000, File.GetUnixFileMode(Path.Combine(result.Outputs["dir"], "seed-config.json")));
    }

    [Fact]
    public void Connection_uses_form_url_encoding_defaults_and_preserves_explicit_creation_intent()
    {
        if (OperatingSystem.IsWindows()) return;
        var environment = PrepareEnv("check", "", "");
        environment["CONNECTION_STRING"] = Connection(account: "a b+c").Replace("%20", "+")
            + "&initialCreationIntent=" + SeedPortableConfig.CreationIntent;
        var result = RunStep("Write protected seed inputs", environment);
        Assert.True(result.ExitCode == 0, result.Output);
        var config = SeedPortableConfig.Parse(File.ReadAllText(Path.Combine(result.Outputs["dir"], "seed-config.json")));
        Assert.Equal("a b+c", config.ProviderAccount);
        Assert.Equal("linux/amd64", config.Architecture);
        Assert.Equal(SeedPortableConfig.CreationIntent, config.InitialCreationIntent);
        Assert.Null(config.Target);
    }

    [Theory]
    [InlineData("&seedId=duplicate")]
    [InlineData("&%73eedId=duplicate")]
    [InlineData("&SeedId=wrong-case")]
    [InlineData("&unknown=value")]
    [InlineData("&providerCredential=synthetic-do-not-echo")]
    [InlineData("&sshKey=synthetic-do-not-echo")]
    [InlineData("&operatorPublicKeys=synthetic-do-not-echo")]
    [InlineData("&target=synthetic-do-not-echo")]
    [InlineData("&schemaVersion=1")]
    [InlineData("&image=ubuntu-24.04")]
    [InlineData("&ipv4=203.0.113.10")]
    [InlineData("&hostFingerprint=untrusted")]
    [InlineData("&primaryIpId=123")]
    [InlineData("&architecture=")]
    [InlineData("&architecture=%20")]
    [InlineData("&architecture=linux%2Famd64%0A")]
    [InlineData("&architecture=%00")]
    [InlineData("&architecture=%7F")]
    [InlineData("&architecture=%C2%85")]
    [InlineData("&architecture=%FF")]
    [InlineData("&architecture=%C0%AF")]
    [InlineData("&architecture=%")]
    [InlineData("&architecture=%2")]
    [InlineData("&architecture=%GG")]
    [InlineData("&architecture")]
    [InlineData("&&architecture=linux%2Farm64")]
    [InlineData("#fragment")]
    [InlineData("#")]
    [InlineData("\n")]
    public void Connection_rejects_ambiguous_malformed_or_credential_fields_without_echoing(string suffix)
    {
        if (OperatingSystem.IsWindows()) return;
        var environment = PrepareEnv("check", "", "");
        environment["CONNECTION_STRING"] = Connection() + suffix;
        var result = RunStep("Write protected seed inputs", environment);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Invalid seed connection string", result.Output);
        Assert.DoesNotContain("synthetic-do-not-echo", result.Output);
        Assert.False(File.Exists(Path.Combine(result.Outputs["dir"], "seed-config.json")));
    }

    [Theory]
    [InlineData("https://seed?")]
    [InlineData("selfrun://user:password@seed?")]
    [InlineData("selfrun://seed:443?")]
    [InlineData("selfrun://seed/path?")]
    [InlineData("selfrun://SEED?")]
    [InlineData(" selfrun://seed?")]
    public void Connection_rejects_noncanonical_authority_or_path(string prefix)
    {
        if (OperatingSystem.IsWindows()) return;
        var environment = PrepareEnv("check", "", "");
        environment["CONNECTION_STRING"] = Connection().Replace("selfrun://seed?", prefix);
        Assert.NotEqual(0, RunStep("Write protected seed inputs", environment).ExitCode);
    }

    [Theory]
    [InlineData("seedId")]
    [InlineData("provider")]
    [InlineData("providerAccount")]
    [InlineData("region")]
    [InlineData("size")]
    [InlineData("domain")]
    [InlineData("appDomain")]
    [InlineData("serverVersion")]
    public void Connection_requires_every_nonempty_required_field(string name)
    {
        if (OperatingSystem.IsWindows()) return;
        foreach (var remove in new[] { false, true })
        {
            var pairs = Connection()["selfrun://seed?".Length..].Split('&');
            var environment = PrepareEnv("check", "", "");
            environment["CONNECTION_STRING"] = "selfrun://seed?" + string.Join("&", remove
                ? pairs.Where(pair => !pair.StartsWith(name + "=", StringComparison.Ordinal))
                : pairs.Select(pair => pair.StartsWith(name + "=", StringComparison.Ordinal) ? name + "=" : pair));
            Assert.NotEqual(0, RunStep("Write protected seed inputs", environment).ExitCode);
        }
    }

    [Theory]
    [InlineData("provider", "unsupported")]
    [InlineData("seedId", "not-a-stable-id")]
    [InlineData("domain", "UPPER.example.com")]
    [InlineData("serverVersion", "latest")]
    [InlineData("architecture", "linux/386")]
    [InlineData("initialCreationIntent", "true")]
    [InlineData("serverId", "../another-host")]
    public void Decoded_connection_still_passes_through_existing_cli_validation_before_use(string name, string value)
    {
        if (OperatingSystem.IsWindows()) return;
        var connection = Connection();
        var pair = Uri.EscapeDataString(name) + "=" + Uri.EscapeDataString(value);
        var query = connection["selfrun://seed?".Length..].Split('&');
        var environment = PrepareEnv("check", "", "");
        environment["CONNECTION_STRING"] = "selfrun://seed?" + string.Join("&",
            query.Where(item => !item.StartsWith(name + "=", StringComparison.Ordinal)).Append(pair));
        var result = RunStep("Write protected seed inputs", environment);
        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Throws<CliCommandException>(() => SeedPortableConfig.Parse(
            File.ReadAllText(Path.Combine(result.Outputs["dir"], "seed-config.json"))));
    }

    [Fact]
    public void Connection_rejects_legacy_ambiguity_and_does_not_infer_creation_intent()
    {
        if (OperatingSystem.IsWindows()) return;
        var environment = PrepareEnv("check", Config(), "");
        environment["CONNECTION_STRING"] = Connection();
        var result = RunStep("Write protected seed inputs", environment);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Ambiguous seed configuration", result.Output);
        environment["SEED_CONFIG"] = "";
        environment["CONNECTION_STRING"] = Connection().Replace("selfrun://seed?", "selfrun://seed/?");
        result = RunStep("Write protected seed inputs", environment);
        Assert.Equal(0, result.ExitCode);
        var config = SeedPortableConfig.Parse(File.ReadAllText(Path.Combine(result.Outputs["dir"], "seed-config.json")));
        Assert.Null(config.InitialCreationIntent);
        Assert.Null(config.Target);
    }

    [Theory]
    [InlineData("signed", "v1.2.3", true)]
    [InlineData("signed", "0123456789abcdef0123456789abcdef01234567", true)]
    [InlineData("local-source", "0123456789abcdef0123456789abcdef01234567", true)]
    [InlineData("local-source", "v1.2.3", false)]
    [InlineData("unsigned", "0123456789abcdef0123456789abcdef01234567", false)]
    public void Test_source_is_explicit_and_requires_exact_source_sha(string artifactSource, string version, bool valid)
    {
        if (OperatingSystem.IsWindows()) return;
        var environment = ValidateEnv("plan", "", "false", "workflow_dispatch", version);
        environment["ARTIFACT_SOURCE"] = artifactSource;
        Assert.Equal(valid, RunStep("Validate inputs", environment).ExitCode == 0);
    }

    [Theory]
    [InlineData("server-v1.2.3-local.reviewed", true)]
    [InlineData("server-v1.2.3", false)]
    [InlineData("server-v1.2.3-rc.1", false)]
    [InlineData("server-v1.2.3-local.bad\ninjection", false)]
    public void Test_package_version_is_derived_only_from_reviewed_server_version(string version, bool valid)
    {
        if (OperatingSystem.IsWindows()) return;
        var config = JsonNode.Parse(Config())!;
        config["serverVersion"] = version;
        var environment = PrepareEnv("check", config.ToJsonString(), "");
        environment["ARTIFACT_SOURCE"] = "local-source";
        var result = RunStep("Write protected seed inputs", environment);
        Assert.Equal(valid, result.ExitCode == 0);
        if (valid) Assert.Equal("1.2.3-local.reviewed", result.Outputs["package_version"]);
        else Assert.False(result.Outputs.ContainsKey("package_version"));
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("apply")]
    [InlineData("check")]
    public void Test_source_archive_and_digest_reach_both_mutating_cli_boundaries_but_not_check(string operation)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Prepared(operation);
        var bin = Path.Combine(home, "bin");
        Directory.CreateDirectory(bin);
        var cli = Path.Combine(bin, "selfrun");
        var arguments = Path.Combine(home, "source-args");
        File.WriteAllText(cli, "#!/usr/bin/env bash\nprintf '%s\\n' \"$@\" > \"$ARGUMENTS\"\n");
        File.SetUnixFileMode(cli, (UnixFileMode)0b111_000_000);
        var archive = Path.Combine(home, "source.tar.gz");
        File.WriteAllText(archive, "synthetic");
        var environment = new Dictionary<string, string>
        {
            ["OPERATION"] = operation, ["APPROVE"] = operation == "apply" ? Digest : "",
            ["NEW_SEED"] = "false", ["SEED_DIR"] = directory, ["ARTIFACT_SOURCE"] = "local-source",
            ["SOURCE_ARCHIVE"] = archive, ["SOURCE_DIGEST"] = Digest, ["ARGUMENTS"] = arguments,
        };
        var result = RunStep("Run selfrun seed", environment, bin);
        Assert.Equal(0, result.ExitCode);
        var args = File.ReadAllLines(arguments);
        if (operation == "check") Assert.DoesNotContain("--local-source", args);
        else Assert.Equal(["--local-source", archive, "--source-sha256", Digest], args[^4..]);
        File.Delete(arguments);
        Directory.Delete(Path.Combine(directory, "report"), true);
        environment["SOURCE_DIGEST"] = "";
        result = RunStep("Run selfrun seed", environment, bin);
        if (operation != "check")
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.False(File.Exists(arguments));
        }
    }

    [Fact]
    public void Independent_clean_runner_packages_have_identical_hashes_and_approval_inputs()
    {
        if (OperatingSystem.IsWindows()) return;
        var revision = Execute("git", ["-C", Root, "rev-parse", "HEAD"], new()).Output.Trim();
        var config = SeedPortableConfig.Parse(Config().Replace("server-v0.0.1", "server-v1.2.3-local.reviewed"));
        var packages = new List<StepResult>();
        var approvals = new List<string>();
        for (var runner = 0; runner < 2; runner++)
        {
            var clone = Path.Combine(home, "runner-" + runner);
            var result = Execute("git", ["clone", "--quiet", "--shared", "--no-checkout", Root, clone], new());
            Assert.True(result.ExitCode == 0, result.Output);
            var package = RunStep("Package exact TEST local source", new()
            {
                ["SOURCE_DIR"] = clone, ["SOURCE_SHA"] = revision, ["PACKAGE_VERSION"] = "1.2.3-local.reviewed",
            });
            Assert.True(package.ExitCode == 0, package.Output);
            packages.Add(package);
            Assert.Contains("TEST", package.Summary);
            Assert.Contains("NOT signed release trust", package.Summary);
            Assert.Equal(package.Outputs["digest"], Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(package.Outputs["archive"]))));
            var release = SeedLocalSource.Verify(package.Outputs["archive"], package.Outputs["digest"],
                config.ServerVersion, Path.Combine(home, "verified-" + runner));
            Assert.Equal(revision, release.Source);
            var state = config.State();
            state.Plan = state.Plan with { ReleaseDigest = release.Digest, ReleaseSource = release.Source, ArtifactTrust = SeedLocalSource.Trust };
            approvals.Add(SeedPortable.Approval(config, state, "new_seed", "synthetic-public-key", true));
            Assert.Empty(Execute("git", ["-C", clone, "status", "--porcelain"], new()).Output);
        }
        Assert.Equal(packages[0].Outputs["digest"], packages[1].Outputs["digest"]);
        Assert.Equal(approvals[0], approvals[1]);
        var dirtyClone = Path.Combine(home, "runner-0");
        File.Delete(packages[0].Outputs["archive"]);
        File.AppendAllText(Path.Combine(dirtyClone, "README.md"), "\nUnreviewed source\n");
        var failure = RunStep("Package exact TEST local source", new()
        {
            ["SOURCE_DIR"] = dirtyClone, ["SOURCE_SHA"] = revision, ["PACKAGE_VERSION"] = "1.2.3-local.reviewed",
        });
        Assert.NotEqual(0, failure.ExitCode);
        Assert.False(File.Exists(packages[0].Outputs["archive"]));
        Assert.False(failure.Outputs.ContainsKey("digest"));
    }
}
