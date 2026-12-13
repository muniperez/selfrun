using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Data;

namespace Selfrun.Common.Services;

public static class RuntimeLogRetention
{
    // SQLite stores DateTimeOffset as local time text with a signed HH:mm offset and
    // zero to seven fractional digits. Strip the fraction before applying the offset:
    // SQLite's date functions otherwise round to milliseconds, even across a second.
    private const string SqliteObservedTicks = """
        (unixepoch(substr(observed_at, 1, 19) || substr(observed_at, -6)) * 10000000 +
            CASE WHEN substr(observed_at, 20, 1) = '.' THEN
                CAST(substr(substr(observed_at, 21, length(observed_at) - 26) || '0000000', 1, 7) AS INTEGER)
            ELSE 0 END)
        """;

    public static Task<int> DeleteExpiredAsync(
        SelfrunDbContext db, DateTimeOffset cutoff, string? appId, CancellationToken cancellationToken)
    {
        if (!db.Database.IsSqlite())
        {
            var expired = db.RuntimeLogRecords.Where(record => record.ObservedAt < cutoff);
            if (appId is not null) expired = expired.Where(record => record.AppId == appId);
            return expired.ExecuteDeleteAsync(cancellationToken);
        }

        var cutoffTicks = (cutoff - DateTimeOffset.UnixEpoch).Ticks;
        const string sql = "DELETE FROM runtime_log_records WHERE " + SqliteObservedTicks + " < {0}";
        const string appSql = sql + " AND app_id = {1}";
        return appId is null
            ? db.Database.ExecuteSqlRawAsync(sql, [cutoffTicks], cancellationToken)
            : db.Database.ExecuteSqlRawAsync(appSql, [cutoffTicks, appId], cancellationToken);
    }

    public static async Task DeleteOverflowAsync(SelfrunDbContext db, string appId, CancellationToken cancellationToken)
    {
        // The old timestamp-only sort did not define a cross-provider tie order.
        // Keep the larger ID (ordinal for generated ASCII IDs) when instants are equal.
        var (order, clampAtZero) = db.Database.IsSqlite()
            ? (SqliteObservedTicks + ", id COLLATE BINARY", "max")
            : ("observed_at, id COLLATE \"C\"", "greatest");
        // Count at most cap + batch via the app index. With no overflow LIMIT is
        // zero; otherwise the database only needs the oldest rows in this batch.
        var sql = $$"""
            DELETE FROM runtime_log_records WHERE id IN (
                SELECT id FROM runtime_log_records WHERE app_id = {0}
                ORDER BY {{order}}
                LIMIT (SELECT {{clampAtZero}}(0, COUNT(*) - {1}) FROM (
                    SELECT 1 FROM runtime_log_records WHERE app_id = {0} LIMIT {2}
                ) AS counted)
            )
            """;

        // Drain any backlog in bounded statements. This is a pre-insert cap: each
        // batch that has pruned but not yet inserted may add up to MaxBatchRecords.
        var countLimit = RuntimeIngestionLimits.PerAppRetentionRows + RuntimeIngestionLimits.MaxBatchRecords;
        while (await db.Database.ExecuteSqlRawAsync(sql,
                   [appId, RuntimeIngestionLimits.PerAppRetentionRows, countLimit],
                   cancellationToken) == RuntimeIngestionLimits.MaxBatchRecords)
        {
        }
    }
}
