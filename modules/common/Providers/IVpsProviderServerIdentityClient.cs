using Selfrun.Common.Providers.Models;

namespace Selfrun.Common.Providers;

/// <summary>
/// Reads and replaces a provider server's name and labels by provider ID.
/// Adapters implement this only when the provider updates both and returns the stored values.
/// </summary>
public interface IVpsProviderServerIdentityClient
{
    /// <summary>Returns the server with this provider ID, or null when the provider reports it missing.</summary>
    Task<ProviderServerInfo?> GetServerAsync(string serverId, CancellationToken ct);

    /// <summary>Replaces the server name and the complete label set, then returns the stored server.</summary>
    Task<ProviderServerInfo> UpdateServerIdentityAsync(
        string serverId, string name, IReadOnlyDictionary<string, string> labels, CancellationToken ct);
}
