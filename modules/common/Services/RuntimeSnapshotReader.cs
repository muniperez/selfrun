using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Data;
using Selfrun.Common.Models;

namespace Selfrun.Common.Services;

public sealed class RuntimeSnapshotReader(SelfrunDbContext db)
{
    // SQLite's DateTimeOffset text includes an offset. Normalize whole seconds first:
    // datetime() can round across a second boundary if given the fractional part.
    private const string SqliteObservedOrder = """
        datetime(substr(s.observed_at, 1, 19) || substr(s.observed_at, -6)) DESC,
        CAST(substr(s.observed_at, 20, length(s.observed_at) - 25) AS REAL) DESC, s.id DESC
        """;

    private const string SqliteReceivedOrder = """
        datetime(substr(s.received_at, 1, 19) || substr(s.received_at, -6)) DESC,
        CAST(substr(s.received_at, 20, length(s.received_at) - 25) AS REAL) DESC, s.id DESC
        """;

    public async Task<List<RuntimeStatusSnapshot>> LatestObservedByServerAsync(string[] serverIds, CancellationToken ct)
    {
        if (serverIds.Length == 0) return [];

        var snapshots = db.Database.IsSqlite()
            ? db.RuntimeStatusSnapshots.FromSqlRaw(
                """
                SELECT s.* FROM (
                    SELECT s.id, ROW_NUMBER() OVER (PARTITION BY s.runtime_server_id ORDER BY
                """ + " " + SqliteObservedOrder + """
                    ) AS position
                    FROM runtime_status_snapshots s
                    WHERE s.runtime_server_id IN (SELECT value FROM json_each({0}))
                ) ranked JOIN runtime_status_snapshots s ON s.id = ranked.id
                WHERE ranked.position = 1
                """, JsonSerializer.Serialize(serverIds))
            : db.RuntimeStatusSnapshots.FromSqlInterpolated($"""
                SELECT s.* FROM (
                    SELECT DISTINCT ON (runtime_server_id) id
                    FROM runtime_status_snapshots
                    WHERE runtime_server_id = ANY ({serverIds})
                    ORDER BY runtime_server_id, observed_at DESC, id DESC
                ) latest JOIN runtime_status_snapshots s ON s.id = latest.id
                """);

        return await snapshots.AsNoTracking().ToListAsync(ct);
    }

    public Task<RuntimeStatusSnapshot?> LatestObservedAsync(string serverId, CancellationToken ct) =>
        db.Database.IsSqlite()
            ? db.RuntimeStatusSnapshots.FromSqlRaw(
                "SELECT s.* FROM runtime_status_snapshots s WHERE s.runtime_server_id = {0} ORDER BY "
                + SqliteObservedOrder + " LIMIT 1", serverId).AsNoTracking().FirstOrDefaultAsync(ct)
            : db.RuntimeStatusSnapshots.AsNoTracking().Where(s => s.RuntimeServerId == serverId)
                .OrderByDescending(s => s.ObservedAt).ThenByDescending(s => s.Id).FirstOrDefaultAsync(ct);

    public Task<RuntimeStatusSnapshot?> LatestReceivedAsync(string appId, CancellationToken ct) =>
        db.Database.IsSqlite()
            ? db.RuntimeStatusSnapshots.FromSqlRaw(
                "SELECT s.* FROM runtime_status_snapshots s WHERE s.app_id = {0} ORDER BY "
                + SqliteReceivedOrder + " LIMIT 1", appId).AsNoTracking().FirstOrDefaultAsync(ct)
            : db.RuntimeStatusSnapshots.AsNoTracking().Where(s => s.AppId == appId)
                .OrderByDescending(s => s.ReceivedAt).ThenByDescending(s => s.Id).FirstOrDefaultAsync(ct);
}
