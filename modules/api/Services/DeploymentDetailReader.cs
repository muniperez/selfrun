using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Data;
using Selfrun.Common.Models;

namespace Selfrun.Api.Services;

internal static class DeploymentDetailReader
{
    private const int DeploymentLimit = 1000;
    private const int RuntimeLimit = 2000;
    private const int RuntimeTail = 500;
    private static readonly TimeSpan RuntimeOverlap = TimeSpan.FromMinutes(2);

    public static Task<List<DeploymentEvent>> ReadEventsAsync(
        SelfrunDbContext db, string deploymentId, DateTimeOffset? since, string? afterId, int? limit, CancellationToken ct) =>
        ReadDeploymentRowsAsync(db, db.DeploymentEvents, "deployment_events", deploymentId, since, afterId, limit, ct);

    public static Task<List<DeploymentLog>> ReadLogsAsync(
        SelfrunDbContext db, string deploymentId, DateTimeOffset? since, string? afterId, int? limit, CancellationToken ct) =>
        ReadDeploymentRowsAsync(db, db.DeploymentLogs, "deployment_logs", deploymentId, since, afterId, limit, ct);

    private static Task<List<T>> ReadDeploymentRowsAsync<T>(
        SelfrunDbContext db, DbSet<T> rows, string table, string deploymentId, DateTimeOffset? since, string? afterId,
        int? limit, CancellationToken ct) where T : class
    {
        var (time, id) = SortKeys(db, "created_at");
        var sql = $"SELECT * FROM {table} WHERE deployment_id = {{0}}";
        if (since is null)
        {
            var full = $"{sql} ORDER BY {time}, {id}";
            return rows.FromSqlRaw(full, deploymentId).AsNoTracking().ToListAsync(ct);
        }

        var lower = ToParameter(db, since.Value);
        var cap = Math.Clamp(limit ?? DeploymentLimit, 1, DeploymentLimit);
        // A continuation is only for walking one poll's capped result, not for resuming the next poll.
        var page = afterId is null
            ? $"{sql} AND {time} >= {{1}} ORDER BY {time}, {id} LIMIT {{2}}"
            : $"{sql} AND ({time}, {id}) > ({{1}}, {{2}}) ORDER BY {time}, {id} LIMIT {{3}}";
        object[] parameters = afterId is null ? [deploymentId, lower, cap] : [deploymentId, lower, afterId, cap];
        return rows.FromSqlRaw(page, parameters).AsNoTracking().ToListAsync(ct);
    }

    public static Task<List<RuntimeLogRecord>> ReadRuntimeLogsAsync(
        SelfrunDbContext db, Deployment deployment, DateTimeOffset? runtimeSince, int? limit, CancellationToken ct)
    {
        var from = deployment.CreatedAt.AddMinutes(-5);
        var through = (deployment.CompletedAt ?? DateTimeOffset.UtcNow).Add(RuntimeOverlap);
        var cap = RuntimeTail;
        if (runtimeSince is { } cursor)
        {
            var utcCursor = cursor.ToUniversalTime();
            if (utcCursor >= DateTimeOffset.MinValue.Add(RuntimeOverlap) && utcCursor - RuntimeOverlap > from)
                from = utcCursor - RuntimeOverlap;
            cap = Math.Clamp(limit ?? RuntimeLimit, 1, RuntimeLimit);
        }

        var (time, id) = SortKeys(db, "observed_at");
        var sql = $$"""
            SELECT * FROM runtime_log_records
            WHERE app_id = {0} AND {{time}} >= {1} AND {{time}} <= {2}
            ORDER BY {{time}} DESC, {{id}} DESC
            LIMIT {3}
            """;
        return db.RuntimeLogRecords.FromSqlRaw(sql, deployment.AppId, ToParameter(db, from), ToParameter(db, through), cap)
            .AsNoTracking().ToListAsync(ct);
    }

    private static object ToParameter(SelfrunDbContext db, DateTimeOffset value) =>
        db.Database.IsSqlite() ? (value - DateTimeOffset.UnixEpoch).Ticks : value.ToUniversalTime();

    private static (string Time, string Id) SortKeys(SelfrunDbContext db, string column) =>
        db.Database.IsSqlite()
            // As in RuntimeLogRetention, apply the UTC offset without SQLite's fractional-second rounding.
            ? ($"""
                (unixepoch(substr({column}, 1, 19) || substr({column}, -6)) * 10000000 +
                    CASE WHEN substr({column}, 20, 1) = '.' THEN
                        CAST(substr(substr({column}, 21, length({column}) - 26) || '0000000', 1, 7) AS INTEGER)
                    ELSE 0 END)
                """, "id COLLATE BINARY")
            : (column, "id COLLATE \"C\"");
}
