using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Selfrun.Worker.Tests.Power;
using Selfrun.Worker.Pipeline.Steps;
using Selfrun.Worker.Ssh;

namespace Selfrun.Worker.Tests.Pipeline;

public sealed class ServerHostKeyEnrollmentTests
{
    private const string ServerId = "0123456789abcdef0123456789abcdef";
    private const string RestoreOperationId = "wake-operation-012345";

    internal static byte[] Ed25519Blob(byte[]? publicKey = null)
    {
        var name = Encoding.ASCII.GetBytes("ssh-ed25519");
        var key = publicKey ?? RandomNumberGenerator.GetBytes(32);
        return [0, 0, 0, (byte)name.Length, .. name, 0, 0, 0, 32, .. key];
    }

    // The proof format of the retired first-boot enrollment, still present in older snapshots.
    internal static string Banner(string serverId, byte[] secret, byte[] blob) =>
        "selfrun-server-host-v1 " + Convert.ToHexString(HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes(
            $"selfrun-server-host-v1\n{serverId}\nssh-ed25519 {Convert.ToBase64String(blob)}"))).ToLowerInvariant() + "\n";

    [Fact]
    public async Task RestoreCloudInitReplacesOnlyPriorSelfrunEnrollmentAndRotatesTheHostKey()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/usr/bin/python3") ||
            !File.Exists("/usr/bin/ssh-keygen"))
            return;
        using var guest = new SyntheticRestoreGuest();
        var staleObservation = guest.ReadObservation()!;
        var priorPublicKey = await File.ReadAllTextAsync(guest.CurrentPublicKeyPath);
        var secret = ServerHostKeyEnrollment.CreateSecret();
        var cloudInit = ResolveProvisionServerStep.BuildWakeCloudInit(
            "ssh-ed25519 AAAAKEY",
            ServerHostKeyEnrollment.RestoreCloudInitScriptForTest(
                ServerId, RestoreOperationId, guest.PriorFingerprint, secret, "/"));
        var observation = await guest.BootFromCloudInitAsync(cloudInit);

        Assert.Equal(priorPublicKey, guest.PublicKeyBeforeEnrollment);
        Assert.False(guest.PriorHostKeyBlob.SequenceEqual(observation.KeyBlob));
        Assert.NotEqual(guest.PriorBanner, observation.Banner);
        Assert.NotNull(ServerHostKeyEnrollment.VerifyRestore(
            ServerId, RestoreOperationId, secret, observation));
        Assert.Null(ServerHostKeyEnrollment.VerifyRestore(
            ServerId, RestoreOperationId, secret, staleObservation));
        Assert.Null(ServerHostKeyEnrollment.VerifyRestore(
            ServerId, "different-wake-operation", secret, observation));
        Assert.Null(ServerHostKeyEnrollment.VerifyRestore(
            "fedcba9876543210fedcba9876543210", RestoreOperationId, secret, observation));
        Assert.Null(ServerHostKeyEnrollment.VerifyRestore(
            ServerId, RestoreOperationId, ServerHostKeyEnrollment.CreateSecret(), observation));
        Assert.Null(ServerHostKeyEnrollment.VerifyRestore(
            ServerId, RestoreOperationId, secret,
            observation with { KeyBlob = guest.PriorHostKeyBlob }));
        var expectedProof = Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
            secret,
            Encoding.ASCII.GetBytes(
                $"selfrun-server-host-v1\n{ServerId}\n{RestoreOperationId}\nssh-ed25519 {Convert.ToBase64String(observation.KeyBlob)}")))
            .ToLowerInvariant();
        Assert.Equal($"selfrun-server-host-v1 {expectedProof}\n", observation.Banner);
        Assert.Equal($"Banner {guest.CurrentBannerPath}\n", await File.ReadAllTextAsync(guest.CurrentConfigPath));
        Assert.Contains("status=$?; rm -f /run/selfrun/host-enrollment.py; cleanup=$?",
            cloudInit);
    }

    [Fact]
    public async Task DefaultSshSetupReplacesSnapshotKeyBeforeRestoreCanAuthenticateIt()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var guest = new SyntheticRestoreGuest();
        var priorPublicKey = await File.ReadAllTextAsync(guest.CurrentPublicKeyPath);
        var secret = ServerHostKeyEnrollment.CreateSecret();
        var cloudInit = ResolveProvisionServerStep.BuildWakeCloudInit(
            "ssh-ed25519 AAAAKEY",
            ServerHostKeyEnrollment.RestoreCloudInitScriptForTest(
                ServerId, RestoreOperationId, guest.PriorFingerprint, secret, "/"))
            .Replace("ssh_deletekeys: false\n", "", StringComparison.Ordinal);

        var result = await guest.ExecuteCloudInitAsync(cloudInit);

        Assert.NotEqual(0, result.ExitCode);
        Assert.NotEqual(priorPublicKey, guest.PublicKeyBeforeEnrollment);
        Assert.Contains("does not match its retired registration", result.StandardError);
        Assert.Equal(guest.PriorBanner, guest.ReadBanner());
        Assert.Null(ServerHostKeyEnrollment.VerifyRestore(
            ServerId, RestoreOperationId, secret, guest.ReadObservation()));
        Assert.False(File.Exists(guest.EnrollmentScriptPathOnGuest));
    }

    [Theory]
    [InlineData("missing-private", "does not match its retired registration")]
    [InlineData("missing-public", "cannot be authenticated")]
    [InlineData("missing-both", "does not match its retired registration")]
    [InlineData("malformed-public", "snapshot host key is malformed")]
    public async Task RestoreCloudInitRefusesMissingOrMalformedSnapshotKeys(string damage, string error)
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var guest = new SyntheticRestoreGuest();
        if (damage is "missing-private" or "missing-both")
            File.Delete(guest.CurrentPrivateKeyPath);
        if (damage is "missing-public" or "missing-both")
            File.Delete(guest.CurrentPublicKeyPath);
        if (damage == "malformed-public")
            await File.WriteAllTextAsync(guest.CurrentPublicKeyPath, "ssh-ed25519 not-base64!\n");
        var secret = ServerHostKeyEnrollment.CreateSecret();
        var cloudInit = ResolveProvisionServerStep.BuildWakeCloudInit(
            "ssh-ed25519 AAAAKEY",
            ServerHostKeyEnrollment.RestoreCloudInitScriptForTest(
                ServerId, RestoreOperationId, guest.PriorFingerprint, secret, "/"));

        var result = await guest.ExecuteCloudInitAsync(cloudInit);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(error, result.StandardError);
        Assert.Equal(guest.PriorBanner, guest.ReadBanner());
        Assert.Equal($"Banner {guest.CurrentBannerPath}\n", await File.ReadAllTextAsync(guest.CurrentConfigPath));
        Assert.DoesNotContain(Convert.ToHexString(secret), result.StandardError, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(guest.EnrollmentScriptPathOnGuest));
    }

    [Fact]
    public async Task RestoreCloudInitPropagatesEnrollmentFailureAfterRemovingItsTemporaryScript()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/usr/bin/python3") ||
            !File.Exists("/usr/bin/ssh-keygen"))
            return;
        using var guest = new SyntheticRestoreGuest { FailHostKeyGeneration = true };
        var secret = ServerHostKeyEnrollment.CreateSecret();
        var cloudInit = ResolveProvisionServerStep.BuildWakeCloudInit(
            "ssh-ed25519 AAAAKEY",
            ServerHostKeyEnrollment.RestoreCloudInitScriptForTest(
                ServerId, RestoreOperationId, guest.PriorFingerprint, secret, "/"));

        var result = await guest.ExecuteCloudInitAsync(cloudInit);

        Assert.NotEqual(0, result.ExitCode);
        Assert.DoesNotContain(Convert.ToHexString(secret), result.StandardError, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(guest.EnrollmentScriptPathOnGuest));
        Assert.Null(guest.ReadObservation());
    }

    [Fact]
    public async Task RestoreCloudInitRefusesMismatchedPriorEnrollmentConfiguration()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/usr/bin/python3") ||
            !File.Exists("/usr/bin/ssh-keygen"))
            return;
        using var guest = new SyntheticRestoreGuest();
        var staleObservation = guest.ReadObservation()!;
        await File.WriteAllTextAsync(guest.CurrentConfigPath, "Banner /etc/ssh/not-selfrun\n");
        var mismatchedConfig = await File.ReadAllTextAsync(guest.CurrentConfigPath);
        var secret = ServerHostKeyEnrollment.CreateSecret();
        var cloudInit = ResolveProvisionServerStep.BuildWakeCloudInit(
            "ssh-ed25519 AAAAKEY",
            ServerHostKeyEnrollment.RestoreCloudInitScriptForTest(
                ServerId, RestoreOperationId, guest.PriorFingerprint, secret, "/"));

        var result = await guest.ExecuteCloudInitAsync(cloudInit);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Prior SSH enrollment files do not match", result.StandardError);
        Assert.Equal(guest.PriorBanner, guest.ReadBanner());
        Assert.Equal(mismatchedConfig, await File.ReadAllTextAsync(guest.CurrentConfigPath));
        Assert.True(staleObservation.KeyBlob.SequenceEqual(guest.ReadObservation()!.KeyBlob));
        Assert.DoesNotContain(Convert.ToHexString(secret), result.StandardError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RestoreCloudInitRefusesHostKeyThatDoesNotMatchRetiredRegistration()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/usr/bin/python3") ||
            !File.Exists("/usr/bin/ssh-keygen"))
            return;
        using var guest = new SyntheticRestoreGuest();
        var mismatchedPublicKey = $"ssh-ed25519 {Convert.ToBase64String(Ed25519Blob())} wrong@image\n";
        await File.WriteAllTextAsync(guest.CurrentPublicKeyPath, mismatchedPublicKey);
        var staleBanner = guest.ReadBanner();
        var secret = ServerHostKeyEnrollment.CreateSecret();
        var cloudInit = ResolveProvisionServerStep.BuildWakeCloudInit(
            "ssh-ed25519 AAAAKEY",
            ServerHostKeyEnrollment.RestoreCloudInitScriptForTest(
                ServerId, RestoreOperationId, guest.PriorFingerprint, secret, "/"));

        var result = await guest.ExecuteCloudInitAsync(cloudInit);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("does not match its retired registration", result.StandardError);
        Assert.Equal(staleBanner, guest.ReadBanner());
        Assert.Equal(mismatchedPublicKey, await File.ReadAllTextAsync(guest.CurrentPublicKeyPath));
        Assert.DoesNotContain(Convert.ToHexString(secret), result.StandardError, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SshClientRefusesHostsWithoutAnyPinBeforeConnecting(bool configureFile)
    {
        var directory = CreateFixtureDirectory("host-pins-");
        try
        {
            var pins = Path.Combine(directory.FullName, "host-pins");
            await File.WriteAllTextAsync(pins, "");
            var client = new SshDeploymentClient(new SshDeploymentOptions { HostKeyPinsFile = configureFile ? pins : "" }, null, new FixedPins(null));

            var refused = await Assert.ThrowsAsync<SshHostKeyTrustException>(() => client.ExecuteCommandAsync(
                "192.0.2.10", "selfrun", "unused-key", "true", (_, _) => Task.CompletedTask, CancellationToken.None));

            Assert.Equal("ssh_host_key_untrusted", refused.FailureCode);
            Assert.Contains("unregistered host", refused.Message);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [SshdFact]
    public async Task FirstKeyIsPinnedThenEnforcedAndHostPinsReTrustARebuiltServer()
    {
        await using var sshd = await LocalSshd.StartAsync();
        await sshd.ListenAsync();
        var options = new SshDeploymentOptions { Port = sshd.Port, ConnectionTimeout = TimeSpan.FromSeconds(10) };
        var target = new SshTarget(ServerId, "127.0.0.1");
        Task<int> RunAsync(FixedPins pins) => new SshDeploymentClient(options, null, pins).ExecuteCommandAsync(
            target, Environment.UserName, sshd.ClientPrivateKey, "true", (_, _) => Task.CompletedTask, CancellationToken.None);

        var firstUse = new FixedPins(null);
        Assert.Equal(0, await RunAsync(firstUse));
        Assert.Equal(sshd.Fingerprint, firstUse.Pinned);

        var other = "SHA256:" + Convert.ToBase64String(SHA256.HashData(Ed25519Blob())).TrimEnd('=');
        var rebuilt = new FixedPins(other);
        var mismatch = await Assert.ThrowsAsync<SshHostKeyTrustException>(() => RunAsync(rebuilt));
        Assert.Equal("ssh_host_key_mismatch", mismatch.FailureCode);
        Assert.Contains($"127.0.0.1 {sshd.Fingerprint}", mismatch.Message);
        Assert.Equal(other, rebuilt.Pinned);

        // A host-pins entry the server does not present never replaces the stored pin.
        options.HostKeyPinsFile = await sshd.WriteAsync("host-pins", $"127.0.0.1 {other}\n");
        var stored = new FixedPins(sshd.Fingerprint);
        Assert.Equal(0, await RunAsync(stored));
        Assert.Equal(sshd.Fingerprint, stored.Pinned);

        await sshd.WriteAsync("host-pins", $"127.0.0.1 {sshd.Fingerprint}\n");
        Assert.Equal(0, await RunAsync(rebuilt));
        Assert.Equal(sshd.Fingerprint, rebuilt.Pinned);
    }

    internal sealed class FixedPins(string? fingerprint) : ISshHostKeyPinSource
    {
        public string? Pinned { get; private set; } = fingerprint;

        public Task<string?> GetPinnedFingerprintAsync(SshTarget target, CancellationToken cancellationToken) => Task.FromResult(Pinned);

        public Task<string> PinAsync(SshTarget target, string fingerprint, string? replacing, CancellationToken cancellationToken)
        {
            if (Pinned != replacing)
                throw new SshHostKeyTrustException(SshHostKeyTrustException.MismatchFailureCode, "Pin changed.");
            Pinned = fingerprint;
            return Task.FromResult(fingerprint);
        }
    }

    internal static DirectoryInfo CreateFixtureDirectory(string prefix)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Selfrun.slnx")))
        {
            root = root.Parent ?? throw new InvalidOperationException("Repository root not found for disposable test artifacts.");
        }
        return Directory.CreateDirectory(Path.Combine(root.FullName, ".local", "artifacts", prefix + Guid.NewGuid().ToString("N")));
    }

    private static async Task<string> RunAsync(string fileName, params string[] arguments)
    {
        var start = new ProcessStartInfo(fileName) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) { start.ArgumentList.Add(argument); }
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, await error);
        return await output;
    }

    internal sealed class LocalSshd : IAsyncDisposable
    {
        private readonly DirectoryInfo _directory;
        private Process? _process;

        private LocalSshd(DirectoryInfo directory, int port) { _directory = directory; Port = port; }

        public int Port { get; }
        public string HostPublicKeyPath => Path.Combine(_directory.FullName, "host_key.pub");
        public string ClientPrivateKey { get; private set; } = "";
        public string Fingerprint { get; private set; } = "";

        public static async Task<LocalSshd> StartAsync()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var sshd = new LocalSshd(CreateFixtureDirectory("sshd-"), port);
            var dir = sshd._directory.FullName;
            await RunAsync("/usr/bin/ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", Path.Combine(dir, "host_key"));
            await RunAsync("/usr/bin/ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", Path.Combine(dir, "client_key"));
            File.Copy(Path.Combine(dir, "client_key.pub"), Path.Combine(dir, "authorized_keys"));
            sshd.ClientPrivateKey = await File.ReadAllTextAsync(Path.Combine(dir, "client_key"));
            sshd.Fingerprint = (await RunAsync("/usr/bin/ssh-keygen", "-l", "-E", "sha256", "-f", sshd.HostPublicKeyPath)).Split(' ')[1];
            return sshd;
        }

        public async Task<string> WriteAsync(string name, string content)
        {
            var path = Path.Combine(_directory.FullName, name);
            await File.WriteAllTextAsync(path, content);
            return path;
        }

        public async Task ListenAsync()
        {
            var dir = _directory.FullName;
            var config = await WriteAsync("sshd_config", $"""
                Port {Port}
                ListenAddress 127.0.0.1
                HostKey {dir}/host_key
                Banner {dir}/banner
                PidFile {dir}/sshd.pid
                AuthorizedKeysFile {dir}/authorized_keys
                StrictModes no
                UsePAM no
                PasswordAuthentication no
                KbdInteractiveAuthentication no
                PerSourcePenalties no

                """);
            var start = new ProcessStartInfo("/usr/sbin/sshd") { RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var argument in new[] { "-D", "-e", "-f", config }) { start.ArgumentList.Add(argument); }
            _process = Process.Start(start)!;
            _ = _process.StandardError.ReadToEndAsync();
            _ = _process.StandardOutput.ReadToEndAsync();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (true)
            {
                try
                {
                    using var probe = new TcpClient();
                    await probe.ConnectAsync(IPAddress.Loopback, Port);
                    return;
                }
                catch (SocketException) when (DateTime.UtcNow < deadline && !_process.HasExited)
                {
                    await Task.Delay(100);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(true);
                await _process.WaitForExitAsync();
            }
            _process?.Dispose();
            _directory.Delete(true);
        }
    }
}

public sealed class SshdFactAttribute : FactAttribute
{
    public SshdFactAttribute()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/usr/sbin/sshd") || !File.Exists("/usr/bin/ssh-keygen") ||
            !File.Exists("/usr/bin/python3"))
        {
            Skip = "Requires local OpenSSH server, ssh-keygen and python3 for the host-key enrollment regression.";
        }
    }
}
