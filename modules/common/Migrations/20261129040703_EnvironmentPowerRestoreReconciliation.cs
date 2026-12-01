using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Selfrun.Common.Migrations
{
    /// <inheritdoc />
    public partial class EnvironmentPowerRestoreReconciliation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "restore_dispatch_state",
                table: "environment_power_operations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "restore_dispatched_at",
                table: "environment_power_operations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "restore_provider_server_id",
                table: "environment_power_operations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "restore_reconcile_after",
                table: "environment_power_operations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_environment_power_restore_dispatch_state",
                table: "environment_power_operations",
                sql: "restore_dispatch_state IS NULL OR restore_dispatch_state IN ('dispatching', 'ambiguous', 'acknowledged', 'rejected')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_environment_power_restore_dispatch_state",
                table: "environment_power_operations");

            migrationBuilder.DropColumn(
                name: "restore_dispatch_state",
                table: "environment_power_operations");

            migrationBuilder.DropColumn(
                name: "restore_dispatched_at",
                table: "environment_power_operations");

            migrationBuilder.DropColumn(
                name: "restore_provider_server_id",
                table: "environment_power_operations");

            migrationBuilder.DropColumn(
                name: "restore_reconcile_after",
                table: "environment_power_operations");
        }
    }
}
