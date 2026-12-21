using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Selfrun.Api.Auth;
using Selfrun.Api.Services;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers.Dns;
using Selfrun.Common.Services;

namespace Selfrun.Tests;

public sealed class ManagedDnsApiTests : IAsyncLifetime
{
    private const string OwnerOrganizationId = "org_managed_dns_owner";
    private const string ZoneId = "0123456789abcdef0123456789abcdef";
    private const string OtherZoneId = "fedcba9876543210fedcba9876543210";
    private const string FirstToken = "synthetic-managed-dns-first";
    private const string SecondToken = "synthetic-managed-dns-second";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private ManagedDnsApiFactory _factory = default!;
    private string _ownerToken = default!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _factory = new ManagedDnsApiFactory(_connection);
        _factory.CreateClient().Dispose();
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        await db.Database.EnsureCreatedAsync();
        db.Organizations.Add(new Organization { Id = OwnerOrganizationId, Name = "Owner", Slug = "owner" });
        db.BootstrapRecords.Add(new BootstrapRecord
        {
            InstallationId = "installation", OperationId = "operation", State = "ready",
            OrganizationId = OwnerOrganizationId, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        _ownerToken = await AddKeyAsync(OwnerOrganizationId, ApiKeyScopes.All);
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task RegionalPlacementApiGuardsConfigurationAndLegacyDispatchWithoutProviderCalls()
    {
        const string foreignId = "org_foreign_placement";
        string appId;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            appId = (await RegionalPlacementTests.SeedAsync(db, OwnerOrganizationId)).Id;
            db.Organizations.Add(new Organization { Id = foreignId, Name = "Foreign", Slug = "foreign_placement" });
            db.ProviderAccounts.Add(new ProviderAccount { Id = "foreign_account", OrganizationId = foreignId, Name = "Foreign",
                CredentialPath = "fixture/foreign", CredentialGeneration = "fixture" });
            db.ProviderPlans.Add(new ProviderPlan { Id = "foreign_plan", OrganizationId = foreignId, Name = "Foreign",
                NormalizedName = "FOREIGN", ProviderAccountId = "foreign_account", Region = "foreign", Sku = "fixture" });
            db.ManagedDnsCredentials.Add(new ManagedDnsCredential { ZoneId = ZoneId, ZoneName = "example.test",
                CredentialPath = "fixture/managed-dns", CredentialGeneration = "fixture", ValidationStatus = ManagedDnsValidationStatuses.Valid });
            await db.SaveChangesAsync();
        }
        using var client = Client(_ownerToken);
        using var outsider = Client(await AddKeyAsync(foreignId, ApiKeyScopes.All));
        var path = $"/api/environments/{appId}/placements";
        var inputs = new[] { new EnvironmentPlacementRequest("Europe", "eu", 1, 2), new("US", "us", 1, 2) };
        var request = new SetEnvironmentPlacementsRequest(0, inputs);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PutAsJsonAsync(path, request)).StatusCode);
        Assert.Equal(0, (await SuccessAsync<EnvironmentPlacementsResponse>(await client.GetAsync(path))).Revision);
        await ErrorAsync(await client.PutAsJsonAsync(path, request with { Placements = [inputs[0] with { DesiredCount = 0 }] }),
            "invalid_regional_placement");
        await ErrorAsync(await client.PutAsJsonAsync(path, request with { Placements = [inputs[0], inputs[1] with { Name = "europe" }] }),
            "invalid_regional_placement");
        await ErrorAsync(await client.PutAsJsonAsync(path, request with { Placements = [inputs[0] with { PlanId = "foreign_plan" }] }),
            "plan_not_found");
        var saved = await SuccessAsync<EnvironmentPlacementsResponse>(await client.PutAsJsonAsync(path, request));
        Assert.Equal(1, saved.Revision);
        Assert.Equal(["Europe", "US"], saved.Placements.Select(x => x.Name));
        var read = await SuccessAsync<EnvironmentPlacementsResponse>(await client.GetAsync(path));
        Assert.Equal(saved.Placements, read.Placements);
        await ErrorAsync(await client.PutAsJsonAsync(path, request), "revision_conflict");
        await ErrorAsync(await client.PostAsJsonAsync("/api/deployments",
            new CreateDeploymentRequest(appId, "none", null, [new DeploymentServiceRequest("web", "nginx:latest", 80, true, "/", "/")])),
            "regional_deployment_unavailable");
        await ErrorAsync(await client.PostAsJsonAsync("/api/deployments/preparations",
            new StartDeploymentPreparationRequest(appId, Guid.NewGuid().ToString(), ["web"])),
            "regional_deployment_unavailable");
        Assert.Empty((await SuccessAsync<EnvironmentPlacementsResponse>(
            await client.PutAsJsonAsync(path, new SetEnvironmentPlacementsRequest(1, [])))).Placements);
        await using var verify = _factory.Services.CreateAsyncScope();
        var checkedDb = verify.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.False(await checkedDb.Deployments.AnyAsync());
        Assert.False(await checkedDb.ServerInstances.AnyAsync());
        Assert.False(await checkedDb.EnvironmentTargets.AnyAsync());
        Assert.Empty(_factory.Secrets.Values);
    }

    [Fact]
    public async Task StoresTokenOnlyInSecretStoreAndRotatesWithCleanup()
    {
        using var client = Client(_ownerToken);
        var none = await client.GetFromJsonAsync<ManagedDnsStatusResponse>("/api/instance/managed-dns");
        Assert.Equal(ManagedDnsSources.None, none!.Source);
        Assert.False(none.Configured);
        Assert.Equal(OwnerOrganizationId, none.OwnerOrganizationId);

        var created = await client.PutAsJsonAsync("/api/instance/managed-dns", new SetManagedDnsRequest(ZoneId.ToUpperInvariant(), FirstToken, null));
        var createdRaw = await created.Content.ReadAsStringAsync();
        Assert.True(created.IsSuccessStatusCode, createdRaw);
        Assert.DoesNotContain(FirstToken, createdRaw);
        var first = JsonSerializer.Deserialize<ManagedDnsStatusResponse>(createdRaw, JsonSerializerOptions.Web)!;
        Assert.Equal((true, ZoneId, "example.test", ManagedDnsSources.Stored, ManagedDnsValidationStatuses.Valid),
            (first.Configured, first.ZoneId, first.ZoneName, first.Source, first.ValidationStatus));
        Assert.Equal(OwnerOrganizationId, first.OwnerOrganizationId);
        Assert.Contains(_factory.Cloudflare.Requests, x => x.Authorization == FirstToken && x.Path.EndsWith("user/tokens/verify"));
        Assert.Contains(_factory.Cloudflare.Requests, x => x.Path.EndsWith($"zones/{ZoneId}/dns_records"));

        var firstPath = await CredentialPathAsync();
        Assert.StartsWith($"env/managed-dns-tests/orgs/{OwnerOrganizationId}/integrations/{ManagedDnsCredential.IntegrationId}/credentials/", firstPath);
        Assert.Equal(FirstToken, _factory.Secrets.Values[firstPath]);
        await AssertTokenAbsentFromDatabaseAsync(FirstToken);

        await ErrorAsync(await client.PutAsJsonAsync("/api/instance/managed-dns", new SetManagedDnsRequest(ZoneId, SecondToken, null)), "revision_conflict");
        var rotated = await SuccessAsync<ManagedDnsStatusResponse>(await client.PutAsJsonAsync("/api/instance/managed-dns",
            new SetManagedDnsRequest(ZoneId, SecondToken, first.Revision)));
        Assert.True(rotated.Revision > first.Revision);
        var secondPath = await CredentialPathAsync();
        Assert.NotEqual(firstPath, secondPath);
        Assert.Equal(SecondToken, _factory.Secrets.Values[secondPath]);

        await RunCleanupAsync(TimeSpan.FromMinutes(5));
        Assert.False(_factory.Secrets.Values.ContainsKey(firstPath));
        Assert.True(_factory.Secrets.Values.ContainsKey(secondPath));
        await RunCleanupAsync(TimeSpan.FromDays(2));
        Assert.True(_factory.Secrets.Values.ContainsKey(secondPath));

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var actions = await db.AuditEvents.AsNoTracking().Where(x => x.Action.StartsWith("managed_dns.")).ToListAsync();
        Assert.Equal(["managed_dns.configured", "managed_dns.rotated"], actions.OrderBy(x => x.CreatedAt).Select(x => x.Action));
        Assert.All(actions, x => Assert.DoesNotContain("synthetic-managed-dns", x.Details ?? ""));
        Assert.DoesNotContain(_factory.Logs.Messages, x => x.Contains("synthetic-managed-dns", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("synthetic-rejected-token", ZoneId)]
    [InlineData(FirstToken, OtherZoneId)]
    [InlineData(FirstToken, "not-a-zone")]
    [InlineData("multi\nline", ZoneId)]
    public async Task InvalidCredentialsStoreNothing(string token, string zoneId)
    {
        using var client = Client(_ownerToken);
        var response = await client.PutAsJsonAsync("/api/instance/managed-dns", new SetManagedDnsRequest(zoneId, token, null));
        var raw = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("managed_dns_invalid", raw);
        Assert.DoesNotContain(token, raw);
        Assert.Empty(_factory.Secrets.Values);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.False(await db.ManagedDnsCredentials.AnyAsync());
    }

    [Fact]
    public async Task ValidateReportsInvalidStoredCredentialWithoutReplacingIt()
    {
        using var client = Client(_ownerToken);
        await ErrorAsync(await client.PostAsync("/api/instance/managed-dns/validate", null), "managed_dns_not_configured");
        var stored = await SuccessAsync<ManagedDnsStatusResponse>(await client.PutAsJsonAsync("/api/instance/managed-dns",
            new SetManagedDnsRequest(ZoneId, FirstToken, null)));
        var validated = await SuccessAsync<ManagedDnsStatusResponse>(await client.PostAsync("/api/instance/managed-dns/validate", null));
        Assert.True(validated.Revision > stored.Revision);

        _factory.Cloudflare.Rejected.Add(FirstToken);
        await ErrorAsync(await client.PostAsync("/api/instance/managed-dns/validate", null), "managed_dns_invalid");
        var status = await client.GetFromJsonAsync<ManagedDnsStatusResponse>("/api/instance/managed-dns");
        Assert.Equal((ManagedDnsValidationStatuses.Invalid, ManagedDnsSources.Stored), (status!.ValidationStatus, status.Source));
        Assert.Equal(FirstToken, _factory.Secrets.Values[await CredentialPathAsync()]);
    }

    [Fact]
    public async Task RemoveIsRefusedWhileSleepDependsOnManagedDnsAndDeletesTheSecretOtherwise()
    {
        using var client = Client(_ownerToken);
        await ErrorAsync(await client.DeleteAsync("/api/instance/managed-dns"), "managed_dns_not_configured");
        await SuccessAsync<ManagedDnsStatusResponse>(await client.PutAsJsonAsync("/api/instance/managed-dns", new SetManagedDnsRequest(ZoneId, FirstToken, null)));
        var path = await CredentialPathAsync();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.Apps.Add(new SelfrunApp { Id = "managed-dns-app", OrganizationId = OwnerOrganizationId, Name = "App", Slug = "app", EnvironmentKind = "production" });
            db.EnvironmentSleepSettings.Add(new EnvironmentSleepSettings
            {
                EnvironmentId = "managed-dns-app", SleepAfterMinutes = 30, AddressMode = EnvironmentAddressModes.Dynamic,
                StateChangedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        await ErrorAsync(await client.DeleteAsync("/api/instance/managed-dns"), "managed_dns_in_use");
        Assert.True(_factory.Secrets.Values.ContainsKey(path));

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            (await db.EnvironmentSleepSettings.SingleAsync()).SleepAfterMinutes = null;
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/instance/managed-dns")).StatusCode);
        Assert.Empty(_factory.Secrets.Values);
        Assert.Equal(ManagedDnsSources.None, (await client.GetFromJsonAsync<ManagedDnsStatusResponse>("/api/instance/managed-dns"))!.Source);
        await using var verify = _factory.Services.CreateAsyncScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.False(await verifyDb.ProviderCredentialCleanups.AnyAsync(x => x.Path == path));
        Assert.True(await verifyDb.AuditEvents.AnyAsync(x => x.Action == "managed_dns.removed"));
    }

    [Fact]
    public async Task OnlyOwnerOrganizationManagersWithProviderScopesCanAccess()
    {
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            db.Organizations.Add(new Organization { Id = "org_managed_dns_other", Name = "Other", Slug = "other" });
            await db.SaveChangesAsync();
        }
        using var other = Client(await AddKeyAsync("org_managed_dns_other", ApiKeyScopes.All));
        using var unscoped = Client(await AddKeyAsync(OwnerOrganizationId, [ApiKeyScopes.AppsRead]));
        using var anonymous = _factory.CreateClient();
        foreach (var client in new[] { other, unscoped })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/instance/managed-dns")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/instance/managed-dns", new SetManagedDnsRequest(ZoneId, FirstToken, null))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/instance/managed-dns/validate", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync("/api/instance/managed-dns")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/instance/managed-dns")).StatusCode);
        Assert.Empty(_factory.Secrets.Values);
        Assert.DoesNotContain(_factory.Cloudflare.Requests, x => x.Authorization == FirstToken);
    }

    [Fact]
    public async Task LegacyConfigurationIsReportedUntilImportedAndImportIsIdempotent()
    {
        await using var legacy = _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Cloudflare:ApiToken"] = "synthetic-legacy-token", ["Cloudflare:ZoneId"] = ZoneId
            })));
        using (var client = legacy.CreateClient())
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _ownerToken);
            var raw = await client.GetStringAsync("/api/instance/managed-dns");
            Assert.DoesNotContain("synthetic-legacy-token", raw);
            var status = JsonSerializer.Deserialize<ManagedDnsStatusResponse>(raw, JsonSerializerOptions.Web)!;
            Assert.Equal((true, ManagedDnsSources.LegacyConfiguration, ZoneId), (status.Configured, status.Source, status.ZoneId));
        }

        await using var scope = legacy.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ManagedDnsCredentialService>();
        var first = await ManagedDnsCommand.ImportAsync(service, ZoneId, FirstToken, CancellationToken.None);
        var again = await ManagedDnsCommand.ImportAsync(service, ZoneId, FirstToken, CancellationToken.None);
        Assert.Equal((ManagedDnsCredentialService.Configured, ManagedDnsCredentialService.Unchanged), (first.Outcome, again.Outcome));
        Assert.Equal(ManagedDnsSources.Stored, again.Status.Source);
        Assert.Single(_factory.Secrets.Values);
        Assert.Equal(ManagedDnsSources.Stored,
            await scope.ServiceProvider.GetRequiredService<IManagedDnsCredentialProvider>().GetSourceAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ImportArgumentsAndTokenInputAreStrict()
    {
        Assert.Equal(new ManagedDnsCommand.Arguments(ZoneId, null), ManagedDnsCommand.Parse(["import", "--zone-id", ZoneId, "--stdin"]));
        Assert.Equal(new ManagedDnsCommand.Arguments(ZoneId, "/run/token"), ManagedDnsCommand.Parse(["import", "--zone-id", ZoneId, "--token-file", "/run/token"]));
        foreach (var args in new[] { new[] { "import", "--zone-id", ZoneId }, ["import", "--stdin"],
                     ["import", "--zone-id", ZoneId, "--stdin", "--token-file", "x"], ["export", "--zone-id", ZoneId, "--stdin"],
                     ["import", "--zone-id", ZoneId, "--token", FirstToken] })
            Assert.Equal("managed_dns_import_usage", Assert.Throws<ManagedDnsException>(() => ManagedDnsCommand.Parse(args)).Code);

        Assert.Equal(FirstToken, await ManagedDnsCommand.ReadTokenAsync(null, new StringReader(FirstToken + "\n"), CancellationToken.None));
        await Assert.ThrowsAsync<ManagedDnsException>(() => ManagedDnsCommand.ReadTokenAsync(null, new StringReader("a\nb\n"), CancellationToken.None));
        await Assert.ThrowsAsync<ManagedDnsException>(() => ManagedDnsCommand.ReadTokenAsync(null, new StringReader(new string('a', 2048)), CancellationToken.None));
        await Assert.ThrowsAsync<ManagedDnsException>(() => ManagedDnsCommand.ReadTokenAsync(null, new StringReader(""), CancellationToken.None));
    }

    private async Task RunCleanupAsync(TimeSpan advance)
    {
        await using (var shift = _factory.Services.CreateAsyncScope())
        {
            var db = shift.ServiceProvider.GetRequiredService<SelfrunDbContext>();
            foreach (var intent in await db.ProviderCredentialCleanups.ToListAsync())
                intent.NotBefore -= advance;
            await db.SaveChangesAsync();
        }
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ProviderAccountService>().CleanupAsync(CancellationToken.None);
    }

    private async Task<string> CredentialPathAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        return (await db.ManagedDnsCredentials.AsNoTracking().SingleAsync()).CredentialPath;
    }

    private async Task AssertTokenAbsentFromDatabaseAsync(string token)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        Assert.DoesNotContain(token, JsonSerializer.Serialize(await db.ManagedDnsCredentials.AsNoTracking().ToListAsync()));
        Assert.DoesNotContain(token, JsonSerializer.Serialize(await db.ProviderCredentialCleanups.AsNoTracking().ToListAsync()));
    }

    private HttpClient Client(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<string> AddKeyAsync(string organizationId, IEnumerable<string> scopes)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfrunDbContext>();
        var tokens = scope.ServiceProvider.GetRequiredService<IApiKeyTokenService>();
        var token = tokens.Generate();
        db.ApiKeys.Add(new ApiKey { Id = Guid.NewGuid().ToString("N"), OrganizationId = organizationId, Name = "Managed DNS fixture",
            KeyPrefix = token.Prefix, KeyHash = tokens.Hash(token.Token), ScopesJson = JsonSerializer.Serialize(scopes),
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        return token.Token;
    }

    private static async Task<T> SuccessAsync<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task ErrorAsync(HttpResponseMessage response, string code)
    {
        Assert.False(response.IsSuccessStatusCode);
        Assert.True(response.Content.Headers.ContentType?.MediaType == "application/json",
            $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        var body = await response.Content.ReadFromJsonAsync<ErrorResponse>();
        Assert.Equal(code, body!.Error.Code);
    }

    private sealed class ManagedDnsApiFactory(SqliteConnection connection) : WebApplicationFactory<Program>
    {
        public FakeSecrets Secrets { get; } = new();
        public FakeCloudflare Cloudflare { get; } = new();
        public CapturingLogs Logs { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Provider"] = "Sqlite", ["Database:RunMigrationsOnStartup"] = "false",
                ["ConnectionStrings:Selfrun"] = "Data Source=:memory:",
                ["OpenBao:EnvironmentPrefix"] = "managed-dns-tests",
                ["ManagedDomains:Suffix"] = "apps.example.test",
                ["Secrets:EncryptionKey"] = "regional-contract-fixture-only"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.UseSharedSqliteConnection(connection);
                services.RemoveAll<ISecretStore>(); services.AddSingleton<ISecretStore>(Secrets);
                services.RemoveAll<IKratosSessionValidator>(); services.AddSingleton<IKratosSessionValidator>(new FakeKratos());
                services.AddHttpClient<CloudflareManagedDnsValidator>().ConfigurePrimaryHttpMessageHandler(() => Cloudflare);
                services.AddSingleton<ILoggerProvider>(Logs);
            });
        }
    }

    private sealed class FakeKratos : IKratosSessionValidator
    {
        public Task<bool> IsSessionActiveAsync(string sessionId, string identityId, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task RevokeSessionAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeSecrets : ISecretStore
    {
        public ConcurrentDictionary<string, string> Values { get; } = new();

        public Task<StoredSecretReference> PutAsync(SecretStoreWriteRequest request, CancellationToken cancellationToken)
        {
            var path = OpenBaoSecretStore.IntegrationPathFor("managed-dns-tests", request.OrganizationId, request.IntegrationId!, request.CredentialGeneration!);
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

    private sealed class FakeCloudflare : HttpMessageHandler
    {
        public ConcurrentQueue<(string Path, string? Authorization)> Requests { get; } = new();
        public ConcurrentBag<string> Rejected { get; } = ["synthetic-rejected-token"];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var token = request.Headers.Authorization?.Parameter;
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue((path, token));
            Assert.Equal(HttpMethod.Get, request.Method);
            if (token is null || Rejected.Contains(token))
                return Json(HttpStatusCode.Forbidden, new { success = false, errors = new[] { new { code = 9109, message = "Invalid access token " + token } } });
            if (path.EndsWith("user/tokens/verify", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, new { success = true, result = new { status = "active" } });
            if (path.EndsWith($"zones/{ZoneId}", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, new { success = true, result = new { id = ZoneId, name = "Example.test" } });
            if (path.EndsWith($"zones/{OtherZoneId}", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, new { success = true, result = new { id = OtherZoneId, name = "unrelated.test" } });
            if (path.EndsWith($"zones/{ZoneId}/dns_records", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, new { success = true, result = Array.Empty<object>() });
            return Json(HttpStatusCode.NotFound, new { success = false });
        }

        private static Task<HttpResponseMessage> Json(HttpStatusCode status, object body) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = JsonContent.Create(body) });
    }

    private sealed class CapturingLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(this);
        public void Dispose() { }

        private sealed class Logger(CapturingLogs owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Messages.Enqueue(formatter(state, exception) + exception);
        }
    }
}
