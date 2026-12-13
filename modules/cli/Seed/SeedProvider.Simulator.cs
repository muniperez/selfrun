// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Selfrun.Cli.Commands;

namespace Selfrun.Cli.Seed;

internal sealed partial class SeedProvider
{
    internal const string SimulatorEndpointVariable = "SELFRUN_VPS_SIM_HETZNER_API";
    private const string SimulatorDisabledMessage = "SELFRUN_VPS_SIM_HETZNER_API is disabled in this CLI build. Unset it or use a simulator-only build with -p:EnableVpsSimulator=true.";
    private const string SimulatorProviderMessage = "SELFRUN_VPS_SIM_HETZNER_API is only for Hetzner. Unset it before using another provider.";
    private const string SimulatorCredentialMessage = "The simulator requires the exact synthetic credential vps-sim-test-only; never use real provider credentials.";
    private const string SimulatorEndpointMessage = "SELFRUN_VPS_SIM_HETZNER_API must be HTTP on a literal loopback IP with an explicit port and exactly /v1/; no userinfo, query or fragment.";
    private const string SimulatorMissingEndpointMessage = "Set SELFRUN_VPS_SIM_HETZNER_API to the local simulator before using the synthetic credential.";
    private const string SimulatorCredential = "vps-sim-test-only";

    internal static bool IsSimulatorConfigurationError(Exception error) =>
        error is CliCommandException && error.Message is SimulatorDisabledMessage or SimulatorProviderMessage
            or SimulatorCredentialMessage or SimulatorEndpointMessage or SimulatorMissingEndpointMessage;

    private static Uri ResolveOrigin(string provider, string credential, out bool simulator)
    {
        var standard = new Uri(provider switch
        {
            "hetzner" => "https://api.hetzner.cloud/v1/",
            "digitalocean" => "https://api.digitalocean.com/v2/",
            "vultr" => "https://api.vultr.com/v2/",
            _ => throw new ArgumentException("Unsupported seed provider.")
        });
        simulator = false;
        var endpoint = Environment.GetEnvironmentVariable(SimulatorEndpointVariable);
        if (endpoint is null)
        {
#if SELFRUN_VPS_SIMULATOR
            SeedGuard.Require(provider != "hetzner" || credential != SimulatorCredential, SimulatorMissingEndpointMessage);
#endif
            return standard;
        }

#if SELFRUN_VPS_SIMULATOR
        SeedGuard.Require(provider == "hetzner", SimulatorProviderMessage);
        SeedGuard.Require(string.Equals(credential, SimulatorCredential, StringComparison.Ordinal), SimulatorCredentialMessage);
        SeedGuard.Require(TryParseSimulatorEndpoint(endpoint, out var simulatorOrigin), SimulatorEndpointMessage);
        simulator = true;
        return simulatorOrigin;
#else
        throw new CliCommandException(CliExitCodes.ValidationError, SimulatorDisabledMessage);
#endif
    }

#if SELFRUN_VPS_SIMULATOR
    private static bool TryParseSimulatorEndpoint(string endpoint, out Uri origin)
    {
        origin = null!;
        var match = Regex.Match(endpoint,
            @"\A(?i:http)://(?<host>[0-9.]+|\[[0-9a-fA-F:]+\]):(?<port>[0-9]{1,5})/v1/\z",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        if (!match.Success) return false;
        var host = match.Groups["host"].Value;
        var literal = host[0] == '[' ? host[1..^1] : host;
        if (!IPAddress.TryParse(literal, out var address) || !IPAddress.IsLoopback(address)
            || address.AddressFamily == AddressFamily.InterNetwork && literal != address.ToString()
            || !int.TryParse(match.Groups["port"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535
            || !Uri.TryCreate(endpoint, UriKind.Absolute, out var parsed)) return false;
        origin = parsed;
        return true;
    }
#endif
}
