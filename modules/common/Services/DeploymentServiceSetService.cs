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

    // Redispatch mutates a deployment in place, but the live service set must survive a failed attempt.
    public static async Task PreserveSuccessfulServiceSetAsync(SelfrunDbContext db, Deployment deployment, string appSlug, CancellationToken ct)
    {
        if (deployment.Status != DeploymentStatus.Succeeded || deployment.AssetReleaseId is not null) { return; }
        var artifactIds = deployment.Services.Where(s => s.ArtifactId != null).Select(s => s.ArtifactId!).Distinct().ToArray();
        var shas = await db.DeploymentArtifacts.Where(x => artifactIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Sha256, ct);
        deployment.LastSuccessfulServiceSetJson = JsonSerializer.Serialize(new SuccessfulServiceSet(
            deployment.CompletedAt ?? deployment.CreatedAt, deployment.Services.Select(s => ActiveRequest(s,
                s.ArtifactId is { } id ? shas.GetValueOrDefault(id) : null, appSlug)).ToArray()), JsonOptions);
    }

    internal sealed record SuccessfulServiceSet(DateTimeOffset SucceededAt, DeploymentServiceRequest[] Services);

    internal static SuccessfulServiceSet ReadSuccessfulServiceSet(string json) =>
        JsonSerializer.Deserialize<SuccessfulServiceSet>(json, JsonOptions)!;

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
            .Select(service => new { Service = service, ArtifactSha = service.Artifact!.Sha256,
                service.Deployment.CreatedAt, service.Deployment.CompletedAt })
            .ToListAsync(cancellationToken);

        var active = new Dictionary<string, DeploymentServiceRequest>(winners.Count, StringComparer.Ordinal);
        var ranks = new Dictionary<string, (DateTimeOffset SucceededAt, DateTimeOffset CreatedAt, string Id)>(StringComparer.Ordinal);
        void SetWinner(DeploymentServiceRequest service, DateTimeOffset succeededAt, DateTimeOffset createdAt, string id)
        {
            if (ranks.TryGetValue(service.Name, out var rank) && (succeededAt < rank.SucceededAt ||
                (succeededAt == rank.SucceededAt && (createdAt < rank.CreatedAt ||
                    (createdAt == rank.CreatedAt && StringComparer.Ordinal.Compare(id, rank.Id) <= 0)))))
            { return; }
            ranks[service.Name] = (succeededAt, createdAt, id);
            active[service.Name] = service;
        }

        foreach (var winner in winners)
        {
            SetWinner(ActiveRequest(winner.Service, winner.ArtifactSha, appSlug), winner.CompletedAt ?? winner.CreatedAt,
                winner.CreatedAt, winner.Service.DeploymentId);
        }
        var archives = await db.Deployments.AsNoTracking().Where(x => x.AppId == appId && x.LastSuccessfulServiceSetJson != null)
            .Select(x => new { x.Id, x.CreatedAt, x.LastSuccessfulServiceSetJson }).ToListAsync(cancellationToken);
        foreach (var archive in archives)
        {
            var set = ReadSuccessfulServiceSet(archive.LastSuccessfulServiceSetJson!);
            foreach (var service in set.Services)
            {
                SetWinner(service, set.SucceededAt, archive.CreatedAt, archive.Id);
            }
        }

        return active;
    }

    private static DeploymentServiceRequest ActiveRequest(DeploymentService service, string? artifactSha, string appSlug)
    {
        var request = ToRequest(service, artifactSha);
        if (!string.IsNullOrWhiteSpace(service.ArtifactId) &&
            service.Image?.StartsWith($"selfrun/{appSlug}-{service.Name}:", StringComparison.Ordinal) != true)
        {
            request = request with { Image = $"selfrun/{appSlug}-{service.Name}:{service.DeploymentId}".ToLowerInvariant() };
        }
        return request;
    }

    private static IQueryable<DeploymentService> SelectWinningServices(SelfrunDbContext db, string appId)
    {
        var succeeded = nameof(DeploymentStatus.Succeeded);
        // A successful redispatch becomes current when it completes, not when it was first created.
        // Rank keys only, with case-sensitive names and descending deployment ID as the final tie-breaker.
        if (db.Database.IsSqlite())
        {
            // Normalize text timestamps to UTC whole seconds before sorting on their fraction.
            // Passing the fraction to datetime() can round up into the next second.
            return db.DeploymentServices.FromSqlInterpolated($"""
                WITH releases AS (
                    SELECT id, created_at, coalesce(completed_at, created_at) AS released_at
                    FROM deployments
                    WHERE app_id = {appId} AND status = {succeeded} AND asset_release_id IS NULL
                )
                SELECT winner.* FROM (
                    SELECT s.id, ROW_NUMBER() OVER (
                        PARTITION BY s.name COLLATE BINARY
                        ORDER BY datetime(substr(d.released_at, 1, 19) ||
                            CASE WHEN substr(d.released_at, -6, 1) IN ('+', '-')
                                THEN substr(d.released_at, -6) ELSE 'Z' END) DESC,
                            CASE WHEN substr(d.released_at, 20, 1) = '.'
                                THEN CAST('0' || substr(d.released_at, 20) AS REAL) ELSE 0 END DESC,
                            datetime(substr(d.created_at, 1, 19) ||
                            CASE WHEN substr(d.created_at, -6, 1) IN ('+', '-')
                                THEN substr(d.created_at, -6) ELSE 'Z' END) DESC,
                            CASE WHEN substr(d.created_at, 20, 1) = '.'
                                THEN CAST('0' || substr(d.created_at, 20) AS REAL) ELSE 0 END DESC,
                            d.id COLLATE BINARY DESC) AS service_rank
                    FROM releases d JOIN deployment_services s ON s.deployment_id = d.id
                ) AS ranked JOIN deployment_services winner ON winner.id = ranked.id
                WHERE ranked.service_rank = 1
                """);
        }

        return db.DeploymentServices.FromSqlInterpolated($"""
            SELECT winner.* FROM (
                SELECT DISTINCT ON (s.name COLLATE "C") s.id
                FROM deployments d JOIN deployment_services s ON s.deployment_id = d.id
                WHERE d.app_id = {appId} AND d.status = {succeeded} AND d.asset_release_id IS NULL
                ORDER BY s.name COLLATE "C", coalesce(d.completed_at, d.created_at) DESC, d.created_at DESC, d.id COLLATE "C" DESC
            ) AS latest JOIN deployment_services winner ON winner.id = latest.id
            """);
    }

    public static DeploymentServiceRequest ToRequest(DeploymentService service) => ToRequest(service, null);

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
