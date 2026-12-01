using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Providers;

namespace Selfrun.Tests;

public sealed class RetainedAddressMigrationPostgresTests
{
    private const string PreviousMigration = "20261128144912_EnvironmentPowerWakeQueue";
    private const string CurrentMigration = "20261129032200_AddRetainedAddressRecoveryIntent";

    [Fact]
    public async Task MigrationPreservesExistingRetainedAddressOnPostgres()
    {
        var container = "mc-address-migration-" + Guid.NewGuid().ToString("N");
        var started = false;
        try
        {
            await Docker("run", "-d", "--name", container, "-e", "POSTGRES_PASSWORD=" + container,
                "-p", "127.0.0.1::5432", "postgres:16-alpine");
            started = true;
            var port = (await Docker("port", container, "5432/tcp")).Trim().Split(':')[^1];
            var options = new DbContextOptionsBuilder<SelfrunDbContext>()
                .UseNpgsql($"Host=127.0.0.1;Port={port};Database=postgres;Username=postgres;Password={container}")
                .Options;

            var ready = false;
            for (var attempt = 0; attempt < 60; attempt++)
            {
                await using var probe = new SelfrunDbContext(options);
                if (await probe.Database.CanConnectAsync())
                {
                    ready = true;
                    break;
                }
                await Task.Delay(500);
            }
            Assert.True(ready, "Isolated PostgreSQL did not become ready.");

            await using var db = new SelfrunDbContext(options);
            await db.Database.MigrateAsync(PreviousMigration);
            var now = DateTimeOffset.UtcNow;
            db.Organizations.Add(new Organization
            {
                Id = "migration_org",
                Name = "Migration test",
                Slug = "migration-test",
                CreatedAt = now,
                UpdatedAt = now
            });
            db.Applications.Add(new SelfrunApplication
            {
                Id = "migration_application",
                OrganizationId = "migration_org",
                Name = "Migration test",
                Slug = "migration-test",
                NormalizedSlug = "migration-test",
                DefaultEnvironmentId = "migration_environment",
                LegacyRootAppId = "migration_environment",
                CreatedAt = now,
                UpdatedAt = now
            });
            db.ProviderAccounts.Add(new ProviderAccount
            {
                Id = "migration_provider",
                OrganizationId = "migration_org",
                Name = "Migration provider",
                ProviderType = CloudProvider.Hetzner,
                CredentialPath = "fixtures/migration/provider",
                CredentialGeneration = "1",
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO apps
                    (id, organization_id, application_id, name, slug, environment_name,
                     normalized_environment_name, plan, database, created_at, updated_at)
                VALUES
                    ('migration_environment', 'migration_org', 'migration_application', 'Migration test',
                     'migration-test', 'production', 'production', 'P0', 'Sqlite', {now}, {now});

                INSERT INTO environment_retained_addresses
                    (id, environment_id, organization_id, provider, provider_account_id,
                     provider_address_id, ipv4, region, datacenter, previous_ipv4, state,
                     created_at, released_at)
                VALUES
                    ('migration_retained_address', 'migration_environment', 'migration_org',
                     'Hetzner', 'migration_provider', '21', '192.0.2.21', 'nbg1', NULL, NULL,
                     'assigned', {now}, NULL);
                """);

            await db.Database.MigrateAsync(CurrentMigration);

            var retained = await db.EnvironmentRetainedAddresses.AsNoTracking().SingleAsync();
            Assert.Equal("migration_retained_address", retained.Id);
            Assert.Equal("21", retained.ProviderAddressId);
            Assert.Equal("192.0.2.21", retained.Ipv4);
            Assert.Null(retained.AllocationIntentId);
            Assert.Null(retained.LastErrorCode);
            Assert.Null(retained.LastErrorMessage);
            Assert.Contains(CurrentMigration, await db.Database.GetAppliedMigrationsAsync());

            await db.Database.MigrateAsync();
            var upgraded = await db.EnvironmentRetainedAddresses.AsNoTracking().SingleAsync();
            Assert.Equal(retained.Id, upgraded.Id);
            Assert.Equal(retained.ProviderAddressId, upgraded.ProviderAddressId);
            Assert.Equal(retained.Ipv4, upgraded.Ipv4);
            Assert.Null(upgraded.AllocationIntentId);
            Assert.Null(upgraded.LastErrorCode);
            Assert.Null(upgraded.LastErrorMessage);
            var environment = await db.Apps.AsNoTracking().SingleAsync();
            Assert.Equal("migration_environment", environment.Id);
            Assert.Equal("migration_application", environment.ApplicationId);
            Assert.Equal(db.Database.GetMigrations(), await db.Database.GetAppliedMigrationsAsync());
        }
        finally
        {
            if (started)
                await Docker("rm", "-f", "-v", container);
        }
    }

    private static async Task<string> Docker(params string[] arguments)
    {
        var start = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        Assert.True(process.ExitCode == 0, await error);
        return await output;
    }
}
