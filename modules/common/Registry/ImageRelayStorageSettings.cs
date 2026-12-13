using System.Collections.Concurrent;
using Amazon.Runtime;
using Amazon.S3;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers.Cloudflare;
using Selfrun.Common.Services;

namespace Selfrun.Common.Registry;

public static class ImageRelaySources
{
    public const string None = "none";
    public const string Installer = "installer";
    public const string Cloudflare = "cloudflare";
}

/// <summary>Non-secret relay storage settings in effect for one resolution.</summary>
public sealed record ImageRelayStorageSettings(
    string Source,
    string Endpoint,
    string Region,
    string Bucket,
    string Prefix,
    long PartSizeBytes,
    TimeSpan UrlLifetime,
    TimeSpan ObjectMaxAge,
    bool AllowInsecureLoopback = false);

public sealed class ImageRelayStorageCredentials(string accessKeyId, string secretAccessKey)
{
    public string AccessKeyId { get; } = accessKeyId;
    public string SecretAccessKey { get; } = secretAccessKey;
    public override string ToString() => "ImageRelayStorageCredentials";
}

/// <summary>
/// Settings plus a lazy credential loader. <see cref="CacheKey"/> changes whenever the settings or the
/// credential change, so clients can be reused until then without reading secrets on every call.
/// </summary>
public sealed record ImageRelayStorageResolution(
    ImageRelayStorageSettings Settings,
    string CacheKey,
    Func<CancellationToken, Task<ImageRelayStorageCredentials>> LoadCredentialsAsync);

/// <summary>
/// Resolves the image relay storage at use time. Installer configuration (<c>Registry:Relay:Enabled</c>)
/// wins; otherwise the dashboard-managed Cloudflare R2 relay applies when enabled and validated.
/// </summary>
public interface IImageRelayStorageSettingsProvider
{
    /// <summary>The relay to use for new work, or null when the relay is not effectively enabled.</summary>
    Task<ImageRelayStorageResolution?> ResolveAsync(CancellationToken ct);

    /// <summary>
    /// The effective relay, or else the last known dashboard relay while its credential remains available.
    /// Used to finish in-flight imports and to clean leftover objects after the relay was disabled.
    /// </summary>
    Task<ImageRelayStorageResolution?> ResolveLastKnownAsync(CancellationToken ct);
}

public sealed record ResolvedImageRelay(ImageRelayStorageSettings Settings, IImageRelayStorage Storage);

/// <summary>Resolves relay settings together with a storage client cached per settings and credential revision.</summary>
public interface IImageRelayResolver
{
    Task<ResolvedImageRelay?> ResolveAsync(CancellationToken ct);
    Task<ResolvedImageRelay?> ResolveLastKnownAsync(CancellationToken ct);
}

public interface IImageRelayStorageFactory
{
    IImageRelayStorage Create(ImageRelayStorageSettings settings, ImageRelayStorageCredentials credentials);
}

public sealed class S3ImageRelayStorageFactory(ILoggerFactory? loggers = null) : IImageRelayStorageFactory
{
    public IImageRelayStorage Create(ImageRelayStorageSettings settings, ImageRelayStorageCredentials credentials)
    {
        var options = S3ImageRelayStorage.OptionsFor(settings);
        var client = new AmazonS3Client(
            new BasicAWSCredentials(credentials.AccessKeyId, credentials.SecretAccessKey),
            new AmazonS3Config
            {
                ServiceURL = settings.Endpoint,
                AuthenticationRegion = settings.Region,
                ForcePathStyle = true,
            });
        return new S3ImageRelayStorage(options, client, loggers?.CreateLogger<S3ImageRelayStorage>());
    }
}

public sealed class ImageRelayStorageSettingsProvider(
    IOptions<RegistryOptions> options,
    IServiceScopeFactory scopes) : IImageRelayStorageSettingsProvider
{
    public const string InstallerCacheKey = "installer";

    public Task<ImageRelayStorageResolution?> ResolveAsync(CancellationToken ct) => ResolveCoreAsync(lastKnown: false, ct);

    public Task<ImageRelayStorageResolution?> ResolveLastKnownAsync(CancellationToken ct) => ResolveCoreAsync(lastKnown: true, ct);

    public static ImageRelayStorageSettings? InstallerSettings(RegistryOptions registry) =>
        !registry.Enabled || !registry.Relay.Enabled
            ? null
            : new(ImageRelaySources.Installer, registry.Relay.Endpoint, registry.Relay.Region, registry.Relay.Bucket,
                registry.Relay.Prefix, registry.Relay.PartSizeBytes, registry.Relay.UrlLifetime, registry.Relay.ObjectMaxAge,
                registry.Relay.AllowInsecureLoopback);

    public static ImageRelayStorageSettings CloudflareSettings(RegistryOptions registry, ImageRelaySetting row) =>
        new(ImageRelaySources.Cloudflare, CloudflareR2Credentials.Endpoint(row.AccountId), CloudflareR2Credentials.Region,
            row.Bucket, row.Prefix, registry.Relay.PartSizeBytes, registry.Relay.UrlLifetime, registry.Relay.ObjectMaxAge);

    /// <summary>True when the dashboard row can serve new relay work with the stored credential.</summary>
    public static bool IsEffective(ImageRelaySetting row, ManagedDnsCredential? credential) =>
        row.Enabled && row.ValidationStatus == ManagedDnsValidationStatuses.Valid && IsUsable(row, credential);

    private static bool IsUsable(ImageRelaySetting row, ManagedDnsCredential? credential) =>
        credential is not null && !string.IsNullOrWhiteSpace(row.TokenId) &&
        row.CredentialGeneration == credential.CredentialGeneration &&
        CloudflareR2Credentials.IsAccountId(row.AccountId) && CloudflareR2Credentials.IsBucketName(row.Bucket);

    private async Task<ImageRelayStorageResolution?> ResolveCoreAsync(bool lastKnown, CancellationToken ct)
    {
        var registry = options.Value;
        if (!registry.Enabled)
            return null;
        if (InstallerSettings(registry) is { } installer)
            return new(installer, InstallerCacheKey, _ => Task.FromResult(new ImageRelayStorageCredentials(
                S3ImageRelayStorage.ReadSecret(registry.Relay.AccessKeyIdFile),
                S3ImageRelayStorage.ReadSecret(registry.Relay.SecretAccessKeyFile))));

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetService<SelfrunDbContext>();
        if (db is null)
            return null;
        var row = await db.ImageRelaySettings.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Provider == ImageRelaySetting.CloudflareProvider, ct);
        if (row is null)
            return null;
        var credential = await db.ManagedDnsCredentials.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Provider == ManagedDnsCredential.CloudflareProvider, ct);
        if (!(lastKnown ? IsUsable(row, credential) : IsEffective(row, credential)))
            return null;

        var reference = new StoredSecretReference(credential!.CredentialStoreProvider, credential.CredentialPath, credential.CredentialVersion);
        var tokenId = row.TokenId!;
        var cacheKey = string.Join('|', ImageRelaySources.Cloudflare, row.AccountId, row.Bucket, row.Prefix, tokenId,
            credential.CredentialPath, credential.CredentialVersion ?? "");
        return new(CloudflareSettings(registry, row), cacheKey, async token =>
        {
            using var secretScope = scopes.CreateScope();
            var secrets = secretScope.ServiceProvider.GetRequiredService<ISecretStore>();
            var derived = CloudflareR2Credentials.Derive(tokenId, await secrets.GetAsync(reference, token));
            return new ImageRelayStorageCredentials(derived.AccessKeyId, derived.SecretAccessKey);
        });
    }
}

public sealed class ImageRelayResolver(IImageRelayStorageSettingsProvider settings, IImageRelayStorageFactory factory)
    : IImageRelayResolver
{
    // Clients for superseded keys are kept (not disposed) so in-flight requests can finish; the map stays small.
    private const int MaximumCachedClients = 4;
    private readonly ConcurrentDictionary<string, Lazy<Task<IImageRelayStorage>>> _clients = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _order = new();

    public async Task<ResolvedImageRelay?> ResolveAsync(CancellationToken ct) =>
        await BindAsync(await settings.ResolveAsync(ct), ct);

    public async Task<ResolvedImageRelay?> ResolveLastKnownAsync(CancellationToken ct) =>
        await BindAsync(await settings.ResolveLastKnownAsync(ct), ct);

    private async Task<ResolvedImageRelay?> BindAsync(ImageRelayStorageResolution? resolution, CancellationToken ct)
    {
        if (resolution is null)
            return null;
        var key = resolution.CacheKey;
        var entry = _clients.GetOrAdd(key, _ =>
        {
            _order.Enqueue(key);
            return new Lazy<Task<IImageRelayStorage>>(async () =>
                factory.Create(resolution.Settings, await resolution.LoadCredentialsAsync(CancellationToken.None)));
        });
        IImageRelayStorage storage;
        try
        {
            storage = await entry.Value.WaitAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // A failed credential read must not be cached; the next call retries.
            _clients.TryRemove(new KeyValuePair<string, Lazy<Task<IImageRelayStorage>>>(key, entry));
            throw;
        }
        while (_order.Count > MaximumCachedClients && _order.TryDequeue(out var old))
            if (old != key)
                _clients.TryRemove(old, out _);
        return new(resolution.Settings, storage);
    }
}

/// <summary>A resolver over fixed installer options and storage, for hosts and tests without dynamic settings.</summary>
public sealed class FixedImageRelayResolver(RegistryOptions options, IImageRelayStorage storage) : IImageRelayResolver
{
    public Task<ResolvedImageRelay?> ResolveAsync(CancellationToken ct) =>
        Task.FromResult(ImageRelayStorageSettingsProvider.InstallerSettings(options) is { } settings
            ? new ResolvedImageRelay(settings, storage)
            : null);

    public Task<ResolvedImageRelay?> ResolveLastKnownAsync(CancellationToken ct) => ResolveAsync(ct);
}
