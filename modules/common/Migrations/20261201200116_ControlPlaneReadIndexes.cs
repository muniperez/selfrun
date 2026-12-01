using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Selfrun.Common.Migrations
{
    /// <inheritdoc />
    public partial class ControlPlaneReadIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_runtime_status_snapshots_server_observed",
                table: "runtime_status_snapshots",
                columns: new[] { "runtime_server_id", "observed_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_runtime_status_snapshots_server_received",
                table: "runtime_status_snapshots",
                columns: new[] { "runtime_server_id", "received_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_environment_power_operations_display_history",
                table: "environment_power_operations",
                columns: new[] { "organization_id", "environment_id", "updated_at", "created_at", "id" },
                descending: new[] { false, false, true, true, true })
                .Annotation("Relational:Collation", new[] { null, null, null, null, "C" });

            migrationBuilder.DropIndex(
                name: "IX_environment_power_operations_organization_id_environment_id",
                table: "environment_power_operations");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_runtime_status_snapshots_server_observed",
                table: "runtime_status_snapshots");

            migrationBuilder.DropIndex(
                name: "ix_runtime_status_snapshots_server_received",
                table: "runtime_status_snapshots");

            migrationBuilder.DropIndex(
                name: "ix_environment_power_operations_display_history",
                table: "environment_power_operations");

            migrationBuilder.CreateIndex(
                name: "IX_environment_power_operations_organization_id_environment_id",
                table: "environment_power_operations",
                columns: new[] { "organization_id", "environment_id" });
        }
    }
}
