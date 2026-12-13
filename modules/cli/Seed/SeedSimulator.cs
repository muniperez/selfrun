// SPDX-License-Identifier: MPL-2.0
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Selfrun.Cli.Commands;

namespace Selfrun.Cli.Seed;

// Test-only simulator inputs bound into a local-source plan. Only populated by EnableVpsSimulator builds.
internal sealed record SeedSimulatorBinding
{
    public required string Authority { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PrivateIpv4 { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TestAcmeDirectory { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TestAcmeDirectoryCaSha256 { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TestHetznerApi { get; init; }
}

internal sealed record SeedSimulatorRequest(string? PrivateIpv4, string? TestAcmeDirectory, string? TestAcmeDirectoryCa,
    string? TestHetznerApi = null)
{
    public bool Any => PrivateIpv4 is not null || TestAcmeDirectory is not null || TestAcmeDirectoryCa is not null
        || TestHetznerApi is not null;
}

internal static class SeedSimulator
{
    internal const string CaFile = "test-acme-directory-ca.pem";
    private const string DisabledMessage = "VPS simulator seed options are disabled in this CLI build. Use a simulator-only build with -p:EnableVpsSimulator=true.";
    private const string LocalSourceMessage = "VPS simulator seed options require explicit --local-source plan/apply.";
    private const string ProviderMessage = "VPS simulator seed options require the simulator Hetzner endpoint and its synthetic credential.";
    private const string AddressMessage = "--vps-simulator-ipv4 must be the canonical RFC 1918 IPv4 the simulator reports for the existing provider-created target.";
    private const string AcmeMessage = "Supply --test-acme-directory (canonical HTTPS URL) and --test-acme-directory-ca (one protected PEM CA certificate) together.";
    private const string AcmeHetznerMessage = "Test ACME options also require --test-hetzner-api for the simulator worker.";
    private const string HetznerMessage = "--test-hetzner-api must be http://PRIVATE-IPV4:PORT/v1/ on a canonical RFC 1918 address with an explicit port.";

    // Mirrors local_source.py TEST_ACME_DIRECTORY.
    private static readonly Regex Directory = new(
        @"\Ahttps://[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+(:[1-9][0-9]{0,4})?(/[A-Za-z0-9._~-]+)+\z",
        RegexOptions.CultureInvariant);

    // Mirrors local_source.py TEST_HETZNER_API.
    private static readonly Regex HetznerApi = new(@"\Ahttp://(?<host>[0-9.]+):(?<port>[1-9][0-9]{0,4})/v1/\z",
        RegexOptions.CultureInvariant);

#if SELFRUN_VPS_SIMULATOR
    internal static bool Enabled => true;
#else
    internal static bool Enabled => false;
#endif

    internal static bool IsConfigurationError(Exception error) =>
        error is CliCommandException && error.Message is DisabledMessage or LocalSourceMessage or ProviderMessage
            or AddressMessage or AcmeMessage or AcmeHetznerMessage or HetznerMessage;

    internal static void RequireAvailable(SeedSimulatorRequest request, bool localSource)
    {
        if (!request.Any) return;
        RequireAvailable(localSource);
        ValidateOptions(request);
    }

    internal static void RequireAvailable(bool localSource)
    {
        SeedGuard.Require(Enabled, DisabledMessage);
        SeedGuard.Require(localSource, LocalSourceMessage);
    }

    internal static void RequireProvider(bool isSimulator) => SeedGuard.Require(isSimulator, ProviderMessage);

    internal static void ValidateOptions(SeedSimulatorRequest request)
    {
        SeedGuard.Require((request.TestAcmeDirectory is null) == (request.TestAcmeDirectoryCa is null), AcmeMessage);
        if (request.TestAcmeDirectory is { } directory)
        {
            SeedGuard.Require(Directory.IsMatch(directory), AcmeMessage);
            SeedGuard.Require(request.TestHetznerApi is not null, AcmeHetznerMessage);
        }
        if (request.TestHetznerApi is { } api)
            SeedGuard.Require(TestHetznerApi(api), HetznerMessage);
    }

    // The address comes from the simulator provider's own server response; operator input must match it exactly.
    internal static SeedSimulatorBinding? Bind(SeedSimulatorRequest request, bool localSource, string? simulatorAuthority,
        SeedResource? providerTarget, string releaseDirectory)
    {
        if (!request.Any) return null;
        RequireAvailable(request, localSource);
        RequireProvider(simulatorAuthority is not null);
        if (request.PrivateIpv4 is { } pinned)
            SeedGuard.Require(PrivateIpv4(pinned) && providerTarget?.Address == pinned, AddressMessage);
        string? caSha256 = null;
        if (request.TestAcmeDirectoryCa is { } caPath)
        {
            var source = Path.GetFullPath(caPath);
            SeedFiles.Check(source);
            SeedGuard.Require(new FileInfo(source).Length is > 0 and <= 64 * 1024, AcmeMessage);
            var bytes = File.ReadAllBytes(source);
            SeedGuard.Require(CaCertificate(bytes), AcmeMessage);
            SeedFiles.Directory(releaseDirectory);
            // The reviewed copy, not the operator path, is what gets uploaded.
            SeedFiles.WriteNew(Path.Combine(releaseDirectory, CaFile), bytes);
            caSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        }
        return new() { Authority = simulatorAuthority!, PrivateIpv4 = request.PrivateIpv4,
            TestAcmeDirectory = request.TestAcmeDirectory, TestAcmeDirectoryCaSha256 = caSha256,
            TestHetznerApi = request.TestHetznerApi };
    }

    internal static bool PrivateIpv4(string value)
    {
        if (!IPAddress.TryParse(value, out var address) || address.AddressFamily != AddressFamily.InterNetwork
            || address.ToString() != value) return false;
        var b = address.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168;
    }

    internal static bool TestHetznerApi(string value)
    {
        var match = HetznerApi.Match(value);
        return match.Success && PrivateIpv4(match.Groups["host"].Value) && int.Parse(match.Groups["port"].Value) <= 65535;
    }

    private static bool CaCertificate(byte[] bytes)
    {
        if (bytes.Any(x => x > 0x7f)) return false;
        var text = Encoding.ASCII.GetString(bytes);
        if (Regex.Count(text, "-----BEGIN ") != 1 || Regex.Count(text, "-----BEGIN CERTIFICATE-----") != 1) return false;
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(text);
            return certificate.Extensions.OfType<X509BasicConstraintsExtension>().SingleOrDefault()?.CertificateAuthority == true;
        }
        catch (CryptographicException) { return false; }
    }

    // Arguments and on-host checks appended to the local-source install; null binding leaves the command unchanged.
    internal static (string Verify, string Arguments) InstallArguments(SeedState state, string directory, string assets,
        Func<string, string> quote)
    {
        if (state.Plan.Simulator is not { } binding) return ("", "");
        SeedGuard.Require(Enabled && state.Plan.ArtifactTrust == SeedLocalSource.Trust, DisabledMessage);
        var arguments = new StringBuilder();
        var verify = "";
        if (binding.PrivateIpv4 is { } address)
        {
            SeedGuard.Require(state.Server?.Address == address, AddressMessage);
            arguments.Append(" --vps-simulator-ipv4 ").Append(quote(address));
        }
        if (binding.TestAcmeDirectory is { } acme)
        {
            var local = Path.Combine(directory, "release", CaFile);
            SeedFiles.Check(local);
            using (var input = File.OpenRead(local))
                SeedGuard.Require(Convert.ToHexStringLower(SHA256.HashData(input)) == binding.TestAcmeDirectoryCaSha256,
                    "Test ACME directory CA differs from the approved SHA256.");
            verify = " " + quote(binding.TestAcmeDirectoryCaSha256!) + " " + CaFile;
            arguments.Append(" --test-acme-directory ").Append(quote(acme))
                .Append(" --test-acme-directory-ca ").Append(quote(assets + "/" + CaFile))
                .Append(" --test-acme-directory-ca-sha256 ").Append(quote(binding.TestAcmeDirectoryCaSha256!));
        }
        if (binding.TestHetznerApi is { } hetzner)
        {
            SeedGuard.Require(TestHetznerApi(hetzner), HetznerMessage);
            arguments.Append(" --test-hetzner-api ").Append(quote(hetzner));
        }
        return (verify, arguments.ToString());
    }
}
