using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Selfrun.Common.Contracts;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Services;

namespace Selfrun.Common.Providers.LoadBalancing;

public sealed partial class CloudflareLoadBalancingClient
{
    private sealed record Zone(string Id, string AccountId, string Name, string Token);
    private sealed record Envelope(JsonElement Result, JsonElement ResultInfo);

    private async Task<Zone> ReadZoneAsync(CancellationToken ct, string? expectedZoneId = null)
    {
        ManagedDnsCredentialResolution? credential;
        try
        {
            credential = await credentials.ResolveAsync(ct);
        }
        catch (SecretStoreUnavailableException)
        {
            throw Error(LoadBalancingError.Unavailable, "The managed DNS secret store is unavailable.");
        }

        if (credential is null || credential.Source != ManagedDnsSources.Stored ||
            !IsId(credential.ZoneId) || string.IsNullOrWhiteSpace(credential.Token) ||
            credential.Token.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~' or '+' or '/' or '=')))
            throw Error(LoadBalancingError.Configuration, "Load balancing requires a stored managed Cloudflare DNS credential.");
        if (expectedZoneId is not null && !Equal(expectedZoneId, credential.ZoneId))
            throw Error(LoadBalancingError.Conflict, "The managed Cloudflare zone no longer matches the saved scope.");

        var zone = (await SendAsync(credential.Token, HttpMethod.Get, $"zones/{credential.ZoneId}", ct)).Result;
        Require(Equal(String(zone, "id"), credential.ZoneId) && IsId(String(Property(zone, "account"), "id")) &&
            IsHostname(String(zone, "name")));
        if (String(zone, "status") != "active")
            throw Error(LoadBalancingError.CapabilityUnavailable, "The managed Cloudflare zone is not active.");
        return new(credential.ZoneId.ToLowerInvariant(), String(Property(zone, "account"), "id")!.ToLowerInvariant(),
            String(zone, "name")!.ToLowerInvariant(), credential.Token);
    }

    private async Task<Zone> OpenAsync(LoadBalancingScope scope, CancellationToken ct)
    {
        ValidateIdentity(scope.Hostname, scope.OwnerId);
        ValidateId(scope.ZoneId);
        ValidateId(scope.AccountId);
        var zone = await ReadZoneAsync(ct, scope.ZoneId);
        if (!Equal(zone.AccountId, scope.AccountId))
            throw Error(LoadBalancingError.Conflict, "The Cloudflare account no longer matches the saved scope.");
        CheckZoneHostname(zone, scope.Hostname);
        return zone;
    }

    private static void ValidateIdentity(string hostname, Guid ownerId)
    {
        if (ownerId == Guid.Empty || !IsHostname(hostname))
            throw Error(LoadBalancingError.Configuration, "A valid service hostname and durable owner ID are required.");
    }

    private static void CheckZoneHostname(Zone zone, string hostname)
    {
        if (!Equal(hostname, zone.Name) && !hostname.EndsWith("." + zone.Name, StringComparison.OrdinalIgnoreCase))
            throw Error(LoadBalancingError.Conflict, "The hostname is outside the managed Cloudflare zone.");
    }

    private async Task<IReadOnlyList<JsonElement>> ListAsync(Zone zone, string path, CancellationToken ct)
    {
        const int pageSize = 100;
        var results = new List<JsonElement>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var separator = path.Contains('?') ? '&' : '?';
        int? total = null;
        for (var page = 1; page <= 100; page++)
        {
            var envelope = await SendAsync(zone.Token, HttpMethod.Get,
                $"{path}{separator}page={page}&per_page={pageSize}", ct);
            var items = Array(envelope.Result);
            var count = Number(envelope.ResultInfo, "total_count");
            var size = Number(envelope.ResultInfo, "per_page");
            Require(Number(envelope.ResultInfo, "page") == page && count is >= 0 &&
                size is > 0 and <= pageSize && items.Length <= size && (total is null || count == total) &&
                (Number(envelope.ResultInfo, "count") is not int reported || reported == items.Length));
            total = count;
            foreach (var item in items)
            {
                Require(IsId(String(item, "id")) && ids.Add(String(item, "id")!));
                results.Add(item);
            }
            Require(results.Count <= total);
            if (results.Count == total)
                return results;
            Require(items.Length == size);
        }
        throw Error(LoadBalancingError.InvalidResponse, "Cloudflare inventory exceeded the bounded scan.");
    }

    private async Task<Envelope> SendAsync(string token, HttpMethod method, string path, CancellationToken ct,
        object? payload = null, bool allowNullResult = false)
    {
        var write = method != HttpMethod.Get;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var request = new HttpRequestMessage(method, new Uri(ApiBase, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (payload is not null)
                request.Content = JsonContent.Create(payload);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                var status = response.StatusCode;
                throw status switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                        Error(LoadBalancingError.PermissionDenied, "Cloudflare rejected access to the managed load balancing resource."),
                    HttpStatusCode.NotFound =>
                        Error(LoadBalancingError.NotFound, "Cloudflare did not return the specified resource."),
                    HttpStatusCode.Conflict =>
                        Error(LoadBalancingError.Conflict, "Cloudflare reported a conflicting resource."),
                    HttpStatusCode.TooManyRequests =>
                        new LoadBalancingException(LoadBalancingError.RateLimited, "Cloudflare rate-limited the request.", RetryAfter(response)),
                    _ when (int)status >= 500 || status == HttpStatusCode.RequestTimeout || (int)status < 400 =>
                        TransportFailure(write),
                    _ => Error(LoadBalancingError.Rejected, "Cloudflare rejected the load balancing request.")
                };
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = document.RootElement;
            var result = Property(root, "result");
            var resultInfo = Property(root, "result_info");
            if (Boolean(root, "success") != true ||
                result.ValueKind == JsonValueKind.Undefined ||
                (result.ValueKind == JsonValueKind.Null && !allowNullResult) ||
                !IsEmpty(Property(root, "errors")))
                throw Error(LoadBalancingError.InvalidResponse, "Cloudflare did not confirm the load balancing request.");
            return new(result.Clone(), resultInfo.ValueKind == JsonValueKind.Undefined ? default : resultInfo.Clone());
        }
        catch (LoadBalancingException ex) when (write && ex.Error == LoadBalancingError.InvalidResponse)
        {
            throw TransportFailure(write: true);
        }
        catch (JsonException)
        {
            throw write ? TransportFailure(write: true) : Error(LoadBalancingError.InvalidResponse, "Cloudflare returned invalid JSON.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
                                   (ex is OperationCanceledException && (write || !ct.IsCancellationRequested)))
        {
            throw TransportFailure(write);
        }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        // Parse raw headers without propagating their contents through exceptions or diagnostics.
        if (!response.Headers.TryGetValues("Retry-After", out var values))
            return null;
        var value = values.FirstOrDefault();
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return TimeSpan.FromSeconds(seconds);
        if (DateTimeOffset.TryParseExact(value, "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when))
            return when > DateTimeOffset.UtcNow ? when - DateTimeOffset.UtcNow : TimeSpan.Zero;
        return null;
    }

    private static LoadBalancingException TransportFailure(bool write) => write
        ? Error(LoadBalancingError.AmbiguousWrite, "Cloudflare did not confirm the write. Read the scoped resource state before proceeding.")
        : Error(LoadBalancingError.Unavailable, "Cloudflare load balancing is unavailable.");

    private static LoadBalancingException Error(LoadBalancingError error, string message) => new(error, message);
    private static void Require(bool condition)
    {
        if (!condition)
            throw Error(LoadBalancingError.InvalidResponse, "Cloudflare returned incomplete or inconsistent load balancing data.");
    }

    private static void ValidateId(string? id)
    {
        if (!IsId(id))
            throw Error(LoadBalancingError.Configuration, "A valid Cloudflare resource ID is required.");
    }

    private static bool IsId(string? value) => value is { Length: 32 } && value.All(Uri.IsHexDigit);
    private static bool Equal(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static bool IsHostname(string? value) => value is { Length: > 0 and <= 253 } &&
        Regex.IsMatch(value, @"\A(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\.)+[a-zA-Z](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z");
    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
    private static string? String(JsonElement element, string name) => Text(Property(element, name));
    private static string? Text(JsonElement element) => element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    private static bool? Boolean(JsonElement element, string name) => Property(element, name).ValueKind switch
    {
        JsonValueKind.True => true, JsonValueKind.False => false, _ => null
    };
    private static int? Number(JsonElement element, string name)
    {
        var value = Property(element, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
    }
    private static JsonElement[] Array(JsonElement element)
    {
        Require(element.ValueKind == JsonValueKind.Array);
        return element.EnumerateArray().ToArray();
    }

    private static string AccountPath(Zone zone) => $"accounts/{zone.AccountId}/load_balancers";
    private static string ZonePath(Zone zone) => $"zones/{zone.Id}/load_balancers";
}
