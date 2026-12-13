// SPDX-License-Identifier: MPL-2.0
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Selfrun.Cli;
using Selfrun.Cli.Api;
using Selfrun.Cli.Auth;
using Selfrun.Cli.Commands;
using Selfrun.Cli.Seed;
using Selfrun.Common.Contracts;

namespace Selfrun.Tests;

public sealed class CliInstanceUpgradeTests : IDisposable
{
    private readonly string home = Path.GetFullPath(Path.Combine(".local", "artifacts", "instance-upgrade-" + Guid.NewGuid().ToString("N")));
    private const string Current = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Target = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Operation = "ebc1cdb5-d32b-468a-bfb4-4584540d24fb";
    private const string Url = "https://cloud.example.com";
    private const string Runner = "print('synthetic runner')\n";
    public void Dispose() { if (Directory.Exists(home)) Directory.Delete(home, true); }

    private (string Path, string Digest, byte[] Bytes) Archive(bool upgrade = true, string? extra = null, int protocol = 1, bool sourcePinned = false, int manifestProtocol = 1)
    {
        SeedFiles.Directory(home);
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionMode.Compress, true))
        using (var tar = new TarWriter(gzip))
        {
            Write("selfrun-local-source.json", JsonSerializer.Serialize(new
            {
                schemaVersion = 1, kind = SeedLocalSource.Trust, sourceRevision = Target, serverVersion = "1.2.3-local.1",
                cliCompatibility = new { protocolVersion = protocol, minimumVersion = sourcePinned ? null : "0.0.0",
                    maximumExclusiveVersion = sourcePinned ? null : "999.0.0", sourceRevisions = sourcePinned ? new[] { Target } : Array.Empty<string>() }
            }));
            foreach (var name in new[] { "modules/api/Dockerfile", "modules/dashboard/Dockerfile", "modules/worker/Dockerfile",
                "packaging/server/bundle/server_install.py", "packaging/server/release.json", "scripts/self-hosting/local_source.py" })
                Write(name, "synthetic");
            if (upgrade)
            {
                Write("scripts/self-hosting/instance_upgrade.py", Runner);
                Write("packaging/server/upgrade.json", JsonSerializer.Serialize(new { schemaVersion = 1, protocolVersions = new[] { manifestProtocol } }));
            }
            if (extra is not null) Write(extra, "unsafe");
            void Write(string name, string text)
            {
                using var data = new MemoryStream(Encoding.UTF8.GetBytes(text));
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data });
            }
        }
        var path = Path.Combine(home, "source.tar.gz");
        var bytes = buffer.ToArray();
        SeedFiles.WriteNew(path, bytes);
        return (path, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes);
    }

    private JsonElement Request(string digest, string operation = Operation, string url = Url) =>
        JsonSerializer.SerializeToElement(new
        {
            protocolVersion = 1, instanceUrl = url, expectedRevision = Current,
            sourceSha256 = digest, tag = "server-v1.2.3-local.1", operationId = operation
        });

    private (CliApplication App, Output Console, Handler Http) Create(
        Func<IReadOnlyList<string>, byte[]?, Handler, Task<SeedProcessResult>> ssh)
    {
        SeedFiles.Directory(home);
        var env = CliEnvironment.ForTests("", Path.Combine(home, "config"));
        SeedFiles.Directory(env.ConfigHome);
        var console = new Output();
        var handler = new Handler();
        var tokens = new TokenStore(env);
        var client = new SelfrunApiClient(env, tokens, new HttpClient(handler));
        return (new CliApplication(console, env, tokens, client)
        {
            InstanceUpgradeSsh = (args, input, _) => ssh(args, input, handler)
        }, console, handler);
    }

    private static string[] Upgrade(string path, string digest, params string[] extra) =>
        ["instance", "upgrade", "CLOUD.example.com/", "--ssh", "root@cloud.example.com", "--source", path, "--sha256", digest, .. extra];

    private static (string Action, JsonElement Request) Invocation(IReadOnlyList<string> args)
    {
        Assert.Contains("StrictHostKeyChecking=yes", args);
        Assert.Contains("BatchMode=yes", args);
        Assert.Contains("ForwardAgent=no", args);
        Assert.DoesNotContain("-n", args);
        Assert.Equal("root@cloud.example.com", args[^2]);
        var match = Regex.Match(args[^1], @" 'run' '([^']+)' '([^']+)' 'https://cloud.example.com' '([^']+)'$");
        Assert.True(match.Success, "Expected fixed transport runner invocation.");
        using var document = JsonDocument.Parse(Convert.FromBase64String(match.Groups[2].Value));
        return (match.Groups[1].Value, document.RootElement.Clone());
    }

    private static SeedProcessResult Response(string action, JsonElement request, string? state = null, int protocol = 1, int exit = 0) =>
        new(exit, JsonSerializer.Serialize(new
        {
            protocolVersion = protocol, state = state ?? action switch
            {
                "discover" => "discovered", "check" => "checked", "prepare" => "prepared", "apply" => "upgraded",
                "restore" => "restored_fenced", "restore-confirm" => "restored", _ => "prepared"
            },
            sourceRevision = Target, operationId = request.GetProperty("operationId").GetString()
        }));

    [Theory]
    [InlineData("", "discover,check,prepare,apply", 3)]
    [InlineData("--check", "discover,check", 1)]
    [InlineData("--prepare-only", "discover,check,prepare", 1)]
    public async Task Verified_bytes_and_release_runner_drive_modes_without_mutating_profile(string flag, string sequence, int reads)
    {
        var archive = Archive();
        var actions = new List<string>();
        var uploads = 0;
        var (app, console, http) = Create((args, input, handler) =>
        {
            if (input is not null)
            {
                Assert.Contains("StrictHostKeyChecking=yes", args);
                Assert.Contains("IdentitiesOnly=yes", args);
                Assert.Contains("-i", args);
                Assert.Equal(uploads++ == 0 ? archive.Bytes : Encoding.UTF8.GetBytes(Runner), input);
                return Task.FromResult(new SeedProcessResult(0, ""));
            }
            var call = Invocation(args);
            Assert.Equal(1, call.Request.GetProperty("protocolVersion").GetInt32());
            Assert.Equal(Url, call.Request.GetProperty("instanceUrl").GetString());
            Assert.Equal(Current, call.Request.GetProperty("expectedRevision").GetString());
            Assert.Equal(archive.Digest, call.Request.GetProperty("sourceSha256").GetString());
            Assert.Equal("server-v1.2.3-local.1", call.Request.GetProperty("tag").GetString());
            Assert.Equal("my-stack", call.Request.GetProperty("project").GetString());
            actions.Add(call.Action);
            if (call.Action == "apply") handler.Revision = Target;
            return Task.FromResult(Response(call.Action, call.Request));
        });
        var options = new[] { "--ssh-key", Path.Combine(home, "identity"), "--project", "my-stack" };
        if (flag.Length > 0) options = [.. options, flag];
        Assert.Equal(0, await app.RunAsync(Upgrade(archive.Path, archive.Digest, options), default));
        Assert.Equal(sequence, string.Join(",", actions));
        Assert.Equal(2, uploads);
        Assert.Equal(reads, http.Requests.Count);
        Assert.DoesNotContain(http.Requests, request => request.RequestUri!.AbsolutePath.EndsWith("/setup"));
        if (flag.Length == 0) Assert.EndsWith("/api/account/capabilities", http.Requests[^1].RequestUri!.AbsoluteUri);
        Assert.Contains("Upgrade operation:", console.Text);
        Assert.False(File.Exists(Path.Combine(home, "config", "instances.json")));
        Assert.False(Directory.Exists(Path.Combine(home, "config", "tokens")));
        Assert.All(http.Requests, request => Assert.Null(request.Headers.Authorization));
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("missing-runner")]
    [InlineData("unsafe-member")]
    [InlineData("protocol")]
    [InlineData("manifest-protocol")]
    public async Task Archive_rejection_precedes_all_ssh_and_public_requests(string failure)
    {
        var archive = Archive(failure != "missing-runner", failure == "unsafe-member" ? "../escape" : null,
            failure == "protocol" ? 2 : 1, manifestProtocol: failure == "manifest-protocol" ? 2 : 1);
        var (app, _, http) = Create((_, _, _) => throw new InvalidOperationException("SSH before verification"));
        Assert.NotEqual(0, await app.RunAsync(Upgrade(archive.Path, failure == "hash" ? new('f', 64) : archive.Digest), default));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Malformed_archive_with_matching_digest_is_a_sanitized_failure_before_ssh()
    {
        SeedFiles.Directory(home);
        var path = Path.Combine(home, "invalid.tar.gz");
        var bytes = Encoding.UTF8.GetBytes("not a gzip archive");
        SeedFiles.WriteNew(path, bytes);
        var (app, console, http) = Create((_, _, _) => throw new InvalidOperationException("Unexpected SSH"));
        Assert.NotEqual(0, await app.RunAsync(Upgrade(path, Convert.ToHexStringLower(SHA256.HashData(bytes))), default));
        Assert.Contains("no success was verified", console.Error);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Protocol_compatible_upgrade_accepts_other_source_pin_without_weakening_seed()
    {
        var archive = Archive(sourcePinned: true);
        var (app, _, _) = Create((args, input, _) =>
        {
            if (input is not null) return Task.FromResult(new SeedProcessResult(0, ""));
            var call = Invocation(args);
            return Task.FromResult(Response(call.Action, call.Request));
        });
        Assert.Equal(0, await app.RunAsync(Upgrade(archive.Path, archive.Digest, "--check"), default));
        Assert.Throws<CliCommandException>(() => SeedLocalSource.Verify(archive.Path, archive.Digest,
            "server-v1.2.3-local.1", Path.Combine(home, "seed-verification")));
    }

    [Theory]
    [InlineData("prepared", 0, 0)]
    [InlineData("running", 0, CliExitCodes.NetworkOrApiUnavailable)]
    [InlineData("failed", 1, CliExitCodes.NetworkOrApiUnavailable)]
    public async Task Json_status_is_one_stable_object_including_nonzero_states(string state, int remoteExit, int expected)
    {
        var request = Request(new('c', 64));
        var (app, console, _) = Create((args, _, _) =>
        {
            if (args[^1].Contains(" 'resolve' "))
                return Task.FromResult(new SeedProcessResult(0, JsonSerializer.Serialize(new
                {
                    protocolVersion = 1, request, sourceRevision = Target
                })));
            return Task.FromResult(Response("status", request, state, exit: remoteExit));
        });
        Assert.Equal(expected, await app.RunAsync(["instance", "upgrade", "status", Url, "--ssh", "root@cloud.example.com",
            "--operation", Operation, "--json"], default));
        using var json = JsonDocument.Parse(console.Text);
        Assert.Equal(4, json.RootElement.EnumerateObject().Count());
        Assert.Equal(1, json.RootElement.GetProperty("protocolVersion").GetInt32());
        Assert.Equal(state, json.RootElement.GetProperty("state").GetString());
        Assert.Equal(Operation, json.RootElement.GetProperty("operationId").GetString());
        Assert.Equal(Target, json.RootElement.GetProperty("sourceRevision").GetString());
        Assert.Single(Directory.GetFiles(Path.Combine(home, "config", "upgrades", "receipts"), "*.json"));
    }

    [Fact]
    public async Task Json_apply_emits_only_final_verified_result()
    {
        var archive = Archive();
        var (app, console, _) = Create((args, input, handler) =>
        {
            if (input is not null) return Task.FromResult(new SeedProcessResult(0, ""));
            var call = Invocation(args);
            if (call.Action == "apply") handler.Revision = Target;
            return Task.FromResult(Response(call.Action, call.Request));
        });
        Assert.Equal(0, await app.RunAsync(Upgrade(archive.Path, archive.Digest, "--json"), default));
        using var json = JsonDocument.Parse(console.Text);
        Assert.Equal("upgraded", json.RootElement.GetProperty("state").GetString());
    }

    [Theory]
    [InlineData("imported", "removed", null, "imported the legacy Cloudflare token")]
    [InlineData("already_stored", "removed", null, "stored credential already existed and was kept")]
    [InlineData("import_failed", "retained", "managed_dns_invalid", "import failed (managed_dns_invalid); legacy wiring was kept")]
    [InlineData("import_failed", "retained", "Bad Code!", "import failed (managed_dns_import_failed)")]
    public async Task Apply_reports_legacy_managed_dns_transition(string result, string wiring, string? code, string expected)
    {
        var archive = Archive();
        var (app, console, _) = Create((args, input, handler) =>
        {
            if (input is not null) return Task.FromResult(new SeedProcessResult(0, ""));
            var call = Invocation(args);
            if (call.Action != "apply") return Task.FromResult(Response(call.Action, call.Request));
            handler.Revision = Target;
            return Task.FromResult(new SeedProcessResult(0, JsonSerializer.Serialize(new
            {
                protocolVersion = 1, state = "upgraded", sourceRevision = Target,
                operationId = call.Request.GetProperty("operationId").GetString(),
                managedDns = new { result, legacyWiring = wiring, code }
            })));
        });
        Assert.Equal(0, await app.RunAsync(Upgrade(archive.Path, archive.Digest), default));
        Assert.Contains("Managed DNS: ", console.Text);
        Assert.Contains(expected, console.Text);
        Assert.DoesNotContain("Bad Code!", console.Text);
    }

    [Theory]
    [InlineData("clear", true)]
    [InlineData("fenced", true)]
    [InlineData("unknown", true)]
    [InlineData("untrusted-value", false)]
    public async Task Json_status_preserves_only_whitelisted_maintenance_without_host_secrets(string maintenance, bool include)
    {
        var request = Request(new('c', 64));
        var (app, console, _) = Create((args, _, _) =>
        {
            if (args[^1].Contains(" 'resolve' "))
                return Task.FromResult(new SeedProcessResult(0, JsonSerializer.Serialize(new
                {
                    protocolVersion = 1, request, sourceRevision = Target
                })));
            return Task.FromResult(new SeedProcessResult(0, JsonSerializer.Serialize(new
            {
                protocolVersion = 1, operationId = Operation, sourceRevision = Target, state = "prepared",
                maintenance, hostSecrets = "synthetic-private-data"
            })));
        });
        Assert.Equal(0, await app.RunAsync(["instance", "upgrade", "status", Url, "--ssh", "root@cloud.example.com",
            "--operation", Operation, "--json"], default));
        using var output = JsonDocument.Parse(console.Text);
        Assert.Equal(include, output.RootElement.TryGetProperty("maintenance", out var value));
        if (include) Assert.Equal(maintenance, value.GetString());
        Assert.Equal(include ? 5 : 4, output.RootElement.EnumerateObject().Count());
        Assert.DoesNotContain("synthetic-private-data", console.Text);
    }

    [Fact]
    public async Task Source_directory_check_packages_exact_commit_then_uses_unchanged_upgrade_protocol()
    {
        var source = await SeedLocalSourcePackageTests.Checkout(home);
        var actions = new List<string>();
        string? digest = null;
        var uploads = 0;
        var (app, _, _) = Create((args, input, _) =>
        {
            if (input is not null)
            {
                if (uploads++ == 0) digest = Convert.ToHexStringLower(SHA256.HashData(input));
                return Task.FromResult(new SeedProcessResult(0, ""));
            }
            var call = Invocation(args);
            Assert.Equal(digest, call.Request.GetProperty("sourceSha256").GetString());
            Assert.Equal("server-v1.2.3-local.1", call.Request.GetProperty("tag").GetString());
            actions.Add(call.Action);
            return Task.FromResult(Response(call.Action, call.Request));
        });
        Assert.Equal(0, await app.RunAsync(["instance", "upgrade", Url, "--ssh", "root@cloud.example.com",
            "--source-dir", source.Root, "--version", "1.2.3-local.1", "--revision", source.Revision, "--check"], default));
        Assert.Equal(["discover", "check"], actions);
        Assert.Equal(2, uploads);
    }

    [Theory]
    [InlineData("--source-dir", "checkout")]
    [InlineData("--version", "1.2.3-local.1")]
    [InlineData("--revision", Current)]
    public async Task Source_archive_and_directory_options_are_mutually_exclusive(string option, string value)
    {
        var archive = Archive();
        var (app, _, http) = Create((_, _, _) => throw new InvalidOperationException("Unexpected SSH"));
        Assert.Equal(CliExitCodes.ValidationError, await app.RunAsync(Upgrade(archive.Path, archive.Digest, option, value), default));
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("dirty")]
    [InlineData("revision")]
    [InlineData("version")]
    public async Task Source_directory_rejection_precedes_all_ssh_and_public_requests(string failure)
    {
        var source = await SeedLocalSourcePackageTests.Checkout(home);
        if (failure == "dirty") File.WriteAllText(Path.Combine(source.Root, "unreviewed.txt"), "not committed");
        var (app, _, http) = Create((_, _, _) => throw new InvalidOperationException("Unexpected SSH"));
        Assert.Equal(CliExitCodes.ValidationError, await app.RunAsync(
            ["instance", "upgrade", Url, "--ssh", "root@cloud.example.com", "--source-dir", source.Root,
                "--version", failure == "version" ? "1.2.3" : "1.2.3-local.1",
                "--revision", failure == "revision" ? new('f', 40) : source.Revision], default));
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("nonzero")]
    [InlineData("protocol")]
    [InlineData("revision")]
    [InlineData("cancel")]
    [InlineData("running")]
    [InlineData("failed")]
    [InlineData("bootstrap")]
    public async Task Nonzero_protocol_mismatch_failure_pending_and_cancellation_never_succeed(string failure)
    {
        var archive = Archive();
        var actions = new List<string>();
        var (app, console, _) = Create((args, input, handler) =>
        {
            if (input is not null) return Task.FromResult(new SeedProcessResult(0, ""));
            var call = Invocation(args);
            actions.Add(call.Action);
            if (call.Action == "prepare")
            {
                if (failure == "cancel") throw new OperationCanceledException();
                if (failure is not ("revision" or "bootstrap"))
                    return Task.FromResult(Response(call.Action, call.Request,
                        state: failure is "running" or "failed" ? failure : null,
                        protocol: failure == "protocol" ? 9 : 1, exit: failure == "nonzero" ? 255 : 0));
            }
            if (call.Action == "apply" && failure == "bootstrap")
            {
                handler.Revision = Target;
                handler.Ready = false;
            }
            return Task.FromResult(Response(call.Action, call.Request));
        });
        Assert.NotEqual(0, await app.RunAsync(Upgrade(archive.Path, archive.Digest), default));
        Assert.Contains("upgrade status", console.Text + console.Error);
        Assert.DoesNotContain("Verified cloud.example.com", console.Text);
        if (failure is not ("revision" or "bootstrap")) Assert.DoesNotContain("apply", actions);
    }

    [Theory]
    [InlineData("status", false, "status", "prepared", 0)]
    [InlineData("status", false, "status", "running", CliExitCodes.NetworkOrApiUnavailable)]
    [InlineData("status", false, "status", "failed", CliExitCodes.NetworkOrApiUnavailable)]
    [InlineData("restore", false, "restore", "restored_fenced", 0)]
    [InlineData("restore", true, "restore-confirm", "restored", 0)]
    public async Task Recovery_uses_protected_retained_request_without_archive_or_public_api(
        string mode, bool confirm, string action, string state, int expected)
    {
        var calls = 0;
        var (app, _, http) = Create((args, input, _) =>
        {
            Assert.Null(input);
            if (calls++ == 0)
            {
                Assert.EndsWith($" 'resolve' '{Url}' '{Operation}'", args[^1]);
                return Task.FromResult(new SeedProcessResult(0, JsonSerializer.Serialize(new
                {
                    protocolVersion = 1, request = Request(new('c', 64)), sourceRevision = Target
                })));
            }
            var call = Invocation(args);
            Assert.Equal(action, call.Action);
            Assert.Equal(Operation, call.Request.GetProperty("operationId").GetString());
            return Task.FromResult(Response(action, call.Request, state));
        });
        string[] command = ["instance", "upgrade", mode, Url, "--ssh", "root@cloud.example.com", "--operation", Operation];
        if (mode == "restore") command = [.. command, "--confirm-operation", Operation];
        if (confirm) command = [.. command, "--confirm-restored"];
        Assert.Equal(expected, await app.RunAsync(command, default));
        Assert.Equal(2, calls);
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("https://other.example.com", Operation)]
    [InlineData(Url, "34ae9cd0-a29a-48e8-bb5b-4c32714153a8")]
    public async Task Recovery_rejects_another_host_or_operation_before_running(string host, string op)
    {
        var calls = 0;
        var (app, _, _) = Create((_, _, _) =>
        {
            calls++;
            return Task.FromResult(new SeedProcessResult(0, JsonSerializer.Serialize(new
            {
                protocolVersion = 1, request = Request(new('c', 64), op, host), sourceRevision = Target
            })));
        });
        Assert.NotEqual(0, await app.RunAsync(["instance", "upgrade", "status", Url, "--ssh", "root@cloud.example.com", "--operation", Operation], default));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resume_keeps_original_expected_revision_while_api_is_offline_until_apply(bool prepareOnly)
    {
        var archive = Archive();
        var retained = Request(archive.Digest);
        var actions = new List<string>();
        var (app, _, http) = Create((args, input, handler) =>
        {
            if (input is not null) return Task.FromResult(new SeedProcessResult(0, ""));
            Assert.Empty(handler.Requests);
            if (args[^1].Contains(" 'resolve' "))
                return Task.FromResult(new SeedProcessResult(0, JsonSerializer.Serialize(new
                {
                    protocolVersion = 1, request = retained, sourceRevision = Target
                })));
            var call = Invocation(args);
            Assert.Equal(Current, call.Request.GetProperty("expectedRevision").GetString());
            actions.Add(call.Action);
            if (call.Action == "apply")
            {
                handler.Revision = Target;
                handler.Offline = false;
            }
            return Task.FromResult(Response(call.Action, call.Request));
        });
        http.Offline = true;
        var options = new[] { "--operation", Operation };
        if (prepareOnly) options = [.. options, "--prepare-only"];
        Assert.Equal(0, await app.RunAsync(Upgrade(archive.Path, archive.Digest, options), default));
        Assert.Equal(prepareOnly ? ["discover", "check", "prepare"] : ["discover", "check", "prepare", "apply"], actions);
        Assert.Equal(prepareOnly ? 0 : 2, http.Requests.Count);
    }

    [Theory]
    [InlineData("--ssh", "-oProxyCommand=bad")]
    [InlineData("--operation", "not-a-uuid")]
    [InlineData("--confirm-operation", Operation)]
    [InlineData("--project", "bad;project")]
    public async Task Unsafe_options_are_rejected_without_connections(string option, string value)
    {
        var archive = Archive();
        var (app, _, http) = Create((_, _, _) => throw new InvalidOperationException("Unexpected SSH"));
        Assert.Equal(CliExitCodes.ValidationError, await app.RunAsync(Upgrade(archive.Path, archive.Digest, option, value), default));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Restore_requires_explicit_matching_confirmation_before_connecting()
    {
        var (app, _, http) = Create((_, _, _) => throw new InvalidOperationException("Unexpected SSH"));
        Assert.NotEqual(0, await app.RunAsync(["instance", "upgrade", "restore", Url, "--ssh", "root@cloud.example.com", "--operation", Operation], default));
        Assert.Empty(http.Requests);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public string Revision { get; set; } = Current;
        public bool Ready { get; set; } = true;
        public bool Offline { get; set; }
        public List<HttpRequestMessage> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            if (Offline) throw new HttpRequestException("Public discovery is unavailable during recovery.");
            if (request.RequestUri!.AbsolutePath.EndsWith("/setup"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.AbsolutePath.EndsWith("/capabilities")
                    ? JsonContent.Create(new AccountCapabilitiesResponse(true, false, false, Ready ? "ready" : "blocked"))
                    : JsonContent.Create(new InstanceInfoResponse("selfrun", 1, "apps.example.com", SourceRevision: Revision))
            });
        }
    }

    private sealed class Output : IConsole
    {
        public string Text = "";
        public string Error = "";
        public bool SupportsAnsi => false;
        public void Write(string message) => Text += message;
        public void WriteLine(string message = "") => Text += message + "\n";
        public void WriteError(string message) => Error += message;
        public string? ReadLine() => throw new InvalidOperationException("Upgrade must not prompt.");
        public ConsoleKeyInfo ReadKey(bool intercept) => throw new InvalidOperationException("Upgrade must not prompt.");
    }
}
