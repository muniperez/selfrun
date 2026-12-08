using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Selfrun.Worker.Pipeline;
using Selfrun.Worker.Pipeline.Steps;

namespace Selfrun.Worker.Tests.Pipeline;

public sealed class TestAcmeAuthorityTests : IDisposable
{
    private const string Directory = "https://acme.vps-sim.example.com:14000/dir";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "selfrun-test-acme-" + Guid.NewGuid().ToString("N"));

    public TestAcmeAuthorityTests()
    {
        System.IO.Directory.CreateDirectory(_root);
    }

    public void Dispose() => System.IO.Directory.Delete(_root, true);

    private static string Pem(bool authority = true)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Test ACME directory CA", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(authority, false, 0, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return certificate.ExportCertificatePem() + "\n";
    }

    private (string Path, string Sha256) Ca(string pem, string name = "ca.pem")
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, pem);
        return (path, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))));
    }

    [Fact]
    public void Load_requires_simulator_complete_pinned_settings_and_one_CA_certificate()
    {
        Assert.Null(TestAcmeAuthority.Load("", "", "", hetznerSimulatorOnly: false));
        var pem = Pem();
        var (path, hash) = Ca(pem);
        var authority = TestAcmeAuthority.Load(Directory, path, hash, hetznerSimulatorOnly: true)!;
        Assert.Equal(pem, authority.DirectoryCaPem);
        Assert.Equal($"{{\n\tacme_ca {Directory}\n\tacme_ca_root {TestAcmeAuthority.HostCaPath}\n}}\n", authority.GlobalOptions);

        var (leaf, leafHash) = Ca(Pem(authority: false), "leaf.pem");
        var (two, twoHash) = Ca(pem + pem, "two.pem");
        foreach (var (directory, file, sha256, simulator) in new (string?, string?, string?, bool)[]
        {
            (Directory, path, hash, false), (Directory, null, hash, true), (null, path, hash, true), (Directory, path, null, true),
            ("http://acme.vps-sim.example.com/dir", path, hash, true), ("https://acme.vps-sim.example.com", path, hash, true),
            (Directory, path, new string('d', 64), true), (Directory, "ca.pem", hash, true),
            (Directory, leaf, leafHash, true), (Directory, two, twoHash, true)
        })
            Assert.Throws<InvalidOperationException>(() => TestAcmeAuthority.Load(directory, file, sha256, simulator));
    }

    [Fact]
    public void Cloud_init_pins_the_test_issuer_first_and_verifies_the_CA_on_host()
    {
        var (path, hash) = Ca(Pem());
        var authority = TestAcmeAuthority.Load(Directory, path, hash, hetznerSimulatorOnly: true)!;
        var plain = ResolveProvisionServerStep.BuildCloudInit("myorg", "myapp", "ssh-ed25519 KEY");
        Assert.DoesNotContain("test-acme", plain);
        Assert.Contains("printf 'import /opt/selfrun/caddy/apps/*.caddy\\n' > /etc/caddy/Caddyfile", plain);

        var cloudInit = ResolveProvisionServerStep.BuildCloudInit("myorg", "myapp", "ssh-ed25519 KEY", authority);
        Assert.Single(cloudInit.Split('\n'), line => line == "write_files:");
        Assert.Contains($"  - path: {TestAcmeAuthority.HostCaPath}\n    owner: root:root\n    permissions: '0644'\n    encoding: b64\n    content: {Convert.ToBase64String(File.ReadAllBytes(path))}", cloudInit);
        Assert.Contains($"  - path: {TestAcmeAuthority.HostGlobalPath}\n    owner: root:root\n    permissions: '0644'\n    encoding: b64\n    content: {Convert.ToBase64String(Encoding.UTF8.GetBytes(authority.GlobalOptions))}", cloudInit);
        var verify = $"  - printf '%s  %s\\n' {hash} {TestAcmeAuthority.HostCaPath} | sha256sum --check --strict || exit 1";
        var caddyfile = $"  - printf 'import {TestAcmeAuthority.HostGlobalPath}\\nimport /opt/selfrun/caddy/apps/*.caddy\\n' > /etc/caddy/Caddyfile";
        Assert.True(cloudInit.IndexOf(verify, StringComparison.Ordinal) is > 0 and var v
            && cloudInit.IndexOf(caddyfile, StringComparison.Ordinal) > v
            && cloudInit.IndexOf("systemctl enable --now caddy", StringComparison.Ordinal) > v);
        Assert.DoesNotContain("printf 'import /opt/selfrun/caddy/apps/*.caddy\\n' > /etc/caddy/Caddyfile", cloudInit);
    }

    [Fact]
    public async Task Remote_deploy_keeps_the_test_issuer_import_first_only_when_provisioned()
    {
        if (OperatingSystem.IsWindows()) return;
        var probe = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(probe!.FullName, "scripts", "github-actions", "selfrun-deploy", "remote-deploy.sh")))
            probe = probe.Parent;
        var body = File.ReadAllText(Path.Combine(probe.FullName, "scripts", "github-actions", "selfrun-deploy", "remote-deploy.sh"));
        var start = body.IndexOf("caddy_root_config() {", StringComparison.Ordinal);
        var function = body[start..(body.IndexOf("\n}\n", start, StringComparison.Ordinal) + 3)];
        var global = Path.Combine(_root, "global.caddy");
        var harness = function.Replace(TestAcmeAuthority.HostGlobalPath, global, StringComparison.Ordinal)
                      + "caddy_root_config /opt/selfrun/caddy/apps\n";
        async Task<string> Run()
        {
            var info = new ProcessStartInfo("bash", ["-c", harness]) { RedirectStandardOutput = true };
            using var process = Process.Start(info)!;
            var output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
            return output;
        }
        Assert.Equal("import /opt/selfrun/caddy/apps/*.caddy\n", await Run());
        File.WriteAllText(global, "{\n}\n");
        Assert.Equal($"import {global}\nimport /opt/selfrun/caddy/apps/*.caddy\n", await Run());
    }
}
