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
    public async Task<CloudflareRelayState> GetStatusAsync(CancellationToken ct)
    {
        var options = registry.Value;
        var row = await db.ImageRelaySettings.AsNoTracking().SingleOrDefaultAsync(ct);
        if (ImageRelayStorageSettingsProvider.InstallerSettings(options) is { } installer)
            return new(ImageRelaySettingSources.Installer, true, true, true, null, installer.Bucket, null, null, null,
                row?.Revision, installer.Endpoint);

        var credential = await db.ManagedDnsCredentials.AsNoTracking().SingleOrDefaultAsync(ct);
        return new(
            row is { Enabled: true } ? ImageRelaySettingSources.Cloudflare : ImageRelaySettingSources.None,
            row?.Enabled ?? false,
            options.Enabled && row is not null && ImageRelayStorageSettingsProvider.IsEffective(row, credential),
            options.Enabled,
            row is { AccountId.Length: > 0 } ? row.AccountId : null,
            row is { Bucket.Length: > 0 } ? row.Bucket : null,
            row?.ValidationStatus,
            row?.ValidationError,
            row?.LastValidatedAt,
            row?.Revision,
            row is { Enabled: true, AccountId.Length: > 0 } ? CloudflareR2Credentials.Endpoint(row.AccountId) : null);
    }

    /// <summary>
    /// Enables the relay with the stored token. The account is <paramref name="accountId"/> when given, otherwise
    /// the only discovered account that allows R2. The bucket name is derived from the installation ID.
    /// </summary>
    public async Task EnableAsync(string? accountId, long? revision, IReadOnlyList<string> r2AccountIds, string actor, CancellationToken ct)
    {
        RequireDashboardManaged();
        var row = await db.ImageRelaySettings.SingleOrDefaultAsync(ct);
        if (row is not null && revision != row.Revision)
            throw Stale();
        var credential = await db.ManagedDnsCredentials.SingleOrDefaultAsync(ct)
            ?? throw new ManagedDnsException("cloudflare_token_required",
                "Save a Cloudflare API token with Account → Workers R2 Storage → Edit first.", StatusCodes.Status409Conflict);
        var account = SelectAccount(accountId, row, r2AccountIds);
        var bucket = row is { Bucket.Length: > 0 } ? row.Bucket : await DefaultBucketAsync(ct)
            ?? throw new ManagedDnsException(CloudflareRelayErrors.BucketInvalid,
                "The installation has no ID to derive the relay bucket name from.", StatusCodes.Status409Conflict);
        var prefix = row is { Prefix.Length: > 0 } ? row.Prefix : registry.Value.Relay.Prefix;
        var token = await credentials.ReadTokenAsync(credential, ct);
        var target = await ProvisionAsync(token, account, bucket, prefix, ct);

        var now = clock.GetUtcNow();
        if (row is null)
        {
            row = new ImageRelaySetting { CreatedAt = now, Revision = 0 };
            db.ImageRelaySettings.Add(row);
        }
        row.Enabled = true;
        row.Bucket = target.Bucket;
        row.Prefix = target.Prefix;
        ManagedDnsCredentialService.ApplyRelayRevalidation(row, target, credential, actor, now);
        await SaveAsync(await credentials.GetOwnerOrganizationIdAsync(ct), actor,
            target.BucketCreated ? "image_relay.enabled_bucket_created" : "image_relay.enabled", row, ct);
    }

    /// <summary>
    /// Remembers the account of an account API token that Cloudflare does not list, so later discovery can verify
    /// it. The relay stays as it is; an enabled relay cannot move to another account.
    /// </summary>
    public async Task RememberAccountAsync(string accountId, string actor, CancellationToken ct)
    {
        var row = await db.ImageRelaySettings.SingleOrDefaultAsync(ct);
        if (row is { AccountId: var current } && current == accountId)
            return;
        if (row is { Enabled: true })
            throw new ManagedDnsException(CloudflareRelayErrors.AccountInvalid,
                "The image relay uses another Cloudflare account. Turn the image relay off before switching accounts.",
                StatusCodes.Status409Conflict);
        var now = clock.GetUtcNow();
        if (row is null)
        {
            row = new ImageRelaySetting
            {
                CreatedAt = now,
                Bucket = string.Empty,
                Prefix = registry.Value.Relay.Prefix
            };
            db.ImageRelaySettings.Add(row);
        }
        else
        {
            row.Revision++;
            // The old token ID belonged to the other account's endpoint.
            row.TokenId = null;
            row.CredentialGeneration = null;
        }
        row.AccountId = accountId;
        row.UpdatedAt = now;
        row.UpdatedBy = actor;
        await SaveAsync(await credentials.GetOwnerOrganizationIdAsync(ct), actor, "image_relay.account_selected", row, ct);
    }

    private static string SelectAccount(string? requested, ImageRelaySetting? row, IReadOnlyList<string> r2AccountIds)
    {
        var account = requested?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(account))
        {
            if (!CloudflareR2Credentials.IsAccountId(account))
                throw new ManagedDnsException(CloudflareRelayErrors.AccountInvalid,
                    "The Cloudflare account ID must be 32 hexadecimal characters.", StatusCodes.Status400BadRequest);
            return account;
        }
        if (row is { AccountId.Length: > 0 } && r2AccountIds.Contains(row.AccountId))
            return row.AccountId;
        return r2AccountIds.Count switch
        {
            1 => r2AccountIds[0],
            0 => throw new ManagedDnsException(CloudflareRelayErrors.R2PermissionMissing,
                "The Cloudflare API token cannot use R2. Add the permission Account → Workers R2 Storage → Edit.",
                StatusCodes.Status400BadRequest),
            _ => throw new ManagedDnsException(CloudflareRelayErrors.AccountRequired,
                "The token can use R2 in several Cloudflare accounts. Choose the account for the image relay.",
                StatusCodes.Status400BadRequest)
        };
    }

    public async Task ValidateAsync(string actor, CancellationToken ct)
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
            var target = await provisioner.ProvisionAsync(token, row.AccountId, row.Bucket, row.Prefix, ct);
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
    }

    /// <summary>
    /// Stops new relay uploads immediately. The settings and token stay so in-flight imports finish and the sweeper
    /// can remove leftover objects; the bucket lifecycle rule expires anything left behind.
    /// </summary>
    public async Task DisableAsync(long? revision, string actor, CancellationToken ct)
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
    }

    private async Task<CloudflareRelayTarget> ProvisionAsync(
        string token, string accountId, string bucket, string prefix, CancellationToken ct)
    {
        try
        {
            return await provisioner.ProvisionAsync(token, accountId, bucket, prefix, ct);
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
