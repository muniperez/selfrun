using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Selfrun.Worker.Ssh;

/// <summary>
/// First-boot SSH host-key enrollment for worker-provisioned servers. The worker supplies a one-time
/// secret through the server's provider-private cloud-init. After the image generates its permanent
/// Ed25519 host key, cloud-init publishes an HMAC-bound proof in an SSH pre-authentication banner.
/// The worker trusts the key only after that proof verifies against the expected registration and,
/// for restores, wake operation.
/// </summary>
public static class ServerHostKeyEnrollment
{
    // Distinct from the seed wizard's "selfrun-seed-host-v1" label.
    public const string Protocol = "selfrun-server-host-v1";
    public const string HostKeyAlgorithm = "ssh-ed25519";
    public const int SecretLength = 32;
    internal const string ScriptPath = "/run/selfrun/host-enrollment.py";

    public static byte[] CreateSecret() => RandomNumberGenerator.GetBytes(SecretLength);

    public static bool IsValidServerId(string serverId) => Regex.IsMatch(serverId, "\\A[0-9a-f]{32}\\z");
    public static bool IsValidRestoreOperationId(string operationId) =>
        !string.IsNullOrWhiteSpace(operationId) && operationId.Length <= 128 &&
        operationId.All(character => char.IsAsciiLetterOrDigit(character) ||
            character is '-' or '_' or '.' or ':');
    private static bool IsValidFingerprint(string? fingerprint)
    {
        if (fingerprint is null || !fingerprint.StartsWith("SHA256:", StringComparison.Ordinal))
            return false;
        var encoded = fingerprint["SHA256:".Length..];
        if (encoded.Length != 43)
            return false;
        try
        {
            return Convert.FromBase64String(encoded + "=").Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static string Fingerprint(byte[] hostKeyBlob) =>
        "SHA256:" + Convert.ToBase64String(SHA256.HashData(hostKeyBlob)).TrimEnd('=');

    internal static byte[] Message(string serverId, byte[] hostKeyBlob) =>
        Encoding.ASCII.GetBytes($"{Protocol}\n{serverId}\n{HostKeyAlgorithm} {Convert.ToBase64String(hostKeyBlob)}");

    /// <summary>
    /// Returns the verified <c>SHA256:</c> fingerprint, or <c>null</c> when the observed Ed25519 key is not
    /// bound to <paramref name="serverId"/> by exactly one valid proof in the banner.
    /// </summary>
    public static string? Verify(string serverId, byte[] secret, SshHostKeyObservation? observation)
        => VerifyCore(serverId, null, secret, observation);

    /// <summary>
    /// Verifies restore enrollment against the exact wake operation and new server registration.
    /// Restore proofs cannot be accepted by the ordinary first-boot verifier.
    /// </summary>
    public static string? VerifyRestore(
        string serverId, string operationId, byte[] secret, SshHostKeyObservation? observation) =>
        VerifyCore(serverId, operationId, secret, observation);

    private static string? VerifyCore(
        string serverId, string? restoreOperationId, byte[] secret, SshHostKeyObservation? observation)
    {
        if (observation is null || secret.Length != SecretLength || !IsValidServerId(serverId) ||
            restoreOperationId is not null && !IsValidRestoreOperationId(restoreOperationId) ||
            observation.Algorithm != HostKeyAlgorithm || !IsEd25519Blob(observation.KeyBlob) ||
            string.IsNullOrEmpty(observation.Banner))
        {
            return null;
        }

        var prefix = Protocol + " ";
        var proofs = observation.Banner.Split('\n').Select(line => line.TrimEnd('\r'))
            .Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        if (proofs.Length != 1 || proofs[0].Length != prefix.Length + 64)
        {
            return null;
        }

        Span<byte> actual = stackalloc byte[32];
        if (Convert.FromHexString(proofs[0].AsSpan(prefix.Length), actual, out _, out var written) !=
            System.Buffers.OperationStatus.Done || written != 32)
        {
            return null;
        }

        var message = restoreOperationId is null
            ? Message(serverId, observation.KeyBlob)
            : Encoding.ASCII.GetBytes(
                $"{Protocol}\n{serverId}\n{restoreOperationId}\n{HostKeyAlgorithm} {Convert.ToBase64String(observation.KeyBlob)}");
        var expected = HMACSHA256.HashData(secret, message);
        return CryptographicOperations.FixedTimeEquals(expected, actual) ? Fingerprint(observation.KeyBlob) : null;
    }

    // SSH wire format: string "ssh-ed25519" followed by a 32-byte public key string.
    private static bool IsEd25519Blob(byte[] blob)
    {
        var name = Encoding.ASCII.GetBytes(HostKeyAlgorithm);
        if (blob.Length != 4 + name.Length + 4 + 32) { return false; }
        return System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(blob) == name.Length &&
            blob.AsSpan(4, name.Length).SequenceEqual(name) &&
            System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(blob.AsSpan(4 + name.Length)) == 32;
    }

    /// <summary>
    /// Python first-boot script. It runs from cloud-init <c>runcmd</c>, after the stock SSH module has
    /// generated the host keys, and changes nothing but an added sshd Banner drop-in. A restore script
    /// first authenticates the snapshot's old key against its retired registration before rotating it.
    /// </summary>
    public static string CloudInitScript(string serverId, byte[] secret)
        => BuildCloudInitScript(
            serverId, secret, restoreOperationId: null, expectedPriorFingerprint: null, filesystemRoot: null);

    public static string RestoreCloudInitScript(
        string serverId, string operationId, string expectedPriorFingerprint, byte[] secret) =>
        BuildCloudInitScript(serverId, secret, operationId, expectedPriorFingerprint, filesystemRoot: null);

    internal static string RestoreCloudInitScriptForTest(
        string serverId, string operationId, string expectedPriorFingerprint,
        byte[] secret, string filesystemRoot) =>
        BuildCloudInitScript(serverId, secret, operationId, expectedPriorFingerprint, filesystemRoot);

    private static string BuildCloudInitScript(
        string serverId,
        byte[] secret,
        string? restoreOperationId,
        string? expectedPriorFingerprint,
        string? filesystemRoot)
    {
        if (!IsValidServerId(serverId) || secret.Length != SecretLength ||
            restoreOperationId is not null &&
            (!IsValidRestoreOperationId(restoreOperationId) ||
             !IsValidFingerprint(expectedPriorFingerprint)) ||
            restoreOperationId is null && expectedPriorFingerprint is not null)
        {
            throw new ArgumentException("Invalid SSH host enrollment material.");
        }

        var root = JsonSerializer.Serialize(filesystemRoot ?? "/");
        var operationId = JsonSerializer.Serialize(restoreOperationId ?? string.Empty);
        var priorFingerprint = JsonSerializer.Serialize(expectedPriorFingerprint ?? string.Empty);
        var restoreMode = restoreOperationId is null ? "False" : "True";
        return $$"""
#!/usr/bin/python3
import base64, binascii, hashlib, hmac, pathlib, re, subprocess

PROTOCOL = "{{Protocol}}"
SERVER_ID = "{{serverId}}"
SECRET = bytes.fromhex("{{Convert.ToHexString(secret).ToLowerInvariant()}}")
RESTORE_MODE = {{restoreMode}}
RESTORE_OPERATION_ID = {{operationId}}
EXPECTED_PRIOR_FINGERPRINT = {{priorFingerprint}}
ROOT = pathlib.Path({{root}})

def root_path(path):
    return ROOT / path.lstrip("/")

HOST_PUBLIC_KEY = root_path("/etc/ssh/ssh_host_ed25519_key.pub")
HOST_PRIVATE_KEY = root_path("/etc/ssh/ssh_host_ed25519_key")
BANNER_PATH = root_path("/etc/ssh/selfrun-host-enrollment")
CONFIG_PATH = root_path("/etc/ssh/sshd_config.d/01-selfrun-host-enrollment.conf")
SSHD_PATH = root_path("/usr/sbin/sshd")

def proof(public_key_line):
    key_type, blob, *_ = public_key_line.split()
    if key_type != "{{HostKeyAlgorithm}}":
        raise RuntimeError("Expected the cloud-init Ed25519 host public key.")
    binding = f"{PROTOCOL}\n{SERVER_ID}\n"
    if RESTORE_MODE:
        binding += f"{RESTORE_OPERATION_ID}\n"
    message = f"{binding}{key_type} {blob}".encode("ascii")
    return hmac.new(SECRET, message, hashlib.sha256).hexdigest()

def effective_banner():
    settings = subprocess.check_output([str(SSHD_PATH), "-T"], text=True)
    return next((line.split(maxsplit=1)[1] for line in settings.splitlines() if line.startswith("banner ")), "none")

def verify_prior_host_key():
    if HOST_PRIVATE_KEY.is_symlink() or HOST_PUBLIC_KEY.is_symlink() or \
       not HOST_PRIVATE_KEY.is_file() or not HOST_PUBLIC_KEY.is_file():
        raise RuntimeError("The snapshot host key pair cannot be authenticated.")
    parts = HOST_PUBLIC_KEY.read_text().split()
    if len(parts) < 2 or parts[0] != "{{HostKeyAlgorithm}}":
        raise RuntimeError("The snapshot does not contain its expected Ed25519 host key.")
    try:
        blob = base64.b64decode(parts[1], validate=True)
    except (ValueError, binascii.Error) as error:
        raise RuntimeError("The snapshot host key is malformed.") from error
    fingerprint = "SHA256:" + base64.b64encode(hashlib.sha256(blob).digest()).decode("ascii").rstrip("=")
    if fingerprint != EXPECTED_PRIOR_FINGERPRINT:
        raise RuntimeError("The snapshot host key does not match its retired registration.")

def clear_prior_enrollment():
    verify_prior_host_key()
    banner_exists = BANNER_PATH.exists() or BANNER_PATH.is_symlink()
    config_exists = CONFIG_PATH.exists() or CONFIG_PATH.is_symlink()
    if not banner_exists and not config_exists:
        if effective_banner() != "none":
            raise RuntimeError("Unexpected SSH banner retained; host enrollment blocked.")
        return
    if not RESTORE_MODE:
        raise RuntimeError("Existing SSH enrollment retained; host enrollment blocked.")
    if banner_exists != config_exists or BANNER_PATH.is_symlink() or CONFIG_PATH.is_symlink() or \
       not BANNER_PATH.is_file() or not CONFIG_PATH.is_file():
        raise RuntimeError("Prior SSH enrollment files are incomplete or not regular files.")
    if CONFIG_PATH.read_text() != f"Banner {BANNER_PATH}\n" or \
       re.fullmatch(r"selfrun-server-host-v1 [0-9a-f]{64}\n", BANNER_PATH.read_text()) is None or \
       effective_banner() != str(BANNER_PATH):
        raise RuntimeError("Prior SSH enrollment files do not match Selfrun's expected configuration.")
    CONFIG_PATH.unlink()
    BANNER_PATH.unlink()
    if effective_banner() != "none":
        raise RuntimeError("An unexpected SSH banner remains after removing prior Selfrun enrollment.")

def rotate_host_key():
    private_exists = HOST_PRIVATE_KEY.exists() or HOST_PRIVATE_KEY.is_symlink()
    public_exists = HOST_PUBLIC_KEY.exists() or HOST_PUBLIC_KEY.is_symlink()
    if private_exists != public_exists or HOST_PRIVATE_KEY.is_symlink() or HOST_PUBLIC_KEY.is_symlink():
        raise RuntimeError("The prior SSH host key pair is incomplete or not a regular file.")
    if private_exists:
        if not HOST_PRIVATE_KEY.is_file() or not HOST_PUBLIC_KEY.is_file():
            raise RuntimeError("The prior SSH host key pair is incomplete or not a regular file.")
        HOST_PRIVATE_KEY.unlink()
        HOST_PUBLIC_KEY.unlink()
    subprocess.run(["ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", str(HOST_PRIVATE_KEY)], check=True)
    if not HOST_PRIVATE_KEY.is_file() or not HOST_PUBLIC_KEY.is_file():
        raise RuntimeError("A fresh Ed25519 SSH host key pair was not generated.")

def main():
    root_path("/run/sshd").mkdir(mode=0o755, exist_ok=True)
    if RESTORE_MODE:
        clear_prior_enrollment()
        rotate_host_key()
    elif effective_banner() != "none":
        raise RuntimeError("Existing SSH banner retained; host enrollment blocked.")
    value = proof(HOST_PUBLIC_KEY.read_text())
    created_banner = False
    created_config = False
    try:
        with BANNER_PATH.open("x") as stream:
            stream.write(f"{PROTOCOL} {value}\n")
        created_banner = True
        with CONFIG_PATH.open("x") as stream:
            stream.write(f"Banner {BANNER_PATH}\n")
        created_config = True
        if effective_banner() != str(BANNER_PATH):
            raise RuntimeError("SSH configuration did not activate host enrollment.")
        subprocess.run(["systemctl", "reload-or-restart", "ssh.service"], check=True)
    except (RuntimeError, subprocess.SubprocessError, OSError):
        if created_config:
            CONFIG_PATH.unlink(missing_ok=True)
        if created_banner:
            BANNER_PATH.unlink(missing_ok=True)
        raise

if __name__ == "__main__":
    main()

""";
    }
}

/// <summary>
/// An Ed25519 host key whose possession the server proved during SSH key exchange,
/// plus the pre-authentication banner received over that session.
/// </summary>
public sealed record SshHostKeyObservation(string Algorithm, byte[] KeyBlob, string? Banner);

public interface IServerHostKeyProbe
{
    /// <summary>
    /// Connects without offering any credential and returns the observed host key and banner,
    /// or <c>null</c> when the server is not reachable or offers no Ed25519 host key.
    /// </summary>
    Task<SshHostKeyObservation?> ObserveAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken);
}

public sealed class SshNetServerHostKeyProbe : IServerHostKeyProbe
{
    public async Task<SshHostKeyObservation?> ObserveAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        // "none" is the only method: SSH.NET sends it first and then stops because nothing else is offered.
        var info = new ConnectionInfo(host, port, "selfrun", new NoneAuthenticationMethod("selfrun")) { Timeout = timeout };
        foreach (var name in info.HostKeyAlgorithms.Keys.Where(name => name != ServerHostKeyEnrollment.HostKeyAlgorithm).ToArray())
        {
            info.HostKeyAlgorithms.Remove(name);
        }

        var banner = new StringBuilder();
        info.AuthenticationBanner += (_, e) => { lock (banner) { banner.Append(e.BannerMessage); } };
        string? algorithm = null;
        byte[]? key = null;
        using var client = new SshClient(info);
        // SSH.NET raises this only after the server's exchange-hash signature verifies for the key.
        client.HostKeyReceived += (_, e) =>
        {
            algorithm = e.HostKeyName;
            key = e.HostKey;
            e.CanTrust = e.HostKeyName == ServerHostKeyEnrollment.HostKeyAlgorithm && e.Certificate is null;
        };
        try
        {
            await client.ConnectAsync(cancellationToken);
        }
        catch (SshAuthenticationException)
        {
            // Expected: no credential was offered.
        }
        catch (Exception ex) when (ex is SshException or System.Net.Sockets.SocketException or TimeoutException or IOException)
        {
            return null;
        }
        finally
        {
            try { client.Disconnect(); } catch (Exception) { /* best effort */ }
        }

        if (algorithm != ServerHostKeyEnrollment.HostKeyAlgorithm || key is null) { return null; }
        lock (banner) { return new SshHostKeyObservation(algorithm, key, banner.ToString()); }
    }
}
