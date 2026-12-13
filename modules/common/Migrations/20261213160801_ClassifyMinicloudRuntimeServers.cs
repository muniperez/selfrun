using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Selfrun.Common.Migrations
{
    /// <summary>
    /// Marks servers that an earlier Selfrun version renamed from their Minicloud identity as Minicloud runtime
    /// servers. The rename left their Minicloud runtime layout in place, so sleep must refuse them; the
    /// <c>environment.server_adoption_requested</c> audit is the only remaining record of their origin.
    /// </summary>
    public partial class ClassifyMinicloudRuntimeServers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // CASE keeps the JSON cast limited to adoption audits, whose details are always JSON objects.
            migrationBuilder.Sql("""
                UPDATE server_instances AS server
                SET provider_identity_status = 'minicloud_runtime',
                    provider_identity_checked_at = now()
                WHERE EXISTS (
                    SELECT 1 FROM audit_events audit
                    WHERE audit.action = 'environment.server_adoption_requested'
                      AND audit.app_id = server.app_id
                      AND audit.organization_id = server.organization_id
                      AND CASE WHEN audit.action = 'environment.server_adoption_requested'
                               THEN audit.details::jsonb ->> 'providerServerId' END = server.provider_server_id
                      AND CASE WHEN audit.action = 'environment.server_adoption_requested'
                               THEN audit.details::jsonb ->> 'providerAccountId' END = server.provider_account_id);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE server_instances
                SET provider_identity_status = NULL, provider_identity_checked_at = NULL
                WHERE provider_identity_status = 'minicloud_runtime';
                """);
        }
    }
}
