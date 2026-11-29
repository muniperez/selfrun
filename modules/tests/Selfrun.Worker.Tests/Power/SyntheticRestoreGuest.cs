using System.Diagnostics;
using System.Text.Json;
using Selfrun.Worker.Ssh;
using Selfrun.Worker.Tests.Pipeline;

namespace Selfrun.Worker.Tests.Power;

internal sealed class SyntheticRestoreGuest : IDisposable
{
    private const string EnrollmentPath = "/etc/ssh/selfrun-host-enrollment";
    private const string EnrollmentConfigPath = "/etc/ssh/sshd_config.d/01-selfrun-host-enrollment.conf";
    private readonly DirectoryInfo artifacts;
    private readonly DirectoryInfo root;
    private readonly DirectoryInfo bin;

    public SyntheticRestoreGuest()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/usr/bin/python3"))
            throw new PlatformNotSupportedException("Synthetic guest execution requires /usr/bin/python3.");

        artifacts = ServerHostKeyEnrollmentTests.CreateFixtureDirectory("restore-guest-");
        root = Directory.CreateDirectory(Path.Combine(artifacts.FullName, "root"));
        bin = Directory.CreateDirectory(Path.Combine(artifacts.FullName, "bin"));
        Directory.CreateDirectory(RootPath("/etc/ssh/sshd_config.d"));
        Directory.CreateDirectory(RootPath("/usr/sbin"));
        Directory.CreateDirectory(RootPath("/run/sshd"));
        WriteExecutable(Path.Combine(RootPath("/usr/sbin"), "sshd"),
            $"#!/bin/sh\nconfig='{RootPath(EnrollmentConfigPath)}'\n" +
            "value=$(if [ -f \"$config\" ]; then sed -n 's/^Banner //p' \"$config\"; else printf 'none'; fi)\n" +
            "printf 'banner %s\\n' \"$value\"\n");
        WriteExecutable(Path.Combine(bin.FullName, "systemctl"), "#!/bin/sh\nexit 0\n");

        PriorHostKeyBlob = ServerHostKeyEnrollmentTests.Ed25519Blob();
        File.WriteAllText(RootPath("/etc/ssh/ssh_host_ed25519_key"), "prior private key material\n");
        File.WriteAllText(RootPath("/etc/ssh/ssh_host_ed25519_key.pub"),
            $"ssh-ed25519 {Convert.ToBase64String(PriorHostKeyBlob)} prior@image\n");
        PriorBanner = "selfrun-server-host-v1 " + new string('a', 64) + "\n";
        File.WriteAllText(RootPath(EnrollmentPath), PriorBanner);
        File.WriteAllText(RootPath(EnrollmentConfigPath), $"Banner {RootPath(EnrollmentPath)}\n");
    }

    public byte[] PriorHostKeyBlob { get; }
    public string PriorBanner { get; }
    public string CurrentBannerPath => RootPath(EnrollmentPath);
    public string CurrentConfigPath => RootPath(EnrollmentConfigPath);

    public async Task<SshHostKeyObservation> BootFromCloudInitAsync(string userData)
    {
        var result = await ExecuteCloudInitAsync(userData);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"Synthetic cloud-init enrollment failed: {result.StandardError}");
        return ReadObservation()
            ?? throw new InvalidOperationException("Synthetic guest did not publish an SSH enrollment proof.");
    }

    public async Task<GuestExecutionResult> ExecuteCloudInitAsync(string userData)
    {
        var script = ExtractEnrollmentScript(userData);
        const string productionRoot = "ROOT = pathlib.Path(\"/\")";
        var testRoot = "ROOT = pathlib.Path(" + JsonSerializer.Serialize(root.FullName) + ")";
        if (!script.Contains(productionRoot, StringComparison.Ordinal))
            throw new InvalidDataException("Generated enrollment script has no production root declaration.");
        script = script.Replace(productionRoot, testRoot, StringComparison.Ordinal);
        var scriptPath = Path.Combine(artifacts.FullName, "host-enrollment.py");
        await File.WriteAllTextAsync(scriptPath, script);
        var start = new ProcessStartInfo("/usr/bin/python3")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(scriptPath);
        start.Environment["PATH"] = bin.FullName + Path.PathSeparator +
            (Environment.GetEnvironmentVariable("PATH") ?? string.Empty);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start the synthetic guest Python interpreter.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return new GuestExecutionResult(process.ExitCode, await stdout, await stderr);
    }

    public SshHostKeyObservation? ReadObservation()
    {
        var publicKeyPath = RootPath("/etc/ssh/ssh_host_ed25519_key.pub");
        var bannerPath = RootPath(EnrollmentPath);
        if (!File.Exists(publicKeyPath) || !File.Exists(bannerPath))
            return null;
        var parts = File.ReadAllText(publicKeyPath).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0] != ServerHostKeyEnrollment.HostKeyAlgorithm)
            return null;
        return new SshHostKeyObservation(parts[0], Convert.FromBase64String(parts[1]), File.ReadAllText(bannerPath));
    }

    public string ReadBanner() => File.ReadAllText(RootPath(EnrollmentPath));

    public void Dispose() => artifacts.Delete(recursive: true);

    private string RootPath(string absolutePath) =>
        Path.Combine(root.FullName, absolutePath.TrimStart('/'));

    private static string ExtractEnrollmentScript(string userData)
    {
        const string start = "    content: |\n";
        const string end = "\nruncmd:\n";
        var contentStart = userData.IndexOf(start, StringComparison.Ordinal);
        if (contentStart < 0)
            throw new InvalidDataException("Generated cloud-init does not contain an enrollment script.");
        contentStart += start.Length;
        var contentEnd = userData.IndexOf(end, contentStart, StringComparison.Ordinal);
        if (contentEnd < 0)
            throw new InvalidDataException("Generated cloud-init enrollment script has no runcmd boundary.");
        var lines = userData[contentStart..contentEnd].TrimEnd('\n').Split('\n');
        return string.Join('\n', lines.Select(line =>
        {
            if (line.Length == 0)
                return string.Empty;
            if (!line.StartsWith("      ", StringComparison.Ordinal))
                throw new InvalidDataException("Generated cloud-init enrollment indentation is invalid.");
            return line[6..];
        }));
    }

    private static void WriteExecutable(string path, string content)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Synthetic guest execution requires Linux.");
        File.WriteAllText(path, content);
        File.SetUnixFileMode(path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    internal sealed record GuestExecutionResult(int ExitCode, string StandardOutput, string StandardError);
}
