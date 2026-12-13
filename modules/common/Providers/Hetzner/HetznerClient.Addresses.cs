using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Selfrun.Common.Providers.Common;
using Selfrun.Common.Providers.Extensibility;
using Selfrun.Common.Providers.Models;

namespace Selfrun.Common.Providers.Hetzner;

public sealed partial class HetznerClient : IVpsProviderAddressClient, IVpsProviderOfflineAddressClient
{
    public async Task<ProviderRetainedAddress> RetainServerAddressAsync(
        string serverId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var request = CreateRequest(HttpMethod.Get, $"servers/{Uri.EscapeDataString(serverId)}");
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new ProviderApiException($"Hetzner server {serverId} was not found while retaining its IPv4 address.", response.StatusCode, Provider);

        await EnsureSuccessAsync(response, cancellationToken);
        var server = (await response.Content.ReadFromJsonAsync<HetznerServerResponse>(cancellationToken: cancellationToken))?.Server;
        if (server is not null)
            EnsureServerMatchesRequestedId(serverId, server);
        if (server?.PublicNet?.Ipv4 is not { Id: > 0, Ip: { Length: > 0 } } ipv4)
            throw new ProviderApiException($"Hetzner server {serverId} has no Primary IPv4 address to retain.", provider: Provider);

        var addressId = ipv4.Id.ToString(CultureInfo.InvariantCulture);
        var address = await GetRetainedAddressAsync(addressId, cancellationToken)
            ?? throw new ProviderApiException($"Hetzner Primary IP {addressId} was not found.", provider: Provider);
        await EnsureSurvivesServerDeletionAsync(addressId, cancellationToken);
        return address;
    }

    public async Task<ProviderRetainedAddress?> GetRetainedAddressAsync(
        string addressId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(addressId);

        using var request = CreateRequest(HttpMethod.Get, $"primary_ips/{Uri.EscapeDataString(addressId)}");
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        await EnsureSuccessAsync(response, cancellationToken);
        var primaryIp = (await response.Content.ReadFromJsonAsync<HetznerPrimaryIpResponse>(cancellationToken: cancellationToken))?.PrimaryIp
            ?? throw new ProviderApiException($"Hetzner API returned an empty Primary IP response for {addressId}.", response.StatusCode, Provider);
        return MapRetainedAddress(EnsurePrimaryIpMatchesRequestedId(addressId, primaryIp));
    }

    public async Task EnsureSurvivesServerDeletionAsync(
        string addressId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(addressId);

        var primaryIp = await ReadPrimaryIpAsync(addressId, cancellationToken)
            ?? throw new ProviderApiException($"Hetzner Primary IP {addressId} was not found.", HttpStatusCode.NotFound, Provider);
        if (primaryIp.AutoDelete == false)
            return;

        using var request = CreateRequest(HttpMethod.Put, $"primary_ips/{Uri.EscapeDataString(addressId)}");
        request.Content = JsonContent.Create(new HetznerUpdatePrimaryIpPayload { AutoDelete = false });
        using var response = await SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task AssignRetainedAddressAsync(
        string addressId,
        string serverId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(addressId);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        if (!long.TryParse(serverId, NumberStyles.None, CultureInfo.InvariantCulture, out var serverNumericId) || serverNumericId <= 0)
            throw new ArgumentException("Hetzner server references must be numeric IDs.", nameof(serverId));

        var primaryIp = await ReadPrimaryIpAsync(addressId, cancellationToken)
            ?? throw new ProviderApiException($"Hetzner Primary IP {addressId} was not found.", HttpStatusCode.NotFound, Provider);
        if (string.Equals(primaryIp.AssigneeType, "server", StringComparison.OrdinalIgnoreCase) &&
            primaryIp.AssigneeId == serverNumericId)
            return;
        if (!string.Equals(primaryIp.AssigneeType, "unassigned", StringComparison.OrdinalIgnoreCase) ||
            primaryIp.AssigneeId is not null)
            throw new ProviderApiException($"Hetzner Primary IP {addressId} is already assigned to another resource.", provider: Provider);

        using var request = CreateRequest(
            HttpMethod.Post,
            $"primary_ips/{Uri.EscapeDataString(addressId)}/actions/assign");
        request.Options.Set(ProviderHttpOptions.NoRetry, true);
        request.Content = JsonContent.Create(new HetznerAssignPrimaryIpPayload
        {
            AssigneeId = serverNumericId,
            AssigneeType = "server"
        });
        using var response = await SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var actionResponse = await response.Content.ReadFromJsonAsync<HetznerPrimaryIpActionResponse>(
            cancellationToken: cancellationToken)
            ?? throw new ProviderApiException(
                $"Hetzner API returned an empty assignment action for Primary IP {addressId}.",
                response.StatusCode,
                Provider);
        if (actionResponse.Action is not { Id: > 0 } action)
            throw new ProviderApiException(
                $"Hetzner API returned an invalid assignment action for Primary IP {addressId}.",
                response.StatusCode,
                Provider);
        await WaitForPrimaryIpActionAsync(action, cancellationToken);

        primaryIp = await ReadPrimaryIpAsync(addressId, cancellationToken)
            ?? throw new ProviderApiException($"Hetzner Primary IP {addressId} disappeared after assignment.", HttpStatusCode.NotFound, Provider);
        if (!string.Equals(primaryIp.AssigneeType, "server", StringComparison.OrdinalIgnoreCase) ||
            primaryIp.AssigneeId != serverNumericId)
            throw new ProviderApiException($"Hetzner Primary IP {addressId} did not become assigned to server {serverId}.", provider: Provider);
    }

    public async Task<bool> RequiresOfflineAssignmentAsync(
        string addressId, string expectedIpv4, string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedIpv4);
        if (!long.TryParse(serverId, NumberStyles.None, CultureInfo.InvariantCulture, out var serverNumericId) ||
            serverNumericId <= 0)
            throw new ArgumentException("Hetzner server references must be numeric IDs.", nameof(serverId));

        var primaryIp = await ReadPrimaryIpAsync(addressId, cancellationToken)
            ?? throw new ProviderApiException($"Hetzner Primary IP {addressId} was not found.", HttpStatusCode.NotFound, Provider);
        if (!string.Equals(primaryIp.Ip, expectedIpv4, StringComparison.Ordinal))
            throw new ProviderApiException($"Hetzner Primary IP {addressId} has a different address.", provider: Provider);
        if (string.Equals(primaryIp.AssigneeType, "server", StringComparison.OrdinalIgnoreCase) &&
            primaryIp.AssigneeId == serverNumericId)
            return false;
        if (string.Equals(primaryIp.AssigneeType, "unassigned", StringComparison.OrdinalIgnoreCase) &&
            primaryIp.AssigneeId is null)
            return true;
        throw new ProviderApiException($"Hetzner Primary IP {addressId} is already assigned to another resource.", provider: Provider);
    }

    public async Task ReleaseRetainedAddressAsync(
        string addressId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(addressId);

        // A deleted server can keep its Primary IP assigned until the delete action finishes.
        // Hetzner rejects deleting an assigned Primary IP with HTTP 422, so wait for it to be unassigned.
        ProviderApiException? lastRejection = null;
        var released = await SnapshotOperations.PollAsync(
            async token =>
            {
                try
                {
                    return await TryReleaseUnassignedPrimaryIpAsync(addressId, token);
                }
                catch (ProviderApiException error) when (error.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    lastRejection = error;
                    return null;
                }
            },
            _options.PrimaryIpReleaseTimeout,
            cancellationToken,
            _options.ActionPollInterval);
        if (released is null)
            throw lastRejection ?? new ProviderApiException(
                $"Hetzner Primary IP {addressId} remained assigned and could not be released.",
                provider: Provider);
    }

    private async Task<object?> TryReleaseUnassignedPrimaryIpAsync(string addressId, CancellationToken cancellationToken)
    {
        var primaryIp = await ReadPrimaryIpAsync(addressId, cancellationToken);
        if (primaryIp is null)
            return addressId;
        if (primaryIp.AssigneeId is not null ||
            (primaryIp.AssigneeType is { } assigneeType &&
                !string.Equals(assigneeType, "unassigned", StringComparison.OrdinalIgnoreCase)))
        {
            _logger?.LogInformation(
                "Hetzner Primary IP {AddressId} is still assigned; waiting before release.", addressId);
            return null;
        }

        using var request = CreateRequest(HttpMethod.Delete, $"primary_ips/{Uri.EscapeDataString(addressId)}");
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return addressId;
        await EnsureSuccessAsync(response, cancellationToken);
        return addressId;
    }

    private async Task<HetznerPrimaryIpDto?> ReadPrimaryIpAsync(string addressId, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, $"primary_ips/{Uri.EscapeDataString(addressId)}");
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        await EnsureSuccessAsync(response, cancellationToken);
        var primaryIp = (await response.Content.ReadFromJsonAsync<HetznerPrimaryIpResponse>(cancellationToken: cancellationToken))?.PrimaryIp
            ?? throw new ProviderApiException($"Hetzner API returned an empty Primary IP response for {addressId}.", response.StatusCode, Provider);
        return EnsurePrimaryIpMatchesRequestedId(addressId, primaryIp);
    }

    private async Task WaitForPrimaryIpActionAsync(
        HetznerPrimaryIpAction action,
        CancellationToken cancellationToken)
    {
        var completed = await SnapshotOperations.PollAsync(
            token => ReadPrimaryIpActionAsync(action, token),
            SnapshotOperations.PowerTimeout,
            cancellationToken)
            ?? throw new TimeoutException($"Hetzner Primary IP action {action.Id} did not complete.");
        if (completed.Status == "error")
            throw new ProviderApiException(
                $"Hetzner Primary IP action {action.Id} failed.",
                provider: Provider,
                providerErrorCode: completed.Error?.Code);
    }

    private async Task<HetznerPrimaryIpAction?> ReadPrimaryIpActionAsync(
        HetznerPrimaryIpAction initial,
        CancellationToken cancellationToken)
    {
        var action = initial;
        if (action.Status == "running")
        {
            using var request = CreateRequest(HttpMethod.Get, $"actions/{initial.Id}");
            using var response = await SendAsync(request, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
            var result = await response.Content.ReadFromJsonAsync<HetznerPrimaryIpActionResponse>(
                cancellationToken: cancellationToken)
                ?? throw new ProviderApiException(
                    $"Hetzner returned an empty response for Primary IP action {initial.Id}.",
                    response.StatusCode,
                    Provider);
            action = result.Action is { } current && current.Id == initial.Id
                ? current
                : throw new ProviderApiException(
                    $"Hetzner did not return Primary IP action {initial.Id}.",
                    response.StatusCode,
                    Provider);
        }

        return action.Status switch
        {
            "success" or "error" => action,
            "running" => null,
            _ => throw new ProviderApiException(
                $"Hetzner Primary IP action {initial.Id} returned an unrecognized status.",
                provider: Provider)
        };
    }

    private ProviderRetainedAddress MapRetainedAddress(HetznerPrimaryIpDto primaryIp)
    {
        if (primaryIp.Id <= 0 || string.IsNullOrWhiteSpace(primaryIp.Ip))
            throw new ProviderApiException("Hetzner API returned an invalid Primary IP.", provider: Provider);
        if (string.Equals(primaryIp.AssigneeType, "unassigned", StringComparison.OrdinalIgnoreCase) &&
            primaryIp.AssigneeId is not null)
            throw new ProviderApiException("Hetzner API returned an inconsistent unassigned Primary IP.", provider: Provider);

        return new ProviderRetainedAddress(
            primaryIp.Id.ToString(CultureInfo.InvariantCulture),
            primaryIp.Ip,
            primaryIp.Location?.Name ?? primaryIp.Datacenter);
    }

    private HetznerPrimaryIpDto EnsurePrimaryIpMatchesRequestedId(
        string addressId,
        HetznerPrimaryIpDto primaryIp)
    {
        if (!long.TryParse(addressId, NumberStyles.None, CultureInfo.InvariantCulture, out var expectedId) ||
            expectedId <= 0 ||
            primaryIp.Id != expectedId)
            throw new ProviderApiException(
                $"Hetzner API returned Primary IP {primaryIp.Id} for requested Primary IP {addressId}.",
                provider: Provider);

        return primaryIp;
    }

    private sealed class HetznerPrimaryIpResponse
    {
        [JsonPropertyName("primary_ip")]
        public HetznerPrimaryIpDto? PrimaryIp { get; set; }
    }

    private sealed class HetznerPrimaryIpDto
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("ip")]
        public string? Ip { get; set; }

        [JsonPropertyName("location")]
        public HetznerPrimaryIpLocation? Location { get; set; }

        [JsonPropertyName("datacenter")]
        public string? Datacenter { get; set; }

        [JsonPropertyName("auto_delete")]
        public bool? AutoDelete { get; set; }

        [JsonPropertyName("assignee_id")]
        public long? AssigneeId { get; set; }

        [JsonPropertyName("assignee_type")]
        public string? AssigneeType { get; set; }
    }

    private sealed class HetznerPrimaryIpLocation
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }

    private sealed class HetznerPrimaryIpActionResponse
    {
        [JsonPropertyName("action")]
        public HetznerPrimaryIpAction? Action { get; set; }
    }

    private sealed class HetznerPrimaryIpAction
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("error")]
        public HetznerPrimaryIpActionError? Error { get; set; }
    }

    private sealed class HetznerPrimaryIpActionError
    {
        [JsonPropertyName("code")]
        public string? Code { get; set; }
    }

    private sealed class HetznerAssignPrimaryIpPayload
    {
        [JsonPropertyName("assignee_id")]
        public long AssigneeId { get; set; }

        [JsonPropertyName("assignee_type")]
        public string AssigneeType { get; set; } = string.Empty;
    }

    private sealed class HetznerUpdatePrimaryIpPayload
    {
        [JsonPropertyName("auto_delete")]
        public bool AutoDelete { get; set; }
    }
}
