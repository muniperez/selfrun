using System.Diagnostics;
using System.Text.Json;
using Selfrun.Worker.Ssh;
using Selfrun.Worker.Tests.Pipeline;

namespace Selfrun.Worker.Tests.Power;

internal sealed class SyntheticRestoreGuest : IDisposable
{
    private const string EnrollmentScriptPath = "/run/selfrun/host-enrollment.py";
    private const string EnrollmentPath = "/etc/ssh/selfrun-host-enrollment";
    private const string EnrollmentConfigPath = "/etc/ssh/sshd_config.d/01-selfrun-host-enrollment.conf";
    private readonly DirectoryInfo artifacts;
    private readonly DirectoryInfo root;
    private readonly DirectoryInfo bin;

    public SyntheticRestoreGuest()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/usr/bin/python3") ||
            !File.Exists("/usr/bin/ssh-keygen"))
            throw new PlatformNotSupportedException("Synthetic guest execution requires python3 and ssh-keygen.");

        artifacts = ServerHostKeyEnrollmentTests.CreateFixtureDirectory("restore-guest-");
        root = Directory.CreateDirectory(Path.Combine(artifacts.FullName, "root"));
        bin = Directory.CreateDirectory(Path.Combine(artifacts.FullName, "bin"));
        Directory.CreateDirectory(RootPath("/etc/ssh/sshd_config.d"));
        Directory.CreateDirectory(RootPath("/usr/sbin"));
        Directory.CreateDirectory(RootPath("/run/sshd"));
        var hostPrivateKey = RootPath("/etc/ssh/ssh_host_ed25519_key");
        RunProcess("/usr/bin/ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", hostPrivateKey);
        PriorHostKeyBlob = ReadEd25519Blob(RootPath("/etc/ssh/ssh_host_ed25519_key.pub"));

        WriteExecutable(Path.Combine(RootPath("/usr/sbin"), "sshd"),
            $"#!/bin/sh\nconfig='{RootPath(EnrollmentConfigPath)}'\n" +
            "value=$(if [ -f \"$config\" ]; then sed -n 's/^Banner //p' \"$config\"; else printf 'none'; fi)\n" +
            "printf 'banner %s\\n' \"$value\"\n");
        WriteExecutable(Path.Combine(bin.FullName, "systemctl"), "#!/bin/sh\nexit 0\n");
        WriteExecutable(Path.Combine(bin.FullName, "ssh-keygen"), """
#!/bin/sh
if [ "${SELFUN_SYNTHETIC_FAIL_SSH_KEYGEN:-0}" = "1" ]; then
    printf 'synthetic host-key generation failure\n' >&2
    exit 17
fi
exec /usr/bin/ssh-keygen "$@"
""");
        WriteExecutable(Path.Combine(bin.FullName, "python3"),
            $"#!/bin/sh\n[ \"$1\" = '{EnrollmentScriptPath}' ] || exit 127\n" +
            $"exec /usr/bin/python3 '{ShellEscape(RootPath(EnrollmentScriptPath))}'\n");
        WriteExecutable(Path.Combine(bin.FullName, "rm"),
            $"#!/bin/sh\n[ \"$1\" = '-f' ] && [ \"$2\" = '{EnrollmentScriptPath}' ] || exit 2\n" +
            $"exec /bin/rm -f '{ShellEscape(RootPath(EnrollmentScriptPath))}'\n");

        var priorSecret = ServerHostKeyEnrollment.CreateSecret();
        try
        {
            PriorBanner = ServerHostKeyEnrollmentTests.Banner(
                PriorServerId, priorSecret, PriorHostKeyBlob);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(priorSecret);
        }
        File.WriteAllText(RootPath(EnrollmentPath), PriorBanner);
        File.WriteAllText(RootPath(EnrollmentConfigPath), $"Banner {RootPath(EnrollmentPath)}\n");
    }

    private const string PriorServerId = "fedcba9876543210fedcba9876543210";
    public byte[] PriorHostKeyBlob { get; }
    public string PriorFingerprint => ServerHostKeyEnrollment.Fingerprint(PriorHostKeyBlob);
    public string PriorBanner { get; }
    public string EnrollmentScriptPathOnGuest => RootPath(EnrollmentScriptPath);
    public string CurrentBannerPath => RootPath(EnrollmentPath);
    public string CurrentConfigPath => RootPath(EnrollmentConfigPath);
    public string CurrentPublicKeyPath => RootPath("/etc/ssh/ssh_host_ed25519_key.pub");
    public string CurrentPrivateKeyPath => RootPath("/etc/ssh/ssh_host_ed25519_key");
    public string? PublicKeyBeforeEnrollment { get; private set; }
    public bool FailHostKeyGeneration { get; set; }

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
        RunSshSetup(userData);
        var script = ExtractEnrollmentScript(userData);
        var command = ExtractEnrollmentCommand(userData);
        const string productionRoot = "ROOT = pathlib.Path(\"/\")";
        var testRoot = "ROOT = pathlib.Path(" + JsonSerializer.Serialize(root.FullName) + ")";
        if (!script.Contains(productionRoot, StringComparison.Ordinal))
            throw new InvalidDataException("Generated enrollment script has no production root declaration.");
        script = script.Replace(productionRoot, testRoot, StringComparison.Ordinal);
        var scriptPath = RootPath(EnrollmentScriptPath);
        Directory.CreateDirectory(Path.GetDirectoryName(scriptPath)!);
        WriteExecutable(scriptPath, script);
        var start = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(command);
        start.Environment["PATH"] = bin.FullName + Path.PathSeparator +
            (Environment.GetEnvironmentVariable("PATH") ?? string.Empty);
        start.Environment["SELFUN_SYNTHETIC_FAIL_SSH_KEYGEN"] =
            FailHostKeyGeneration ? "1" : "0";
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start the synthetic guest startup shell.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return new GuestExecutionResult(process.ExitCode, await stdout, await stderr);
    }

    private void RunSshSetup(string userData)
    {
        // Model cc_ssh's default deletion/generation before the final-stage runcmd, using real keygen.
        // Previously this fixture skipped that phase and hid snapshot-key replacement before authentication.
        var deleteKeys = userData.Split('\n')
            .FirstOrDefault(line => line.StartsWith("ssh_deletekeys:", StringComparison.Ordinal));
        if (deleteKeys != "ssh_deletekeys: false")
        {
            foreach (var path in Directory.EnumerateFiles(RootPath("/etc/ssh"), "ssh_host_*key*"))
                File.Delete(path);
        }
        if (!File.Exists(CurrentPrivateKeyPath))
            RunProcess("/usr/bin/ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", CurrentPrivateKeyPath);
        PublicKeyBeforeEnrollment = File.Exists(CurrentPublicKeyPath)
            ? File.ReadAllText(CurrentPublicKeyPath)
            : null;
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

    private static string ExtractEnrollmentCommand(string userData)
    {
        const string start = "runcmd:\n  - ";
        var commandStart = userData.IndexOf(start, StringComparison.Ordinal);
        if (commandStart < 0)
            throw new InvalidDataException("Generated cloud-config has no enrollment startup command.");
        commandStart += start.Length;
        var commandEnd = userData.IndexOf('\n', commandStart);
        var command = commandEnd < 0 ? userData[commandStart..] : userData[commandStart..commandEnd];
        if (!command.StartsWith($"python3 {EnrollmentScriptPath};", StringComparison.Ordinal))
            throw new InvalidDataException("Generated cloud-config has an unexpected enrollment startup command.");
        return command;
    }

    private static byte[] ReadEd25519Blob(string path)
    {
        var parts = File.ReadAllText(path).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0] != ServerHostKeyEnrollment.HostKeyAlgorithm)
            throw new InvalidDataException("Synthetic guest host-key generation returned an invalid Ed25519 key.");
        return Convert.FromBase64String(parts[1]);
    }

    private static void RunProcess(string fileName, params string[] arguments)
    {
        var start = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start synthetic guest setup.");
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Synthetic guest setup failed: {stderr.GetAwaiter().GetResult()}");
    }

    private static string ShellEscape(string value) => value.Replace("'", "'\\''", StringComparison.Ordinal);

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
