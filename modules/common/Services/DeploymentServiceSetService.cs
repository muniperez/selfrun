using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Data;
using Selfrun.Common.Contracts;
using Selfrun.Common.Models;

namespace Selfrun.Common.Services;

public sealed class DeploymentServiceSetService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<DeploymentServiceRequest>> BuildMergedServicesAsync(
        SelfrunDbContext db,
        string appId,
        IReadOnlyList<DeploymentServiceRequest> requestedServices,
        CancellationToken cancellationToken)
    {
        var active = await BuildActiveServicesByNameAsync(db, appId, cancellationToken);
        foreach (var service in requestedServices)
        {
            active[service.Name] = service;
        }

        return active.Values
            .OrderByDescending(x => x.Public)
            .ThenBy(x => x.Path, StringComparer.Ordinal)
            .ThenBy(x => x.Name, StringComparer.Ordinal)
            .ToArray();
    }

    public Task<IReadOnlyList<DeploymentServiceRequest>> BuildMergedServicesAsync(
        SelfrunDbContext db,
        string appId,
        IReadOnlyList<DeploymentService> requestedServices,
        CancellationToken cancellationToken) =>
        BuildMergedServicesAsync(db, appId,
            requestedServices.Select(x => ToRequest(x, x.Artifact?.Sha256)).ToArray(), cancellationToken);

    public async Task<IReadOnlyList<DeploymentServiceRequest>> BuildActiveServicesAsync(
        SelfrunDbContext db,
        string appId,
        CancellationToken cancellationToken)
    {
        var active = await BuildActiveServicesByNameAsync(db, appId, cancellationToken);
        return active.Values
            .OrderByDescending(x => x.Public)
            .ThenBy(x => x.Path, StringComparer.Ordinal)
            .ThenBy(x => x.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private static async Task<Dictionary<string, DeploymentServiceRequest>> BuildActiveServicesByNameAsync(
        SelfrunDbContext db,
        string appId,
        CancellationToken cancellationToken)
    {
        var appSlug = await db.Apps.AsNoTracking()
            .Where(x => x.Id == appId)
            .Select(x => x.Slug)
            .SingleAsync(cancellationToken);
        var winners = await SelectWinningServices(db, appId)
            .AsNoTracking()
            .Select(service => new { Service = service, ArtifactSha = service.Artifact!.Sha256 })
            .ToListAsync(cancellationToken);

        var active = new Dictionary<string, DeploymentServiceRequest>(winners.Count, StringComparer.Ordinal);
        foreach (var winner in winners)
        {
            var service = winner.Service;
            var request = ToRequest(service, winner.ArtifactSha);
            if (!string.IsNullOrWhiteSpace(service.ArtifactId) &&
                service.Image?.StartsWith($"selfrun/{appSlug}-{service.Name}:", StringComparison.Ordinal) != true)
            {
                request = request with { Image = $"selfrun/{appSlug}-{service.Name}:{service.DeploymentId}".ToLowerInvariant() };
            }
            active.Add(service.Name, request);
        }

        return active;
    }

    private static IQueryable<DeploymentService> SelectWinningServices(SelfrunDbContext db, string appId)
    {
        var succeeded = nameof(DeploymentStatus.Succeeded);
        // Rank keys only, with case-sensitive names and descending deployment ID as the tie-breaker.
        if (db.Database.IsSqlite())
        {
            // Normalize text timestamps to UTC whole seconds before sorting on their fraction.
            // Passing the fraction to datetime() can round up into the next second.
            return db.DeploymentServices.FromSqlInterpolated($"""
                SELECT winner.* FROM (
                    SELECT s.id, ROW_NUMBER() OVER (
                        PARTITION BY s.name COLLATE BINARY
                        ORDER BY datetime(substr(d.created_at, 1, 19) ||
                            CASE WHEN substr(d.created_at, -6, 1) IN ('+', '-')
                                THEN substr(d.created_at, -6) ELSE 'Z' END) DESC,
                            CASE WHEN substr(d.created_at, 20, 1) = '.'
                                THEN CAST('0' || substr(d.created_at, 20) AS REAL) ELSE 0 END DESC,
                            d.id COLLATE BINARY DESC) AS service_rank
                    FROM deployments d JOIN deployment_services s ON s.deployment_id = d.id
                    WHERE d.app_id = {appId} AND d.status = {succeeded} AND d.asset_release_id IS NULL
                ) AS ranked JOIN deployment_services winner ON winner.id = ranked.id
                WHERE ranked.service_rank = 1
                """);
        }

        return db.DeploymentServices.FromSqlInterpolated($"""
            SELECT winner.* FROM (
                SELECT DISTINCT ON (s.name COLLATE "C") s.id
                FROM deployments d JOIN deployment_services s ON s.deployment_id = d.id
                WHERE d.app_id = {appId} AND d.status = {succeeded} AND d.asset_release_id IS NULL
                ORDER BY s.name COLLATE "C", d.created_at DESC, d.id COLLATE "C" DESC
            ) AS latest JOIN deployment_services winner ON winner.id = latest.id
            """);
    }

    private static DeploymentServiceRequest ToRequest(DeploymentService service, string? artifactSha) =>
        new(
            service.Name,
            service.Image,
            service.Port,
            service.Public,
            service.Path,
            service.HealthPath,
            DeserializeEnv(service.EnvJson),
            DeserializeEnv(service.SecretEnvJson),
            service.ArtifactId,
            service.Sha256 ?? artifactSha,
            service.AssetMountsJson is null ? null : JsonSerializer.Deserialize<Dictionary<string, AssetMountRequest>>(service.AssetMountsJson, JsonOptions),
            service.ImagePublicationId, StorageMounts.Read(service.StorageJson), service.Workload);

    private static IReadOnlyDictionary<string, string>? DeserializeEnv(string? envJson)
    {
        if (string.IsNullOrWhiteSpace(envJson))
        {
            return null;
        }

        return JsonSerializer.Deserialize<Dictionary<string, string>>(envJson, JsonOptions);
    }
}
