using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Selfrun.Api.Auth;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;

namespace Selfrun.Tests;

public sealed class ControlPlanePrincipalResolverTests
{
    [Fact]
    public async Task UnknownBearerDoesNotAdmitOrCreateHumanUsers()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var resolver = CreateResolver(db, new BrowserSessionService(db, new IdGenerator(), TimeProvider.System), new KratosValidator());

        var principal = await resolver.ResolveAsync("unrecognized-token", CancellationToken.None);

        Assert.Null(principal);
        Assert.Empty(await db.Users.ToListAsync());
    }

    [Fact]
    public async Task BrowserSessionRequiresExactBoundIdentityAndActiveUpstreamSession()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        db.Users.Add(new User
        {
            Id = "usr_bound",
            KratosIdentityId = "identity_bound",
            Email = "user@example.test"
        });
        await db.SaveChangesAsync();
        var sessions = new BrowserSessionService(db, new IdGenerator(), TimeProvider.System);
        var created = await sessions.CreateAsync("usr_bound", "identity_bound", "session_bound", CancellationToken.None);
        var resolver = CreateResolver(db, sessions, new KratosValidator());

        var principal = await resolver.ResolveBrowserSessionAsync(created.Cookie, CancellationToken.None);

        Assert.NotNull(principal);
        Assert.Equal("browser_session", principal.Kind);
        Assert.Equal("usr_bound", principal.UserId);
        Assert.Equal(created.Session.Id, principal.BrowserSessionId);
    }

    [Fact]
    public async Task InactiveKratosSessionRevokesTheLocalSession()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        db.Users.Add(new User { Id = "usr_bound", KratosIdentityId = "identity_bound", Email = "user@example.test" });
        await db.SaveChangesAsync();
        var sessions = new BrowserSessionService(db, new IdGenerator(), TimeProvider.System);
        var created = await sessions.CreateAsync("usr_bound", "identity_bound", "session_bound", CancellationToken.None);
        var resolver = CreateResolver(db, sessions, new KratosValidator(active: false));

        Assert.Null(await resolver.ResolveBrowserSessionAsync(created.Cookie, CancellationToken.None));
        var stored = await db.BrowserSessions.SingleAsync(x => x.Id == created.Session.Id);
        Assert.NotNull(stored.RevokedAt);
    }

    [Fact]
    public async Task CachedValidationExpiresWithoutExtendingItsLifetimeOnHits()
    {
        await using var scenario = await CachedScenario.StartAsync();
        Assert.NotNull(await scenario.ResolveAsync());
        scenario.Clock.Advance(TimeSpan.FromSeconds(29));
        scenario.Kratos.Active = false;
        Assert.NotNull(await scenario.ResolveAsync());
        Assert.Equal(1, scenario.Kratos.Checks);

        scenario.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(await scenario.ResolveAsync());
        Assert.Equal(2, scenario.Kratos.Checks);
    }

    [Fact]
    public async Task NegativeKratosAnswersAreNotCached()
    {
        await using var scenario = await CachedScenario.StartAsync();
        scenario.Kratos.Active = false;
        Assert.Null(await scenario.ResolveAsync());
        // Isolate upstream cache behavior from the deliberate local revocation on a negative answer.
        await scenario.Db.BrowserSessions.ExecuteUpdateAsync(update => update.SetProperty(x => x.RevokedAt, (DateTimeOffset?)null));
        scenario.Kratos.Active = true;

        Assert.NotNull(await scenario.ResolveAsync());
        Assert.Equal(2, scenario.Kratos.Checks);
    }

    [Fact]
    public async Task KratosOutageOnlyAllowsAnUnexpiredCachedPositive()
    {
        await using var scenario = await CachedScenario.StartAsync();
        scenario.Kratos.Unavailable = true;
        await Assert.ThrowsAsync<KratosUnavailableException>(scenario.ResolveAsync);

        scenario.Kratos.Unavailable = false;
        Assert.NotNull(await scenario.ResolveAsync());
        scenario.Kratos.Unavailable = true;
        scenario.Clock.Advance(TimeSpan.FromSeconds(29));
        Assert.NotNull(await scenario.ResolveAsync());
        Assert.Equal(2, scenario.Kratos.Checks);

        scenario.Clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<KratosUnavailableException>(scenario.ResolveAsync);
        Assert.Null((await scenario.Db.BrowserSessions.AsNoTracking().SingleAsync()).RevokedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedPositiveDoesNotBypassFreshLocalRevocationOrDeletion(bool delete)
    {
        await using var scenario = await CachedScenario.StartAsync();
        Assert.NotNull(await scenario.ResolveAsync());
        Assert.True(scenario.Cache.TryGet(scenario.Created.Session, out _));

        if (delete)
            await scenario.Db.BrowserSessions.ExecuteDeleteAsync();
        else
            await scenario.Sessions.RevokeUserSessionsAsync(scenario.Created.Session.UserId, CancellationToken.None);

        scenario.Kratos.Unavailable = true;
        Assert.Null(await scenario.ResolveAsync());
        Assert.Equal(1, scenario.Kratos.Checks);
        if (!delete)
            Assert.False(scenario.Cache.TryGet(scenario.Created.Session, out _));
    }

    private static SelfrunDbContext CreateDb(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(connection).Options);

    private static ControlPlanePrincipalResolver CreateResolver(
        SelfrunDbContext db,
        BrowserSessionService sessions,
        IKratosSessionValidator kratosSessions) =>
        new(db, new ApiKeyTokenService(), TimeProvider.System, sessions, kratosSessions,
            new BrowserSessionValidationCache(TimeProvider.System));

    private sealed class KratosValidator(bool active = true) : IKratosSessionValidator
    {
        public int Checks { get; private set; }
        public bool Active { get; set; } = active;
        public bool Unavailable { get; set; }

        public Task<bool> IsSessionActiveAsync(string sessionId, string identityId, CancellationToken cancellationToken)
        {
            Checks++;
            if (Unavailable)
                throw new KratosUnavailableException();
            return Task.FromResult(Active && sessionId == "session_bound" && identityId == "identity_bound");
        }

        public Task RevokeSessionAsync(string sessionId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class TestClock : TimeProvider
    {
        private readonly DateTimeOffset _start = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        private TimeSpan _elapsed;
        public override DateTimeOffset GetUtcNow() => _start + _elapsed;
        public override long GetTimestamp() => _elapsed.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan by) => _elapsed += by;
    }

    private sealed class CachedScenario : IAsyncDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        public TestClock Clock { get; } = new();
        public KratosValidator Kratos { get; } = new();
        public SelfrunDbContext Db { get; }
        public BrowserSessionValidationCache Cache { get; }
        public BrowserSessionService Sessions { get; }
        public CreatedBrowserSession Created { get; private set; } = null!;

        private CachedScenario()
        {
            Db = CreateDb(_connection);
            Cache = new(Clock);
            Sessions = new(Db, new IdGenerator(), Clock, validationCache: Cache);
        }

        public static async Task<CachedScenario> StartAsync()
        {
            var scenario = new CachedScenario();
            await scenario._connection.OpenAsync();
            await scenario.Db.Database.EnsureCreatedAsync();
            scenario.Db.Users.Add(new User { Id = "usr_bound", KratosIdentityId = "identity_bound", Email = "user@example.test" });
            await scenario.Db.SaveChangesAsync();
            scenario.Created = await scenario.Sessions.CreateAsync("usr_bound", "identity_bound", "session_bound", CancellationToken.None);
            return scenario;
        }

        public Task<ControlPlanePrincipal?> ResolveAsync() =>
            new ControlPlanePrincipalResolver(Db, new ApiKeyTokenService(), Clock, Sessions, Kratos, Cache)
                .ResolveBrowserSessionAsync(Created.Cookie, CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
