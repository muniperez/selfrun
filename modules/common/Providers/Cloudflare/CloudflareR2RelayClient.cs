using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Selfrun.Common.Providers.Dns;

namespace Selfrun.Common.Providers.Cloudflare;

public static class CloudflareRelayErrors
{
    public const string TokenInvalid = "cloudflare_token_invalid";
    public const string TokenInactive = "cloudflare_token_inactive";
    public const string AccountInvalid = "cloudflare_account_invalid";
    public const string AccountRequired = "cloudflare_account_required";
    public const string BucketInvalid = "cloudflare_r2_bucket_invalid";
    public const string R2PermissionMissing = "cloudflare_r2_permission_missing";
    public const string BucketUnavailable = "cloudflare_r2_bucket_unavailable";
    public const string LifecycleFailed = "cloudflare_r2_lifecycle_failed";
    public const string StorageProbeFailed = "cloudflare_r2_storage_probe_failed";
}

/// <summary>Cloudflare rejected the relay configuration. Messages never contain the token or provider bodies.</summary>
public sealed class CloudflareRelayValidationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Cloudflare could not be reached, so the relay configuration could not be validated.</summary>
public sealed class CloudflareRelayUnavailableException(Exception? inner = null)
    : Exception("Cloudflare could not be reached to validate the image relay.", inner);

public sealed record CloudflareAccountRef(string Id, string Name);

public sealed record CloudflareZoneRef(string Id, string Name, string? AccountId, string? AccountName);

/// <summary>
/// Cloudflare REST calls for the shared Cloudflare connection: token verification, discovery of the accounts and
/// zones a token can reach, R2 bucket creation or adoption, and the lifecycle rule that expires relay objects.
/// </summary>
public sealed class CloudflareR2RelayClient
{
    public const string LifecycleRuleId = "selfrun-image-relay-expiry";
    private static readonly TimeSpan MinimumLifecycleAge = TimeSpan.FromDays(1);
    private readonly HttpClient _httpClient;

    public CloudflareR2RelayClient(HttpClient httpClient, IOptions<CloudflareOptions> options)
    {
        _httpClient = httpClient;
        if (_httpClient.BaseAddress is null && !string.IsNullOrWhiteSpace(options.Value.BaseUrl))
            _httpClient.BaseAddress = new Uri(options.Value.BaseUrl.TrimEnd('/') + "/");
    }

    /// <summary>
    /// Returns the token ID. User-owned tokens verify at <c>/user/tokens/verify</c>; account-owned tokens
    /// only at <c>/accounts/{account_id}/tokens/verify</c>, so each candidate account is tried in turn.
    /// </summary>
    public async Task<string> VerifyTokenAsync(string token, IEnumerable<string> accountIds, CancellationToken ct)
    {
        var result = await GuardAsync(async () =>
        {
            var user = await SendAsync<TokenVerifyResult>(token, HttpMethod.Get, "user/tokens/verify", null, ct);
            if (user.Ok && !string.IsNullOrWhiteSpace(user.Result?.Id))
                return user.Result;
            foreach (var accountId in accountIds.Where(CloudflareR2Credentials.IsAccountId).Distinct())
            {
                var account = await SendAsync<TokenVerifyResult>(token, HttpMethod.Get, $"accounts/{accountId}/tokens/verify", null, ct);
                if (account.Ok && !string.IsNullOrWhiteSpace(account.Result?.Id))
                    return account.Result;
            }
            return null;
        }, ct);
        if (result is null)
            throw new CloudflareRelayValidationException(CloudflareRelayErrors.TokenInvalid, "Cloudflare rejected the API token.");
        if (!string.Equals(result.Status, "active", StringComparison.OrdinalIgnoreCase))
            throw new CloudflareRelayValidationException(CloudflareRelayErrors.TokenInactive, "The Cloudflare API token is not active.");
        return result.Id!.Trim();
    }

    /// <summary>Accounts the token can see. Tokens without account permissions may see none.</summary>
    public Task<IReadOnlyList<CloudflareAccountRef>> ListAccountsAsync(string token, CancellationToken ct) => GuardAsync(async () =>
    {
        var accounts = await SendAsync<List<NamedResult>>(token, HttpMethod.Get, "accounts?per_page=50", null, ct);
        return (IReadOnlyList<CloudflareAccountRef>)(accounts.Result ?? [])
            .Select(x => (Id: x.Id?.Trim().ToLowerInvariant(), Name: x.Name?.Trim()))
            .Where(x => CloudflareR2Credentials.IsAccountId(x.Id))
            .Select(x => new CloudflareAccountRef(x.Id!, string.IsNullOrEmpty(x.Name) ? x.Id! : x.Name))
            .ToList();
    }, ct);

    /// <summary>Zones the token can read, with their owning account.</summary>
    public Task<IReadOnlyList<CloudflareZoneRef>> ListZonesAsync(string token, CancellationToken ct) => GuardAsync(async () =>
    {
        var zones = await SendAsync<List<ZoneResult>>(token, HttpMethod.Get, "zones?per_page=50", null, ct);
        return (IReadOnlyList<CloudflareZoneRef>)(zones.Result ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x.Id) && !string.IsNullOrWhiteSpace(x.Name))
            .Select(x => new CloudflareZoneRef(x.Id!.Trim().ToLowerInvariant(), x.Name!.Trim().TrimEnd('.').ToLowerInvariant(),
                x.Account?.Id?.Trim().ToLowerInvariant(), x.Account?.Name?.Trim()))
            .ToList();
    }, ct);

    /// <summary>True when the token can use R2 in the account.</summary>
    public Task<bool> CanUseR2Async(string token, string accountId, CancellationToken ct) => GuardAsync(async () =>
        (await SendAsync<JsonElement>(token, HttpMethod.Get, $"accounts/{accountId}/r2/buckets?per_page=1", null, ct)).Ok, ct);

    /// <summary>True when the token can list DNS records in the zone.</summary>
    public Task<bool> CanReadDnsAsync(string token, string zoneId, CancellationToken ct) => GuardAsync(async () =>
        (await SendAsync<JsonElement>(token, HttpMethod.Get, $"zones/{zoneId}/dns_records?per_page=1", null, ct)).Ok, ct);

    /// <summary>Uses the bucket when it exists and creates it otherwise. Returns true when it was created.</summary>
    public Task<bool> EnsureBucketAsync(string token, string accountId, string bucket, CancellationToken ct) => GuardAsync(async () =>
    {
        var existing = await SendAsync<JsonElement>(token, HttpMethod.Get, $"accounts/{accountId}/r2/buckets/{bucket}", null, ct);
        if (existing.Ok)
            return false;
        RequirePermission(existing.Status, accountId);
        if (existing.Status != HttpStatusCode.NotFound)
            throw BucketUnavailable(bucket);

        var created = await SendAsync<JsonElement>(token, HttpMethod.Post, $"accounts/{accountId}/r2/buckets",
            new JsonObject { ["name"] = bucket }, ct);
        if (created.Ok)
            return true;
        RequirePermission(created.Status, accountId);
        throw BucketUnavailable(bucket);
    }, ct);

    /// <summary>
    /// Adds or replaces the Selfrun rule that deletes relay objects and aborts relay multipart uploads after
    /// <paramref name="maxAge"/>, rounded up to whole days. Other rules on the bucket are kept.
    /// </summary>
    public Task ApplyLifecycleAsync(string token, string accountId, string bucket, string prefix, TimeSpan maxAge, CancellationToken ct) =>
        GuardAsync(async () =>
        {
            var path = $"accounts/{accountId}/r2/buckets/{bucket}/lifecycle";
            var current = await SendAsync<LifecycleResult>(token, HttpMethod.Get, path, null, ct);
            if (!current.Ok)
            {
                RequirePermission(current.Status, accountId);
                if (current.Status != HttpStatusCode.NotFound)
                    throw LifecycleFailed();
            }

            var rules = new JsonArray();
            foreach (var rule in current.Result?.Rules ?? [])
            {
                if (rule is JsonObject existing && existing["id"]?.GetValue<string>() == LifecycleRuleId)
                    continue;
                rules.Add(rule?.DeepClone());
            }
            var seconds = (long)Math.Ceiling(LifecycleAge(maxAge).TotalSeconds);
            rules.Add(new JsonObject
            {
                ["id"] = LifecycleRuleId,
                ["enabled"] = true,
                ["conditions"] = new JsonObject { ["prefix"] = prefix },
                ["deleteObjectsTransition"] = new JsonObject
                {
                    ["condition"] = new JsonObject { ["type"] = "Age", ["maxAge"] = seconds }
                },
                ["abortMultipartUploadsTransition"] = new JsonObject
                {
                    ["condition"] = new JsonObject { ["type"] = "Age", ["maxAge"] = seconds }
                }
            });
            var updated = await SendAsync<JsonElement>(token, HttpMethod.Put, path, new JsonObject { ["rules"] = rules }, ct);
            if (updated.Ok)
                return true;
            RequirePermission(updated.Status, accountId);
            throw LifecycleFailed();
        }, ct);

    /// <summary>R2 lifecycle ages are applied with day granularity; the sweeper enforces shorter ages.</summary>
    public static TimeSpan LifecycleAge(TimeSpan maxAge)
    {
        var days = Math.Max(1, Math.Ceiling(maxAge.TotalDays));
        var age = TimeSpan.FromDays(days);
        return age < MinimumLifecycleAge ? MinimumLifecycleAge : age;
    }

    private static void RequirePermission(HttpStatusCode status, string accountId)
    {
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new CloudflareRelayValidationException(CloudflareRelayErrors.R2PermissionMissing,
                $"The Cloudflare API token cannot manage R2 in account {accountId}. Add the permission Account → Workers R2 Storage → Edit for this account.");
    }

    private static CloudflareRelayValidationException BucketUnavailable(string bucket) =>
        new(CloudflareRelayErrors.BucketUnavailable, $"The R2 bucket {bucket} could not be created or used.");

    private static CloudflareRelayValidationException LifecycleFailed() =>
        new(CloudflareRelayErrors.LifecycleFailed, "Cloudflare rejected the R2 object lifecycle rule for the relay bucket.");

    private static async Task<T> GuardAsync<T>(Func<Task<T>> operation, CancellationToken ct)
    {
        try
        {
            return await operation();
        }
        catch (HttpRequestException error) { throw new CloudflareRelayUnavailableException(error); }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested) { throw new CloudflareRelayUnavailableException(error); }
    }

    private async Task<(bool Ok, HttpStatusCode Status, T? Result)> SendAsync<T>(
        string token, HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        using var response = await _httpClient.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
            throw new CloudflareRelayUnavailableException();
        if (!response.IsSuccessStatusCode)
            return (false, response.StatusCode, default);
        try
        {
            var envelope = await response.Content.ReadFromJsonAsync<Envelope<T>>(ct);
            return envelope?.Success == true ? (true, response.StatusCode, envelope.Result) : (false, response.StatusCode, default);
        }
        catch (JsonException)
        {
            return (false, response.StatusCode, default);
        }
    }

    private sealed class Envelope<T>
    {
        [JsonPropertyName("success")] public bool Success { get; set; }
        [JsonPropertyName("result")] public T? Result { get; set; }
    }

    private sealed class TokenVerifyResult
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("status")] public string? Status { get; set; }
    }

    private sealed class ZoneResult
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("account")] public NamedResult? Account { get; set; }
    }

    private sealed class NamedResult
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
    }

    private sealed class LifecycleResult
    {
        [JsonPropertyName("rules")] public JsonArray? Rules { get; set; }
    }
}
