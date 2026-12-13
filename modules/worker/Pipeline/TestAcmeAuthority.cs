// SPDX-License-Identifier: MPL-2.0
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace Selfrun.Worker.Pipeline;

/// <summary>
/// Simulator-only ACME directory for app proxies on worker-provisioned servers. Only the
/// local-source simulator overlay configures it, and only together with the Hetzner emulator.
/// </summary>
public sealed record TestAcmeAuthority(string Directory, string DirectoryCaPem, string DirectoryCaSha256)
{
    public const string HostDirectory = "/etc/selfrun/test-acme";
    public const string HostCaPath = HostDirectory + "/directory-ca.pem";
    public const string HostGlobalPath = HostDirectory + "/global.caddy";

    // Mirrors local_source.py TEST_ACME_DIRECTORY.
    private static readonly Regex DirectoryPattern = new(
        @"\Ahttps://[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+(:[1-9][0-9]{0,4})?(/[A-Za-z0-9._~-]+)+\z",
        RegexOptions.CultureInvariant);

    /// <summary>Returns null when unconfigured; throws when partially configured, unverified or outside the simulator.</summary>
    public static TestAcmeAuthority? Load(string? directory, string? caFile, string? caSha256, bool hetznerSimulatorOnly)
    {
        if (string.IsNullOrEmpty(directory) && string.IsNullOrEmpty(caFile) && string.IsNullOrEmpty(caSha256))
            return null;
        Require(!string.IsNullOrEmpty(directory) && !string.IsNullOrEmpty(caFile) && !string.IsNullOrEmpty(caSha256),
            "Worker:Pipeline test ACME directory, directory CA file and its SHA256 must be configured together.");
        Require(hetznerSimulatorOnly, "Worker:Pipeline test ACME is limited to the VPS simulator (Hetzner:SimulatorOnly).");
        Require(DirectoryPattern.IsMatch(directory!), "Worker:Pipeline test ACME directory must be a canonical HTTPS URL.");
        Require(Regex.IsMatch(caSha256!, "\\A[0-9a-f]{64}\\z"), "Worker:Pipeline test ACME directory CA SHA256 is invalid.");
        var info = new FileInfo(caFile!);
        Require(Path.IsPathFullyQualified(caFile!) && info.Exists && info.Length is > 0 and <= 64 * 1024,
            "Worker:Pipeline test ACME directory CA file is missing or invalid.");
        var bytes = File.ReadAllBytes(caFile!);
        Require(Convert.ToHexStringLower(SHA256.HashData(bytes)) == caSha256,
            "Worker:Pipeline test ACME directory CA differs from its pinned SHA256.");
        Require(bytes.All(b => b is (>= 0x20 and < 0x7f) or (byte)'\n' or (byte)'\r'),
            "Worker:Pipeline test ACME directory CA must be one PEM CA certificate.");
        var pem = Encoding.ASCII.GetString(bytes);
        Require(Regex.Count(pem, "-----BEGIN ") == 1 && Regex.Count(pem, "-----BEGIN CERTIFICATE-----") == 1 && IsCa(pem),
            "Worker:Pipeline test ACME directory CA must be one PEM CA certificate.");
        return new TestAcmeAuthority(directory!, pem, caSha256!);
    }

    /// <summary>Caddy global options imported first by the server Caddyfile; the only issuer is the test directory.</summary>
    public string GlobalOptions => $"{{\n\tacme_ca {Directory}\n\tacme_ca_root {HostCaPath}\n}}\n";

    private static bool IsCa(string pem)
    {
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(pem);
            return certificate.Extensions.OfType<X509BasicConstraintsExtension>().SingleOrDefault()?.CertificateAuthority == true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
