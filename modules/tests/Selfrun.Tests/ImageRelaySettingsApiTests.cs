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
    private const string ListedAccountToken = "cfat_synthetic-relay-listed";
    private const string UnlistedAccountToken = "cfat_synthetic-relay-unlisted";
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
    public async Task UserTokenWithBothPermissionsDiscoversZoneAndAccountAndEnablesBothFeatures()
    {
        using var client = Client();
        var initial = await GetAsync(client);
        Assert.Equal((false, ManagedDnsSources.None, (string?)null), (initial.Token.Stored, initial.Token.Source, initial.Token.Status));
        Assert.Empty(initial.Accounts);

        var saved = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/token",
            new SetCloudflareTokenRequest(FirstToken, null, null)));
        Assert.Equal((true, CloudflareTokenStatuses.Connected), (saved.Token.Stored, saved.Token.Status));
        Assert.Equal([new CloudflareAccountState(ZoneAccount, "Zone account", true, CloudflareR2AccessReasons.Available)], saved.Accounts);
        Assert.Equal([new CloudflareZoneState(ZoneId, "example.test", true, true)], saved.Zones);
        Assert.Equal((false, false), (saved.Dns.Enabled, saved.Relay.Enabled));

        var dns = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/dns",
            new SetCloudflareDnsRequest(true, ZoneId, saved.Token.Revision)));
        Assert.Equal((true, ZoneId, "example.test"), (dns.Dns.Enabled, dns.Dns.ZoneId, dns.Dns.ZoneName));

        var response = await client.PutAsJsonAsync("/api/instance/cloudflare/relay", new SetCloudflareRelayRequest(true, null, null));
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, raw);
        Assert.DoesNotContain(FirstToken, raw);
        Assert.DoesNotContain(Sha256Hex(FirstToken), raw);
        var enabled = JsonSerializer.Deserialize<CloudflareConnectionResponse>(raw, JsonSerializerOptions.Web)!.Relay;
        var expectedBucket = CloudflareR2Credentials.DefaultBucketName(InstallationId);
        Assert.Equal((ImageRelaySettingSources.Cloudflare, true, true, ZoneAccount, expectedBucket),
            (enabled.Source, enabled.Enabled, enabled.Effective, enabled.AccountId, enabled.Bucket));
        Assert.Equal(ManagedDnsValidationStatuses.Valid, enabled.ValidationStatus);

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
        var audit = await db.AuditEvents.AsNoTracking().Where(x => x.Action.StartsWith("image_relay.") || x.Action.StartsWith("cloudflare.")).ToListAsync();
        Assert.Contains(audit, x => x.Action == "image_relay.enabled_bucket_created");
        Assert.All(audit, x => Assert.DoesNotContain("synthetic-relay", x.Details ?? ""));

        var provider = scope.ServiceProvider.GetRequiredService<IImageRelayStorageSettingsProvider>();
        var resolved = await provider.ResolveAsync(CancellationToken.None);
        Assert.Equal(ImageRelaySources.Cloudflare, resolved!.Settings.Source);
        var credentials = await resolved.LoadCredentialsAsync(CancellationToken.None);
        Assert.Equal((TokenId(FirstToken), Sha256Hex(FirstToken)), (credentials.AccessKeyId, credentials.SecretAccessKey));
        Assert.NotNull(await scope.ServiceProvider.GetRequiredService<IManagedDnsCredentialProvider>().ResolveAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AccountOwnedR2OnlyTokenVerifiesThroughItsAccountAndLeavesManagedDnsUnavailable()
    {
        using var client = Client();
        var saved = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/token",
            new SetCloudflareTokenRequest(ListedAccountToken, null, null)));
        Assert.Equal(CloudflareTokenStatuses.Connected, saved.Token.Status);
        Assert.Equal([new CloudflareAccountState(OtherAccount, "R2 account", true, CloudflareR2AccessReasons.Available)], saved.Accounts);
        Assert.Empty(saved.Zones);
        Assert.Contains(_factory.Cloudflare.Requests, x => x.Path.EndsWith($"accounts/{OtherAccount}/tokens/verify"));

        var relay = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/relay",
            new SetCloudflareRelayRequest(true, null, null)));
        Assert.Equal((true, OtherAccount), (relay.Relay.Effective, relay.Relay.AccountId));
        Assert.Equal((TokenId(ListedAccountToken), Sha256Hex(ListedAccountToken)),
            (_factory.Storage.Created[^1].Credentials.AccessKeyId, _factory.Storage.Created[^1].Credentials.SecretAccessKey));

        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/cloudflare/dns", new SetCloudflareDnsRequest(true, ZoneId, relay.Token.Revision)),
            "managed_dns_invalid");
        var managed = await client.GetFromJsonAsync<ManagedDnsStatusResponse>("/api/instance/managed-dns");
        Assert.Equal((false, ManagedDnsSources.None, true), (managed!.Configured, managed.Source, managed.CloudflareTokenStored));
        await using var scope = _factory.Services.CreateAsyncScope();
        Assert.Null(await scope.ServiceProvider.GetRequiredService<IManagedDnsCredentialProvider>().ResolveAsync(CancellationToken.None));
        // The installer/CLI managed DNS removal keeps a token the enabled relay still uses.
        await ErrorAsync(await client.DeleteAsync("/api/instance/managed-dns"), "cloudflare_token_in_use");
    }

    [Fact]
    public async Task AccountTokenThatCloudflareDoesNotListNeedsItsAccountIdOnlyThen()
    {
        using var client = Client();
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/cloudflare/token", new SetCloudflareTokenRequest(UnlistedAccountToken, null, null)),
            CloudflareRelayErrors.AccountRequired);
        Assert.Empty(_factory.Secrets.Values);

        var saved = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/token",
            new SetCloudflareTokenRequest(UnlistedAccountToken, OtherAccount, null)));
        Assert.Equal(CloudflareTokenStatuses.Connected, saved.Token.Status);
        Assert.Equal([new CloudflareAccountState(OtherAccount, OtherAccount, true, CloudflareR2AccessReasons.Available)], saved.Accounts);
        Assert.Empty(saved.Zones);
        var relay = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/relay",
            new SetCloudflareRelayRequest(true, null, saved.Relay.Revision)));
        Assert.True(relay.Relay.Effective);

        // A new API instance has no cached discovery and still verifies the token through the remembered account.
        await using var fresh = WithConfiguration(new());
        using var other = ClientFor(fresh);
        Assert.Equal(CloudflareTokenStatuses.Connected, (await GetAsync(other)).Token.Status);
    }

    [Fact]
    public async Task UserTokenWithOnlyZonePermissionsAllowsDnsButNotTheRelay()
    {
        using var client = Client();
        var saved = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/token",
            new SetCloudflareTokenRequest(NoR2Token, null, null)));
        Assert.Equal([new CloudflareAccountState(ZoneAccount, "Zone account", false, CloudflareR2AccessReasons.PermissionMissing, 10000, "Authentication error")], saved.Accounts);
        Assert.Equal([new CloudflareZoneState(ZoneId, "example.test", true, true)], saved.Zones);
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/cloudflare/relay", new SetCloudflareRelayRequest(true, null, null)),
            CloudflareRelayErrors.R2PermissionMissing);
        var dns = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/dns",
            new SetCloudflareDnsRequest(true, ZoneId, saved.Token.Revision)));
        Assert.True(dns.Dns.Enabled);
        Assert.False(dns.Relay.Enabled);
    }

    [Theory]
    [InlineData("cfut_synthetic-rejected", null, CloudflareRelayErrors.TokenInvalid)]
    [InlineData("synthetic-rejected-token", null, CloudflareRelayErrors.AccountRequired)]
    [InlineData("synthetic-rejected-token", OtherAccount, CloudflareRelayErrors.TokenInvalid)]
    [InlineData(FirstToken, "not-an-account", CloudflareRelayErrors.AccountInvalid)]
    [InlineData("two\nlines", null, CloudflareRelayErrors.TokenInvalid)]
    public async Task RejectedTokensMapToStableCodesAndStoreNothing(string token, string? accountId, string code)
    {
        using var client = Client();
        var response = await client.PutAsJsonAsync("/api/instance/cloudflare/token", new SetCloudflareTokenRequest(token, accountId, null));
        var raw = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, JsonSerializer.Deserialize<ErrorResponse>(raw, JsonSerializerOptions.Web)!.Error.Code);
        Assert.DoesNotContain(token, raw);
        Assert.Empty(_factory.Secrets.Values);
        await using var scope = _factory.Services.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<SelfrunDbContext>().ImageRelaySettings.AnyAsync());
    }

    [Fact]
    public async Task RevisionsGuardChangesAndDisableStopsNewWorkButKeepsLastKnownSettings()
    {
        using var client = Client();
        var saved = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/token",
            new SetCloudflareTokenRequest(FirstToken, null, null)));
        var enabled = (await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/relay",
            new SetCloudflareRelayRequest(true, null, null)))).Relay;
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/cloudflare/relay", new SetCloudflareRelayRequest(true, null, null)), "revision_conflict");
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/cloudflare/token",
            new SetCloudflareTokenRequest(SecondToken, null, saved.Token.Revision - 1)), "revision_conflict");
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/cloudflare/relay",
            new SetCloudflareRelayRequest(false, null, enabled.Revision - 1)), "revision_conflict");

        var disabled = (await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/relay",
            new SetCloudflareRelayRequest(false, null, enabled.Revision)))).Relay;
        Assert.Equal((false, false, ImageRelaySettingSources.None), (disabled.Enabled, disabled.Effective, disabled.Source));
        Assert.True(disabled.Revision > enabled.Revision);

        await using var scope = _factory.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredService<IImageRelayStorageSettingsProvider>();
        Assert.Null(await provider.ResolveAsync(CancellationToken.None));
        Assert.Equal(ZoneAccount + ".r2.cloudflarestorage.com",
            new Uri((await provider.ResolveLastKnownAsync(CancellationToken.None))!.Settings.Endpoint).Host);
        Assert.Single(_factory.Secrets.Values);

        var reenabled = (await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/relay",
            new SetCloudflareRelayRequest(true, null, disabled.Revision)))).Relay;
        Assert.True(reenabled.Effective);
    }

    [Fact]
    public async Task RotatingTheSharedTokenRevalidatesTheRelayAndSwitchesCredentialsWithoutRestart()
    {
        using var client = Client();
        var saved = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/token",
            new SetCloudflareTokenRequest(FirstToken, null, null)));
        saved = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/dns",
            new SetCloudflareDnsRequest(true, ZoneId, saved.Token.Revision)));
        saved = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/relay",
            new SetCloudflareRelayRequest(true, null, null)));
        var resolver = _factory.Services.GetRequiredService<IImageRelayResolver>();
        var before = await resolver.ResolveAsync(CancellationToken.None);

        // A replacement token that cannot use R2 would break the enabled relay, so it is rejected.
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/cloudflare/token", new SetCloudflareTokenRequest(NoR2Token, null, saved.Token.Revision)),
            CloudflareRelayErrors.R2PermissionMissing);
        Assert.Equal([FirstToken], _factory.Secrets.Values.Values);

        var rotated = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/token",
            new SetCloudflareTokenRequest(SecondToken, null, saved.Token.Revision)));
        Assert.Equal((true, true), (rotated.Dns.Enabled, rotated.Relay.Effective));
        var after = await resolver.ResolveAsync(CancellationToken.None);
        Assert.NotSame(before!.Storage, after!.Storage);
        Assert.Equal((TokenId(SecondToken), Sha256Hex(SecondToken)),
            (_factory.Storage.Created[^1].Credentials.AccessKeyId, _factory.Storage.Created[^1].Credentials.SecretAccessKey));
        Assert.Same(after.Storage, (await resolver.ResolveAsync(CancellationToken.None))!.Storage);
    }

    [Fact]
    public async Task RemovingTheTokenTurnsBothFeaturesOffAndDeletesTheSecret()
    {
        using var client = Client();
        var saved = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/token",
            new SetCloudflareTokenRequest(FirstToken, null, null)));
        await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/dns",
            new SetCloudflareDnsRequest(true, ZoneId, saved.Token.Revision)));
        saved = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/relay",
            new SetCloudflareRelayRequest(true, null, null)));
        var off = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/dns",
            new SetCloudflareDnsRequest(false, null, saved.Token.Revision)));
        Assert.Equal((false, true, true), (off.Dns.Enabled, off.Token.Stored, off.Relay.Effective));

        await ErrorAsync(await client.DeleteAsync($"/api/instance/cloudflare/token?revision={off.Token.Revision - 1}"), "revision_conflict");
        var removed = await SuccessAsync<CloudflareConnectionResponse>(await client.DeleteAsync($"/api/instance/cloudflare/token?revision={off.Token.Revision}"));
        Assert.Equal((false, false, false), (removed.Token.Stored, removed.Dns.Enabled, removed.Relay.Enabled));
        Assert.Empty(_factory.Secrets.Values);
        await using var scope = _factory.Services.CreateAsyncScope();
        Assert.Null(await scope.ServiceProvider.GetRequiredService<IImageRelayStorageSettingsProvider>().ResolveAsync(CancellationToken.None));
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

    private static async Task<CloudflareConnectionResponse> GetAsync(HttpClient client) =>
        await SuccessAsync<CloudflareConnectionResponse>(await client.GetAsync("/api/instance/cloudflare"));

    private async Task<CloudflareRelayState> EnableRelayThenRevokeR2Async(HttpClient client, FakeCloudflare cloudflare)
    {
        await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/token", new SetCloudflareTokenRequest(FirstToken, null, null)));
        await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/relay", new SetCloudflareRelayRequest(true, null, null)));
        cloudflare.NoR2[FirstToken] = true;
        var checkedStatus = await SuccessAsync<CloudflareConnectionResponse>(await client.PostAsync("/api/instance/cloudflare/check", null));
        Assert.False(checkedStatus.Accounts.Single().R2Available);
        return checkedStatus.Relay;
    }

    public static TheoryData<int, int, string, string, string> R2Refusals => new()
    {
        { 403, 10042, "Please enable R2 through the Cloudflare Dashboard.", CloudflareR2AccessReasons.NotEnabled, CloudflareRelayErrors.R2NotEnabled },
        { 403, 10000, "Authentication error", CloudflareR2AccessReasons.PermissionMissing, CloudflareRelayErrors.R2PermissionMissing },
        { 404, 7003, "Could not route to /accounts/x/r2/buckets, perhaps your object identifier is invalid?", CloudflareR2AccessReasons.AccountNotFound, CloudflareRelayErrors.BucketUnavailable },
        { 400, 12345, "Something new", CloudflareR2AccessReasons.Refused, CloudflareRelayErrors.BucketUnavailable },
    };

    [Theory, MemberData(nameof(R2Refusals))]
    public async Task R2ProbeReportsCloudflareReason(int status, int code, string message, string reason, string enableError)
    {
        _factory.Cloudflare.R2Response[FirstToken] = () => new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = JsonContent.Create(new { success = false, errors = new[] { new { code, message } } })
        };
        using var client = Client();
        var saved = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/token",
            new SetCloudflareTokenRequest(FirstToken, null, null)));
        Assert.Equal([new CloudflareAccountState(ZoneAccount, "Zone account", false, reason, code, message)], saved.Accounts);
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/cloudflare/relay", new SetCloudflareRelayRequest(true, null, null)), enableError);
        Assert.False((await GetAsync(client)).Relay.Enabled);
    }

    [Fact]
    public async Task R2ProbeServerErrorIsTransientAndDoesNotFailDiscovery()
    {
        _factory.Cloudflare.R2Response[FirstToken] = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = JsonContent.Create(new { success = false, errors = new[] { new { code = 10043, message = "Service unavailable" } } })
        };
        using var client = Client();
        var saved = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/token",
            new SetCloudflareTokenRequest(FirstToken, null, null)));
        Assert.Equal(CloudflareTokenStatuses.Connected, saved.Token.Status);
        Assert.Equal([new CloudflareAccountState(ZoneAccount, "Zone account", false, CloudflareR2AccessReasons.Unavailable)], saved.Accounts);
        Assert.True(saved.Zones.Single().DnsAvailable);
        var response = await client.PutAsJsonAsync("/api/instance/cloudflare/relay", new SetCloudflareRelayRequest(true, null, null));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task EnablingWithAnExplicitAccountReportsR2NotEnabled()
    {
        using var client = Client();
        await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/token",
            new SetCloudflareTokenRequest(FirstToken, null, null)));
        _factory.Cloudflare.R2Response[FirstToken] = () => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = JsonContent.Create(new { success = false, errors = new[] { new { code = 10042, message = "Please enable R2 through the Cloudflare Dashboard." } } })
        };
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/cloudflare/relay", new SetCloudflareRelayRequest(true, ZoneAccount, null)),
            CloudflareRelayErrors.R2NotEnabled);
    }

    [Fact]
    public async Task FailedCheckStoresTheStableCodeWithinTheColumnLimit()
    {
        using var client = Client();
        var relay = await EnableRelayThenRevokeR2Async(client, _factory.Cloudflare);
        Assert.Equal((false, ManagedDnsValidationStatuses.Invalid, CloudflareRelayErrors.R2PermissionMissing),
            (relay.Effective, relay.ValidationStatus, relay.ValidationError));

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var row = await db.ImageRelaySettings.AsNoTracking().SingleAsync();
        Assert.Equal(CloudflareRelayErrors.R2PermissionMissing, row.ValidationError);
        // SQLite ignores varchar limits; Postgres rejects longer values.
        var limit = db.Model.FindEntityType(typeof(ImageRelaySetting))!.FindProperty(nameof(ImageRelaySetting.ValidationError))!.GetMaxLength();
        Assert.True(row.ValidationError!.Length <= limit, $"{row.ValidationError.Length} > {limit}");
    }

    [Fact]
    public async Task FailedCheckOnPostgresIsRecordedNotARevisionConflict()
    {
        await ApplicationEnvironmentMigrationPostgresTests.WithPostgres(async options =>
        {
            var connectionString = options.FindExtension<Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal.NpgsqlOptionsExtension>()!.ConnectionString!;
            await using var factory = new RelayApiFactory(null, connectionString);
            var token = await SeedAsync(factory, db => db.Database.MigrateAsync());
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var relay = await EnableRelayThenRevokeR2Async(client, factory.Cloudflare);
            Assert.Equal((ManagedDnsValidationStatuses.Invalid, CloudflareRelayErrors.R2PermissionMissing), (relay.ValidationStatus, relay.ValidationError));
            await ErrorAsync(await client.PutAsJsonAsync("/api/instance/cloudflare/relay", new SetCloudflareRelayRequest(false, null, relay.Revision!.Value - 1)),
                "revision_conflict");
            await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/relay",
                new SetCloudflareRelayRequest(false, null, relay.Revision)));
        });
    }

    [Fact]
    public async Task SavingATokenIsRefusedWhileManagedDnsUsesConfigurationCredentials()
    {
        await using var legacy = WithConfiguration(new() { ["Cloudflare:ApiToken"] = "synthetic-relay-legacy", ["Cloudflare:ZoneId"] = ZoneId });
        using var client = ClientFor(legacy);
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/cloudflare/token", new SetCloudflareTokenRequest(FirstToken, null, null)),
            "managed_dns_legacy_configuration");
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/cloudflare/relay", new SetCloudflareRelayRequest(true, null, null)),
            "cloudflare_token_required");
        Assert.Empty(_factory.Secrets.Values);
        Assert.DoesNotContain(_factory.Cloudflare.Requests, x => x.Path.Contains("/r2/buckets/"));
        var status = await GetAsync(client);
        Assert.Equal((false, ManagedDnsSources.LegacyConfiguration, true), (status.Token.Stored, status.Token.Source, status.Dns.Enabled));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnInapplicableEnabledRelayDoesNotBlockTokenChangesAndCanBeDisabled(bool installer)
    {
        using (var client = Client())
        {
            var saved = await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/token",
                new SetCloudflareTokenRequest(FirstToken, null, null)));
            await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/dns",
                new SetCloudflareDnsRequest(true, ZoneId, saved.Token.Revision)));
            await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/relay",
                new SetCloudflareRelayRequest(true, null, null)));
        }
        await using var changed = WithConfiguration(installer ? InstallerRelayConfiguration() : new() { ["Registry:Enabled"] = "false" });
        using var other = ClientFor(changed);
        var r2Calls = _factory.Cloudflare.Requests.Count(x => x.Path.Contains("/r2/buckets/"));

        // A token without R2 access is accepted because the relay does not apply.
        var status = await GetAsync(other);
        status = await SuccessAsync<CloudflareConnectionResponse>(await other.PutAsJsonAsync("/api/instance/cloudflare/token",
            new SetCloudflareTokenRequest(NoR2Token, null, status.Token.Revision)));
        Assert.Equal(r2Calls, _factory.Cloudflare.Requests.Count(x => x.Path.Contains("/r2/buckets/")));

        long revision;
        await using (var scope = _factory.Services.CreateAsyncScope())
            revision = (await scope.ServiceProvider.GetRequiredService<SelfrunDbContext>().ImageRelaySettings.AsNoTracking().SingleAsync()).Revision;
        await SuccessAsync<CloudflareConnectionResponse>(await other.PutAsJsonAsync("/api/instance/cloudflare/relay",
            new SetCloudflareRelayRequest(false, null, revision)));
        await using (var scope = _factory.Services.CreateAsyncScope())
            Assert.False((await scope.ServiceProvider.GetRequiredService<SelfrunDbContext>().ImageRelaySettings.AsNoTracking().SingleAsync()).Enabled);
    }

    [Fact]
    public async Task ManagedDnsCanBeRemovedWhenAnInstallerRelayOverridesTheDashboardRelay()
    {
        using (var client = Client())
        {
            await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/token",
                new SetCloudflareTokenRequest(ListedAccountToken, null, null)));
            await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/relay",
                new SetCloudflareRelayRequest(true, null, null)));
        }
        await using var installer = WithConfiguration(InstallerRelayConfiguration());
        using var other = ClientFor(installer);
        Assert.Equal(HttpStatusCode.NoContent, (await other.DeleteAsync("/api/instance/managed-dns")).StatusCode);
        Assert.Empty(_factory.Secrets.Values);
    }

    [Fact]
    public async Task InstallerRelayTakesPrecedenceAndIsReadOnly()
    {
        await using var installer = WithConfiguration(InstallerRelayConfiguration());
        using var client = ClientFor(installer);
        var status = (await GetAsync(client)).Relay;
        Assert.Equal((ImageRelaySettingSources.Installer, true, "installer-bucket", "https://s3.installer.example.test"),
            (status.Source, status.Effective, status.Bucket, status.Endpoint));
        await SuccessAsync<CloudflareConnectionResponse>(await client.PutAsJsonAsync("/api/instance/cloudflare/token",
            new SetCloudflareTokenRequest(FirstToken, null, null)));
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/cloudflare/relay", new SetCloudflareRelayRequest(true, null, null)),
            "image_relay_externally_managed");
        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/cloudflare/relay", new SetCloudflareRelayRequest(false, null, 1)),
            "image_relay_not_enabled");
        Assert.DoesNotContain(_factory.Cloudflare.Requests, x => x.Path.Contains("/r2/buckets/"));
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

    /// <summary>
    /// Fake Cloudflare API. Token IDs are derived from token values. User tokens (synthetic-relay-*) see the zone
    /// account and the zone; account tokens (cfat_*) fail user verification and only reach R2 in their own account.
    /// </summary>
    internal sealed class FakeCloudflare : HttpMessageHandler
    {
        public ConcurrentQueue<(string Method, string Path, string? Authorization)> Requests { get; } = new();
        public ConcurrentQueue<JsonObject> Lifecycles { get; } = new();
        public ConcurrentDictionary<string, bool> NoR2 { get; } = new() { [NoR2Token] = true };
        /// <summary>Overrides every R2 response for a token, e.g. R2 not enabled on the account.</summary>
        public ConcurrentDictionary<string, Func<HttpResponseMessage>> R2Response { get; } = new();
        private readonly ConcurrentDictionary<string, bool> _buckets = new();

        private static bool IsAccountToken(string token) => token.StartsWith("cfat_", StringComparison.Ordinal);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var token = request.Headers.Authorization?.Parameter;
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue((request.Method.Method, path, token));
            if (token is null || token.Contains("rejected", StringComparison.Ordinal))
                return Denied(HttpStatusCode.Unauthorized, 1000);
            var accountToken = IsAccountToken(token);
            if (path.EndsWith("user/tokens/verify", StringComparison.Ordinal))
                return accountToken ? Denied(HttpStatusCode.Unauthorized, 1000) : Verified(token);
            if (path.EndsWith($"accounts/{OtherAccount}/tokens/verify", StringComparison.Ordinal) && accountToken)
                return Verified(token);
            if (path.EndsWith("/tokens/verify", StringComparison.Ordinal))
                return Denied(HttpStatusCode.Unauthorized, 1000);
            if (path.EndsWith("/client/v4/accounts", StringComparison.Ordinal))
                return token == ListedAccountToken
                    ? Json(HttpStatusCode.OK, new { success = true, result = new[] { new { id = OtherAccount, name = "R2 account" } } })
                    : Json(HttpStatusCode.OK, new { success = true, result = Array.Empty<object>() });
            if (path.EndsWith("/client/v4/zones", StringComparison.Ordinal))
                return token == UnlistedAccountToken ? Denied(HttpStatusCode.Forbidden, 9109)
                    : accountToken ? Json(HttpStatusCode.OK, new { success = true, result = Array.Empty<object>() })
                    : Json(HttpStatusCode.OK, new { success = true, result = new[] { Zone() } });
            if (path.EndsWith($"zones/{ZoneId}", StringComparison.Ordinal))
                return accountToken ? Denied(HttpStatusCode.Forbidden, 9109) : Json(HttpStatusCode.OK, new { success = true, result = Zone() });
            if (path.EndsWith($"zones/{ZoneId}/dns_records", StringComparison.Ordinal))
                return accountToken ? Denied(HttpStatusCode.Forbidden, 9109) : Json(HttpStatusCode.OK, new { success = true, result = Array.Empty<object>() });
            if (path.Contains("/r2/buckets", StringComparison.Ordinal))
            {
                var account = path.Split('/')[path.Split('/').ToList().IndexOf("accounts") + 1];
                if (R2Response.TryGetValue(token, out var response))
                    return response();
                if (NoR2.ContainsKey(token) || account != (accountToken ? OtherAccount : ZoneAccount))
                    return Denied(HttpStatusCode.Forbidden, 10000);
                var segments = path[(path.IndexOf("/r2/buckets", StringComparison.Ordinal) + "/r2/buckets".Length)..].Trim('/').Split('/');
                if (request.Method == HttpMethod.Get && segments is [""])
                    return Json(HttpStatusCode.OK, new { success = true, result = new { buckets = Array.Empty<object>() } });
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

        private static object Zone() => new { id = ZoneId, name = "example.test", account = new { id = ZoneAccount, name = "Zone account" } };

        private static HttpResponseMessage Verified(string token) =>
            Json(HttpStatusCode.OK, new { success = true, result = new { id = TokenId(token), status = "active" } });

        private static HttpResponseMessage Denied(HttpStatusCode status, int code) =>
            Json(status, new { success = false, errors = new[] { new { code, message = "Authentication error" } } });

        private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
