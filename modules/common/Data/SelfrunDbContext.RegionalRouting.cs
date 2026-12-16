using Microsoft.EntityFrameworkCore;

namespace Selfrun.Common.Data;

public sealed partial class SelfrunDbContext
{
    public DbSet<RegionalHostnameRoute> RegionalHostnameRoutes => Set<RegionalHostnameRoute>();

    private static void ConfigureRegionalRouting(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RegionalHostnameRoute>(entity =>
        {
            entity.ToTable("regional_hostname_routes");
            entity.HasKey(x => x.Hostname);
            entity.HasIndex(x => x.AppId);
        });
    }
}

// No cascading FK: deleting a binding or environment must not discard provider ownership.
public sealed class RegionalHostnameRoute
{
    public string Hostname { get; set; } = null!;
    public string BindingId { get; set; } = null!;
    public string AppId { get; set; } = null!;
    public string OrganizationId { get; set; } = null!;
    public Guid OwnerId { get; set; }
    public string AccountId { get; set; } = null!;
    public string ZoneId { get; set; } = null!;
    public long Generation { get; set; }
    public string DeploymentId { get; set; } = null!;
    public string OwnershipToken { get; set; } = null!;
    public long PlacementRevision { get; set; }
    public string StateJson { get; set; } = null!;
}
