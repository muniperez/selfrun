using Microsoft.EntityFrameworkCore;
using Selfrun.Common.Data;

namespace Selfrun.Common.Services;

public static class RuntimeSnapshotRetention
{
    private const int BatchSize = 5_000;

    public static async Task<long> PruneAsync(SelfrunDbContext db, CancellationToken cancellationToken)
    {
        const string nextServer = """SELECT runtime_server_id AS "Value" FROM runtime_status_snapshots """;
        const string firstResult = " ORDER BY runtime_server_id LIMIT 1";
        var (observed, received) = db.Database.IsSqlite()
            ? (RuntimeSnapshotOrdering.SqliteObserved, RuntimeSnapshotOrdering.SqliteReceived)
            : (RuntimeSnapshotOrdering.PostgresObserved, RuntimeSnapshotOrdering.PostgresReceived);

        // Select both winners and delete in the same statement. An ingest that
        // races a batch can add a new winner, but the batch cannot delete it.
        var delete = $$"""
            DELETE FROM runtime_status_snapshots WHERE id IN (
                SELECT id FROM runtime_status_snapshots WHERE runtime_server_id = {0}
                  AND id <> (SELECT id FROM runtime_status_snapshots WHERE runtime_server_id = {0}
                             ORDER BY {{observed}} LIMIT 1)
                  AND id <> (SELECT id FROM runtime_status_snapshots WHERE runtime_server_id = {0}
                             ORDER BY {{received}} LIMIT 1)
                ORDER BY {{observed}} LIMIT {1}
            )
            """;

        // Seek over keys in the snapshot index rather than scanning history or
        // relying on the server table: retired servers can still have snapshots.
        string? server = null;
        long total = 0;
        while (true)
        {
            var servers = server is null
                ? db.Database.SqlQueryRaw<string>(nextServer + firstResult)
                : db.Database.SqlQueryRaw<string>(nextServer + " WHERE runtime_server_id > {0}" + firstResult, server);
            server = await servers.FirstOrDefaultAsync(cancellationToken);
            if (server is null) return total;

            int deleted;
            do
            {
                deleted = await db.Database.ExecuteSqlRawAsync(delete, [server, BatchSize], cancellationToken);
                total += deleted;
            } while (deleted == BatchSize);
        }
    }
}
