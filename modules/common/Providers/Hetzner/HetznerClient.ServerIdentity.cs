using System.Net;
using System.Net.Http.Json;
using Selfrun.Common.Providers.Common;
using Selfrun.Common.Providers.Models;

namespace Selfrun.Common.Providers.Hetzner;

public sealed partial class HetznerClient : IVpsProviderServerIdentityClient
{
    public async Task<ProviderServerInfo?> GetServerAsync(string serverId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        using var request = CreateRequest(HttpMethod.Get, $"servers/{Uri.EscapeDataString(serverId)}");
        using var response = await SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureSuccessAsync(response, ct);
        var server = (await response.Content.ReadFromJsonAsync<HetznerServerResponse>(cancellationToken: ct))?.Server;
        if (server is null)
            return null;
        EnsureServerMatchesRequestedId(serverId, server);
        return MapServerInfo(server);
    }

    public async Task<ProviderServerInfo> UpdateServerIdentityAsync(
        string serverId, string name, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(labels);
        // Hetzner replaces the complete label set and the name in one update.
        using var request = CreateRequest(HttpMethod.Put, $"servers/{Uri.EscapeDataString(serverId)}");
        request.Content = JsonContent.Create(new Dictionary<string, object>
        {
            ["name"] = name,
            ["labels"] = new Dictionary<string, string>(labels, StringComparer.Ordinal)
        });
        using var response = await SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        var server = (await response.Content.ReadFromJsonAsync<HetznerServerResponse>(cancellationToken: ct))?.Server
            ?? throw new ProviderApiException("Hetzner API returned an empty server update response.", response.StatusCode, Provider);
        EnsureServerMatchesRequestedId(serverId, server);
        return MapServerInfo(server);
    }
}
