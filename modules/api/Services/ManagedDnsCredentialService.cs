using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers.Cloudflare;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Registry;
using Selfrun.Common.Services;

namespace Selfrun.Api.Services;

public sealed class ManagedDnsException(string code, string message, int statusCode) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

public sealed record ManagedDnsChange(ManagedDnsStatusResponse Status, string Outcome);

/// <summary>
/// Stores the instance-level managed DNS credential in the secret store. The database keeps only
/// the reference and metadata; superseded generations are deleted through credential cleanup intents.
/// </summary>
public sealed class ManagedDnsCredentialService(
    SelfrunDbContext db,
    ISecretStore secrets,
    CloudflareManagedDnsValidator validator,
    IIdGenerator ids,
    TimeProvider clock,
    AuditEventService audit,
    IOptions<OpenBaoSecretStoreOptions> secretOptions,
    IOptions<ManagedDomainOptions> managedDomains,
    IOptions<CloudflareOptions> cloudflare,
    CloudflareRelayProvisioner? relayProvisioner = null,
    IOptions<RegistryOptions>? registry = null)
{
    // Secret path segment used when the credential is imported before setup creates the owner organization.
    public const string InstallationOrganizationSegment = "installation";
    public const string Configured = "configured";
    public const string Rotated = "rotated";
    public const string Unchanged = "unchanged";

    // In-flight readers may still hold the previous reference; delete it after they finish.
    public static readonly TimeSpan RotationCleanupDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PendingWriteCleanupDelay = TimeSpan.FromDays(1);

    public async Task<string?> GetOwnerOrganizationIdAsync(CancellationToken ct) =>
        await db.BootstrapRecords.AsNoTracking()
            .Where(x => x.State == "ready" && x.OrganizationId != null)
            .Select(x => x.OrganizationId)
            .FirstOrDefaultAsync(ct);

    public async Task<ManagedDnsStatusResponse> GetStatusAsync(CancellationToken ct)
    {
        var row = await db.ManagedDnsCredentials.AsNoTracking().SingleOrDefaultAsync(ct);
        if (row is not null)
            return ToStatus(row);
        ManagedDnsCredentialResolution? legacy;
        try
        {
            legacy = ManagedDnsCredentialProvider.LegacyConfiguration(cloudflare.Value);
        }
        catch (InvalidOperationException)
        {
            legacy = null;
        }
        return legacy is null
            ? new(false, ManagedDnsCredential.CloudflareProvider, null, null, ManagedDnsSources.None, null, null, null)
            : new(true, ManagedDnsCredential.CloudflareProvider, legacy.ZoneId, null, ManagedDnsSources.LegacyConfiguration,
                null, null, null);
    }

    public async Task<ManagedDnsChange> SetAsync(SetManagedDnsRequest request, string actor, bool skipIfUnchanged, CancellationToken ct)
    {
        var zoneId = request.ZoneId?.Trim().ToLowerInvariant() ?? string.Empty;
        var token = request.ApiToken?.Trim() ?? string.Empty;
        if (!CloudflareManagedDnsValidator.IsZoneId(zoneId))
            throw Invalid("The zone ID must be 32 hexadecimal characters.");

        var existing = await db.ManagedDnsCredentials.SingleOrDefaultAsync(ct);
        if (existing is not null && request.Revision != existing.Revision)
            throw Stale();
        // An empty token keeps the stored Cloudflare token, for example one first stored for the image relay.
        var storedToken = existing is null ? null : await secrets.GetAsync(Reference(existing), ct);
        if (token.Length == 0 && storedToken is not null)
            token = storedToken;
        else if (!CloudflareManagedDnsValidator.IsTokenShape(token))
            throw Invalid("The API token must be a single line of letters, digits, '-' or '_'.");
        var tokenChanged = storedToken is null || !FixedTimeEquals(storedToken, token);
        if (skipIfUnchanged && existing is not null && existing.ZoneId == zoneId && !tokenChanged)
            return new(ToStatus(existing), Unchanged);

        var zoneName = await ValidateCandidateAsync(zoneId, token, ct);
        var relay = await db.ImageRelaySettings.SingleOrDefaultAsync(ct);
        CloudflareRelayTarget? relayTarget = null;
        if (tokenChanged && relay is not null && IsDashboardRelayActive(relay))
            relayTarget = await RevalidateRelayAsync(relay, token, ct);

        var owner = await GetOwnerOrganizationIdAsync(ct);
        var outcome = existing is null || existing.ZoneId.Length == 0 ? Configured : Rotated;
        var now = clock.GetUtcNow();
        var row = tokenChanged ? await StoreTokenAsync(existing, token, owner, ct) : existing!;
        if (!tokenChanged)
            row.Revision++;
        if (relay is not null && relayTarget is not null)
            ApplyRelayRevalidation(relay, relayTarget, row, actor, now);

        row.ZoneId = zoneId;
        row.ZoneName = zoneName;
        row.ValidationStatus = ManagedDnsValidationStatuses.Valid;
        row.LastValidatedAt = now;
        row.UpdatedAt = now;
        row.UpdatedBy = actor;
        await SaveWithAuditAsync(owner, actor, outcome == Configured ? "managed_dns.configured" : "managed_dns.rotated", row, ct);
        return new(ToStatus(row), outcome);
    }

    /// <summary>
    /// Stores or replaces the shared token without changing the managed DNS zone. With managed DNS on, the new
    /// token must still manage the zone; with the image relay on, it must still manage R2.
    /// </summary>
    public async Task<ManagedDnsStatusResponse> ReplaceTokenAsync(string token, long? revision, string actor, CancellationToken ct)
    {
        token = token.Trim();
        if (!CloudflareManagedDnsValidator.IsTokenShape(token))
            throw new ManagedDnsException("cloudflare_token_invalid",
                "The API token must be a single line of letters, digits, '-' or '_'.", StatusCodes.Status400BadRequest);
        var existing = await db.ManagedDnsCredentials.SingleOrDefaultAsync(ct);
        if (existing is not null && revision != existing.Revision)
            throw Stale();
        if (existing is { ZoneId.Length: > 0 })
            return (await SetAsync(new SetManagedDnsRequest(existing.ZoneId, token, revision), actor, skipIfUnchanged: true, ct)).Status;
        // Storing a token here would replace the unsupported configuration-file DNS credential and turn DNS off.
        if (existing is null && (await GetStatusAsync(ct)).Source == ManagedDnsSources.LegacyConfiguration)
            throw new ManagedDnsException("managed_dns_legacy_configuration",
                "Managed DNS uses a Cloudflare token from server configuration. Import that credential with the managed DNS API (PUT /api/instance/managed-dns) first, then replace the token here.",
                StatusCodes.Status409Conflict);
        if (existing is not null && FixedTimeEquals(await secrets.GetAsync(Reference(existing), ct), token))
            return ToStatus(existing);

        var relay = await db.ImageRelaySettings.SingleOrDefaultAsync(ct);
        var relayTarget = relay is not null && IsDashboardRelayActive(relay) ? await RevalidateRelayAsync(relay, token, ct) : null;
        var owner = await GetOwnerOrganizationIdAsync(ct);
        var now = clock.GetUtcNow();
        var row = await StoreTokenAsync(existing, token, owner, ct);
        if (relayTarget is not null)
            ApplyRelayRevalidation(relay!, relayTarget, row, actor, now);
        row.UpdatedAt = now;
        row.UpdatedBy = actor;
        await SaveWithAuditAsync(owner, actor, existing is null ? "cloudflare.token_stored" : "cloudflare.token_rotated", row, ct);
        return ToStatus(row);
    }

    /// <summary>Turns managed DNS off and keeps the shared token.</summary>
    public async Task<ManagedDnsStatusResponse> ClearZoneAsync(long? revision, string actor, CancellationToken ct)
    {
        var row = await db.ManagedDnsCredentials.SingleOrDefaultAsync(ct);
        if (row is not { ZoneId.Length: > 0 })
            throw NotConfigured();
        if (revision != row.Revision)
            throw Stale();
        if (await IsInUseAsync(ct))
            throw InUse();
        row.ZoneId = string.Empty;
        row.ZoneName = null;
        row.ValidationStatus = ManagedDnsValidationStatuses.Unchecked;
        row.LastValidatedAt = null;
        row.UpdatedAt = clock.GetUtcNow();
        row.UpdatedBy = actor;
        row.Revision++;
        await SaveWithAuditAsync(await GetOwnerOrganizationIdAsync(ct), actor, "managed_dns.removed", row, ct);
        return ToStatus(row);
    }

    /// <summary>
    /// Deletes the shared token, turning managed DNS and the dashboard image relay off. The relay settings stay
    /// disabled; the bucket lifecycle rule expires leftover objects.
    /// </summary>
    public async Task RemoveTokenAsync(long? revision, string actor, CancellationToken ct)
    {
        var row = await db.ManagedDnsCredentials.SingleOrDefaultAsync(ct)
            ?? throw new ManagedDnsException("cloudflare_token_required", "No Cloudflare API token is stored.", StatusCodes.Status404NotFound);
        if (revision != row.Revision)
            throw Stale();
        if (row.ZoneId.Length > 0 && await IsInUseAsync(ct))
            throw InUse();
        var now = clock.GetUtcNow();
        if (await db.ImageRelaySettings.SingleOrDefaultAsync(ct) is { Enabled: true } relay)
        {
            relay.Enabled = false;
            relay.UpdatedAt = now;
            relay.UpdatedBy = actor;
            relay.Revision++;
        }
        await DeleteCredentialAsync(row, await GetOwnerOrganizationIdAsync(ct), actor, ct);
    }

    /// <summary>
    /// Writes <paramref name="token"/> as a new secret generation and points the (new or existing) credential row at it.
    /// The superseded generation is deleted after <see cref="RotationCleanupDelay"/>. The caller saves the row.
    /// </summary>
    internal async Task<ManagedDnsCredential> StoreTokenAsync(ManagedDnsCredential? existing, string token, string? owner, CancellationToken ct)
    {
        var pathOrganization = owner ?? InstallationOrganizationSegment;
        var generation = Guid.NewGuid().ToString("N");
        var path = OpenBaoSecretStore.IntegrationPathFor(secretOptions.Value.EnvironmentPrefix, pathOrganization,
            ManagedDnsCredential.IntegrationId, generation);
        var now = clock.GetUtcNow();
        // Record cleanup intent before writing so a failed swap never orphans the new generation.
        db.ProviderCredentialCleanups.Add(CleanupIntent(pathOrganization, path, null, now + PendingWriteCleanupDelay));
        await db.SaveChangesAsync(ct);
        var reference = await secrets.PutAsync(new SecretStoreWriteRequest(pathOrganization, "", "", "credential", token)
        {
            IntegrationId = ManagedDnsCredential.IntegrationId,
            CredentialGeneration = generation
        }, ct);

        var row = existing ?? new ManagedDnsCredential { CreatedAt = now, ZoneId = string.Empty };
        if (existing is not null)
        {
            var previous = Reference(existing);
            var intent = await db.ProviderCredentialCleanups.FirstOrDefaultAsync(x => x.Path == previous.Path, ct);
            if (intent is null)
                db.ProviderCredentialCleanups.Add(CleanupIntent(pathOrganization, previous.Path, previous.Version, now + RotationCleanupDelay));
            else
                intent.NotBefore = now + RotationCleanupDelay;
            row.Revision++;
        }
        else
        {
            db.ManagedDnsCredentials.Add(row);
        }

        row.CredentialStoreProvider = reference.Provider;
        row.CredentialPath = reference.Path;
        row.CredentialVersion = reference.Version;
        row.CredentialGeneration = generation;
        return row;
    }

    internal async Task<string> ReadTokenAsync(ManagedDnsCredential row, CancellationToken ct) =>
        await secrets.GetAsync(Reference(row), ct);

    /// <summary>
    /// The dashboard relay uses the shared token only while it applies: the registry is enabled, no installer relay
    /// takes precedence and the row is enabled. A stale enabled row must not block managed DNS changes.
    /// </summary>
    internal bool IsDashboardRelayActive(ImageRelaySetting relay) =>
        relay.Enabled && registry?.Value is { Enabled: true } options && !options.Relay.Enabled;

    private async Task<CloudflareRelayTarget> RevalidateRelayAsync(ImageRelaySetting relay, string token, CancellationToken ct)
    {
        if (relayProvisioner is null)
            throw ValidationUnavailable();
        try
        {
            return await relayProvisioner.ProvisionAsync(token, relay.AccountId, relay.Bucket, relay.Prefix, ct);
        }
        catch (CloudflareRelayValidationException error)
        {
            // Rotating the shared token must not silently break the enabled image relay.
            throw new ManagedDnsException(error.Code,
                "The new token cannot be used for the enabled image relay: " + error.Message, StatusCodes.Status400BadRequest);
        }
        catch (CloudflareRelayUnavailableException)
        {
            throw ValidationUnavailable();
        }
    }

    internal static void ApplyRelayRevalidation(
        ImageRelaySetting relay, CloudflareRelayTarget target, ManagedDnsCredential credential, string actor, DateTimeOffset now)
    {
        relay.TokenId = target.TokenId;
        relay.AccountId = target.AccountId;
        relay.CredentialGeneration = credential.CredentialGeneration;
        relay.ValidationStatus = ManagedDnsValidationStatuses.Valid;
        relay.ValidationError = null;
        relay.LastValidatedAt = now;
        relay.UpdatedAt = now;
        relay.UpdatedBy = actor;
        relay.Revision++;
    }

    public async Task<ManagedDnsStatusResponse> ValidateAsync(string actor, CancellationToken ct)
    {
        var row = await db.ManagedDnsCredentials.SingleOrDefaultAsync(ct);
        if (row is null || row.ZoneId.Length == 0)
            throw NotConfigured();
        var token = await secrets.GetAsync(Reference(row), ct);
        string? failure = null;
        try
        {
            row.ZoneName = await validator.ValidateAsync(row.ZoneId, token, managedDomains.Value.Suffix, ct);
            row.ValidationStatus = ManagedDnsValidationStatuses.Valid;
        }
        catch (ManagedDnsValidationException error)
        {
            failure = error.Message;
            row.ValidationStatus = ManagedDnsValidationStatuses.Invalid;
        }
        catch (ManagedDnsValidationUnavailableException)
        {
            throw ValidationUnavailable();
        }

        var now = clock.GetUtcNow();
        row.LastValidatedAt = now;
        row.UpdatedAt = now;
        row.Revision++;
        await SaveWithAuditAsync(await GetOwnerOrganizationIdAsync(ct), actor, "managed_dns.validated", row, ct);
        if (failure is not null)
            throw Invalid(failure);
        return ToStatus(row);
    }

    public async Task RemoveAsync(string actor, CancellationToken ct)
    {
        var row = await db.ManagedDnsCredentials.SingleOrDefaultAsync(ct) ?? throw NotConfigured();
        if (row.ZoneId.Length > 0 && await IsInUseAsync(ct))
            throw InUse();

        var owner = await GetOwnerOrganizationIdAsync(ct);
        if (await db.ImageRelaySettings.AsNoTracking().SingleOrDefaultAsync(ct) is { } relay && IsDashboardRelayActive(relay))
        {
            // The enabled image relay still uses the shared token: turn managed DNS off and keep the token.
            if (row.ZoneId.Length == 0)
                throw new ManagedDnsException("cloudflare_token_in_use",
                    "The image relay uses the stored Cloudflare token. Disable the image relay before removing the token.",
                    StatusCodes.Status409Conflict);
            row.ZoneId = string.Empty;
            row.ZoneName = null;
            row.ValidationStatus = ManagedDnsValidationStatuses.Unchecked;
            row.LastValidatedAt = null;
            row.UpdatedAt = clock.GetUtcNow();
            row.UpdatedBy = actor;
            row.Revision++;
            await SaveWithAuditAsync(owner, actor, "managed_dns.removed", row, ct);
            return;
        }

        await DeleteCredentialAsync(row, owner, actor, ct);
    }

    private async Task DeleteCredentialAsync(ManagedDnsCredential row, string? owner, string actor, CancellationToken ct)
    {
        var reference = Reference(row);
        var now = clock.GetUtcNow();
        var intent = await db.ProviderCredentialCleanups.FirstOrDefaultAsync(x => x.Path == reference.Path, ct);
        if (intent is null)
        {
            intent = CleanupIntent(owner ?? InstallationOrganizationSegment, reference.Path, reference.Version, now);
            db.ProviderCredentialCleanups.Add(intent);
        }
        else
        {
            intent.NotBefore = now;
        }
        db.ManagedDnsCredentials.Remove(row);
        await SaveWithAuditAsync(owner, actor, "managed_dns.removed", row, ct);

        try
        {
            await secrets.DeleteAsync(reference, ct);
            db.ProviderCredentialCleanups.Remove(intent);
            await db.SaveChangesAsync(ct);
        }
        catch (SecretStoreUnavailableException)
        {
            // The committed cleanup intent is retried by the credential cleanup worker.
        }
    }

    public Task<bool> IsInUseAsync(CancellationToken ct) =>
        db.EnvironmentSleepSettings.AsNoTracking().AnyAsync(x =>
            x.AddressMode == EnvironmentAddressModes.Dynamic &&
            (x.SleepAfterMinutes != null || x.PowerState != EnvironmentPowerStates.Awake), ct);

    public static ManagedDnsStatusResponse ToStatus(ManagedDnsCredential row) =>
        row.ZoneId.Length == 0
            // A token stored only for the image relay leaves managed DNS unconfigured.
            ? new(false, row.Provider, null, null, ManagedDnsSources.None, null, null, row.Revision, CloudflareTokenStored: true)
            : new(true, row.Provider, row.ZoneId, row.ZoneName, ManagedDnsSources.Stored, row.ValidationStatus,
                row.LastValidatedAt, row.Revision, CloudflareTokenStored: true);

    private async Task<string> ValidateCandidateAsync(string zoneId, string token, CancellationToken ct)
    {
        try
        {
            return await validator.ValidateAsync(zoneId, token, managedDomains.Value.Suffix, ct);
        }
        catch (ManagedDnsValidationException error)
        {
            throw Invalid(error.Message);
        }
        catch (ManagedDnsValidationUnavailableException)
        {
            throw ValidationUnavailable();
        }
    }

    internal async Task SaveWithAuditAsync(string? owner, string actor, string action, ManagedDnsCredential row, CancellationToken ct)
    {
        try
        {
            // Audit events belong to an organization; before setup there is none to attribute them to.
            if (owner is null)
                await db.SaveChangesAsync(ct);
            else
                await audit.AppendAsync(owner, null, actor, action, JsonSerializer.Serialize(new
                {
                    provider = row.Provider,
                    zoneId = row.ZoneId,
                    zoneName = row.ZoneName,
                    validationStatus = row.ValidationStatus,
                    revision = row.Revision
                }), ct);
        }
        catch (DbUpdateException)
        {
            throw Stale();
        }
    }

    private ProviderCredentialCleanup CleanupIntent(string organizationId, string path, string? version, DateTimeOffset notBefore) => new()
    {
        Id = ids.NewId("credential_cleanup"),
        OrganizationId = organizationId,
        ProviderAccountId = ManagedDnsCredential.IntegrationId,
        Path = path,
        Version = version,
        NotBefore = notBefore
    };

    private static StoredSecretReference Reference(ManagedDnsCredential row) =>
        new(row.CredentialStoreProvider, row.CredentialPath, row.CredentialVersion);

    private static bool FixedTimeEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    private static ManagedDnsException Invalid(string reason) =>
        new("managed_dns_invalid", reason, StatusCodes.Status400BadRequest);

    internal static ManagedDnsException Stale() =>
        new("revision_conflict", "The managed DNS credential changed. Reload it before saving.", StatusCodes.Status409Conflict);

    private static ManagedDnsException InUse() =>
        new("managed_dns_in_use",
            "Sleep-enabled environments with dynamic addresses depend on managed DNS. Disable sleep on them before removing the credential.",
            StatusCodes.Status409Conflict);

    private static ManagedDnsException NotConfigured() =>
        new("managed_dns_not_configured", "No managed DNS credential is stored.", StatusCodes.Status404NotFound);

    internal static ManagedDnsException ValidationUnavailable() =>
        new("managed_dns_validation_unavailable", "Cloudflare could not be reached to validate the credential. Retry later.",
            StatusCodes.Status503ServiceUnavailable);
}
