using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Selfrun.Api.Services;
using Selfrun.Common.Data;
using Selfrun.Common.Models;

namespace Selfrun.Tests;

public sealed class ManagedDnsCredentialMigrationTests
{
    private const string BeforeManagedDns = "20261201201514_RuntimeSnapshotIndexes";

    [Fact]
    public async Task PostgresUpgradeAddsSingleLiveManagedDnsCredentialTable()
    {
        await ApplicationEnvironmentMigrationPostgresTests.WithPostgres(async options =>
        {
            await using var db = new SelfrunDbContext(options);
            await db.GetService<IMigrator>().MigrateAsync(BeforeManagedDns);
            db.Organizations.Add(new Organization { Id = "org_existing", Name = "Existing", Slug = "existing" });
            await db.SaveChangesAsync();

            await DatabaseMigrationCommand.MigratePostgresAsync(db);

            Assert.Equal(1, await db.Organizations.CountAsync());
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.False(db.Database.HasPendingModelChanges());
            await AssertSingleLiveRowAsync(db);
        });
    }

    [Fact]
    public async Task SqliteInitializerAddsManagedDnsTableToExistingDatabaseAndRecognizesItOnRetry()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SelfrunDbContext(new DbContextOptionsBuilder<SelfrunDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.Organizations.Add(new Organization { Id = "org_existing", Name = "Existing", Slug = "existing" });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE managed_dns_credentials;");

        await SqliteDatabaseInitializer.InitializeAsync(db);
        await SqliteDatabaseInitializer.InitializeAsync(db);

        Assert.Equal(1, await db.Organizations.CountAsync());
        await AssertSingleLiveRowAsync(db);
    }

    private static async Task AssertSingleLiveRowAsync(SelfrunDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        db.ManagedDnsCredentials.Add(new ManagedDnsCredential
        {
            ZoneId = "0123456789abcdef0123456789abcdef", CredentialPath = "env/x/integrations/managed-dns-cloudflare/credentials/a",
            CredentialGeneration = "a", CreatedAt = now, UpdatedAt = now
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        db.ManagedDnsCredentials.Add(new ManagedDnsCredential
        {
            Id = "second", ZoneId = "0123456789abcdef0123456789abcdef", CredentialPath = "b", CredentialGeneration = "b",
            CreatedAt = now, UpdatedAt = now
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        Assert.Equal(1, await db.ManagedDnsCredentials.CountAsync());
    }
}
