using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Selfrun.Api.Auth;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers.Cloudflare;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Registry;
using Selfrun.Common.Services;

namespace Selfrun.Tests;

public sealed class ImageRelaySettingsApiTests : IAsyncLifetime
{
    private const string OwnerOrganizationId = "org_image_relay_owner";
    private const string ZoneId = "0123456789abcdef0123456789abcdef";
    private const string ZoneAccount = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherAccount = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string FirstToken = "synthetic-relay-first";
    private const string SecondToken = "synthetic-relay-second";
    private const string NoR2Token = "synthetic-relay-no-r2";
    private const string InstallationId = "installation-relay";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private RelayApiFactory _factory = default!;
    private string _ownerToken = default!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _factory = new RelayApiFactory(_connection);
        _ownerToken = await SeedAsync(_factory, db => db.Database.EnsureCreatedAsync());
    }

    private static async Task<string> SeedAsync(RelayApiFactory factory, Func<SelfrunDbContext, Task> createSchema)
    {
        factory.CreateClient().Dispose();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        await createSchema(db);
        db.Organizations.Add(new Organization { Id = OwnerOrganizationId, Name = "Owner", Slug = "owner" });
        db.BootstrapRecords.Add(new BootstrapRecord
        {
            InstallationId = InstallationId, OperationId = "operation", State = "ready",
            OrganizationId = OwnerOrganizationId, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        var tokens = scope.ServiceProvider.GetRequiredService<IApiKeyTokenService>();
        var token = tokens.Generate();
        db.ApiKeys.Add(new ApiKey { Id = Guid.NewGuid().ToString("N"), OrganizationId = OwnerOrganizationId, Name = "Relay fixture",
            KeyPrefix = token.Prefix, KeyHash = tokens.Hash(token.Token), ScopesJson = JsonSerializer.Serialize(ApiKeyScopes.All),
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        return token.Token;
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task EnablingWithTheManagedDnsTokenDerivesR2CredentialsBucketAndLifecycle()
    {
        using var client = Client();
        var dns = await SuccessAsync<ManagedDnsStatusResponse>(await client.PutAsJsonAsync("/api/instance/managed-dns",
            new SetManagedDnsRequest(ZoneId, FirstToken, null)));
        var initial = await client.GetFromJsonAsync<ImageRelayStatusResponse>("/api/instance/image-relay");
        Assert.Equal((ImageRelaySettingSources.None, false, true, true), (initial!.Source, initial.Enabled, initial.CloudflareTokenStored, initial.CloudflareZoneConfigured));
        var expectedBucket = CloudflareR2Credentials.DefaultBucketName(InstallationId);
        Assert.Equal(expectedBucket, initial.DefaultBucket);

        var response = await client.PutAsJsonAsync("/api/instance/image-relay", new SetImageRelayRequest(null, null, null, null, null));
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, raw);
        Assert.DoesNotContain(FirstToken, raw);
        Assert.DoesNotContain(Sha256Hex(FirstToken), raw);
        var enabled = JsonSerializer.Deserialize<ImageRelayStatusResponse>(raw, JsonSerializerOptions.Web)!;
        Assert.Equal((ImageRelaySettingSources.Cloudflare, true, true, ZoneAccount, expectedBucket, "selfrun-relay/"),
            (enabled.Source, enabled.Enabled, enabled.Effective, enabled.AccountId, enabled.Bucket, enabled.Prefix));
        Assert.Equal(ManagedDnsValidationStatuses.Valid, enabled.ValidationStatus);
        Assert.Equal(dns.Revision, enabled.CredentialRevision);

        Assert.Contains(_factory.Cloudflare.Requests, x => x.Method == "POST" && x.Path.EndsWith($"accounts/{ZoneAccount}/r2/buckets"));
        var lifecycle = Assert.Single(_factory.Cloudflare.Lifecycles);
        var rule = Assert.Single(lifecycle["rules"]!.AsArray())!;
        Assert.Equal(CloudflareR2RelayClient.LifecycleRuleId, rule["id"]!.GetValue<string>());
        Assert.Equal("selfrun-relay/", rule["conditions"]!["prefix"]!.GetValue<string>());
        Assert.Equal(86400, rule["deleteObjectsTransition"]!["condition"]!["maxAge"]!.GetValue<long>());

        var probe = Assert.Single(_factory.Storage.Created);
        Assert.Equal(($"https://{ZoneAccount}.r2.cloudflarestorage.com", "auto", expectedBucket), (probe.Settings.Endpoint, probe.Settings.Region, probe.Settings.Bucket));
        Assert.Equal((TokenId(FirstToken), Sha256Hex(FirstToken)), (probe.Credentials.AccessKeyId, probe.Credentials.SecretAccessKey));

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var stored = JsonSerializer.Serialize(await db.ImageRelaySettings.AsNoTracking().ToListAsync());
        Assert.DoesNotContain(FirstToken, stored);
        Assert.DoesNotContain(Sha256Hex(FirstToken), stored);
        Assert.Single(_factory.Secrets.Values);
        var audit = await db.AuditEvents.AsNoTracking().Where(x => x.Action.StartsWith("image_relay.")).ToListAsync();
        Assert.Equal("image_relay.enabled_bucket_created", Assert.Single(audit).Action);
        Assert.All(audit, x => Assert.DoesNotContain("synthetic-relay", x.Details ?? ""));

        var provider = scope.ServiceProvider.GetRequiredService<IImageRelayStorageSettingsProvider>();
        var resolved = await provider.ResolveAsync(CancellationToken.None);
        Assert.Equal(ImageRelaySources.Cloudflare, resolved!.Settings.Source);
        var credentials = await resolved.LoadCredentialsAsync(CancellationToken.None);
        Assert.Equal((TokenId(FirstToken), Sha256Hex(FirstToken)), (credentials.AccessKeyId, credentials.SecretAccessKey));
    }

    [Fact]
    public async Task RelayOnlyTokenLeavesManagedDnsOffUntilAZoneIsAdded()
    {
        using var client = Client();
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/image-relay", new SetImageRelayRequest(null, null, FirstToken, null, null)),
            CloudflareRelayErrors.AccountRequired);
        Assert.Empty(_factory.Secrets.Values);
        var enabled = await SuccessAsync<ImageRelayStatusResponse>(await client.PutAsJsonAsync("/api/instance/image-relay",
            new SetImageRelayRequest(OtherAccount, "custom-relay-bucket", FirstToken, null, null)));
        Assert.Equal((true, OtherAccount, "custom-relay-bucket", false), (enabled.Effective, enabled.AccountId, enabled.Bucket, enabled.CloudflareZoneConfigured));

        var dns = await client.GetFromJsonAsync<ManagedDnsStatusResponse>("/api/instance/managed-dns");
        Assert.Equal((false, ManagedDnsSources.None, true), (dns!.Configured, dns.Source, dns.CloudflareTokenStored));
        await ErrorAsync(await client.PostAsync("/api/instance/managed-dns/validate", null), "managed_dns_not_configured");
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var provider = scope.ServiceProvider.GetRequiredService<IManagedDnsCredentialProvider>();
            Assert.Null(await provider.ResolveAsync(CancellationToken.None));
            Assert.Equal(ManagedDnsSources.None, await provider.GetSourceAsync(CancellationToken.None));
        }
        await ErrorAsync(await client.DeleteAsync("/api/instance/managed-dns"), "cloudflare_token_in_use");

        // Managed DNS reuses the stored token when only the zone is supplied.
        var configured = await SuccessAsync<ManagedDnsStatusResponse>(await client.PutAsJsonAsync("/api/instance/managed-dns",
            new SetManagedDnsRequest(ZoneId, "", dns.Revision)));
        Assert.Equal((true, ManagedDnsSources.Stored, ZoneId), (configured.Configured, configured.Source, configured.ZoneId));
        Assert.Single(_factory.Secrets.Values);
        var relay = await client.GetFromJsonAsync<ImageRelayStatusResponse>("/api/instance/image-relay");
        Assert.True(relay!.Effective);

        // Removing managed DNS while the relay uses the token turns DNS off and keeps the token.
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/instance/managed-dns")).StatusCode);
        Assert.Single(_factory.Secrets.Values);
        Assert.False((await client.GetFromJsonAsync<ManagedDnsStatusResponse>("/api/instance/managed-dns"))!.Configured);
        Assert.True((await client.GetFromJsonAsync<ImageRelayStatusResponse>("/api/instance/image-relay"))!.Effective);
    }

    [Theory]
    [InlineData("synthetic-rejected-token", null, CloudflareRelayErrors.TokenInvalid)]
    [InlineData(NoR2Token, null, CloudflareRelayErrors.R2PermissionMissing)]
    [InlineData(FirstToken, OtherAccount, CloudflareRelayErrors.AccountMismatch)]
    [InlineData(FirstToken, "not-an-account", CloudflareRelayErrors.AccountInvalid)]
    public async Task CloudflareFailuresMapToStableCodesAndStoreNothing(string token, string? accountId, string code)
    {
        using var client = Client();
        var dns = await SuccessAsync<ManagedDnsStatusResponse>(await client.PutAsJsonAsync("/api/instance/managed-dns",
            new SetManagedDnsRequest(ZoneId, FirstToken, null)));
        var secrets = _factory.Secrets.Values.ToDictionary();
        var response = await client.PutAsJsonAsync("/api/instance/image-relay", new SetImageRelayRequest(accountId, null, token, null, dns.Revision));
        var raw = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, JsonSerializer.Deserialize<ErrorResponse>(raw, JsonSerializerOptions.Web)!.Error.Code);
        Assert.DoesNotContain(token, raw);
        Assert.Equal(secrets, _factory.Secrets.Values.ToDictionary());
        await using var scope = _factory.Services.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<SelfrunDbContext>().ImageRelaySettings.AnyAsync());
    }

    [Fact]
    public async Task RevisionsGuardChangesAndDisableStopsNewWorkButKeepsLastKnownSettings()
    {
        using var client = Client();
        var enabled = await SuccessAsync<ImageRelayStatusResponse>(await client.PutAsJsonAsync("/api/instance/image-relay",
            new SetImageRelayRequest(OtherAccount, null, FirstToken, null, null)));
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/image-relay", new SetImageRelayRequest(null, null, null, null, null)), "revision_conflict");
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/image-relay",
            new SetImageRelayRequest(null, null, SecondToken, enabled.Revision, enabled.CredentialRevision! - 1)), "revision_conflict");
        await ErrorAsync(await client.DeleteAsync($"/api/instance/image-relay?revision={enabled.Revision - 1}"), "revision_conflict");

        var disabled = await SuccessAsync<ImageRelayStatusResponse>(await client.DeleteAsync($"/api/instance/image-relay?revision={enabled.Revision}"));
        Assert.Equal((false, false, ImageRelaySettingSources.None), (disabled.Enabled, disabled.Effective, disabled.Source));
        Assert.True(disabled.Revision > enabled.Revision);
        await ErrorAsync(await client.PostAsync("/api/instance/image-relay/validate", null), "image_relay_not_enabled");

        await using var scope = _factory.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredService<IImageRelayStorageSettingsProvider>();
        Assert.Null(await provider.ResolveAsync(CancellationToken.None));
        Assert.Equal(OtherAccount + ".r2.cloudflarestorage.com",
            new Uri((await provider.ResolveLastKnownAsync(CancellationToken.None))!.Settings.Endpoint).Host);
        Assert.Single(_factory.Secrets.Values);

        var reenabled = await SuccessAsync<ImageRelayStatusResponse>(await client.PutAsJsonAsync("/api/instance/image-relay",
            new SetImageRelayRequest(null, null, null, disabled.Revision, null)));
        Assert.True(reenabled.Effective);
        Assert.Equal(OtherAccount, reenabled.AccountId);
    }

    [Fact]
    public async Task RotatingTheSharedTokenRevalidatesTheRelayAndSwitchesCredentialsWithoutRestart()
    {
        using var client = Client();
        var dns = await SuccessAsync<ManagedDnsStatusResponse>(await client.PutAsJsonAsync("/api/instance/managed-dns",
            new SetManagedDnsRequest(ZoneId, FirstToken, null)));
        await SuccessAsync<ImageRelayStatusResponse>(await client.PutAsJsonAsync("/api/instance/image-relay", new SetImageRelayRequest(null, null, null, null, null)));
        var resolver = _factory.Services.GetRequiredService<IImageRelayResolver>();
        var before = await resolver.ResolveAsync(CancellationToken.None);
        dns = (await client.GetFromJsonAsync<ManagedDnsStatusResponse>("/api/instance/managed-dns"))!;

        // A replacement token that cannot use R2 would break the enabled relay, so it is rejected.
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/managed-dns", new SetManagedDnsRequest(ZoneId, NoR2Token, dns.Revision)),
            CloudflareRelayErrors.R2PermissionMissing);
        Assert.Equal([FirstToken], _factory.Secrets.Values.Values);

        await SuccessAsync<ManagedDnsStatusResponse>(await client.PutAsJsonAsync("/api/instance/managed-dns", new SetManagedDnsRequest(ZoneId, SecondToken, dns.Revision)));
        var after = await resolver.ResolveAsync(CancellationToken.None);
        Assert.NotSame(before!.Storage, after!.Storage);
        Assert.Equal((TokenId(SecondToken), Sha256Hex(SecondToken)),
            (_factory.Storage.Created[^1].Credentials.AccessKeyId, _factory.Storage.Created[^1].Credentials.SecretAccessKey));
        Assert.Same(after.Storage, (await resolver.ResolveAsync(CancellationToken.None))!.Storage);
    }

    private static Dictionary<string, string?> InstallerRelayConfiguration()
    {
        var secrets = Path.Combine(AppContext.BaseDirectory, "relay-installer-secrets");
        Directory.CreateDirectory(secrets);
        File.WriteAllText(Path.Combine(secrets, "access-key-id"), "installer-key-id");
        File.WriteAllText(Path.Combine(secrets, "secret-access-key"), "installer-secret");
        return new()
        {
            ["Registry:Relay:Enabled"] = "true",
            ["Registry:Relay:Endpoint"] = "https://s3.installer.example.test",
            ["Registry:Relay:Region"] = "us-east-1",
            ["Registry:Relay:Bucket"] = "installer-bucket",
            ["Registry:Relay:AccessKeyIdFile"] = Path.Combine(secrets, "access-key-id"),
            ["Registry:Relay:SecretAccessKeyFile"] = Path.Combine(secrets, "secret-access-key"),
        };
    }

    private WebApplicationFactory<Program> WithConfiguration(Dictionary<string, string?> values) =>
        _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(values)));

    private HttpClient ClientFor(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _ownerToken);
        return client;
    }

    [Fact]
    public async Task FailedValidationStoresTheStableCodeWithinTheColumnLimit()
    {
        using var client = Client();
        await SuccessAsync<ManagedDnsStatusResponse>(await client.PutAsJsonAsync("/api/instance/managed-dns", new SetManagedDnsRequest(ZoneId, FirstToken, null)));
        await SuccessAsync<ImageRelayStatusResponse>(await client.PutAsJsonAsync("/api/instance/image-relay", new SetImageRelayRequest(null, null, null, null, null)));
        _factory.Cloudflare.NoR2[FirstToken] = true;

        var response = await client.PostAsync("/api/instance/image-relay/validate", null);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = JsonSerializer.Deserialize<ErrorResponse>(raw, JsonSerializerOptions.Web)!.Error;
        Assert.Equal(CloudflareRelayErrors.R2PermissionMissing, error.Code);
        Assert.Contains("Workers R2 Storage Write", error.Message);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var row = await db.ImageRelaySettings.AsNoTracking().SingleAsync();
        Assert.Equal((ManagedDnsValidationStatuses.Invalid, CloudflareRelayErrors.R2PermissionMissing), (row.ValidationStatus, row.ValidationError));
        // SQLite ignores varchar limits; Postgres rejects longer values.
        var limit = db.Model.FindEntityType(typeof(ImageRelaySetting))!.FindProperty(nameof(ImageRelaySetting.ValidationError))!.GetMaxLength();
        Assert.True(row.ValidationError!.Length <= limit, $"{row.ValidationError.Length} > {limit}");
        var status = await client.GetFromJsonAsync<ImageRelayStatusResponse>("/api/instance/image-relay");
        Assert.Equal((false, CloudflareRelayErrors.R2PermissionMissing), (status!.Effective, status.ValidationError));
    }

    [Fact]
    public async Task FailedValidationOnPostgresIsABadRequestNotARevisionConflict()
    {
        await ApplicationEnvironmentMigrationPostgresTests.WithPostgres(async options =>
        {
            var connectionString = options.FindExtension<Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal.NpgsqlOptionsExtension>()!.ConnectionString!;
            await using var factory = new RelayApiFactory(null, connectionString);
            var token = await SeedAsync(factory, db => db.Database.MigrateAsync());
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            await SuccessAsync<ManagedDnsStatusResponse>(await client.PutAsJsonAsync("/api/instance/managed-dns", new SetManagedDnsRequest(ZoneId, FirstToken, null)));
            await SuccessAsync<ImageRelayStatusResponse>(await client.PutAsJsonAsync("/api/instance/image-relay", new SetImageRelayRequest(null, null, null, null, null)));
            factory.Cloudflare.NoR2[FirstToken] = true;

            var response = await client.PostAsync("/api/instance/image-relay/validate", null);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var status = await client.GetFromJsonAsync<ImageRelayStatusResponse>("/api/instance/image-relay");
            Assert.Equal((ManagedDnsValidationStatuses.Invalid, CloudflareRelayErrors.R2PermissionMissing),
                (status!.ValidationStatus, status.ValidationError));
            await ErrorAsync(await client.DeleteAsync($"/api/instance/image-relay?revision={status.Revision!.Value - 1}"), "revision_conflict");
            await SuccessAsync<ImageRelayStatusResponse>(await client.DeleteAsync($"/api/instance/image-relay?revision={status.Revision}"));
        });
    }

    [Fact]
    public async Task EnablingIsRefusedWhileManagedDnsUsesConfigurationCredentials()
    {
        await using var legacy = WithConfiguration(new() { ["Cloudflare:ApiToken"] = "synthetic-relay-legacy", ["Cloudflare:ZoneId"] = ZoneId });
        using var client = ClientFor(legacy);
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/image-relay", new SetImageRelayRequest(OtherAccount, null, FirstToken, null, null)),
            "managed_dns_legacy_configuration");
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/image-relay", new SetImageRelayRequest(null, null, null, null, null)),
            "managed_dns_legacy_configuration");
        Assert.Empty(_factory.Secrets.Values);
        Assert.DoesNotContain(_factory.Cloudflare.Requests, x => x.Path.Contains("/r2/"));
        Assert.Equal(ManagedDnsSources.LegacyConfiguration,
            (await client.GetFromJsonAsync<ManagedDnsStatusResponse>("/api/instance/managed-dns"))!.Source);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnInapplicableEnabledRelayDoesNotBlockManagedDnsAndCanBeDisabled(bool installer)
    {
        using (var client = Client())
        {
            await SuccessAsync<ManagedDnsStatusResponse>(await client.PutAsJsonAsync("/api/instance/managed-dns", new SetManagedDnsRequest(ZoneId, FirstToken, null)));
            await SuccessAsync<ImageRelayStatusResponse>(await client.PutAsJsonAsync("/api/instance/image-relay", new SetImageRelayRequest(null, null, null, null, null)));
        }
        await using var changed = WithConfiguration(installer ? InstallerRelayConfiguration() : new() { ["Registry:Enabled"] = "false" });
        using var other = ClientFor(changed);
        var r2Calls = _factory.Cloudflare.Requests.Count(x => x.Path.Contains("/r2/"));

        // A token without R2 access is accepted because the relay does not apply.
        var dns = (await other.GetFromJsonAsync<ManagedDnsStatusResponse>("/api/instance/managed-dns"))!;
        await SuccessAsync<ManagedDnsStatusResponse>(await other.PutAsJsonAsync("/api/instance/managed-dns", new SetManagedDnsRequest(ZoneId, NoR2Token, dns.Revision)));
        Assert.Equal(r2Calls, _factory.Cloudflare.Requests.Count(x => x.Path.Contains("/r2/")));

        long revision;
        await using (var scope = _factory.Services.CreateAsyncScope())
            revision = (await scope.ServiceProvider.GetRequiredService<SelfrunDbContext>().ImageRelaySettings.AsNoTracking().SingleAsync()).Revision;
        var disabled = await SuccessAsync<ImageRelayStatusResponse>(await other.DeleteAsync($"/api/instance/image-relay?revision={revision}"));
        Assert.Equal(revision + 1, disabled.Revision);
        await using (var scope = _factory.Services.CreateAsyncScope())
            Assert.False((await scope.ServiceProvider.GetRequiredService<SelfrunDbContext>().ImageRelaySettings.AsNoTracking().SingleAsync()).Enabled);
    }

    [Fact]
    public async Task ManagedDnsCanBeRemovedWhenAnInstallerRelayOverridesTheDashboardRelay()
    {
        using (var client = Client())
            await SuccessAsync<ImageRelayStatusResponse>(await client.PutAsJsonAsync("/api/instance/image-relay",
                new SetImageRelayRequest(OtherAccount, null, FirstToken, null, null)));
        await using var installer = WithConfiguration(InstallerRelayConfiguration());
        using var other = ClientFor(installer);
        Assert.Equal(HttpStatusCode.NoContent, (await other.DeleteAsync("/api/instance/managed-dns")).StatusCode);
        Assert.Empty(_factory.Secrets.Values);
    }

    [Fact]
    public async Task InstallerRelayTakesPrecedenceAndIsReadOnly()
    {
        await using var installer = WithConfiguration(InstallerRelayConfiguration());
        using var client = installer.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _ownerToken);
        var status = await client.GetFromJsonAsync<ImageRelayStatusResponse>("/api/instance/image-relay");
        Assert.Equal((ImageRelaySettingSources.Installer, true, "installer-bucket", "https://s3.installer.example.test"),
            (status!.Source, status.Effective, status.Bucket, status.Endpoint));
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/image-relay", new SetImageRelayRequest(OtherAccount, null, FirstToken, null, null)),
            "image_relay_externally_managed");
        await ErrorAsync(await client.DeleteAsync("/api/instance/image-relay?revision=1"), "image_relay_not_enabled");
        Assert.Empty(_factory.Secrets.Values);
        Assert.DoesNotContain(_factory.Cloudflare.Requests, x => x.Path.Contains("/r2/"));
        var resolved = await installer.Services.GetRequiredService<IImageRelayStorageSettingsProvider>().ResolveAsync(CancellationToken.None);
        Assert.Equal((ImageRelaySources.Installer, "installer-bucket"), (resolved!.Settings.Source, resolved.Settings.Bucket));
        var credentials = await resolved.LoadCredentialsAsync(CancellationToken.None);
        Assert.Equal(("installer-key-id", "installer-secret"), (credentials.AccessKeyId, credentials.SecretAccessKey));
    }

    internal static string TokenId(string token) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(token)))[..32];

    private static string Sha256Hex(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _ownerToken);
        return client;
    }

    private static async Task<T> SuccessAsync<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task ErrorAsync(HttpResponseMessage response, string code)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.False(response.IsSuccessStatusCode, raw);
        Assert.Equal(code, JsonSerializer.Deserialize<ErrorResponse>(raw, JsonSerializerOptions.Web)!.Error.Code);
    }

    private sealed class RelayApiFactory(SqliteConnection? connection, string? postgres = null) : WebApplicationFactory<Program>
    {
        public FakeSecrets Secrets { get; } = new();
        public FakeCloudflare Cloudflare { get; } = new();
        public FakeStorageFactory Storage { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Provider"] = postgres is null ? "Sqlite" : "Postgres", ["Database:RunMigrationsOnStartup"] = "false",
                ["ConnectionStrings:Selfrun"] = postgres ?? "Data Source=:memory:",
                ["OpenBao:EnvironmentPrefix"] = "relay-tests",
                ["ManagedDomains:Suffix"] = "apps.example.test",
                ["Registry:Enabled"] = "true"
            }));
            builder.ConfigureTestServices(services =>
            {
                if (connection is not null)
                    services.UseSharedSqliteConnection(connection);
                services.RemoveAll<ISecretStore>(); services.AddSingleton<ISecretStore>(Secrets);
                services.RemoveAll<IKratosSessionValidator>(); services.AddSingleton<IKratosSessionValidator>(new NoKratos());
                services.RemoveAll<IImageRelayStorageFactory>(); services.AddSingleton<IImageRelayStorageFactory>(Storage);
                services.AddHttpClient<CloudflareManagedDnsValidator>().ConfigurePrimaryHttpMessageHandler(() => Cloudflare);
                services.AddHttpClient<CloudflareR2RelayClient>().ConfigurePrimaryHttpMessageHandler(() => Cloudflare);
            });
        }
    }

    private sealed class NoKratos : IKratosSessionValidator
    {
        public Task<bool> IsSessionActiveAsync(string sessionId, string identityId, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task RevokeSessionAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    internal sealed class FakeSecrets : ISecretStore
    {
        public ConcurrentDictionary<string, string> Values { get; } = new();

        public Task<StoredSecretReference> PutAsync(SecretStoreWriteRequest request, CancellationToken cancellationToken)
        {
            var path = OpenBaoSecretStore.IntegrationPathFor("relay-tests", request.OrganizationId, request.IntegrationId!, request.CredentialGeneration!);
            Values[path] = request.Value;
            return Task.FromResult(new StoredSecretReference("openbao", path, "1"));
        }

        public Task<string> GetAsync(StoredSecretReference reference, CancellationToken cancellationToken) =>
            Values.TryGetValue(reference.Path, out var value)
                ? Task.FromResult(value)
                : throw new SecretStoreUnavailableException("Synthetic secret-store outage.");

        public Task DeleteAsync(StoredSecretReference reference, CancellationToken cancellationToken)
        {
            Values.TryRemove(reference.Path, out _);
            return Task.CompletedTask;
        }
    }

    internal sealed class FakeStorageFactory : IImageRelayStorageFactory
    {
        public List<(ImageRelayStorageSettings Settings, ImageRelayStorageCredentials Credentials)> Created { get; } = [];

        public IImageRelayStorage Create(ImageRelayStorageSettings settings, ImageRelayStorageCredentials credentials)
        {
            lock (Created) Created.Add((settings, credentials));
            return new ImageRelayResolverTests.RecordingStorage(settings.Bucket);
        }
    }

    /// <summary>Fake Cloudflare API for DNS validation and R2 management. Token IDs are derived from token values.</summary>
    internal sealed class FakeCloudflare : HttpMessageHandler
    {
        public ConcurrentQueue<(string Method, string Path, string? Authorization)> Requests { get; } = new();
        public ConcurrentQueue<JsonObject> Lifecycles { get; } = new();
        public ConcurrentDictionary<string, bool> NoR2 { get; } = new() { [NoR2Token] = true };
        private readonly ConcurrentDictionary<string, bool> _buckets = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var token = request.Headers.Authorization?.Parameter;
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue((request.Method.Method, path, token));
            if (token is null || token == "synthetic-rejected-token")
                return Json(HttpStatusCode.Unauthorized, new { success = false, errors = new[] { new { code = 1000, message = "Invalid API Token " + token } } });
            if (path.EndsWith("user/tokens/verify", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, new { success = true, result = new { id = TokenId(token), status = "active" } });
            if (path.EndsWith($"zones/{ZoneId}", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, new { success = true, result = new { id = ZoneId, name = "example.test", account = new { id = ZoneAccount } } });
            if (path.EndsWith($"zones/{ZoneId}/dns_records", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, new { success = true, result = Array.Empty<object>() });
            if (path.Contains("/r2/buckets", StringComparison.Ordinal))
            {
                if (NoR2.ContainsKey(token))
                    return Json(HttpStatusCode.Forbidden, new { success = false, errors = new[] { new { code = 10000, message = "Authentication error" } } });
                var segments = path[(path.IndexOf("/r2/buckets", StringComparison.Ordinal) + "/r2/buckets".Length)..].Trim('/').Split('/');
                var account = path.Split('/')[path.Split('/').ToList().IndexOf("accounts") + 1];
                if (request.Method == HttpMethod.Post && segments is [""])
                {
                    var body = await request.Content!.ReadFromJsonAsync<JsonObject>(cancellationToken);
                    _buckets[$"{account}/{body!["name"]!.GetValue<string>()}"] = true;
                    return Json(HttpStatusCode.OK, new { success = true, result = new { name = body["name"]!.GetValue<string>() } });
                }
                var key = $"{account}/{segments[0]}";
                if (!_buckets.ContainsKey(key))
                    return Json(HttpStatusCode.NotFound, new { success = false, errors = new[] { new { code = 10006, message = "The specified bucket does not exist." } } });
                if (segments.Length == 1)
                    return Json(HttpStatusCode.OK, new { success = true, result = new { name = segments[0] } });
                if (segments is [_, "lifecycle"] && request.Method == HttpMethod.Get)
                    return Json(HttpStatusCode.OK, new { success = true, result = new { rules = Array.Empty<object>() } });
                if (segments is [_, "lifecycle"] && request.Method == HttpMethod.Put)
                {
                    Lifecycles.Enqueue((await request.Content!.ReadFromJsonAsync<JsonObject>(cancellationToken))!);
                    return Json(HttpStatusCode.OK, new { success = true, result = new { } });
                }
            }
            return Json(HttpStatusCode.NotFound, new { success = false });
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
