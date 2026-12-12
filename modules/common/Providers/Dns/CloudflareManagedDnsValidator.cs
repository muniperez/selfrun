using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using System.Net.Http;

namespace Selfrun.Common.Providers.Dns;

/// <summary>A credential that Cloudflare rejected. The reason never contains the token or provider bodies.</summary>
public sealed class ManagedDnsValidationException(string reason) : Exception(reason);

/// <summary>Cloudflare could not be reached, so the credential could not be validated.</summary>
public sealed class ManagedDnsValidationUnavailableException(Exception? inner = null)
    : Exception("Cloudflare could not be reached to validate the managed DNS credential.", inner);

public sealed partial class CloudflareManagedDnsValidator
{
    private readonly HttpClient _httpClient;

    public CloudflareManagedDnsValidator(HttpClient httpClient, IOptions<CloudflareOptions> options)
    {
        _httpClient = httpClient;
        if (_httpClient.BaseAddress is null && !string.IsNullOrWhiteSpace(options.Value.BaseUrl))
            _httpClient.BaseAddress = new Uri(options.Value.BaseUrl.TrimEnd('/') + "/");
    }

    public static bool IsZoneId(string? zoneId) => zoneId is not null && ZoneIdPattern().IsMatch(zoneId);

    public static bool IsTokenShape(string? token) => token is not null && TokenPattern().IsMatch(token);

    /// <summary>Checks the candidate token against Cloudflare and returns the zone name.</summary>
    public async Task<string> ValidateAsync(string zoneId, string token, string managedSuffix, CancellationToken ct)
    {
        if (!IsZoneId(zoneId))
            throw new ManagedDnsValidationException("The zone ID must be 32 hexadecimal characters.");
        if (!IsTokenShape(token))
            throw new ManagedDnsValidationException("The API token must be a single line of letters, digits, '-' or '_'.");

        try
        {
            // Account-owned tokens cannot use the user verify endpoint; the zone reads below prove access.
            var verify = await GetAsync<CloudflareEnvelope<TokenVerifyResult>>(token, "user/tokens/verify", ct);
            if (verify.Success && verify.Body?.Result?.Status is { } status &&
                !string.Equals(status, "active", StringComparison.OrdinalIgnoreCase))
                throw new ManagedDnsValidationException("The Cloudflare API token is not active.");

            var zone = await GetAsync<CloudflareEnvelope<ZoneResult>>(token, $"zones/{zoneId}", ct);
            if (!zone.Success || zone.Body?.Success != true || string.IsNullOrWhiteSpace(zone.Body.Result?.Name))
                throw new ManagedDnsValidationException("The Cloudflare API token cannot read the zone.");
            var zoneName = zone.Body.Result.Name.Trim().TrimEnd('.').ToLowerInvariant();
            var suffix = managedSuffix.Trim().TrimEnd('.').ToLowerInvariant();
            if (suffix.Length == 0 || !(suffix == zoneName || suffix.EndsWith("." + zoneName, StringComparison.Ordinal)))
                throw new ManagedDnsValidationException("The zone does not cover the managed domain suffix.");

            var records = await GetAsync<CloudflareEnvelope<JsonElement>>(token, $"zones/{zoneId}/dns_records?per_page=1", ct);
            if (!records.Success || records.Body?.Success != true)
                throw new ManagedDnsValidationException("The Cloudflare API token cannot list DNS records in the zone.");
            return zoneName;
        }
        catch (HttpRequestException error) { throw new ManagedDnsValidationUnavailableException(error); }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested) { throw new ManagedDnsValidationUnavailableException(error); }
    }

    private async Task<(bool Success, T? Body)> GetAsync<T>(string token, string path, CancellationToken ct) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await _httpClient.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
            throw new ManagedDnsValidationUnavailableException();
        if (!response.IsSuccessStatusCode)
            return (false, null);
        try
        {
            return (true, await response.Content.ReadFromJsonAsync<T>(ct));
        }
        catch (JsonException)
        {
            return (false, null);
        }
    }

    [GeneratedRegex(@"\A[a-fA-F0-9]{32}\z")]
    private static partial Regex ZoneIdPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,256}\z")]
    private static partial Regex TokenPattern();

    private sealed class CloudflareEnvelope<T>
    {
        [JsonPropertyName("success")] public bool Success { get; set; }
        [JsonPropertyName("result")] public T? Result { get; set; }
    }

    private sealed class TokenVerifyResult
    {
        [JsonPropertyName("status")] public string? Status { get; set; }
    }

    private sealed class ZoneResult
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
    }
}
