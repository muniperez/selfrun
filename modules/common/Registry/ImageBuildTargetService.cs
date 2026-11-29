using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Selfrun.Common.Contracts;
using Selfrun.Common.Data;
using Selfrun.Common.Models;
using Selfrun.Common.Services;
using Selfrun.Common.Validation;

namespace Selfrun.Common.Registry;

public sealed class ImageBuildTargetService(SelfrunDbContext db, IOptions<RegistryOptions> registry, IOptions<ProviderPlanOptions> plans)
{
    public async Task<ImageBuildTarget> ResolveAsync(SelfrunApp app, CancellationToken ct)
    {
        var servers = await db.ServerInstances.AsNoTracking()
            .Where(x => x.AppId == app.Id && x.Status != ServerInstance.RetiredStatus).ToListAsync(ct);
        var runtimes = await db.RuntimeServers.AsNoTracking().Where(x => x.AppId == app.Id).ToListAsync(ct);
        if (servers.Any(x => x.OrganizationId != app.OrganizationId) || runtimes.Any(x => x.OrganizationId != app.OrganizationId))
        {
            throw new RegistryImageValidationException(ImagePublicationErrors.PlatformUnknown, "Server ownership is inconsistent.");
        }
        string? platform;
        object identity;
        if (servers.Count > 0)
        {
            if (servers.Count != 1 || string.IsNullOrWhiteSpace(servers[0].ProviderServerId) ||
                runtimes.Any(x => x.ProviderAccountId != servers[0].ProviderAccountId || !string.Equals(x.Provider, servers[0].Provider, StringComparison.OrdinalIgnoreCase) || x.ProviderServerId != servers[0].ProviderServerId) ||
                servers[0].BuildPlatformObservedAt is null)
            {
                throw new RegistryImageValidationException(ImagePublicationErrors.PlatformUnknown, "Server platform is not verified; deploy source once to record the target architecture.");
            }
            var server = servers[0];
            platform = server.BuildPlatform;
            identity = PlacementIdentity(app, server.ProviderAccountId, server.Provider, server.Region, server.Sku ?? "unknown", platform);
        }
        else if (runtimes.Count > 0)
        {
            var snapshot = await db.EnvironmentSnapshots.AsNoTracking().SingleOrDefaultAsync(x =>
                x.EnvironmentId == app.Id &&
                x.OrganizationId == app.OrganizationId &&
                x.Status == EnvironmentSnapshotStatuses.Current &&
                x.ProviderImageId != null, ct);
            if (snapshot is null || runtimes.Count != 1 ||
                runtimes[0].ProviderAccountId != snapshot.ProviderAccountId ||
                !string.Equals(runtimes[0].Provider, snapshot.Provider, StringComparison.OrdinalIgnoreCase) ||
                runtimes[0].ProviderServerId is not null)
            {
                throw new RegistryImageValidationException(ImagePublicationErrors.PlatformUnknown, "The environment has no verified build platform for its current snapshot placement.");
            }

            var retiredServers = await db.ServerInstances.AsNoTracking().Where(x =>
                x.AppId == app.Id &&
                x.OrganizationId == app.OrganizationId &&
                x.Status == ServerInstance.RetiredStatus &&
                x.ProviderAccountId == snapshot.ProviderAccountId &&
                x.Region == snapshot.Region &&
                x.Sku == (snapshot.Sku == "unknown" ? null : snapshot.Sku) &&
                x.BuildPlatformObservedAt != null &&
                x.ProviderServerId != null &&
                x.Provider.ToLower() == snapshot.Provider.ToLower()).ToListAsync(ct);
            var platforms = retiredServers.Select(x => x.BuildPlatform).Distinct(StringComparer.Ordinal).ToArray();
            if (platforms.Length != 1)
            {
                throw new RegistryImageValidationException(ImagePublicationErrors.PlatformUnknown, "The environment has no verified build platform for its current snapshot placement.");
            }

            platform = platforms[0];
            identity = PlacementIdentity(app, snapshot.ProviderAccountId, snapshot.Provider, snapshot.Region, snapshot.Sku, platform);
        }
        else
        {
            if (await db.Deployments.AnyAsync(x => x.AppId == app.Id && x.Status == DeploymentStatus.Succeeded, ct) ||
                await db.ServerInstances.AnyAsync(x => x.AppId == app.Id, ct))
            {
                throw new RegistryImageValidationException(ImagePublicationErrors.PlatformUnknown, "Existing deployment has no verified server registration.");
            }
            if (app.PlanId is not null)
            {
                var plan = await db.ProviderPlans.AsNoTracking().Include(x => x.ProviderAccount)
                    .SingleOrDefaultAsync(x => x.Id == app.PlanId && x.OrganizationId == app.OrganizationId, ct);
                if (plan is null || plan.ProviderAccount.OrganizationId != app.OrganizationId || !plan.Enabled || !plan.ProviderAccount.Enabled)
                {
                    throw new RegistryImageValidationException(ImagePublicationErrors.PlatformUnknown, "The selected plan or provider account is unavailable.");
                }
                platform = plan.BuildPlatform;
                identity = new { version = 2, app.Id, app.OrganizationId, app.PlanId,
                    plan.ProviderAccountId, plan.ProviderAccount.ProviderType, plan.Region, plan.Sku, plan.Image, platform };
            }
            else
            {
                var mapping = ProviderPlanMapping.FromAppPlan(app.Plan, plans.Value);
                var platformKey = $"{mapping.Provider}_{mapping.Sku}".Replace('-', '_');
                registry.Value.PlannedPlatforms.TryGetValue(platformKey, out platform);
                identity = new { version = 1, app.Id, app.OrganizationId, app.Plan, mapping.Provider, mapping.Region, mapping.Sku, platform };
            }
        }
        if (!ImagePublicationValidation.IsPlatform(platform))
        {
            throw new RegistryImageValidationException(ImagePublicationErrors.PlatformUnknown, "The target Linux platform is not configured or verified.");
        }
        return new ImageBuildTarget(RegistryImageValidator.Digest(JsonSerializer.SerializeToUtf8Bytes(identity))[7..], platform!);
    }

    private static object PlacementIdentity(
        SelfrunApp app, string? providerAccountId, string provider, string region, string? sku, string? platform) =>
        new
        {
            version = 3,
            app.Id,
            app.OrganizationId,
            app.Plan,
            app.PlanId,
            providerAccountId,
            provider = provider.ToLowerInvariant(),
            region,
            sku,
            platform
        };
}
