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

/// <summary>
/// Dashboard-managed Cloudflare R2 image relay. It shares the stored Cloudflare token with managed DNS and keeps
/// only non-secret settings in the database. Installer relay configuration takes precedence and is read-only here.
/// </summary>
public sealed class ImageRelaySettingsService(
    SelfrunDbContext db,
    ManagedDnsCredentialService credentials,
    CloudflareRelayProvisioner provisioner,
    IOptions<RegistryOptions> registry,
    AuditEventService audit,
    TimeProvider clock)
{
    public async Task<ImageRelayStatusResponse> GetStatusAsync(CancellationToken ct)
    {
        var options = registry.Value;
        var credential = await db.ManagedDnsCredentials.AsNoTracking().SingleOrDefaultAsync(ct);
        var maxAge = (long)options.Relay.ObjectMaxAge.TotalSeconds;
        if (ImageRelayStorageSettingsProvider.InstallerSettings(options) is { } installer)
            return new(ImageRelaySettingSources.Installer, true, true, true, credential is not null,
                credential is { ZoneId.Length: > 0 }, null, installer.Bucket, installer.Prefix, null,
                null, null, null, await db.ImageRelaySettings.AsNoTracking().Select(x => (long?)x.Revision).SingleOrDefaultAsync(ct),
                credential?.Revision, maxAge, installer.Endpoint);

        var row = await db.ImageRelaySettings.AsNoTracking().SingleOrDefaultAsync(ct);
        var defaultBucket = await DefaultBucketAsync(ct);
        return new(
            row is { Enabled: true } ? ImageRelaySettingSources.Cloudflare : ImageRelaySettingSources.None,
            row?.Enabled ?? false,
            options.Enabled && row is not null && ImageRelayStorageSettingsProvider.IsEffective(row, credential),
            options.Enabled,
            credential is not null,
            credential is { ZoneId.Length: > 0 },
            row?.AccountId,
            row?.Bucket,
            row?.Prefix ?? options.Relay.Prefix,
            defaultBucket,
            row?.ValidationStatus,
            row?.ValidationError,
            row?.LastValidatedAt,
            row?.Revision,
            credential?.Revision,
            maxAge);
    }

    public async Task<ImageRelayStatusResponse> EnableAsync(SetImageRelayRequest request, string actor, CancellationToken ct)
    {
        RequireDashboardManaged();
        var row = await db.ImageRelaySettings.SingleOrDefaultAsync(ct);
        if (row is not null && request.Revision != row.Revision)
            throw Stale();
        var credential = await db.ManagedDnsCredentials.SingleOrDefaultAsync(ct);
        // Storing a relay token here would replace the unsupported configuration-file DNS credential and turn DNS off.
        if (credential is null && (await credentials.GetStatusAsync(ct)).Source == ManagedDnsSources.LegacyConfiguration)
            throw new ManagedDnsException("managed_dns_legacy_configuration",
                "Managed DNS uses a Cloudflare token from server configuration. Store the managed DNS credential in the dashboard or with managed-dns import first; the image relay then reuses it.",
                StatusCodes.Status409Conflict);
        var newToken = request.ApiToken?.Trim();
        if (string.IsNullOrEmpty(newToken))
            newToken = null;
        if (newToken is not null)
        {
            if (!CloudflareManagedDnsValidator.IsTokenShape(newToken))
                throw new ManagedDnsException("image_relay_invalid",
                    "The API token must be a single line of letters, digits, '-' or '_'.", StatusCodes.Status400BadRequest);
            if (credential is not null && request.CredentialRevision != credential.Revision)
                throw ManagedDnsCredentialService.Stale();
        }
        else if (credential is null)
        {
            throw new ManagedDnsException("cloudflare_token_required",
                "Enter a Cloudflare API token with Workers R2 Storage Write permission.", StatusCodes.Status400BadRequest);
        }

        var token = newToken ?? await credentials.ReadTokenAsync(credential!, ct);
        var zoneId = credential is { ZoneId.Length: > 0 } ? credential.ZoneId : null;
        var bucket = string.IsNullOrWhiteSpace(request.Bucket)
            ? row?.Bucket ?? await DefaultBucketAsync(ct)
            : request.Bucket.Trim().ToLowerInvariant();
        if (bucket is null)
            throw new ManagedDnsException(CloudflareRelayErrors.BucketInvalid,
                "Enter a bucket name; the installation has no ID to derive one from.", StatusCodes.Status400BadRequest);
        var prefix = row?.Prefix ?? registry.Value.Relay.Prefix;
        var accountId = string.IsNullOrWhiteSpace(request.AccountId) ? zoneId is null ? row?.AccountId : null : request.AccountId;
        var target = await ProvisionAsync(token, zoneId, accountId, bucket, prefix, ct);

        var owner = await credentials.GetOwnerOrganizationIdAsync(ct);
        var now = clock.GetUtcNow();
        if (newToken is not null && zoneId is not null)
        {
            // The token is shared: replacing it also revalidates managed DNS and saves the new credential.
            await credentials.SetAsync(new SetManagedDnsRequest(zoneId, newToken, credential!.Revision), actor, skipIfUnchanged: true, ct);
            credential = await db.ManagedDnsCredentials.SingleAsync(ct);
            row = await db.ImageRelaySettings.SingleOrDefaultAsync(ct);
        }
        else if (newToken is not null)
        {
            credential = await credentials.StoreTokenAsync(credential, newToken, owner, ct);
            credential.UpdatedAt = now;
            credential.UpdatedBy = actor;
        }
        if (row is null)
        {
            row = new ImageRelaySetting { CreatedAt = now, Revision = 0 };
            db.ImageRelaySettings.Add(row);
        }
        row.Enabled = true;
        row.Bucket = target.Bucket;
        row.Prefix = target.Prefix;
        ManagedDnsCredentialService.ApplyRelayRevalidation(row, target, credential, actor, now);
        await SaveAsync(owner, actor, target.BucketCreated ? "image_relay.enabled_bucket_created" : "image_relay.enabled", row, ct);
        return await GetStatusAsync(ct);
    }

    public async Task<ImageRelayStatusResponse> ValidateAsync(string actor, CancellationToken ct)
    {
        RequireDashboardManaged();
        var row = await db.ImageRelaySettings.SingleOrDefaultAsync(ct);
        if (row is not { Enabled: true })
            throw NotEnabled();
        var credential = await db.ManagedDnsCredentials.SingleOrDefaultAsync(ct)
            ?? throw new ManagedDnsException("cloudflare_token_required", "No Cloudflare API token is stored.", StatusCodes.Status409Conflict);
        var token = await credentials.ReadTokenAsync(credential, ct);
        var now = clock.GetUtcNow();
        string? failure = null;
        string? code = null;
        try
        {
            var target = await provisioner.ProvisionAsync(token, credential.ZoneId.Length > 0 ? credential.ZoneId : null,
                credential.ZoneId.Length > 0 ? null : row.AccountId, row.Bucket, row.Prefix, ct);
            ManagedDnsCredentialService.ApplyRelayRevalidation(row, target, credential, actor, now);
        }
        catch (CloudflareRelayValidationException error)
        {
            code = error.Code;
            failure = error.Message;
            row.ValidationStatus = ManagedDnsValidationStatuses.Invalid;
            // Only the stable code is stored; the message is returned to the caller.
            row.ValidationError = error.Code;
            row.LastValidatedAt = now;
            row.UpdatedAt = now;
            row.UpdatedBy = actor;
            row.Revision++;
        }
        catch (CloudflareRelayUnavailableException)
        {
            throw ManagedDnsCredentialService.ValidationUnavailable();
        }

        await SaveAsync(await credentials.GetOwnerOrganizationIdAsync(ct), actor, "image_relay.validated", row, ct);
        if (failure is not null)
            throw new ManagedDnsException(code!, failure, StatusCodes.Status400BadRequest);
        return await GetStatusAsync(ct);
    }

    /// <summary>
    /// Stops new relay uploads immediately. The settings and token stay so in-flight imports finish and the sweeper
    /// can remove leftover objects; the bucket lifecycle rule expires anything left behind.
    /// </summary>
    public async Task<ImageRelayStatusResponse> DisableAsync(long? revision, string actor, CancellationToken ct)
    {
        // Disabling only clears the flag, so it is allowed even when the installer relay or a disabled registry
        // makes the dashboard relay inapplicable.
        var row = await db.ImageRelaySettings.SingleOrDefaultAsync(ct);
        if (row is not { Enabled: true })
            throw NotEnabled();
        if (revision != row.Revision)
            throw Stale();
        var now = clock.GetUtcNow();
        row.Enabled = false;
        row.UpdatedAt = now;
        row.UpdatedBy = actor;
        row.Revision++;
        await SaveAsync(await credentials.GetOwnerOrganizationIdAsync(ct), actor, "image_relay.disabled", row, ct);
        return await GetStatusAsync(ct);
    }

    private async Task<CloudflareRelayTarget> ProvisionAsync(
        string token, string? zoneId, string? accountId, string bucket, string prefix, CancellationToken ct)
    {
        try
        {
            return await provisioner.ProvisionAsync(token, zoneId, accountId, bucket, prefix, ct);
        }
        catch (CloudflareRelayValidationException error)
        {
            throw new ManagedDnsException(error.Code, error.Message, StatusCodes.Status400BadRequest);
        }
        catch (CloudflareRelayUnavailableException)
        {
            throw ManagedDnsCredentialService.ValidationUnavailable();
        }
    }

    private async Task<string?> DefaultBucketAsync(CancellationToken ct)
    {
        var installationId = await db.BootstrapRecords.AsNoTracking()
            .OrderBy(x => x.InstallationId)
            .Select(x => x.InstallationId)
            .FirstOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(installationId) ? null : CloudflareR2Credentials.DefaultBucketName(installationId);
    }

    private void RequireDashboardManaged()
    {
        var options = registry.Value;
        if (!options.Enabled)
            throw new ManagedDnsException("image_relay_registry_disabled",
                "The built-in registry is disabled, so the image relay cannot be used.", StatusCodes.Status409Conflict);
        if (options.Relay.Enabled)
            throw new ManagedDnsException("image_relay_externally_managed",
                "The image relay is configured by the server installer and cannot be changed here.", StatusCodes.Status409Conflict);
    }

    private async Task SaveAsync(string? owner, string actor, string action, ImageRelaySetting row, CancellationToken ct)
    {
        try
        {
            if (owner is null)
                await db.SaveChangesAsync(ct);
            else
                await audit.AppendAsync(owner, null, actor, action, JsonSerializer.Serialize(new
                {
                    provider = row.Provider,
                    enabled = row.Enabled,
                    accountId = row.AccountId,
                    bucket = row.Bucket,
                    prefix = row.Prefix,
                    validationStatus = row.ValidationStatus,
                    revision = row.Revision
                }), ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw Stale();
        }
        catch (DbUpdateException error) when (IsUniqueViolation(error))
        {
            // Two first enables raced to insert the singleton row.
            throw Stale();
        }
    }

    private static bool IsUniqueViolation(DbUpdateException error) =>
        error.InnerException is Npgsql.PostgresException { SqlState: "23505" }
            or Microsoft.Data.Sqlite.SqliteException { SqliteExtendedErrorCode: 2067 or 1555 };

    private static ManagedDnsException Stale() =>
        new("revision_conflict", "The image relay settings changed. Reload them before saving.", StatusCodes.Status409Conflict);

    private static ManagedDnsException NotEnabled() =>
        new("image_relay_not_enabled", "The Cloudflare image relay is not enabled.", StatusCodes.Status404NotFound);
}
