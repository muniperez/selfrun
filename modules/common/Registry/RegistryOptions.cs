namespace Selfrun.Common.Registry;

public sealed class RegistryOptions
{
    public bool Enabled { get; set; }
    public bool AllowInsecureLoopback { get; set; }
    public string PublicUrl { get; set; } = "";
    public string BackendUrl { get; set; } = "http://registry:5000";
    public string CertificatePath { get; set; } = "/var/lib/selfrun/artifacts/registry-auth/cert.pem";
    public string KeyPath { get; set; } = "/var/lib/selfrun/artifacts/registry-auth/key.pem";
    public string StoragePath { get; set; } = "/var/lib/selfrun/artifacts/registry";
    public string Issuer { get; set; } = "selfrun-registry";
    public string Audience { get; set; } = "selfrun-registry";
    public long MinFreeBytes { get; set; } = 10L * 1024 * 1024 * 1024;
    public int PreviousImagesToKeep { get; set; } = 3;
    public Dictionary<string, string> PlannedPlatforms { get; set; } = new(StringComparer.Ordinal);
    public RegistryRelayOptions Relay { get; set; } = new();

    // Call before binding the Registry section: explicit settings still win, while services that
    // share an artifact root resolve the same signing material and storage without extra settings.
    public RegistryOptions UseArtifactRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) { return this; }
        var trimmed = root.TrimEnd('/');
        CertificatePath = trimmed + "/registry-auth/cert.pem";
        KeyPath = trimmed + "/registry-auth/key.pem";
        StoragePath = trimmed + "/registry";
        return this;
    }
}

public sealed class RegistryRelayOptions
{
    public bool Enabled { get; set; }
    public bool AllowInsecureLoopback { get; set; }
    public string Endpoint { get; set; } = "";
    public string Region { get; set; } = "auto";
    public string Bucket { get; set; } = "";
    public string Prefix { get; set; } = "selfrun-relay/";
    public string AccessKeyIdFile { get; set; } = "";
    public string SecretAccessKeyFile { get; set; } = "";
    public long PartSizeBytes { get; set; } = 32L * 1024 * 1024;
    public TimeSpan UrlLifetime { get; set; } = TimeSpan.FromMinutes(30);
    public TimeSpan ObjectMaxAge { get; set; } = TimeSpan.FromHours(24);
}
