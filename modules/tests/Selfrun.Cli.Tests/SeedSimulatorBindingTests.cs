// SPDX-License-Identifier: MPL-2.0
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Selfrun.Cli;
using Selfrun.Cli.Api;
using Selfrun.Cli.Auth;
using Selfrun.Cli.Commands;
using Selfrun.Cli.Seed;

namespace Selfrun.Tests;

public sealed class SeedSimulatorBindingTests : IDisposable
{
    private const string Address = "192.168.64.10";
    private const string Acme = "https://acme.vps-sim.example.com:14000/dir";
    private const string Hetzner = "http://192.168.64.1:18080/v1/";
    private const string Authority = "simulator-authority";
    private readonly string home = Path.GetFullPath(Path.Combine(".local", "artifacts", "seed-simulator-binding-" + Guid.NewGuid().ToString("N")));

#if SELFRUN_VPS_SIMULATOR
    private static bool SimulatorBuild => true;
#else
    private static bool SimulatorBuild => false;
#endif

    public void Dispose() { if (Directory.Exists(home)) Directory.Delete(home, true); }

    private static SeedState State(SeedSimulatorBinding? simulator = null, string address = Address)
    {
        var selection = new SeedSelection("hetzner", "fsn1", "cx22", "cloud.example.com", "apps.example.com", "server-v1.2.3-local.1");
        var quote = new SeedQuote("hetzner-project:sim", "authorized-account-access", "42", "linux/arm64", "root", 2, 2048, 40, [],
            DateTimeOffset.UnixEpoch, "synthetic");
        var state = new SeedState
        {
            Id = new('a', 32),
            Plan = new(selection, quote, new('b', 64), new('c', 40)) { ArtifactTrust = SeedLocalSource.Trust, Simulator = simulator }
        };
        state.Server = new("1", state.Id, "fsn1", "cx22", "42", address);
        return state;
    }

    private static SeedResource Target(string address = Address) => new("1", new('a', 32), "fsn1", "cx22", "42", address);

    private static byte[] Certificate(bool authority = true)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=vps-sim ACME directory", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(authority, false, 0, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return Encoding.ASCII.GetBytes(certificate.ExportCertificatePem() + "\n");
    }

    private string Input(string name, byte[] bytes)
    {
        SeedFiles.Directory(home);
        var path = Path.Combine(home, name);
        SeedFiles.WriteNew(path, bytes);
        return path;
    }

    private SeedSimulatorBinding Bind(SeedSimulatorRequest request, string release = "release")
        => SeedSimulator.Bind(request, true, Authority, Target(), Path.Combine(home, release))!;

    [Fact]
    public async Task Simulator_seed_options_are_rejected_before_any_input_unless_build_and_local_source_opt_in()
    {
        foreach (var option in new[] { new[] { "--vps-simulator-ipv4", Address }, ["--test-acme-directory", Acme], ["--test-hetzner-api", Hetzner] })
        {
            var console = new CaptureConsole();
            var args = new[] { "seed", "plan", "--config", Path.Combine(home, "missing.json"), "--report", Path.Combine(home, "r.json") }
                .Concat(option).ToArray();
            Assert.Equal(2, await Application(console).RunAsync(args, default));
            Assert.Contains(SimulatorBuild ? "require explicit --local-source" : "disabled in this CLI build", console.Errors);
            Assert.False(Directory.Exists(home));
        }
        if (SimulatorBuild) return;
        var error = Assert.Throws<CliCommandException>(() =>
            SeedSimulator.Bind(new(Address, null, null), true, Authority, Target(), Path.Combine(home, "release")));
        Assert.Contains("disabled in this CLI build", error.Message);
        var host = new SeedHost("explicit-user-key", process: (_, _, _, _, _) => throw new InvalidOperationException("No host access."),
            localSource: true);
        await Assert.ThrowsAsync<CliCommandException>(() =>
            host.InstallAsync(State(new() { Authority = Authority, PrivateIpv4 = Address }), home, false, default));
    }

    [Fact]
    public async Task Test_ACME_without_the_worker_simulator_route_is_rejected_before_reading_seed_inputs()
    {
        if (!SimulatorBuild) return;
        var console = new CaptureConsole();
        var args = new[] { "seed", "plan", "--config", Path.Combine(home, "missing.json"), "--report", Path.Combine(home, "r.json"),
            "--local-source", Path.Combine(home, "missing.tar.gz"), "--source-sha256", new string('d', 64),
            "--test-acme-directory", Acme, "--test-acme-directory-ca", Path.Combine(home, "missing.pem") };

        Assert.Equal(2, await Application(console).RunAsync(args, default));
        Assert.Contains("require --test-hetzner-api", console.Errors);
        Assert.False(Directory.Exists(home));
    }

    [Fact]
    public void Binding_requires_simulator_provider_and_its_reported_private_target()
    {
        if (!SimulatorBuild) return;
        Assert.Null(SeedSimulator.Bind(new(null, null, null), false, null, null, home));
        var binding = Bind(new(Address, null, null));
        Assert.Equal(new SeedSimulatorBinding { Authority = Authority, PrivateIpv4 = Address }, binding);
        var release = Path.Combine(home, "release");
        foreach (var (localSource, authority, target, address) in new (bool, string?, SeedResource?, string)[]
        {
            (false, Authority, Target(), Address), (true, null, Target(), Address), (true, Authority, null, Address),
            (true, Authority, Target("192.168.64.11"), Address), (true, Authority, Target("203.0.113.1"), "203.0.113.1"),
            (true, Authority, Target("100.64.0.1"), "100.64.0.1"), (true, Authority, Target(), "192.168.064.10")
        })
            Assert.Throws<CliCommandException>(() =>
                SeedSimulator.Bind(new(address, null, null), localSource, authority, target, release));
    }

    [Fact]
    public void Test_ACME_binding_hashes_one_protected_CA_certificate_and_rejects_invalid_inputs()
    {
        if (!SimulatorBuild) return;
        var ca = Certificate();
        var binding = Bind(new(null, Acme, Input("ca.pem", ca), Hetzner));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(ca)), binding.TestAcmeDirectoryCaSha256);
        Assert.Equal(Acme, binding.TestAcmeDirectory);
        Assert.Equal(ca, File.ReadAllBytes(Path.Combine(home, "release", SeedSimulator.CaFile)));

        var leaf = Input("leaf.pem", Certificate(authority: false));
        var two = Input("two.pem", [.. ca, .. ca]);
        var good = Input("good.pem", ca);
        foreach (var (directory, path) in new (string?, string?)[]
        {
            (Acme, null), (null, good), ("http://acme.vps-sim.example.com/dir", good), ("https://acme.vps-sim.example.com", good),
            ("https://acme.vps-sim.example.com/dir?x=1", good), (Acme, leaf), (Acme, two)
        })
            Assert.Throws<CliCommandException>(() => Bind(new(null, directory, path, Hetzner), "release-" + Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public void Test_Hetzner_binding_accepts_only_a_private_plain_HTTP_emulator_endpoint()
    {
        if (!SimulatorBuild) return;
        Assert.Equal(new SeedSimulatorBinding { Authority = Authority, TestHetznerApi = Hetzner }, Bind(new(null, null, null, Hetzner)));
        Assert.Throws<CliCommandException>(() =>
            SeedSimulator.Bind(new(null, null, null, Hetzner), true, null, Target(), Path.Combine(home, "release")));
        foreach (var endpoint in new[]
        {
            "http://127.0.0.1:18080/v1/", "http://169.254.169.254:80/v1/", "http://203.0.113.1:18080/v1/", "https://192.168.64.1:18080/v1/",
            "http://localhost:18080/v1/", "http://192.168.64.1/v1/", "http://192.168.64.1:18080/v1", "http://192.168.064.1:18080/v1/",
            "http://192.168.64.1:99999/v1/", "http://192.168.64.1:18080/v1/servers"
        })
            Assert.Throws<CliCommandException>(() => Bind(new(null, null, null, endpoint)));
    }

    [Fact]
    public void Approval_and_plan_show_bound_values_and_change_when_any_value_changes()
    {
        if (!SimulatorBuild) return;
        var config = new SeedPortableConfig
        {
            SchemaVersion = 1, SeedId = new('a', 32), Provider = "hetzner", ProviderAccount = "hetzner-project:sim", Region = "fsn1",
            Size = "cx22", Domain = "cloud.example.com", AppDomain = "apps.example.com", ServerVersion = "server-v1.2.3-local.1"
        };
        string Approval(SeedSimulatorBinding? binding) =>
            SeedPortable.Approval(config, State(binding), "continue_partial", "ssh-ed25519 AAAA", false);
        var bound = new SeedSimulatorBinding
            {
                Authority = Authority, PrivateIpv4 = Address, TestAcmeDirectory = Acme, TestAcmeDirectoryCaSha256 = new('d', 64),
                TestHetznerApi = Hetzner
            };

        var plan = JsonSerializer.Serialize(State(bound).Plan, SeedJournal.Json);
        Assert.Contains("\"privateIpv4\": \"" + Address + "\"", plan);
        Assert.Contains("\"testAcmeDirectory\": \"" + Acme + "\"", plan);
        Assert.Contains("\"testAcmeDirectoryCaSha256\": \"" + new string('d', 64) + "\"", plan);
        Assert.Contains("\"testHetznerApi\": \"" + Hetzner + "\"", plan);
        Assert.DoesNotContain("simulator", JsonSerializer.Serialize(State().Plan, SeedJournal.Json));

        var approvals = new[]
        {
            Approval(null), Approval(bound), Approval(bound with { PrivateIpv4 = "192.168.64.11" }),
            Approval(bound with { TestAcmeDirectoryCaSha256 = new('e', 64) }), Approval(bound with { TestAcmeDirectory = Acme + "2" }),
            Approval(bound with { Authority = "other-simulator" }), Approval(bound with { PrivateIpv4 = null }),
            Approval(bound with { TestHetznerApi = "http://192.168.64.1:18081/v1/" }), Approval(bound with { TestHetznerApi = null })
        };
        Assert.Equal(approvals.Length, approvals.Distinct().Count());
    }

    private (SeedHost Host, List<string> Commands, Dictionary<string, byte[]> Uploads) Installer(
        string? installed = null, int verifyExit = 0)
    {
        var commands = new List<string>();
        var uploads = new Dictionary<string, byte[]>();
        var host = new SeedHost("explicit-user-key", process: (executable, arguments, input, ct, agent) =>
        {
            var command = arguments.Last();
            commands.Add(command);
            if (command.Contains(" python3 -c ") && command.Contains("selfrun.seed-operation"))
                return Task.FromResult(new SeedProcessResult(0, installed ?? "null"));
            if (input is not null && command.Contains("pending=p.with_name"))
                uploads[command[(command.LastIndexOf(' ') + 1)..].Trim('\'')] = input;
            if (command.Contains("local-source.py install"))
                return Task.FromResult(new SeedProcessResult(verifyExit, verifyExit == 0 ? """{"state":"awaiting_operator"}""" : ""));
            if (command.Contains("base64.b64encode(p.read_bytes())"))
                return Task.FromResult(new SeedProcessResult(0, Convert.ToBase64String(Encoding.UTF8.GetBytes("synthetic recovery data"))));
            return Task.FromResult(new SeedProcessResult(0, ""));
        }, localSource: true);
        return (host, commands, uploads);
    }

    private SeedSimulatorBinding Release()
    {
        var release = Path.Combine(home, "release");
        SeedFiles.Directory(release);
        SeedFiles.WriteNew(Path.Combine(release, "source.tar.gz"), [1]);
        SeedFiles.WriteNew(Path.Combine(release, "local-source.py"), [2]);
        return Bind(new(Address, Acme, Input("ca.pem", Certificate()), Hetzner));
    }

    [Fact]
    public async Task Install_uploads_and_verifies_the_approved_CA_and_passes_bound_options_to_the_runner()
    {
        if (!SimulatorBuild || OperatingSystem.IsWindows()) return;
        var binding = Release();
        var (host, commands, uploads) = Installer();
        Assert.Equal("awaiting_operator", await host.InstallAsync(State(binding), home, false, default));
        var assets = "/var/lib/selfrun-seed/" + new string('a', 32) + "/assets/" + new string('b', 64);
        Assert.Equal(File.ReadAllBytes(Path.Combine(home, "release", SeedSimulator.CaFile)), uploads[assets + "/" + SeedSimulator.CaFile]);
        var install = Assert.Single(commands, x => x.Contains("local-source.py install"));
        Assert.Contains(binding.TestAcmeDirectoryCaSha256 + "'\\'' " + SeedSimulator.CaFile + " | sha256sum --check --strict", install);
        Assert.Contains("--test-acme-directory '\\''" + Acme + "'\\''", install);
        Assert.Contains("--test-acme-directory-ca '\\''" + assets + "/" + SeedSimulator.CaFile + "'\\''", install);
        Assert.Contains("--test-acme-directory-ca-sha256 '\\''" + binding.TestAcmeDirectoryCaSha256 + "'\\''", install);
        Assert.Contains("--vps-simulator-ipv4 '\\''" + Address + "'\\''", install);
        Assert.Contains("--test-hetzner-api '\\''" + Hetzner + "'\\''", install);
        Assert.True(install.IndexOf("sha256sum", StringComparison.Ordinal) < install.IndexOf("local-source.py install", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Changed_CA_or_target_or_on_host_hash_mismatch_never_runs_an_unverified_install()
    {
        if (!SimulatorBuild || OperatingSystem.IsWindows()) return;
        var binding = Release();
        var (host, commands, _) = Installer();
        await Assert.ThrowsAsync<CliCommandException>(() => host.InstallAsync(State(binding, "192.168.64.11"), home, false, default));
        await Assert.ThrowsAsync<CliCommandException>(() =>
            host.InstallAsync(State(binding with { TestAcmeDirectoryCaSha256 = new('d', 64) }), home, false, default));
        Assert.DoesNotContain(commands, x => x.Contains("local-source.py install"));

        var (failing, _, _) = Installer(verifyExit: 1);
        var error = await Assert.ThrowsAsync<CliCommandException>(() => failing.InstallAsync(State(binding), home, false, default));
        Assert.Contains("Local source build/installation failed", error.Message);
    }

    [Fact]
    public async Task Resume_requires_the_installed_test_ACME_and_Hetzner_identity_to_equal_the_approved_binding()
    {
        if (!SimulatorBuild || OperatingSystem.IsWindows()) return;
        var binding = Release();
        var route = new { baseUrl = Hetzner };
        string Installed(object? testAcme, object? testHetzner) => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1, ["product"] = "selfrun", ["installationId"] = Guid.NewGuid().ToString(),
            ["operationId"] = Guid.NewGuid().ToString(), ["releaseTag"] = "server-v1.2.3-local.1", ["sourceRevision"] = new string('c', 40),
            ["root"] = "/opt/selfrun", ["recoveryDir"] = "/var/lib/selfrun-seed/" + new string('a', 32) + "/recovery",
            ["publicAddresses"] = new[] { Address }, ["phase"] = "prepared",
            ["configuration"] = new { consoleUrl = "https://cloud.example.com", apiUrl = "https://api.cloud.example.com", appDomain = "apps.example.com" },
            ["testAcme"] = testAcme, ["testHetzner"] = testHetzner
        });
        var same = new { directory = Acme, directoryCaSha256 = binding.TestAcmeDirectoryCaSha256 };
        var installedHost = Installer(Installed(same, route)).Host;
        Assert.Equal("awaiting_operator", await installedHost.InstallAsync(State(binding), home, false, default));
        var recovery = Path.Combine(home, "recovery");
        await installedHost.ExportAsync(State(binding), home, recovery, false, default);
        Assert.Equal("synthetic recovery data", File.ReadAllText(Path.Combine(recovery, "openbao-recovery.json")));
        foreach (var (installed, hetzner, plan) in new (object?, object?, SeedSimulatorBinding?)[]
        {
            (new { directory = Acme, directoryCaSha256 = new string('d', 64) }, route, binding),
            (new { directory = Acme + "2", directoryCaSha256 = binding.TestAcmeDirectoryCaSha256 }, route, binding),
            (null, route, binding), (same, route, binding with { TestAcmeDirectory = null, TestAcmeDirectoryCaSha256 = null }),
            (same, new { baseUrl = "http://192.168.64.1:18081/v1/" }, binding), (same, null, binding),
            (same, route, binding with { TestHetznerApi = null })
        })
        {
            var (host, commands, _) = Installer(Installed(installed, hetzner));
            await Assert.ThrowsAsync<CliCommandException>(() => host.InstallAsync(State(plan), home, false, default));
            await Assert.ThrowsAsync<CliCommandException>(() => host.ExportAsync(State(plan), home, recovery, false, default));
            Assert.DoesNotContain(commands, x => x.Contains("local-source.py install"));
            Assert.DoesNotContain(commands, x => x.Contains("base64.b64encode(p.read_bytes())"));
        }
    }

    [Fact]
    public void Guided_simulator_answers_pin_a_protected_CA_copy_and_reject_invalid_or_empty_choices()
    {
        var ca = Certificate();
        var source = Input("operator-ca.pem", ca);
        var saved = Path.Combine(home, SeedSimulator.CaFile);
        var choice = Application(new CaptureConsole("simulator", "pin", Acme, source, Hetzner)).GuidedSimulatorAnswers(saved);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(ca));
        Assert.Equal(new CliApplication.GuidedSimulator(true, Acme, sha256, Hetzner), choice);
        Assert.Equal(ca, File.ReadAllBytes(saved));
        CliApplication.RequireGuidedSimulatorCa(saved, sha256);
        File.WriteAllBytes(saved, Certificate());
        Assert.Contains("CA changed", Assert.Throws<CliCommandException>(() => CliApplication.RequireGuidedSimulatorCa(saved, sha256)).Message);

        Assert.Null(Application(new CaptureConsole("")).GuidedSimulatorAnswers(saved));
        Assert.Null(Application(new CaptureConsole("simulator", "", "", "")).GuidedSimulatorAnswers(saved));
        Assert.Throws<CliCommandException>(() =>
            Application(new CaptureConsole("simulator", "", "", "http://127.0.0.1:18080/v1/")).GuidedSimulatorAnswers(saved));
        var error = Assert.Throws<CliCommandException>(() =>
            Application(new CaptureConsole("simulator", "", Acme, source, "")).GuidedSimulatorAnswers(saved));
        Assert.Contains("require --test-hetzner-api", error.Message);
    }

    private CliApplication Application(IConsole console)
    {
        var environment = CliEnvironment.ForTests("", Path.Combine(home, "unused-cli-home"));
        var token = new TokenStore(environment);
        return new(console, environment, token, new SelfrunApiClient(environment, token, new HttpClient(new NoRequests())));
    }

    private sealed class NoRequests : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new InvalidOperationException("No instance API calls.");
    }

    private sealed class CaptureConsole(params string[] inputs) : IConsole
    {
        private readonly Queue<string> answers = new(inputs);
        public string Errors = "";
        public bool SupportsAnsi => false;
        public void Write(string message) { }
        public void WriteLine(string message = "") { }
        public void WriteError(string message) => Errors += message + "\n";
        public string? ReadLine() => answers.TryDequeue(out var answer) ? answer : throw new InvalidOperationException("No prompts.");
        public ConsoleKeyInfo ReadKey(bool intercept) => throw new InvalidOperationException("No prompts.");
    }
}
