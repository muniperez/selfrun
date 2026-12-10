// SPDX-License-Identifier: MPL-2.0
using System.Security.Cryptography;
using Selfrun.Cli.Commands;
using Selfrun.Cli.Seed;

namespace Selfrun.Tests;

public sealed class SeedLocalSourcePackageTests : IDisposable
{
    private readonly string home = Path.GetFullPath(Path.Combine(".local", "artifacts", "source-package-" + Guid.NewGuid().ToString("N")));
    private const string Operation = "ebc1cdb5-d32b-468a-bfb4-4584540d24fb";
    public void Dispose() { if (Directory.Exists(home)) Directory.Delete(home, true); }

    internal static async Task<(string Root, string Revision)> Checkout(string home)
    {
        SeedFiles.Directory(home);
        var root = Path.Combine(home, "checkout");
        SeedFiles.Directory(root);
        foreach (var name in new[] { "modules/api/Dockerfile", "modules/dashboard/Dockerfile", "modules/worker/Dockerfile",
            "packaging/server/bundle/server_install.py", "packaging/server/release.json", "scripts/self-hosting/local_source.py",
            "scripts/self-hosting/instance_upgrade.py", "modules/tests/" + new string('a', 100) + "/fixture.txt" })
        {
            var path = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "synthetic");
        }
        File.WriteAllText(Path.Combine(root, "packaging/server/upgrade.json"), """{"schemaVersion":1,"protocolVersions":[1]}""");
        File.WriteAllText(Path.Combine(root, ".gitignore"), ".local/\n");
        await Git(root, "init", "--quiet");
        await Commit(root);
        return (root, (await Git(root, "rev-parse", "HEAD")).Trim());
    }

    private static async Task<string> Git(string root, params string[] args)
    {
        var result = await SeedProcess.RunAsync("git", ["--no-pager", "-C", root, .. args], null, default);
        Assert.Equal(0, result.ExitCode);
        return result.Output;
    }

    private static async Task Commit(string root)
    {
        await Git(root, "add", "--all");
        await Git(root, "-c", "user.name=Selfrun fixture", "-c", "user.email=fixture@example.invalid",
            "-c", "core.hooksPath=.git/no-fixture-hooks", "commit", "--quiet", "-m",
            "Synthetic source package fixture\n\nCo-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>");
    }

    [Fact]
    public async Task Clean_exact_commit_packages_deterministically_without_python_and_is_verifiable()
    {
        var source = await Checkout(home);
        var first = await SeedLocalSource.PackageDirectoryAsync(source.Root, "1.2.3-local.1", source.Revision, Operation, default);
        var second = await SeedLocalSource.PackageDirectoryAsync(source.Root, "1.2.3-local.1", source.Revision, Guid.NewGuid().ToString(), default);
        var repeated = await SeedLocalSource.PackageDirectoryAsync(source.Root, "1.2.3-local.1", source.Revision, Operation, default);
        Assert.Equal(first, repeated);
        Assert.Equal(first.Digest, second.Digest);
        Assert.StartsWith(Path.Combine(source.Root, ".local", "artifacts"), first.Archive);
        Assert.Equal("", await Git(source.Root, "status", "--porcelain", "--untracked-files=all"));
        Assert.Equal(0, (await SeedProcess.RunAsync("git", ["-C", source.Root, "check-ignore", "--quiet", first.Archive], null, default)).ExitCode);
        var verified = SeedLocalSource.Verify(first.Archive, first.Digest, "server-v1.2.3-local.1", Path.Combine(home, "verified"), upgrade: true);
        Assert.Equal(source.Revision, verified.Source);
        Assert.Equal("synthetic", File.ReadAllText(Path.Combine(home, "verified", "instance-upgrade.py")));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(first.Archive));
    }

    [Theory]
    [InlineData("tracked")]
    [InlineData("untracked")]
    [InlineData("revision")]
    [InlineData("version")]
    [InlineData("ignored")]
    [InlineData("subdirectory")]
    [InlineData("symlink")]
    public async Task Unsafe_or_unreviewed_checkout_does_not_produce_an_approved_package(string failure)
    {
        if (OperatingSystem.IsWindows() && failure == "symlink") return;
        var source = await Checkout(home);
        var root = source.Root;
        if (failure == "tracked") File.AppendAllText(Path.Combine(root, "modules/api/Dockerfile"), "\nuncommitted");
        if (failure == "untracked") File.WriteAllText(Path.Combine(root, "unreviewed.txt"), "not committed");
        if (failure == "ignored")
        {
            File.WriteAllText(Path.Combine(root, ".gitignore"), "");
            await Commit(root);
        }
        if (failure == "symlink")
        {
            File.CreateSymbolicLink(Path.Combine(root, "link.py"), "scripts/self-hosting/instance_upgrade.py");
            await Commit(root);
        }
        await Assert.ThrowsAsync<CliCommandException>(() => SeedLocalSource.PackageDirectoryAsync(
            failure == "subdirectory" ? Path.Combine(root, "modules") : root,
            failure == "version" ? "1.2.3;bad" : "1.2.3-local.1",
            failure == "revision" ? new('f', 40) : null, Operation, default));
        Assert.Empty(Directory.GetFiles(root, "source-*.tar.gz", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Existing_different_package_is_never_overwritten()
    {
        var source = await Checkout(home);
        var package = await SeedLocalSource.PackageDirectoryAsync(source.Root, "1.2.3-local.1", null, Operation, default);
        File.AppendAllText(package.Archive, "conflict");
        var previous = SHA256.HashData(File.ReadAllBytes(package.Archive));
        await Assert.ThrowsAsync<CliCommandException>(() => SeedLocalSource.PackageDirectoryAsync(
            source.Root, "1.2.3-local.1", null, Operation, default));
        Assert.Equal(previous, SHA256.HashData(File.ReadAllBytes(package.Archive)));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(package.Archive)!, "*.pending"));
    }
}
