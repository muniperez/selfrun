using System.Data.Common;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Selfrun.Api.Controllers;
using Selfrun.Api.Providers;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;

namespace Selfrun.Tests;

public sealed class DeploymentHistoryPagingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PagesAreBoundedAndStableForTiesAndConcurrentInserts(bool postgres)
    {
        if (postgres)
        {
            await ApplicationEnvironmentMigrationPostgresTests.WithPostgres(CheckAsync);
        }
        else
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await CheckAsync(new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(connection).Options);
        }

        async Task CheckAsync(DbContextOptions<SelfrunDbContext> options)
        {
            var trace = new PagingTrace();
            await using var db = new SelfrunDbContext(new DbContextOptionsBuilder<SelfrunDbContext>(options)
                .AddInterceptors(trace).EnableServiceProviderCaching(false).Options);
            await db.Database.EnsureCreatedAsync();
            var now = new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero);
            var tie = now.AddTicks(9_999_990);
            var offset = postgres ? TimeSpan.Zero : TimeSpan.FromHours(-5);
            db.Organizations.AddRange(Organization("org"), Organization("other-org"));
            db.Applications.Add(new SelfrunApplication
            {
                Id = "application", OrganizationId = "org", Name = "Application", Slug = "application", NormalizedSlug = "application",
            });
            db.Apps.AddRange(App("primary", "org", "application"), App("other-app"), App("foreign", "other-org"));
            var newest = Row("dep_a", tie.ToOffset(offset));
            newest.Services.Add(new DeploymentService { Id = "service", Name = "web", Image = "fixture",
                Port = 8080, Public = true, Path = "/", HealthPath = "/" });
            newest.Events.AddRange([
                new DeploymentEvent { Id = "retry", Message = DeploymentLifecycleService.ManuallyQueuedMessage, CreatedAt = now },
                new DeploymentEvent { Id = "irrelevant", Message = "Other event", CreatedAt = now.AddMinutes(1) },
            ]);
            db.Deployments.AddRange(newest, Row("dep_Z", tie), Row("dep_A", tie),
                Row("dep_z_earlier", tie.AddTicks(-10)), Row("dep_following_second", now.AddSeconds(1)),
                Row("dep_other_app", now.AddDays(1), "other-app"), Row("dep_other_tenant", now.AddDays(1), "foreign", "other-org"));
            db.Deployments.AddRange(Enumerable.Range(1, 205).Select(i => Row($"history_{i:D3}", now.AddSeconds(-i))));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var controller = new DeploymentsController
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity([
                            new Claim("auth_kind", "api_key"), new Claim("organization_id", "org"),
                            new Claim("scope", ApiKeyScopes.DeploymentsRead),
                        ])),
                    },
                },
            };
            var auth = new ControlPlaneAuthorization(db);
            var console = new ConsoleUrl();
            Task<IResult> ReadPage(string? before = null, int limit = 2) =>
                controller.ListDeploymentPage("org", null, "application", null, before, db, auth, console, default, limit);

            trace.Reset();
            var first = Value<DeploymentHistoryPage>(await ReadPage());
            Assert.Equal(["dep_following_second", "dep_a"], first.Deployments.Select(x => x.Id));
            Assert.Equal("web", Assert.Single(first.Deployments[1].Services).Name);
            Assert.Equal(now, first.Deployments[1].RequeuedAt);
            Assert.NotNull(first.NextCursor);
            trace.AssertBound(2, postgres);
            Assert.Empty(db.ChangeTracker.Entries());

            db.Deployments.Add(Row("dep_inserted", now.AddMinutes(10)));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            trace.Reset();
            var second = Value<DeploymentHistoryPage>(await ReadPage(first.NextCursor));
            Assert.Equal(["dep_Z", "dep_A"], second.Deployments.Select(x => x.Id));
            Assert.NotNull(second.NextCursor);
            trace.AssertBound(2, postgres);
            Assert.Equal("dep_z_earlier", Value<DeploymentHistoryPage>(await ReadPage(second.NextCursor)).Deployments[0].Id);
            Assert.Equal("dep_inserted", Value<DeploymentHistoryPage>(await ReadPage()).Deployments[0].Id);
            var final = Value<DeploymentHistoryPage>(await ReadPage(new DeploymentHistoryKey("history_204", now.AddSeconds(-204)).Encode()));
            Assert.Equal("history_205", Assert.Single(final.Deployments).Id);
            Assert.Null(final.NextCursor);

            var invalid = await ReadPage("!invalid!");
            Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(invalid).StatusCode);

            trace.Reset();
            var legacy = Value<IReadOnlyList<DeploymentResponse>>(
                await controller.ListDeployments("org", null, db, auth, console, default));
            Assert.Equal(100, legacy.Count);
            Assert.Equal("dep_other_app", legacy[0].Id);
            Assert.DoesNotContain(legacy, x => x.OrganizationId != "org");
            trace.AssertBound(100, postgres);

            trace.Reset();
            var legacyAll = Value<IReadOnlyList<DeploymentResponse>>(
                await controller.ListDeployments("org", "primary", db, auth, console, default, all: true));
            Assert.Equal(200, legacyAll.Count);
            Assert.All(legacyAll, item => Assert.Equal("primary", item.AppId));
            trace.AssertBound(200, postgres);

            trace.Reset();
            Assert.Equal(200, Value<DeploymentHistoryPage>(await ReadPage(limit: int.MaxValue)).Deployments.Count);
            trace.AssertBound(200, postgres);
        }
    }

    private static T Value<T>(IResult result) => Assert.IsAssignableFrom<T>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);

    private static Organization Organization(string id) => new() { Id = id, Name = id, Slug = id };

    private static SelfrunApp App(string id, string org = "org", string? application = null) =>
        new() { Id = id, Name = id, Slug = id, OrganizationId = org, ApplicationId = application };

    private static Deployment Row(string id, DateTimeOffset created, string app = "primary", string org = "org") =>
        new() { Id = id, AppId = app, OrganizationId = org, CreatedAt = created, UpdatedAt = created };

    private sealed class ConsoleUrl : IConsoleUrlProvider
    {
        public string GetConsoleBaseUrl() => "https://console.example.test";
    }

    private sealed class PagingTrace : DbCommandInterceptor, IMaterializationInterceptor
    {
        private readonly List<(string Sql, object?[] Parameters)> _queries = [];
        private int _materialized;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _queries.Add((command.CommandText, command.Parameters.Cast<DbParameter>().Select(x => x.Value).ToArray()));
            return ValueTask.FromResult(result);
        }

        public object InitializedInstance(MaterializationInterceptionData data, object entity)
        {
            if (entity is Deployment) _materialized++;
            return entity;
        }

        public void Reset()
        {
            _queries.Clear();
            _materialized = 0;
        }

        public void AssertBound(int limit, bool postgres)
        {
            var (sql, parameters) = Assert.Single(_queries, x => x.Sql.Contains("SELECT d.id AS \"Id\""));
            Assert.Contains("LIMIT", sql, StringComparison.Ordinal);
            Assert.Contains(postgres ? "COLLATE \"C\"" : "COLLATE BINARY", sql, StringComparison.Ordinal);
            Assert.Contains(limit + 1, parameters);
            Assert.Equal(limit, _materialized);
        }
    }
}
