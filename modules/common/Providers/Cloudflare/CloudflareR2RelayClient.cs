using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
    public const string R2NotEnabled = "cloudflare_r2_not_enabled";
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
public sealed class CloudflareRelayUnavailableException(Exception? inner = null, HttpStatusCode? status = null)
    : Exception("Cloudflare could not be reached to validate the image relay.", inner)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>Why a token can or cannot use R2 in an account. Values are stable API contract strings.</summary>
public static class CloudflareR2AccessReasons
{
    public const string Available = "available";
    /// <summary>The account has no R2 subscription (Cloudflare code 10042, NotEntitled).</summary>
    public const string NotEnabled = "r2_not_enabled";
    /// <summary>Cloudflare reported an authentication or authorization error for R2.</summary>
    public const string PermissionMissing = "permission_missing";
    public const string AccountNotFound = "account_not_found";
    /// <summary>Cloudflare was unreachable, rate limited or failed; try again.</summary>
    public const string Unavailable = "unavailable";
    /// <summary>Any other refusal; the Cloudflare code and message are reported.</summary>
    public const string Refused = "refused";
}

/// <summary>An R2 probe result. The Cloudflare code and message come from Cloudflare's error envelope, never the token.</summary>
public sealed record CloudflareR2Access(string Reason, int? CloudflareCode = null, string? CloudflareMessage = null)
{
    public static readonly CloudflareR2Access Granted = new(CloudflareR2AccessReasons.Available);
    public bool Available => Reason == CloudflareR2AccessReasons.Available;
}

/// <summary>The first entry of Cloudflare's <c>errors</c> array.</summary>
public sealed record CloudflareApiError(int? Code, string? Message);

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
    private const int MaxMessageLength = 200;
    private readonly HttpClient _httpClient;
    private readonly ILogger<CloudflareR2RelayClient> _logger;

    public CloudflareR2RelayClient(HttpClient httpClient, IOptions<CloudflareOptions> options, ILogger<CloudflareR2RelayClient>? logger = null)
    {
        _httpClient = httpClient;
        _logger = logger ?? NullLogger<CloudflareR2RelayClient>.Instance;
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

    /// <summary>
    /// Lists one bucket to learn whether the token can use R2 in the account and, if not, why. Transient failures
    /// are reported as <see cref="CloudflareR2AccessReasons.Unavailable"/> instead of failing discovery.
    /// </summary>
    public async Task<CloudflareR2Access> ProbeR2Async(string token, string accountId, CancellationToken ct)
    {
        try
        {
            var probe = await GuardAsync(() => SendAsync<JsonElement>(token, HttpMethod.Get, $"accounts/{accountId}/r2/buckets?per_page=1", null, ct), ct);
            if (probe.Ok)
                return CloudflareR2Access.Granted;
            var access = ClassifyR2Error(probe.Status, probe.Error);
            _logger.LogWarning("Cloudflare refused the R2 probe for account {AccountId}: HTTP {HttpStatus}, Cloudflare code {CloudflareCode}, reason {Reason}.",
                accountId, (int)probe.Status, probe.Error?.Code, access.Reason);
            return access;
        }
        catch (CloudflareRelayUnavailableException error)
        {
            _logger.LogWarning("Cloudflare R2 probe for account {AccountId} was unavailable: HTTP {HttpStatus}.",
                accountId, error.Status is { } status ? (int)status : null);
            return new(CloudflareR2AccessReasons.Unavailable);
        }
    }

    /// <summary>
    /// Maps a refused R2 call to a reason. Codes follow https://developers.cloudflare.com/r2/api/error-codes/ and the
    /// generic API codes 10000 (authentication error), 9109 (unauthorized) and 7003 (unknown object identifier).
    /// </summary>
    public static CloudflareR2Access ClassifyR2Error(HttpStatusCode status, CloudflareApiError? error)
    {
        var code = error?.Code;
        var message = error?.Message;
        if (code == 10042 || message?.Contains("enable R2", StringComparison.OrdinalIgnoreCase) == true)
            return new(CloudflareR2AccessReasons.NotEnabled, code, message);
        if (code is 10000 or 9109 or 10002 or 10003 || code is null && status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new(CloudflareR2AccessReasons.PermissionMissing, code, message);
        if (code == 7003 || code is null && status == HttpStatusCode.NotFound)
            return new(CloudflareR2AccessReasons.AccountNotFound, code, message);
        return new(CloudflareR2AccessReasons.Refused, code, message);
    }

    /// <summary>True when the token can list DNS records in the zone.</summary>
    public Task<bool> CanReadDnsAsync(string token, string zoneId, CancellationToken ct) => GuardAsync(async () =>
        (await SendAsync<JsonElement>(token, HttpMethod.Get, $"zones/{zoneId}/dns_records?per_page=1", null, ct)).Ok, ct);

    /// <summary>Uses the bucket when it exists and creates it otherwise. Returns true when it was created.</summary>
    public Task<bool> EnsureBucketAsync(string token, string accountId, string bucket, CancellationToken ct) => GuardAsync(async () =>
    {
        var existing = await SendAsync<JsonElement>(token, HttpMethod.Get, $"accounts/{accountId}/r2/buckets/{bucket}", null, ct);
        if (existing.Ok)
            return false;
        RequirePermission(existing.Status, existing.Error, accountId);
        if (existing.Status != HttpStatusCode.NotFound)
            throw BucketUnavailable(bucket);

        var created = await SendAsync<JsonElement>(token, HttpMethod.Post, $"accounts/{accountId}/r2/buckets",
            new JsonObject { ["name"] = bucket }, ct);
        if (created.Ok)
            return true;
        RequirePermission(created.Status, created.Error, accountId);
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
                RequirePermission(current.Status, current.Error, accountId);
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
            RequirePermission(updated.Status, updated.Error, accountId);
            throw LifecycleFailed();
        }, ct);

    /// <summary>R2 lifecycle ages are applied with day granularity; the sweeper enforces shorter ages.</summary>
    public static TimeSpan LifecycleAge(TimeSpan maxAge)
    {
        var days = Math.Max(1, Math.Ceiling(maxAge.TotalDays));
        var age = TimeSpan.FromDays(days);
        return age < MinimumLifecycleAge ? MinimumLifecycleAge : age;
    }

    private void RequirePermission(HttpStatusCode status, CloudflareApiError? error, string accountId)
    {
        var access = ClassifyR2Error(status, error);
        if (access.Reason == CloudflareR2AccessReasons.NotEnabled)
        {
            _logger.LogWarning("Cloudflare reports R2 is not enabled for account {AccountId}: HTTP {HttpStatus}, Cloudflare code {CloudflareCode}.",
                accountId, (int)status, error?.Code);
            throw new CloudflareRelayValidationException(CloudflareRelayErrors.R2NotEnabled,
                $"R2 is not enabled on Cloudflare account {accountId}. Enable R2 Object Storage in the Cloudflare dashboard, then try again.");
        }
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _logger.LogWarning("Cloudflare refused R2 access for account {AccountId}: HTTP {HttpStatus}, Cloudflare code {CloudflareCode}.",
                accountId, (int)status, error?.Code);
            throw new CloudflareRelayValidationException(CloudflareRelayErrors.R2PermissionMissing,
                $"The Cloudflare API token cannot manage R2 in account {accountId}. Add the permission Account → Workers R2 Storage → Edit for this account.");
        }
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

    private async Task<(bool Ok, HttpStatusCode Status, T? Result, CloudflareApiError? Error)> SendAsync<T>(
        string token, HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        using var response = await _httpClient.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
            throw new CloudflareRelayUnavailableException(status: response.StatusCode);
        if (!response.IsSuccessStatusCode)
            return (false, response.StatusCode, default, await ReadErrorAsync(response, ct));
        try
        {
            var envelope = await response.Content.ReadFromJsonAsync<Envelope<T>>(ct);
            return envelope?.Success == true
                ? (true, response.StatusCode, envelope.Result, null)
                : (false, response.StatusCode, default, FirstError(envelope?.Errors));
        }
        catch (JsonException)
        {
            return (false, response.StatusCode, default, null);
        }
    }

    private static async Task<CloudflareApiError?> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return FirstError((await response.Content.ReadFromJsonAsync<Envelope<JsonElement>>(ct))?.Errors);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Keeps one line of Cloudflare's message, bounded, for display and logs.</summary>
    private static CloudflareApiError? FirstError(List<ErrorResult>? errors)
    {
        if (errors is not [var first, ..])
            return null;
        var message = first.Message is null ? null : string.Join(' ', first.Message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (message?.Length > MaxMessageLength)
            message = message[..MaxMessageLength];
        return new(first.Code, string.IsNullOrEmpty(message) ? null : message);
    }

    private sealed class Envelope<T>
    {
        [JsonPropertyName("success")] public bool Success { get; set; }
        [JsonPropertyName("result")] public T? Result { get; set; }
        [JsonPropertyName("errors")] public List<ErrorResult>? Errors { get; set; }
    }

    private sealed class ErrorResult
    {
        [JsonPropertyName("code")] public int? Code { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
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
