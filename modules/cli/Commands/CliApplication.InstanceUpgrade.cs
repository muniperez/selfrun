// SPDX-License-Identifier: MPL-2.0
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Selfrun.Cli.Config;
using Selfrun.Cli.Seed;

namespace Selfrun.Cli.Commands;

public sealed partial class CliApplication
{
    private static readonly Regex UpgradeRevision = new(@"\A[0-9a-f]{40}\z");
    private static readonly Regex UpgradeDigest = new(@"\A[0-9a-f]{64}\z");
    private static readonly Regex UpgradeSshTarget = new(@"\A(?:[A-Za-z0-9_][A-Za-z0-9_.-]*@)?[A-Za-z0-9][A-Za-z0-9_.-]*\z");
    internal Func<IReadOnlyList<string>, byte[]?, CancellationToken, Task<SeedProcessResult>> InstanceUpgradeSsh { get; init; } =
        (args, input, ct) => SeedProcess.RunAsync("ssh", args, input, ct, useSshAgent: true);

    internal static string UpgradeTransport
    {
        get
        {
            using var stream = typeof(CliApplication).Assembly.GetManifestResourceStream("Selfrun.Cli.Seed.instance-upgrade-transport.py")!;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }

    private async Task<int> RunInstanceUpgradeAsync(string[] args, CancellationToken ct)
    {
        var mode = args.ElementAtOrDefault(0) is "status" or "restore" ? args[0] : "upgrade";
        var offset = mode == "upgrade" ? 0 : 1;
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = offset + 1; i < args.Length; i++)
        {
            var name = args[i];
            if (name is "--check" or "--prepare-only" or "--confirm-restored" or "--json" && options.TryAdd(name, "")) continue;
            if (name is not ("--ssh" or "--source" or "--sha256" or "--source-dir" or "--version" or "--revision"
                or "--ssh-key" or "--operation" or "--confirm-operation" or "--project")
                || i + 1 == args.Length || args[i + 1].StartsWith('-') || !options.TryAdd(name, args[++i]))
                throw UpgradeInvalid("Invalid instance upgrade arguments.");
        }
        if (args.Length <= offset || !options.TryGetValue("--ssh", out var target) || !UpgradeSshTarget.IsMatch(target))
            throw UpgradeInvalid("Enter the instance URL and an SSH host or alias.");
        var normalized = InstanceStore.NormalizeUrl(args[offset]);
        var url = new Uri(normalized);
        if (url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || !Regex.IsMatch(url.IdnHost, @"\A[A-Za-z0-9.-]+\z"))
            throw UpgradeInvalid("Instance upgrade requires an HTTPS hostname on the default port.");
        var suppliedOperation = options.GetValueOrDefault("--operation");
        var op = suppliedOperation ?? Guid.NewGuid().ToString();
        if (!Guid.TryParseExact(op, "D", out var operation) || operation.ToString() != op)
            throw UpgradeInvalid("Operation must be a canonical UUID.");
        var check = options.ContainsKey("--check");
        var prepareOnly = options.ContainsKey("--prepare-only");
        if (check && prepareOnly || mode != "upgrade" && (check || prepareOnly || options.ContainsKey("--source")
            || options.ContainsKey("--sha256") || options.ContainsKey("--source-dir") || options.ContainsKey("--version")
            || options.ContainsKey("--revision") || options.ContainsKey("--project") || suppliedOperation is null)
            || mode != "restore" && (options.ContainsKey("--confirm-operation") || options.ContainsKey("--confirm-restored"))
            || mode == "restore" && options.GetValueOrDefault("--confirm-operation") != op)
            throw UpgradeInvalid("Status requires --operation; restore also requires --confirm-operation with the same UUID. Upgrade modes are exclusive.");
        if (options.TryGetValue("--project", out var project) && !Regex.IsMatch(project, @"\A[a-z0-9][a-z0-9_-]{0,62}\z"))
            throw UpgradeInvalid("Project must be a valid Compose project name.");
        var sourceDirectory = options.GetValueOrDefault("--source-dir");
        if (mode == "upgrade" && (sourceDirectory is null
            ? !options.ContainsKey("--source") || !UpgradeDigest.IsMatch(options.GetValueOrDefault("--sha256") ?? "")
                || options.ContainsKey("--version") || options.ContainsKey("--revision")
            : !options.ContainsKey("--version") || options.ContainsKey("--source") || options.ContainsKey("--sha256")))
            throw UpgradeInvalid("Choose either --source with --sha256, or --source-dir with --version and optional --revision guard.");

        var ssh = new List<string>
        {
            "-T", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes", "-o", "ConnectTimeout=10",
            "-o", "ForwardAgent=no", "-o", "ClearAllForwardings=yes", "-o", "ControlMaster=no", "-o", "ControlPath=none",
            "-o", "PermitLocalCommand=no", "-o", "RequestTTY=no"
        };
        if (options.TryGetValue("--ssh-key", out var key))
            ssh.AddRange(["-o", "IdentitiesOnly=yes", "-i", Path.GetFullPath(key)]);
        ssh.AddRange(["--", target]);
        var recovery = $"selfrun instance upgrade status {normalized} --ssh {target} --operation {op}"
            + (key is null ? "" : $" --ssh-key \"{Path.GetFullPath(key)}\"");
        var json = options.ContainsKey("--json");
        void Progress(string message) { if (!json) _console.WriteLine(message); }
        Progress($"Upgrade operation: {op}");
        Progress($"Recovery/status: {recovery}");
        string? directory = null;
        JsonElement? finalResponse = null;
        try
        {
            var receipts = Path.Combine(_environment.ConfigHome, "upgrades", "receipts");
            SeedFiles.Directory(receipts);
            var receipt = Path.Combine(receipts, op + ".json");
            if (!File.Exists(receipt))
            {
                var pending = receipt + "." + Guid.NewGuid().ToString("N") + ".pending";
                SeedFiles.WriteNew(pending, JsonSerializer.SerializeToUtf8Bytes(new
                {
                    protocolVersion = 1, operationId = op, instanceUrl = normalized, sshTarget = target, recoveryCommand = recovery
                }));
                SeedJournal.PublishDurably(pending, receipt, overwrite: false);
            }
            else
            {
                SeedFiles.Check(receipt);
                var saved = Parse(await File.ReadAllTextAsync(receipt, ct));
                if (saved.GetProperty("instanceUrl").GetString() != normalized)
                    throw UpgradeInvalid("Local operation receipt belongs to a different instance.");
            }
            Progress($"Local operation receipt: {receipt}");
            JsonElement request;
            string revision;
            if (mode == "upgrade")
            {
                var archive = options.GetValueOrDefault("--source");
                var digest = options.GetValueOrDefault("--sha256");
                if (sourceDirectory is not null)
                {
                    (archive, digest) = await SeedLocalSource.PackageDirectoryAsync(sourceDirectory, options["--version"],
                        options.GetValueOrDefault("--revision"), op, ct);
                    Progress($"Approved committed source package: {archive} (SHA256 {digest}).");
                }
                directory = Path.Combine(_environment.ConfigHome, "upgrades", op + "-" + Guid.NewGuid().ToString("N"));
                var release = SeedLocalSource.Verify(Path.GetFullPath(archive!), digest!, null, directory, upgrade: true);
                revision = release.Source;
                using var metadata = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "selfrun-local-source.json"), ct));
                var tag = "server-v" + metadata.RootElement.GetProperty("serverVersion").GetString();
                if (suppliedOperation is not null)
                {
                    var resolved = Parse(await Remote(["resolve", normalized, op]));
                    request = resolved.GetProperty("request").Clone();
                    ValidateRequest(request, normalized, op);
                    if (request.GetProperty("sourceSha256").GetString() != release.Digest
                        || request.GetProperty("tag").GetString() != tag
                        || resolved.GetProperty("sourceRevision").GetString() != revision
                        || request.TryGetProperty("project", out var retainedProject) && retainedProject.GetString() != project
                        || project is not null && !request.TryGetProperty("project", out _))
                        throw UpgradeInvalid("Operation is already bound to another source or project.");
                }
                else
                {
                    var current = (await _apiClient.GetInstanceInfoAsync(InstanceStore.DeriveApiUrl(normalized), ct)).SourceRevision ?? "";
                    if (!UpgradeRevision.IsMatch(current))
                        throw UpgradeInvalid("The instance did not report a full current source revision.");
                    var fields = new Dictionary<string, object>
                    {
                        ["protocolVersion"] = 1, ["instanceUrl"] = normalized, ["expectedRevision"] = current,
                        ["sourceSha256"] = release.Digest, ["tag"] = tag, ["operationId"] = op
                    };
                    if (project is not null) fields["project"] = project;
                    request = JsonSerializer.SerializeToElement(fields);
                }
                await Remote(["upload", "source", release.Digest, release.Digest], await File.ReadAllBytesAsync(Path.Combine(directory, "source.tar.gz"), ct));
                var runner = await File.ReadAllBytesAsync(Path.Combine(directory, "instance-upgrade.py"), ct);
                await Remote(["upload", "runner", release.Digest, Convert.ToHexStringLower(SHA256.HashData(runner))], runner);
            }
            else
            {
                var resolved = Parse(await Remote(["resolve", normalized, op]));
                request = resolved.GetProperty("request").Clone();
                revision = resolved.GetProperty("sourceRevision").GetString()!;
                ValidateRequest(request, normalized, op);
                if (!UpgradeRevision.IsMatch(revision)) throw UpgradeInvalid("Invalid retained source revision.");
            }
            var encoded = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(request));
            if (mode == "upgrade")
            {
                await Action("discover", ["discovered", "checked", "prepared", "upgraded", "idle"]);
                await Action("check", ["checked"]);
                if (!check)
                {
                    await Action("prepare", ["prepared", "upgraded"]);
                    if (!prepareOnly)
                    {
                        await Action("apply", ["upgraded"]);
                        await VerifyPublic(revision);
                    }
                }
            }
            else if (mode == "restore")
                await Action(options.ContainsKey("--confirm-restored") ? "restore-confirm" : "restore",
                    options.ContainsKey("--confirm-restored") ? ["restored"] : ["restored_fenced", "restored"]);
            else
                await Action("status", ["checked", "prepared", "upgraded", "restored_fenced", "restored", "idle"]);
            return CliExitCodes.Success;

            async Task<JsonElement> Action(string action, string[] allowed)
            {
                finalResponse = null;
                var response = Parse(await Remote(["run", action, encoded, normalized, op]));
                if (response.GetProperty("operationId").GetString() != op
                    || !response.TryGetProperty("sourceRevision", out var source)
                    || !UpgradeRevision.IsMatch(source.GetString() ?? ""))
                    throw UpgradeInvalid("Upgrade response does not match the operation.");
                finalResponse = response;
                if (!allowed.Contains(response.GetProperty("state").GetString())
                    || action == "apply" && source.GetString() != revision)
                    throw new CliCommandException(CliExitCodes.NetworkOrApiUnavailable, $"Upgrade {action} did not complete successfully. {recovery}");
                Progress($"Upgrade {action}: {response.GetProperty("state").GetString()}.");
                if (action == "apply" && ManagedDnsNotice(response) is { } notice)
                    Progress(notice);
                return response;
            }

            async Task VerifyPublic(string expected)
            {
                var info = await _apiClient.GetInstanceInfoAsync(InstanceStore.DeriveApiUrl(normalized), ct);
                if (info.SourceRevision != expected)
                    throw new CliCommandException(CliExitCodes.NetworkOrApiUnavailable, $"Upgrade public revision mismatch; expected {expected}. {recovery}");
                if (!await _apiClient.IsInstanceBootstrapReadyAsync(InstanceStore.DeriveApiUrl(normalized), ct))
                    throw new CliCommandException(CliExitCodes.NetworkOrApiUnavailable, $"Upgrade bootstrap readiness was not verified. {recovery}");
                Progress($"Verified {url.IdnHost} is running {expected}.");
            }

            async Task<string> Remote(string[] arguments, byte[]? input = null)
            {
                var command = "python3 -EsB -c " + Quote(UpgradeTransport) + " " + string.Join(" ", arguments.Select(Quote));
                var result = await InstanceUpgradeSsh([.. ssh, command], input, ct);
                if (result.ExitCode != 0)
                {
                    if (arguments[0] == "run" && result.Output.Length <= 65536)
                    {
                        try
                        {
                            var failed = Parse(result.Output);
                            if (failed.GetProperty("operationId").GetString() == op
                                && failed.GetProperty("state").GetString() is "running" or "failed"
                                && UpgradeRevision.IsMatch(failed.GetProperty("sourceRevision").GetString() ?? ""))
                                finalResponse = failed;
                        }
                        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or CliCommandException) { }
                    }
                    throw new CliCommandException(CliExitCodes.NetworkOrApiUnavailable, $"Upgrade remote command failed (exit {result.ExitCode}); it may still be running. {recovery}");
                }
                if (result.Output.Length > 65536) throw UpgradeInvalid("Oversized upgrade protocol response.");
                return result.Output;
            }
        }
        catch (OperationCanceledException)
        {
            throw new CliCommandException(CliExitCodes.NetworkOrApiUnavailable, $"Upgrade interrupted, not verified; host work may continue. {recovery}");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException
            or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new CliCommandException(CliExitCodes.NetworkOrApiUnavailable, $"Invalid upgrade protocol or source archive; no success was verified. {recovery}");
        }
        finally
        {
            if (directory is not null && Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            if (json && finalResponse is { } result)
            {
                var output = new Dictionary<string, object?>
                {
                    ["protocolVersion"] = 1, ["state"] = result.GetProperty("state").GetString(),
                    ["operationId"] = result.GetProperty("operationId").GetString(),
                    ["sourceRevision"] = result.GetProperty("sourceRevision").GetString()
                };
                if (mode == "status" && result.TryGetProperty("maintenance", out var maintenance)
                    && maintenance.ValueKind == JsonValueKind.String && maintenance.GetString() is "clear" or "fenced" or "unknown")
                    output["maintenance"] = maintenance.GetString();
                _console.WriteLine(JsonSerializer.Serialize(output));
            }
        }
    }

    private static readonly Regex UpgradeCode = new(@"\A[a-z_]{1,64}\z");

    // Only fixed, non-secret upgrade facts are rendered; the host never returns token material.
    private static string? ManagedDnsNotice(JsonElement response)
    {
        if (!response.TryGetProperty("managedDns", out var dns) || dns.ValueKind != JsonValueKind.Object
            || !dns.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.String)
            return null;
        string? Text(string name) => dns.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && UpgradeCode.IsMatch(value.GetString() ?? "") ? value.GetString() : null;
        return (result.GetString(), Text("legacyWiring")) switch
        {
            ("imported", "removed") => "Managed DNS: imported the legacy Cloudflare token into the secret store and removed its container wiring. The host token file can be removed after you verify DNS.",
            ("already_stored", "removed") => "Managed DNS: a stored credential already existed and was kept; removed legacy Cloudflare token wiring. The host token file can be removed after you verify DNS.",
            ("import_failed", _) => $"Managed DNS: legacy Cloudflare token import failed ({Text("code") ?? "managed_dns_import_failed"}); legacy wiring was kept. Import it with `selfrun instance dns set`; the next upgrade removes the wiring.",
            _ => null
        };
    }

    private static JsonElement Parse(string text)
    {
        using var document = JsonDocument.Parse(text);
        if (document.RootElement.GetProperty("protocolVersion").GetInt32() != 1)
            throw UpgradeInvalid("Unsupported upgrade protocol.");
        return document.RootElement.Clone();
    }

    private static void ValidateRequest(JsonElement request, string url, string op)
    {
        if (request.GetProperty("protocolVersion").GetInt32() != 1
            || request.GetProperty("instanceUrl").GetString() != url || request.GetProperty("operationId").GetString() != op
            || !UpgradeDigest.IsMatch(request.GetProperty("sourceSha256").GetString() ?? "")
            || !UpgradeRevision.IsMatch(request.GetProperty("expectedRevision").GetString() ?? "")
            || !Regex.IsMatch(request.GetProperty("tag").GetString() ?? "", @"\Aserver-v[0-9]+\.[0-9]+\.[0-9]+(?:[-+][A-Za-z0-9.+-]+)?\z"))
            throw UpgradeInvalid("Retained request does not match the instance and operation.");
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";
    private static CliCommandException UpgradeInvalid(string message) =>
        new(CliExitCodes.ValidationError, message + " See 'selfrun help instance upgrade'.");
}
