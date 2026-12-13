// SPDX-License-Identifier: MPL-2.0
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Selfrun.Cli.Commands;
using Selfrun.Cli.Seed;

namespace Selfrun.Tests;

public sealed class InstanceUpgradeTransportTests : IDisposable
{
    private readonly string home = Path.GetFullPath(Path.Combine(".local", "artifacts", "upgrade-transport-" + Guid.NewGuid().ToString("N")));
    private const string Operation = "ebc1cdb5-d32b-468a-bfb4-4584540d24fb";
    private const string Url = "https://cloud.example.com";
    private const string Revision = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    public void Dispose() { if (Directory.Exists(home)) Directory.Delete(home, true); }

    private string Script =>
        CliApplication.UpgradeTransport.Replace("BASE = \"/var/lib/selfrun-upgrade\"", "BASE = " + JsonSerializer.Serialize(home + "/host"))
            // Exercise the identical protection and publication logic without requiring a root test process.
            .Replace("info.st_uid == 0", "info.st_uid in (0, os.geteuid())")
            .Replace("require(os.geteuid() == 0)", "require(True)");

    private Task<SeedProcessResult> Run(string[] args, byte[]? input = null, string? script = null) =>
        SeedProcess.RunAsync("python3", ["-EsB", "-c", script ?? Script, .. args], input, default);

    private static string Hash(byte[] value) => Convert.ToHexStringLower(SHA256.HashData(value));

    private async Task<(byte[] Archive, byte[] Runner, string Digest)> Stage()
    {
        SeedFiles.Directory(home);
        var runner = Encoding.UTF8.GetBytes("""
            import base64, json, sys
            request = json.loads(base64.b64decode(sys.argv[3]))
            print(json.dumps({"protocolVersion": 1, "state": "checked", "sourceRevision": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "operationId": request["operationId"]}))
            """);
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionMode.Compress, true))
        using (var tar = new TarWriter(gzip))
        {
            Write("scripts/self-hosting/instance_upgrade.py", runner);
            Write("selfrun-local-source.json", JsonSerializer.SerializeToUtf8Bytes(new { sourceRevision = Revision, serverVersion = "1.2.3" }));
            void Write(string name, byte[] value)
            {
                using var data = new MemoryStream(value);
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data });
            }
        }
        var archive = buffer.ToArray();
        var sha = Hash(archive);
        Assert.Equal(0, (await Run(["upload", "source", sha, sha], archive)).ExitCode);
        Assert.Equal(0, (await Run(["upload", "runner", sha, Hash(runner)], runner)).ExitCode);
        return (archive, runner, sha);
    }

    private byte[] Request(string digest, string url = Url) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        protocolVersion = 1, instanceUrl = url, expectedRevision = Revision,
        sourceSha256 = digest, tag = "server-v1.2.3", operationId = Operation
    });

    [Fact]
    public async Task Uploader_is_byte_exact_idempotent_nonoverwriting_and_root_only()
    {
        var staged = await Stage();
        var path = home + "/host/releases/" + staged.Digest + "/source.tar.gz";
        Assert.Equal(staged.Archive, File.ReadAllBytes(path));
        Assert.Equal(0, (await Run(["upload", "source", staged.Digest, staged.Digest], staged.Archive)).ExitCode);
        var other = Encoding.UTF8.GetBytes("different approved bytes");
        Assert.NotEqual(0, (await Run(["upload", "source", staged.Digest, Hash(other)], other)).ExitCode);
        Assert.Equal(staged.Archive, File.ReadAllBytes(path));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.GetDirectoryName(path)!));
        }
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, ".upload-*"));
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("symlink")]
    [InlineData("ancestry")]
    [InlineData("permissions")]
    public async Task Uploader_rejects_bad_hash_symlinks_and_unsafe_ancestry(string failure)
    {
        var staged = await Stage();
        var path = home + "/host/runners/" + staged.Digest + ".py";
        if (failure == "symlink")
        {
            File.Delete(path);
            File.CreateSymbolicLink(path, home + "/host/releases/" + staged.Digest + "/source.tar.gz");
        }
        else if (failure == "ancestry")
        {
            Directory.Move(home + "/host/runners", home + "/retained-runners");
            Directory.CreateSymbolicLink(home + "/host/runners", home + "/retained-runners");
        }
        else if (failure == "permissions" && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(home + "/host/runners", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherWrite);
        var result = await Run(["upload", "runner", staged.Digest, failure == "hash" ? new('f', 64) : Hash(staged.Runner)], staged.Runner);
        Assert.NotEqual(0, result.ExitCode);
    }

    [Theory]
    [InlineData("runner")]
    [InlineData("archive")]
    [InlineData("host")]
    [InlineData("request-link")]
    public async Task Observational_resolver_rejects_tampering_and_cross_host_requests(string failure)
    {
        var staged = await Stage();
        var directory = home + "/host/operations/" + Operation;
        SeedFiles.Directory(directory);
        SeedFiles.WriteNew(directory + "/request.json", Request(staged.Digest, failure == "host" ? "https://wrong.example.com" : Url));
        if (failure == "runner")
            File.WriteAllText(home + "/host/runners/" + staged.Digest + ".py", "print('tampered')");
        if (failure == "archive")
            File.WriteAllText(home + "/host/releases/" + staged.Digest + "/source.tar.gz", "tampered");
        if (failure == "request-link")
        {
            File.Move(directory + "/request.json", directory + "/original.json");
            File.CreateSymbolicLink(directory + "/request.json", directory + "/original.json");
        }
        Assert.NotEqual(0, (await Run(["resolve", Url, Operation])).ExitCode);
        var direct = await Run(["run", "check", Convert.ToBase64String(Request(staged.Digest)), Url, Operation]);
        if (failure is "runner" or "archive") Assert.NotEqual(0, direct.ExitCode);
    }

    [Fact]
    public async Task Resolver_returns_only_exact_protocol_request_and_runner_uses_retained_archive()
    {
        var staged = await Stage();
        var directory = home + "/host/operations/" + Operation;
        SeedFiles.Directory(directory);
        SeedFiles.WriteNew(directory + "/request.json", Request(staged.Digest));
        var result = await Run(["resolve", Url, Operation]);
        Assert.Equal(0, result.ExitCode);
        using var resolved = JsonDocument.Parse(result.Output);
        Assert.Equal(Revision, resolved.RootElement.GetProperty("sourceRevision").GetString());
        Assert.Equal(staged.Digest, resolved.RootElement.GetProperty("request").GetProperty("sourceSha256").GetString());
        var check = await Run(["run", "check", Convert.ToBase64String(Request(staged.Digest)), Url, Operation]);
        Assert.Equal(0, check.ExitCode);
        using var response = JsonDocument.Parse(check.Output);
        Assert.Equal("checked", response.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Mutating_runner_is_systemd_owned_with_protected_log_independent_of_ssh()
    {
        var staged = await Stage();
        var capture = home + "/systemd-arguments.json";
        var shim = """
            def fake_run(command, **kwargs):
                if command[0] == "systemd-run":
                    with open(CAPTURE, "w") as stream:
                        json.dump(command, stream)
                    log = next(x.split("append:", 1)[1] for x in command if x.startswith("--property=StandardOutput=append:"))
                    with open(log, "w") as stream:
                        stream.write(json.dumps({"protocolVersion": 1, "state": "prepared", "operationId": OP, "sourceRevision": REV}))
                    return type("Result", (), {"returncode": 0})()
                raise ValueError("unexpected subprocess")
            subprocess.run = fake_run
            """.Replace("CAPTURE", JsonSerializer.Serialize(capture)).Replace("OP", JsonSerializer.Serialize(Operation))
            .Replace("REV", JsonSerializer.Serialize(Revision));
        var script = Script.Replace("\ntry:\n    os.umask", "\n" + shim + "\ntry:\n    os.umask");
        var result = await Run(["run", "prepare", Convert.ToBase64String(Request(staged.Digest)), Url, Operation], script: script);
        Assert.Equal(0, result.ExitCode);
        var arguments = JsonSerializer.Deserialize<string[]>(File.ReadAllText(capture))!;
        Assert.Contains("--wait", arguments);
        Assert.Contains("--collect", arguments);
        Assert.Contains("--unit=selfrun-upgrade-" + Operation + "-prepare", arguments);
        Assert.Contains("--property=Type=exec", arguments);
        Assert.Contains("--property=UMask=0077", arguments);
        Assert.Contains("-EsB", arguments);
        Assert.Contains(home + "/host/runners/" + staged.Digest + ".py", arguments);
    }
}
