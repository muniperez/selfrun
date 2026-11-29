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
            identity = await RestoredPlacementIdentityAsync(app, server, runtimes, platform, ct)
                ?? ActiveServerIdentity(app, server, platform);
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
            var lineage = ReadLineage(snapshot);
            if (lineage is null || lineage.RestoredServerInstanceId is not null ||
                lineage.RestoredProviderServerId is not null)
                throw new RegistryImageValidationException(ImagePublicationErrors.PlatformUnknown, "The environment has no verified build platform for its current snapshot placement.");
            var server = await db.ServerInstances.AsNoTracking().SingleOrDefaultAsync(x =>
                x.AppId == app.Id && x.OrganizationId == app.OrganizationId &&
                x.Id == lineage.SnapshotSourceServerInstanceId &&
                x.Status == ServerInstance.RetiredStatus, ct);
            if (server is null ||
                server.ProviderServerId != lineage.SnapshotSourceProviderServerId ||
                !MatchesLineage(server, snapshot, lineage))
            {
                throw new RegistryImageValidationException(ImagePublicationErrors.PlatformUnknown, "The environment has no verified build platform for its current snapshot placement.");
            }
            if (!await IsCompletedSleepSnapshotAsync(snapshot, ct))
                throw new RegistryImageValidationException(ImagePublicationErrors.PlatformUnknown, "The current snapshot is not linked to a completed sleep operation.");
            platform = lineage.Platform;
            identity = SnapshotIdentity(app, lineage);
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

    private async Task<object?> RestoredPlacementIdentityAsync(
        SelfrunApp app, ServerInstance server, IReadOnlyList<RuntimeServer> runtimes,
        string? platform, CancellationToken ct)
    {
        var snapshot = await db.EnvironmentSnapshots.AsNoTracking().SingleOrDefaultAsync(x =>
            x.EnvironmentId == app.Id && x.OrganizationId == app.OrganizationId &&
            x.Status == EnvironmentSnapshotStatuses.Current && x.ProviderImageId != null, ct);
        if (snapshot is null)
            return null;

        var lineage = ReadLineage(snapshot);
        if (lineage is null || lineage.RestoredServerInstanceId != server.Id ||
            lineage.RestoredProviderServerId != server.ProviderServerId ||
            runtimes.Count != 1 || runtimes[0].ProviderServerId != server.ProviderServerId ||
            runtimes[0].ProviderAccountId != server.ProviderAccountId ||
            !string.Equals(runtimes[0].Provider, server.Provider, StringComparison.OrdinalIgnoreCase) ||
            !MatchesLineage(server, snapshot, lineage) ||
            !await IsCompletedSleepSnapshotAsync(snapshot, ct))
            return null;

        return SnapshotIdentity(app, lineage);
    }

    private async Task<bool> IsCompletedSleepSnapshotAsync(EnvironmentSnapshot snapshot, CancellationToken ct) =>
        await db.EnvironmentPowerOperations.AsNoTracking().AnyAsync(x =>
            x.Id == snapshot.Id &&
            x.EnvironmentId == snapshot.EnvironmentId &&
            x.OrganizationId == snapshot.OrganizationId &&
            x.Kind == "sleep" &&
            x.Status == EnvironmentPowerOperationStatuses.Completed, ct);

    private static ImageBuildTargetSnapshotLineage? ReadLineage(EnvironmentSnapshot snapshot)
    {
        try
        {
            return ImageBuildTargetSnapshotLineageJson.Read(snapshot.PlacementJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool MatchesLineage(
        ServerInstance server, EnvironmentSnapshot snapshot, ImageBuildTargetSnapshotLineage lineage) =>
        lineage.Version == 1 &&
        !string.IsNullOrWhiteSpace(lineage.ServerInstanceId) &&
        !string.IsNullOrWhiteSpace(lineage.ProviderServerId) &&
        !string.IsNullOrWhiteSpace(lineage.SnapshotSourceServerInstanceId) &&
        !string.IsNullOrWhiteSpace(lineage.SnapshotSourceProviderServerId) &&
        !string.IsNullOrWhiteSpace(lineage.ProviderAccountId) &&
        !string.IsNullOrWhiteSpace(lineage.Provider) &&
        !string.IsNullOrWhiteSpace(lineage.Region) &&
        ImagePublicationValidation.IsPlatform(lineage.Platform) &&
        server.ProviderAccountId == lineage.ProviderAccountId &&
        string.Equals(server.Provider, lineage.Provider, StringComparison.OrdinalIgnoreCase) &&
        server.Region == lineage.Region &&
        (server.Sku ?? "unknown") == lineage.Sku &&
        server.BuildPlatformObservedAt == lineage.PlatformObservedAt &&
        server.BuildPlatform == lineage.Platform &&
        snapshot.ProviderAccountId == lineage.ProviderAccountId &&
        string.Equals(snapshot.Provider, lineage.Provider, StringComparison.OrdinalIgnoreCase) &&
        snapshot.Region == lineage.Region &&
        snapshot.Sku == lineage.Sku;

    private static object ActiveServerIdentity(SelfrunApp app, ServerInstance server, string? platform) =>
        new
        {
            version = 1,
            app.Id,
            app.OrganizationId,
            app.Plan,
            app.PlanId,
            serverId = server.Id,
            server.ProviderAccountId,
            server.Provider,
            server.ProviderServerId,
            server.Region,
            platform
        };

    private static object SnapshotIdentity(SelfrunApp app, ImageBuildTargetSnapshotLineage lineage) =>
        new
        {
            version = 1,
            app.Id,
            app.OrganizationId,
            app.Plan,
            app.PlanId,
            serverId = lineage.ServerInstanceId,
            ProviderAccountId = lineage.ProviderAccountId,
            Provider = lineage.Provider,
            ProviderServerId = lineage.ProviderServerId,
            Region = lineage.Region,
            platform = lineage.Platform
        };
}
