using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Selfrun.Common.Services;
using Selfrun.Worker.Pipeline.Regional;
using Selfrun.Worker.Pipeline.Steps;

namespace Selfrun.Worker.Tests.Pipeline;

public sealed class RegionalOriginIngressTests
{
    private const string Host = "web.apps.example.test";

    [Fact]
    public void Key_hostname_and_expiry_are_checked_without_trusting_the_supplied_chain()
    {
        var now = DateTimeOffset.UtcNow;
        using var key = RSA.Create(2048);
        using var otherKey = RSA.Create(2048);
        var request = new CertificateRequest("CN=ignored.example.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(Host);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        var pem = certificate.ExportCertificatePem();
        var keyPem = key.ExportPkcs8PrivateKeyPem();
        using var matched = RegionalOriginIngress.ReadMatchingCertificate(pem, keyPem, Host, now);
        Assert.True(matched.HasPrivateKey);
        Assert.Throws<PipelineStepException>(() => RegionalOriginIngress.ReadMatchingCertificate(pem, keyPem, "other.apps.example.test", now));
        Assert.Throws<PipelineStepException>(() => RegionalOriginIngress.ReadMatchingCertificate(pem, keyPem, Host, now.AddDays(2)));
        Assert.Throws<PipelineStepException>(() => RegionalOriginIngress.ReadMatchingCertificate(pem, otherKey.ExportPkcs8PrivateKeyPem(), Host, now));
        Assert.Throws<PipelineStepException>(() => RegionalOriginIngress.VerifyCertificate(pem, keyPem, Host, now));
    }

    [Theory]
    [InlineData("deployment/redirect", "198.51.100.10", false)]
    [InlineData("revision-1", "0.0.0.0/0", false)]
    [InlineData("revision-1", "203.0.113.10", false)]
    [InlineData("revision-1", "198.51.100.10", true)]
    public async Task Only_pinned_installation_owner_references_can_be_read(string generation, string probe, bool reads)
    {
        var ct = CancellationToken.None;
        var now = DateTimeOffset.UtcNow;
        var fixture = new WorkerSqliteTestHarness();
        await fixture.InitializeAsync();
        try
        {
            var (org, _) = await fixture.SeedOrgAndAppAsync();
            await using var db = fixture.CreateDbContext();
            db.BootstrapRecords.Add(new()
            {
                InstallationId = "test", OperationId = "ops", OrganizationId = org.Id, State = "ready", CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync(ct);

            var store = new Store();
            var ingress = new RegionalOriginIngress(db, store, Options.Create(new OpenBaoSecretStoreOptions { EnvironmentPrefix = "fixture" }),
                Options.Create(new RegionalOriginIngressOptions
                {
                    Certificates = new() { [Host] = new() { Generation = generation, Version = 2 } },
                    CloudflareEdgeCidrs = ["203.0.113.0/24"],
                    CloudflareMonitorCidrs = ["192.0.2.0/24"],
                    RolloutProbeAddresses = [probe]
                }), Options.Create(new ManagedDomainOptions { Suffix = "apps.example.test" }), TimeProvider.System);
            var failure = await Assert.ThrowsAsync<PipelineStepException>(() => ingress.PrepareAsync([new("web", Host, "/ready")], ct));
            Assert.DoesNotContain("never-return-this-key", failure.ToString());
            if (reads)
                Assert.Equal(new(OpenBaoSecretStore.ProviderName,
                    $"env/fixture/orgs/{org.Id}/integrations/regional-origin-tls/credentials/revision-1", "2"), Assert.Single(store.References));
            else
                Assert.Empty(store.References);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private sealed class Store : ISecretStore
    {
        public List<StoredSecretReference> References { get; } = [];
        public Task<StoredSecretReference> PutAsync(SecretStoreWriteRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteAsync(StoredSecretReference reference, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> GetAsync(StoredSecretReference reference, CancellationToken cancellationToken)
        {
            References.Add(reference);
            return Task.FromResult(JsonSerializer.Serialize(new { certificatePem = "invalid", privateKeyPem = "never-return-this-key" }));
        }
    }
}
