namespace Selfrun.Common.Providers.Hetzner;

public class HetznerOptions
{
    public const string SectionName = "Hetzner";

    public string ApiToken { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://api.hetzner.cloud/v1/";

    // Set only by the local-source VPS simulator overlay: requests carry nothing but the synthetic credential.
    public bool SimulatorOnly { get; set; }

    public const string SimulatorCredential = "vps-sim-test-only";
}
