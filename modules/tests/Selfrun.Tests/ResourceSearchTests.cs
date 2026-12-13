using System.Data.Common;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Selfrun.Api.Controllers;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;

namespace Selfrun.Tests;

public sealed class ResourceSearchTests : IAsyncLifetime
{
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly MetadataReads reads = new();
    private SelfrunDbContext db = default!;

    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        db = new SelfrunDbContext(new DbContextOptionsBuilder<SelfrunDbContext>()
            .UseSqlite(connection).AddInterceptors(reads).Options);
        await db.Database.EnsureCreatedAsync();
        foreach (var orgId in new[] { "org", "foreign" })
        {
            db.Organizations.Add(new Organization { Id = orgId, Name = orgId, Slug = orgId });
            db.Applications.Add(new SelfrunApplication
            {
                Id = "app_" + orgId, OrganizationId = orgId, Name = "Web", Slug = orgId, NormalizedSlug = orgId,
            });
            foreach (var envName in new[] { "web-production", "internal" })
            {
                var envId = orgId + "_" + envName;
                db.Apps.Add(new SelfrunApp
                {
                    Id = envId, OrganizationId = orgId, ApplicationId = "app_" + orgId,
                    Name = envName, EnvironmentName = envName, Slug = envId,
                    EnvironmentKind = envName == "internal" ? EnvironmentKinds.Internal : EnvironmentKinds.Persistent,
                });
                foreach (var status in new[] { DeploymentStatus.Succeeded, DeploymentStatus.Failed })
                {
                    var deploymentId = envId + "_" + status;
                    db.Deployments.Add(new Deployment
                    {
                        Id = deploymentId, OrganizationId = orgId, AppId = envId, Status = status,
                        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                        Services = [
                            new DeploymentService {
                                Id = deploymentId + "_service", Name = status == DeploymentStatus.Succeeded ? "web-api" : "web-failed",
                                Image = "fixture", Path = "/", HealthPath = "/",
                                EnvJson = "{\"secret\":\"must-not-appear\"}", SecretEnvJson = "{\"secret\":\"must-not-appear\"}",
                            },
                        ],
                    });
                }
            }
        }
        // Repeated successful service versions must remain a single resource.
        db.Deployments.Add(new Deployment
        {
            Id = "repeat", OrganizationId = "org", AppId = "org_web-production", Status = DeploymentStatus.Succeeded,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            Services = [new DeploymentService { Id = "repeat_service", Name = "web-api", Image = "fixture", Path = "/", HealthPath = "/" }],
        });
        db.Users.Add(new User { Id = "viewer", Email = "viewer@example.test", DisplayName = "Viewer" });
        db.OrganizationMembers.Add(new OrganizationMember
        {
            Id = "member", OrganizationId = "org", UserId = "viewer", Role = OrganizationRole.Viewer,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        reads.Statements.Clear();
    }

    [Fact]
    public async Task SearchesNamesOnly_WithContext_AllTypes_AndScopedDistinctServices()
    {
        var response = await Search(" WEB ");
        var results = Read(response);
        Assert.Equal(new[] { "app", "service", "environment" }, results.Select(x => x.Type));
        Assert.Equal(new[] { "Web", "web-api", "web-production" }, results.Select(x => x.Name));
        Assert.All(results, x => Assert.Equal("app_org", x.ApplicationId));
        var service = Assert.Single(results, x => x.Type == "service");
        Assert.Equal("org_web-production/web-api", service.Id);
        Assert.Equal("web-api", service.ServiceName);
        Assert.Equal("web-production", service.EnvironmentName);
        Assert.DoesNotContain("must-not-appear", JsonSerializer.Serialize(results));
        Assert.Equal(3, reads.Statements.Count);
        Assert.All(reads.Statements, sql =>
        {
            Assert.DoesNotContain("env_json", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("image", sql, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("LIMIT", sql, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task ExcludesPendingAndAssetOnlyServices()
    {
        db.DeploymentArtifacts.Add(new DeploymentArtifact
        {
            Id = "artifact", OrganizationId = "org", AppId = "org_web-production",
            ServiceName = "assets", FileName = "fixture", ContentType = "application/octet-stream",
            ManifestJson = "{}", StoragePath = "fixture",
        });
        db.AssetReleases.Add(new AssetRelease
        {
            Id = "assets", OrganizationId = "org", AppId = "org_web-production", ArtifactId = "artifact",
            Name = "assets", InputSha256 = "fixture", OutputPath = "fixture",
        });
        db.Deployments.AddRange(
            new Deployment
            {
                Id = "asset_deployment", OrganizationId = "org", AppId = "org_web-production",
                Status = DeploymentStatus.Succeeded, AssetReleaseId = "assets",
                Services = [new DeploymentService { Id = "asset_service", Name = "web-assets", Image = "fixture", Path = "/", HealthPath = "/" }],
            },
            new Deployment
            {
                Id = "pending_deployment", OrganizationId = "org", AppId = "org_web-production",
                Status = DeploymentStatus.Queued,
                Services = [new DeploymentService { Id = "pending_service", Name = "web-pending", Image = "fixture", Path = "/", HealthPath = "/" }],
            });
        await db.SaveChangesAsync();
        Assert.Equal(new[] { "Web", "web-api", "web-production" }, Read(await Search("web")).Select(x => x.Name));
    }

    [Fact]
    public async Task KeepsDuplicateServicesDistinctByEnvironment()
    {
        db.Apps.Add(new SelfrunApp
        {
            Id = "staging", OrganizationId = "org", ApplicationId = "app_org",
            Name = "staging", EnvironmentName = "staging", Slug = "staging",
        });
        db.Deployments.Add(new Deployment
        {
            Id = "staging_deployment", OrganizationId = "org", AppId = "staging", Status = DeploymentStatus.Succeeded,
            Services = [new DeploymentService { Id = "staging_service", Name = "web-api", Image = "fixture", Path = "/", HealthPath = "/" }],
        });
        await db.SaveChangesAsync();
        var services = Read(await Search("web-api"));
        Assert.Equal(2, services.Length);
        Assert.Equal(2, services.Select(x => x.Id).Distinct().Count());
        Assert.Equal(new[] { "web-production", "staging" }, services.Select(x => x.EnvironmentName));
    }

    [Fact]
    public async Task RanksExactBeforePrefixBeforeSubstring_AndBoundsFinalResultCount()
    {
        db.Applications.AddRange(
            new SelfrunApplication { Id = "prefix", OrganizationId = "org", Name = "web-one", Slug = "prefix", NormalizedSlug = "prefix" },
            new SelfrunApplication { Id = "substring", OrganizationId = "org", Name = "a-web", Slug = "substring", NormalizedSlug = "substring" });
        await db.SaveChangesAsync();
        var results = Read(await Search("web"));
        Assert.Equal("Web", results[0].Name);
        Assert.Equal("a-web", results[^1].Name);
        Assert.Equal(new[] { "Web", "web-api" }, Read(await Search("web", limit: 2)).Select(x => x.Name));
        Assert.Equal(results, Read(await Search("web")));
        Assert.Empty(Read(await Search("no-match")));
    }

    [Theory]
    [InlineData("", 20)]
    [InlineData("  ", 20)]
    [InlineData("web", 0)]
    [InlineData("web", 51)]
    public async Task RejectsInvalidBounds(string query, int limit)
    {
        Assert.Equal(400, ((IStatusCodeHttpResult)await Search(query, limit: limit)).StatusCode);
    }

    [Fact]
    public async Task EnforcesQueryLengthBoundary()
    {
        Assert.Equal(400, ((IStatusCodeHttpResult)await Search(new string('w', 101))).StatusCode);
        Assert.Empty(Read(await Search(new string('w', 100), limit: 50)));
    }

    [Theory]
    [InlineData("foreign", "apps:read")]
    [InlineData("org", "deployments:read")]
    public async Task DeniesWrongOrganizationOrMissingAppsRead(string organizationId, string scope)
    {
        Assert.Equal(403, ((IStatusCodeHttpResult)await Search("web", organizationId, scope)).StatusCode);
    }

    [Fact]
    public async Task BrowserMembersUseTheSameOrganizationGate()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("auth_kind", "browser_session"), new Claim(ClaimTypes.NameIdentifier, "viewer"),
        ], "fixture"));
        Assert.NotEmpty(Read(await Search("web", principal: principal)));
        Assert.Equal(403, ((IStatusCodeHttpResult)await Search("web", "foreign", principal: principal)).StatusCode);
    }

    [Fact]
    public async Task AnonymousHttpRequestsRequireAuthentication()
    {
        await using var factory = new SearchApiFactory(connection);
        using var client = factory.CreateClient();
        var response = await client.GetAsync("/api/search?organizationId=org&q=web");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private Task<IResult> Search(string query, string organizationId = "org", string scope = ApiKeyScopes.AppsRead,
        int limit = 20, ClaimsPrincipal? principal = null)
    {
        var controller = new SearchController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = principal ?? new ClaimsPrincipal(new ClaimsIdentity([
                        new Claim("auth_kind", "api_key"), new Claim("organization_id", "org"),
                        new Claim("api_key_id", "fixture"), new Claim("scope", scope),
                    ], "fixture")),
                },
            },
        };
        return controller.Search(organizationId, query, db, new ControlPlaneAuthorization(db), default, limit);
    }

    private static ResourceSearchResult[] Read(IResult result) =>
        Assert.IsType<ResourceSearchResult[]>(((IValueHttpResult)result).Value);

    public async Task DisposeAsync()
    {
        await db.DisposeAsync();
        await connection.DisposeAsync();
    }

    private sealed class SearchApiFactory(SqliteConnection connection) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Provider"] = "Sqlite",
                ["Database:RunMigrationsOnStartup"] = "false",
                ["ConnectionStrings:Selfrun"] = "Data Source=:memory:",
            }));
            builder.ConfigureTestServices(services => services.UseSharedSqliteConnection(connection));
        }
    }

    private sealed class MetadataReads : DbCommandInterceptor
    {
        public List<string> Statements { get; } = [];
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Statements.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
