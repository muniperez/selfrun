using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Selfrun.Common.Migrations
{
    /// <inheritdoc />
    public partial class RuntimeSnapshotIndexes : Migration
    {
        private const string Observed = "ix_runtime_status_snapshots_server_observed";
        private const string Received = "ix_runtime_status_snapshots_server_received";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            CreateIndex(migrationBuilder, Observed, "observed_at");
            CreateIndex(migrationBuilder, Received, "received_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($"DROP INDEX CONCURRENTLY IF EXISTS {Received}", suppressTransaction: true);
            migrationBuilder.Sql($"DROP INDEX CONCURRENTLY IF EXISTS {Observed}", suppressTransaction: true);
        }

        private static void CreateIndex(MigrationBuilder migrationBuilder, string name, string timestamp)
        {
            // IF NOT EXISTS also accepts invalid indexes. Repair those separately:
            // a conditional concurrent drop cannot run inside a DO block.
            migrationBuilder.Sql($$"""
                DO $$
                BEGIN
                    IF EXISTS (
                        SELECT 1 FROM pg_catalog.pg_index
                        WHERE indexrelid = pg_catalog.to_regclass('{{name}}')
                          AND indrelid = 'runtime_status_snapshots'::regclass
                          AND NOT indisvalid
                    ) THEN
                        SET LOCAL lock_timeout = '2s';
                        DROP INDEX {{name}};
                    END IF;
                END $$;
                """, suppressTransaction: true);

            migrationBuilder.Sql($"""
                CREATE INDEX CONCURRENTLY IF NOT EXISTS {name}
                    ON runtime_status_snapshots (runtime_server_id, {timestamp} DESC, id DESC)
                """, suppressTransaction: true);
        }
    }
}
