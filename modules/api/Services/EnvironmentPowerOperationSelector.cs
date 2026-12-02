using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Data;
using Selfrun.Common.Models;

namespace Selfrun.Api.Services;

internal static class EnvironmentPowerOperationSelector
{
    // Keep the wake predicate aligned with the partial unique index. It guarantees at
    // most one active wake, and COALESCE only visits history when there isn't one.
    private const string Selection = $$"""
        SELECT * FROM environment_power_operations
        WHERE id = COALESCE(
            (SELECT id FROM environment_power_operations
             WHERE organization_id = {0} AND environment_id = {1} AND kind = 'wake'
               AND status NOT IN ('{{EnvironmentPowerOperationStatuses.Completed}}', '{{EnvironmentPowerOperationStatuses.Failed}}', '{{EnvironmentPowerOperationStatuses.Cancelled}}')
             LIMIT 1),
            (SELECT id FROM environment_power_operations
             WHERE organization_id = {0} AND environment_id = {1}
             ORDER BY
        """;

    // Strip the fraction before normalizing the UTC second: SQLite's date functions
    // round fractional input. Compare all seven tick digits separately.
    private const string SqliteOrdering = """
        unixepoch(substr(updated_at, 1, 19) || substr(updated_at, -6)) DESC,
        CASE WHEN substr(updated_at, 20, 1) = '.' THEN CAST('0.' || substr(updated_at, 21, 7) AS REAL) ELSE 0 END DESC,
        unixepoch(substr(created_at, 1, 19) || substr(created_at, -6)) DESC,
        CASE WHEN substr(created_at, 20, 1) = '.' THEN CAST('0.' || substr(created_at, 21, 7) AS REAL) ELSE 0 END DESC,
        id COLLATE BINARY DESC
        """;

    // Binary/C collation preserves ordinal ordering for generated ASCII operation IDs.
    private const string PostgresOrdering = """updated_at DESC, created_at DESC, id COLLATE "C" DESC""";

    private const string SqliteQuery = Selection + "\n" + SqliteOrdering + " LIMIT 1))";
    private const string PostgresQuery = Selection + "\n" + PostgresOrdering + " LIMIT 1))";

    public static Task<EnvironmentPowerOperation?> ReadAsync(
        SelfrunDbContext db, string organizationId, string environmentId, CancellationToken ct) =>
        db.EnvironmentPowerOperations
            .FromSqlRaw(db.Database.IsSqlite() ? SqliteQuery : PostgresQuery, organizationId, environmentId)
            .AsNoTracking()
            .FirstOrDefaultAsync(ct);
}
