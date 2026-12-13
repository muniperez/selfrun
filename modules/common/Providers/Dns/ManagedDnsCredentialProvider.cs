using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;

namespace Selfrun.Common.Providers.Dns;

public sealed record ManagedDnsCredentialResolution(string ZoneId, string Token, string Source);

/// <summary>
/// Resolves the managed DNS zone and token at use time. A stored credential always wins;
/// legacy Cloudflare configuration is used only when nothing is stored.
/// </summary>
public interface IManagedDnsCredentialProvider
{
    /// <summary>Returns null when managed DNS is not configured. Secret-store outages throw <see cref="SecretStoreUnavailableException"/>.</summary>
    Task<ManagedDnsCredentialResolution?> ResolveAsync(CancellationToken ct);

    /// <summary>Returns the credential source without reading the secret.</summary>
    Task<string> GetSourceAsync(CancellationToken ct);
}

public static class ManagedDnsCredentialProviderExtensions
{
    public static async Task<bool> IsConfiguredAsync(this IManagedDnsCredentialProvider provider, CancellationToken ct) =>
        await provider.GetSourceAsync(ct) != ManagedDnsSources.None;
}

public sealed class ManagedDnsCredentialProvider(
    IServiceScopeFactory scopes,
    IOptions<CloudflareOptions> options,
    TimeProvider? clock = null) : IManagedDnsCredentialProvider
{
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private CachedToken? _cached;

    public async Task<ManagedDnsCredentialResolution?> ResolveAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var stored = await ReadStoredAsync(scope.ServiceProvider, ct);
        if (stored is null)
            return LegacyConfiguration(options.Value);
        // A Cloudflare credential stored only for the image relay has no zone and leaves managed DNS off.
        if (stored.ZoneId.Length == 0)
            return null;

        var now = _clock.GetUtcNow();
        var cached = Volatile.Read(ref _cached);
        if (cached is not null && cached.Path == stored.CredentialPath && cached.Version == stored.CredentialVersion &&
            cached.ExpiresAt > now)
            return new(stored.ZoneId, cached.Token, ManagedDnsSources.Stored);

        var secrets = scope.ServiceProvider.GetRequiredService<ISecretStore>();
        var token = await secrets.GetAsync(
            new StoredSecretReference(stored.CredentialStoreProvider, stored.CredentialPath, stored.CredentialVersion), ct);
        Volatile.Write(ref _cached, new CachedToken(stored.CredentialPath, stored.CredentialVersion, token, now + CacheLifetime));
        return new(stored.ZoneId, token, ManagedDnsSources.Stored);
    }

    public async Task<string> GetSourceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        if (await ReadStoredAsync(scope.ServiceProvider, ct) is { } stored)
            return stored.ZoneId.Length == 0 ? ManagedDnsSources.None : ManagedDnsSources.Stored;
        return LegacyConfiguration(options.Value) is null ? ManagedDnsSources.None : ManagedDnsSources.LegacyConfiguration;
    }

    public static ManagedDnsCredentialResolution? LegacyConfiguration(CloudflareOptions options) =>
        string.IsNullOrWhiteSpace(options.ApiToken) || string.IsNullOrWhiteSpace(options.ZoneId)
            ? null
            : new(options.ZoneId, options.ApiToken, ManagedDnsSources.LegacyConfiguration);

    private static async Task<ManagedDnsCredential?> ReadStoredAsync(IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetService<SelfrunDbContext>();
        if (db is null)
            return null;
        return await db.ManagedDnsCredentials.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Provider == ManagedDnsCredential.CloudflareProvider, ct);
    }

    private sealed record CachedToken(string Path, string? Version, string Token, DateTimeOffset ExpiresAt);
}

/// <summary>Logs one startup warning when deprecated Cloudflare token configuration is present.</summary>
public sealed class ManagedDnsLegacyConfigurationWarning(
    IServiceScopeFactory scopes,
    IOptions<CloudflareOptions> options,
    ILogger<ManagedDnsLegacyConfigurationWarning> logger) : IHostedService
{
    public const string ImportCommand =
        "dotnet Selfrun.Api.dll managed-dns import --zone-id <zone-id> --token-file <path>";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        bool legacy;
        try
        {
            legacy = ManagedDnsCredentialProvider.LegacyConfiguration(options.Value) is not null;
        }
        catch (InvalidOperationException)
        {
            logger.LogWarning("Deprecated Cloudflare token configuration is invalid. Store the managed DNS credential with `{ImportCommand}` and remove the Cloudflare token configuration.", ImportCommand);
            return;
        }
        if (!legacy)
            return;

        var stored = false;
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetService<SelfrunDbContext>();
            stored = db is not null && await db.ManagedDnsCredentials.AsNoTracking().AnyAsync(cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // The database may not be reachable yet; the warning below still applies.
        }

        if (stored)
            logger.LogWarning("Deprecated Cloudflare token configuration is ignored because a managed DNS credential is stored in the secret store. Remove Cloudflare:ApiToken, Cloudflare:ApiTokenFile and CLOUDFLARE_API_TOKEN.");
        else
            logger.LogWarning("Managed DNS uses deprecated Cloudflare token configuration (Cloudflare:ApiToken, Cloudflare:ApiTokenFile or CLOUDFLARE_API_TOKEN). Store it in the secret store with `{ImportCommand}`, then remove the configuration.", ImportCommand);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
