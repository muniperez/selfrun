// SPDX-License-Identifier: MPL-2.0
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Selfrun.Cli.Commands;

namespace Selfrun.Cli.Seed;

internal static partial class SeedLocalSource
{
    internal static async Task<(string Archive, string Digest)> PackageDirectoryAsync(
        string sourceDirectory, string version, string? expectedRevision, string operation, CancellationToken ct)
    {
        SeedGuard.Require(version.Length <= 128 && Regex.IsMatch(version, @"\A[0-9]+\.[0-9]+\.[0-9]+-local\.[A-Za-z0-9]+(?:[.-][A-Za-z0-9]+)*\z"),
            "Source-directory upgrades require a distinct version such as 1.2.3-local.1.");
        SeedGuard.Require(expectedRevision is null || Regex.IsMatch(expectedRevision, @"\A[0-9a-f]{40}\z"),
            "The optional source revision guard must be a full lowercase commit SHA.");
        SeedGuard.Require(Guid.TryParseExact(operation, "D", out var id) && operation == id.ToString(),
            "Invalid source-package operation.");
        var root = Path.GetFullPath(sourceDirectory).TrimEnd(Path.DirectorySeparatorChar);
        SeedGuard.Require(System.IO.Directory.Exists(root), "Source directory must be an existing clean Git checkout.");
        SeedFiles.NoLinks(root);
        var gitRoot = (await Git("rev-parse", "--show-toplevel")).TrimEnd('\r', '\n').Replace('/', Path.DirectorySeparatorChar);
        SeedGuard.Require(string.Equals(Path.GetFullPath(gitRoot).TrimEnd(Path.DirectorySeparatorChar), root,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
            "Select the Git checkout root, not a subdirectory.");
        var revision = (await Git("rev-parse", "--verify", "HEAD")).Trim();
        SeedGuard.Require(Regex.IsMatch(revision, @"\A[0-9a-f]{40}\z") && (expectedRevision is null || expectedRevision == revision),
            "The checkout HEAD differs from the selected source revision.");
        await Clean();
        var directory = Path.Combine(root, ".local", "artifacts", "instance-upgrade", operation);
        var archive = Path.Combine(directory, "source-" + revision + "-" + version + ".tar.gz");
        var ignored = await SeedProcess.RunAsync("git", ["--no-pager", "-C", root, "check-ignore", "--quiet", "--", archive], null, ct);
        SeedGuard.Require(ignored.ExitCode == 0, "Source packages must remain under the checkout's ignored .local/artifacts/.");
        SeedFiles.Directory(directory);
        var pending = Path.Combine(directory, ".package-" + Guid.NewGuid().ToString("N") + ".pending");
        try
        {
            var start = new ProcessStartInfo("git")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
            };
            foreach (var argument in new[] { "--no-pager", "-C", root, "archive", "--format=tar", revision })
                start.ArgumentList.Add(argument);
            var inherited = new Dictionary<string, string?>();
            foreach (var name in new[] { "PATH", "HOME", "SystemRoot", "WINDIR", "USERPROFILE", "LOCALAPPDATA", "SSL_CERT_FILE", "SSL_CERT_DIR" })
                if (Environment.GetEnvironmentVariable(name) is { } value) inherited[name] = value;
            start.Environment.Clear();
            foreach (var pair in inherited) start.Environment[pair.Key] = pair.Value;
            using (var process = new Process { StartInfo = start })
            {
                try { process.Start(); }
                catch (System.ComponentModel.Win32Exception)
                {
                    throw new CliCommandException(CliExitCodes.ValidationError, "Source-directory packaging requires Git on this workstation.");
                }
                using var registration = ct.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
                var error = process.StandardError.ReadToEndAsync(ct);
                try
                {
                    using (var output = SeedFiles.Create(pending))
                    {
                        WriteSourceArchive(process.StandardOutput.BaseStream, output, "server-v" + version, revision);
                        output.Flush(true);
                    }
                    await process.WaitForExitAsync(ct);
                    await error;
                    SeedGuard.Require(process.ExitCode == 0, "Git could not archive the selected committed source.");
                }
                catch
                {
                    try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { }
                    ct.ThrowIfCancellationRequested();
                    throw;
                }
            }
            ct.ThrowIfCancellationRequested();
            await Clean();
            SeedGuard.Require((await Git("rev-parse", "--verify", "HEAD")).Trim() == revision,
                "The checkout HEAD changed during packaging; no source was approved.");
            SeedGuard.Require(new FileInfo(pending).Length is > 0 and <= 256 * 1024 * 1024, "Source package exceeds safety bounds.");
            string digest;
            using (var input = File.OpenRead(pending))
                digest = Convert.ToHexStringLower(SHA256.HashData(input));
            if (File.Exists(archive))
            {
                SeedFiles.Check(archive);
                using var input = File.OpenRead(archive);
                SeedGuard.Require(Convert.ToHexStringLower(SHA256.HashData(input)) == digest,
                    "Retained source package differs; preserve it and select the original committed source/version.");
            }
            else SeedJournal.PublishDurably(pending, archive, overwrite: false);
            return (archive, digest);
        }
        finally { File.Delete(pending); }

        async Task<string> Git(params string[] args)
        {
            var result = await SeedProcess.RunAsync("git", ["--no-pager", "-C", root, .. args], null, ct);
            SeedGuard.Require(result.ExitCode == 0, "Source-directory packaging requires a readable Git checkout and Git on this workstation.");
            return result.Output;
        }

        async Task Clean() => SeedGuard.Require(
            (await Git("status", "--porcelain", "--untracked-files=all", "--ignore-submodules=none")).Length == 0,
            "Commit or remove all source changes before approving a source-directory upgrade.");
    }
}
