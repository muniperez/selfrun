using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Selfrun.Worker.Pipeline.Steps;

internal static class RuntimeAgentVerification
{
    // Exit codes describe bounded repair actions. Credentials stay on the target host.
    internal const string Script = """
import base64, hashlib, hmac, json, os, pathlib, pwd, stat, subprocess, sys
expected = json.loads(base64.b64decode(sys.argv[1]))
root = pathlib.Path('/opt/selfrun/agent')
try:
    agent = pwd.getpwnam('selfrun-agent')
    if root.is_symlink() or root.stat().st_uid != 0 or root.stat().st_mode & 0o022:
        sys.exit(12)
    for name, digest in expected['files'].items():
        path = root / name
        mode = path.lstat()
        if not stat.S_ISREG(mode.st_mode) or mode.st_uid != 0 or mode.st_mode & 0o022:
            sys.exit(12)
        if hashlib.sha256(path.read_bytes()).hexdigest() != digest:
            sys.exit(12)
    unit = pathlib.Path('/etc/systemd/system/selfrun-agent.service')
    if unit.is_symlink() or unit.read_bytes() != (root / 'selfrun-agent.service').read_bytes():
        sys.exit(12)
    running = subprocess.run(['systemctl', 'is-active', '--quiet', 'selfrun-agent.service']).returncode == 0
    for field, wanted in [('FragmentPath', '/etc/systemd/system/selfrun-agent.service'), ('User', 'selfrun-agent'), ('DropInPaths', '')]:
        if subprocess.check_output(['systemctl', 'show', '-p', field, '--value', 'selfrun-agent.service'], text=True).strip() != wanted:
            sys.exit(12)
    sudoers = pathlib.Path('/etc/sudoers.d/selfrun-agent-routing')
    if sudoers.is_symlink() or sudoers.stat().st_uid != 0 or stat.S_IMODE(sudoers.stat().st_mode) != 0o440 or sudoers.read_text().strip() != 'selfrun-agent ALL=(root) NOPASSWD: /opt/selfrun/agent/apply-selfrun-routing ""':
        sys.exit(12)
    if subprocess.check_output(['systemctl', 'show', '-p', 'NeedDaemonReload', '--value', 'selfrun-agent.service'], text=True).strip() != 'no':
        sys.exit(12)
    pid = subprocess.check_output(['systemctl', 'show', '-p', 'MainPID', '--value', 'selfrun-agent.service'], text=True).strip()
    if running and (not pid.isdigit() or pathlib.Path('/proc/' + pid + '/exe').resolve() != root / 'selfrun-agent'):
        sys.exit(12)
    configuration = root / 'config.json'
    token = root / 'runtime-token'
    if configuration.is_symlink() or token.is_symlink() or configuration.stat().st_mode & 0o027 or token.stat().st_mode & 0o077 or configuration.stat().st_uid != 0 or token.stat().st_uid != agent.pw_uid or configuration.stat().st_gid != agent.pw_gid:
        sys.exit(12)
    credential = expected.get('credentialHash')
    if not credential:
        sys.exit(11)
    secret = token.read_text().strip().encode()
    parts = credential.split('$')
    try:
        if len(parts) == 2 and parts[0] == 'sha256v1' and len(parts[1]) == 64:
            actual = hashlib.sha256(secret).digest()
            wanted = bytes.fromhex(parts[1])
        elif len(parts) == 4 and parts[0] == 'pbkdf2_sha256' and 1 <= int(parts[1]) <= 1000000:
            salt = base64.b64decode(parts[2], validate=True)
            wanted = base64.b64decode(parts[3], validate=True)
            if len(salt) != 16:
                sys.exit(11)
            actual = hashlib.pbkdf2_hmac('sha256', secret, salt, int(parts[1]))
        else:
            sys.exit(11)
    except ValueError:
        sys.exit(11)
    if len(wanted) != 32 or not hmac.compare_digest(actual, wanted):
        sys.exit(11)
    if json.loads(configuration.read_text()) != expected['config']:
        sys.exit(10)
    if not running:
        sys.exit(13)
except (OSError, ValueError, KeyError):
    sys.exit(12)
sys.exit(0)
""";

    internal static IReadOnlyDictionary<string, string> Fingerprints(string bundlePath, string binaryPath) =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["selfrun-agent"] = Digest(Path.GetDirectoryName(binaryPath)!, Path.GetFileName(binaryPath)),
            ["apply-selfrun-routing"] = Digest(bundlePath, "apply-selfrun-routing.py"),
            ["selfrun-agent.service"] = Digest(bundlePath, "selfrun-agent.service"),
            ["install-selfrun-agent.sh"] = Digest(bundlePath, "install-selfrun-agent.sh")
        };

    private static string Digest(string root, string name)
    {
        using var input = File.OpenRead(Path.Combine(root, name));
        return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
    }

    internal static string Encode(object config, IReadOnlyDictionary<string, string> files, string? credentialHash) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { config, files, credentialHash }));

    internal static string Command(string verification) =>
        "sudo python3 -c '" + Script.Replace("'", "'\\''", StringComparison.Ordinal) + "' '" + verification + "'";
}
