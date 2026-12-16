using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Models;

namespace Selfrun.Common.Data;

public partial class SelfrunDbContext
{
    public DbSet<EnvironmentPlacementConfiguration> EnvironmentPlacementConfigurations => Set<EnvironmentPlacementConfiguration>();
    public DbSet<EnvironmentPlacement> EnvironmentPlacements => Set<EnvironmentPlacement>();
    public DbSet<EnvironmentTarget> EnvironmentTargets => Set<EnvironmentTarget>();
    public DbSet<DeploymentTarget> DeploymentTargets => Set<DeploymentTarget>();

    private static void ConfigureRegionalPlacement(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<EnvironmentPlacementConfiguration>(entity =>
        {
            entity.ToTable("environment_placement_configurations", table =>
                table.HasCheckConstraint("ck_environment_placement_revision", "revision > 0"));
            entity.HasKey(x => x.AppId);
            entity.HasAlternateKey(x => new { x.AppId, x.OrganizationId });
            entity.Property(x => x.Revision).IsConcurrencyToken();
            entity.HasOne<SelfrunApp>().WithOne()
                .HasForeignKey<EnvironmentPlacementConfiguration>(x => new { x.OrganizationId, x.AppId })
                .HasPrincipalKey<SelfrunApp>(x => new { x.OrganizationId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<EnvironmentPlacement>(entity =>
        {
            entity.ToTable("environment_placements", table =>
                table.HasCheckConstraint("ck_environment_placement_count", "desired_count > 0"));
            entity.HasAlternateKey(x => new { x.Id, x.AppId, x.OrganizationId });
            entity.HasIndex(x => new { x.AppId, x.NormalizedName }).IsUnique();
            entity.HasOne<EnvironmentPlacementConfiguration>().WithMany()
                .HasForeignKey(x => new { x.AppId, x.OrganizationId })
                .HasPrincipalKey(x => new { x.AppId, x.OrganizationId }).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<EnvironmentTarget>(entity =>
        {
            entity.ToTable("environment_targets", table =>
                table.HasCheckConstraint("ck_environment_target_ordinal", "ordinal > 0"));
            entity.HasAlternateKey(x => new { x.Id, x.PlacementId, x.AppId, x.OrganizationId });
            entity.HasIndex(x => new { x.PlacementId, x.Ordinal }).IsUnique();
            entity.HasIndex(x => x.ServerInstanceId).IsUnique();
            entity.HasIndex(x => new { x.AppId, x.Desired });
            entity.HasOne<EnvironmentPlacement>().WithMany()
                .HasForeignKey(x => new { x.PlacementId, x.AppId, x.OrganizationId })
                .HasPrincipalKey(x => new { x.Id, x.AppId, x.OrganizationId }).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<DeploymentTarget>(entity =>
        {
            entity.ToTable("deployment_targets", table =>
                table.HasCheckConstraint("ck_deployment_target_snapshot",
                    "placement_revision > 0 AND plan_revision > 0 AND desired_count > 0 AND target_ordinal > 0"));
            entity.HasKey(x => new { x.DeploymentId, x.TargetId });
            entity.HasOne<Deployment>().WithMany().HasForeignKey(x => x.DeploymentId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<EnvironmentTarget>().WithMany()
                .HasForeignKey(x => new { x.TargetId, x.PlacementId, x.AppId, x.OrganizationId })
                .HasPrincipalKey(x => new { x.Id, x.PlacementId, x.AppId, x.OrganizationId }).OnDelete(DeleteBehavior.NoAction);
        });
    }
}
