using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Data;
using Selfrun.Common.Services;
using Selfrun.Worker.Pipeline.Steps;
using Selfrun.Worker.Ssh;

namespace Selfrun.Worker.Pipeline.Regional;

internal sealed class RegionalOriginIngressOptions
{
    public const string SectionName = "Worker:RegionalOriginIngress";
    public Dictionary<string, RegionalOriginSecret> Certificates { get; set; } = new(StringComparer.Ordinal);
    public string[] CloudflareEdgeCidrs { get; set; } = [];
    public string[] CloudflareMonitorCidrs { get; set; } = [];
    public string[] RolloutProbeAddresses { get; set; } = [];
}

internal sealed class RegionalOriginSecret
{
    public string Generation { get; set; } = "";
    public int Version { get; set; }
}

internal sealed record RegionalOriginRoute(string BundleId, string ReadinessPath, string[] EdgeCidrs, string[] ProbeCidrs);
internal sealed record RegionalOriginPackage(
    IReadOnlyDictionary<string, RegionalOriginRoute> Sites, IReadOnlyList<SshDeploymentArtifactUpload> Uploads);

internal interface IRegionalOriginIngress
{
    Task<RegionalOriginPackage> PrepareAsync(IReadOnlyList<RegionalServiceHost> hosts, CancellationToken ct);
}

internal sealed class RegionalOriginIngress(
    SelfrunDbContext db, ISecretStore secrets, IOptions<OpenBaoSecretStoreOptions> secretStore,
    IOptions<RegionalOriginIngressOptions> options, IOptions<ManagedDomainOptions> domains, TimeProvider clock) : IRegionalOriginIngress
{
    internal const string Integration = "regional-origin-tls";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<RegionalOriginPackage> PrepareAsync(IReadOnlyList<RegionalServiceHost> hosts, CancellationToken ct)
    {
        var owner = await db.BootstrapRecords.AsNoTracking().Where(x => x.State == "ready" && x.OrganizationId != null)
            .Select(x => x.OrganizationId).SingleOrDefaultAsync(ct) ?? throw Invalid();
        var config = options.Value;
        var edges = ParseNetworks(config.CloudflareEdgeCidrs);
        var monitorCidrs = ParseNetworks(config.CloudflareMonitorCidrs);
        if (config.RolloutProbeAddresses.Length == 0)
            throw Invalid();
        var direct = config.RolloutProbeAddresses.Select(value =>
        {
            if (!IPAddress.TryParse(value, out var address) || address.IsIPv4MappedToIPv6 ||
                address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || value.Contains('%') ||
                edges.Any(network => IPNetwork.Parse(network).Contains(address)))
                throw Invalid();
            return $"{address}/{(address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128)}";
        });
        var probes = monitorCidrs.Concat(direct).Distinct(StringComparer.Ordinal).ToArray();

        var sites = new Dictionary<string, RegionalOriginRoute>(StringComparer.Ordinal);
        var uploads = new List<SshDeploymentArtifactUpload>();
        foreach (var host in hosts)
        {
            var uri = RegionalOriginProbe.ReadinessUri(host.Hostname, host.ReadinessPath);
            if (!domains.Value.Contains(host.Hostname) || !IsLiteralPath(host.ReadinessPath) || uri.AbsolutePath != host.ReadinessPath ||
                !config.Certificates.TryGetValue(host.Hostname, out var reference) ||
                !ValidGeneration(reference.Generation) || reference.Version < 1 || sites.ContainsKey(host.Hostname))
                throw Invalid();

            var path = OpenBaoSecretStore.IntegrationPathFor(secretStore.Value.EnvironmentPrefix, owner, Integration,
                reference.Generation);
            var version = reference.Version.ToString(CultureInfo.InvariantCulture);
            string value;
            try
            {
                value = await secrets.GetAsync(new(OpenBaoSecretStore.ProviderName, path, version), ct);
            }
            catch (SecretStoreUnavailableException)
            {
                throw Invalid();
            }
            var pair = ReadAndValidate(value, host.Hostname, clock.GetUtcNow());
            // Derive immutable filenames from reference identity and public chain, never from the private key.
            var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{host.Hostname}\n{path}\n{version}\n{pair.CertificatePem}")));
            sites.Add(host.Hostname, new(id, host.ReadinessPath, edges, probes));
            uploads.Add(Upload(host.ServiceName, $"origin-{id}.crt", pair.CertificatePem!));
            uploads.Add(Upload(host.ServiceName, $"origin-{id}.key", pair.PrivateKeyPem!));
        }
        if (sites.Count == 0)
            throw Invalid();
        return new(sites, uploads);
    }

    internal static X509Certificate2 ReadMatchingCertificate(string certificatePem, string privateKeyPem,
        string hostname, DateTimeOffset now)
    {
        if (certificatePem.Length is < 1 or > 64_000 || privateKeyPem.Length is < 1 or > 16_000)
            throw Invalid();
        try
        {
            var certificate = X509Certificate2.CreateFromPem(certificatePem, privateKeyPem);
            if (!certificate.MatchesHostname(hostname, allowWildcards: true, allowCommonName: false) ||
                now.UtcDateTime < certificate.NotBefore.ToUniversalTime() ||
                now.UtcDateTime >= certificate.NotAfter.ToUniversalTime())
            {
                certificate.Dispose();
                throw Invalid();
            }
            return certificate;
        }
        catch (Exception error) when (error is ArgumentException or CryptographicException)
        {
            throw Invalid();
        }
    }

    internal static void VerifyCertificate(string certificatePem, string privateKeyPem, string hostname, DateTimeOffset now)
    {
        using var certificate = ReadMatchingCertificate(certificatePem, privateKeyPem, hostname, now);
        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationTime = now.UtcDateTime;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // TLS server authentication
            var provided = new X509Certificate2Collection();
            try
            {
                provided.ImportFromPem(certificatePem);
                chain.ChainPolicy.ExtraStore.AddRange(provided);
                if (!chain.Build(certificate))
                    throw Invalid();
            }
            finally
            {
                foreach (var item in provided)
                    item.Dispose();
            }
        }
        catch (Exception error) when (error is ArgumentException or CryptographicException)
        {
            // Do not retain parser errors, input material, or the secret reference in failure/log output.
            throw Invalid();
        }
    }

    private static OriginPair ReadAndValidate(string value, string hostname, DateTimeOffset now)
    {
        try
        {
            var pair = value.Length <= 96_000 ? JsonSerializer.Deserialize<OriginPair>(value, Json) : null;
            if (pair?.CertificatePem is null || pair.PrivateKeyPem is null)
                throw Invalid();
            VerifyCertificate(pair.CertificatePem, pair.PrivateKeyPem, hostname, now);
            return pair;
        }
        catch (JsonException)
        {
            throw Invalid();
        }
    }

    private static string[] ParseNetworks(string[] values)
    {
        if (values.Length is < 1 or > 128)
            throw Invalid();
        return values.Select(value =>
        {
            if (!IPNetwork.TryParse(value, out var network) || network.PrefixLength == 0 ||
                network.BaseAddress.IsIPv4MappedToIPv6 || value.Contains('%'))
                throw Invalid();
            return network.ToString();
        }).Distinct(StringComparer.Ordinal).ToArray();
    }

    private static bool IsLiteralPath(string value) => value.Length is > 0 and <= 256 &&
        value[0] == '/' && !value.Contains("//", StringComparison.Ordinal) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.' or '~');

    private static bool ValidGeneration(string value) => value.Length is > 0 and <= 64 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static SshDeploymentArtifactUpload Upload(string service, string filename, string contents) =>
        new(service, filename, _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(contents), writable: false)),
            Encoding.UTF8.GetByteCount(contents), Sensitive: filename.EndsWith(".key", StringComparison.Ordinal));

    private static PipelineStepException Invalid() => new("regional_origin_ingress_invalid",
        "A regional hostname requires a current, publicly trusted origin certificate and matching key, plus authorized ingress sources.");

    private sealed record OriginPair(string? CertificatePem, string? PrivateKeyPem);
}
