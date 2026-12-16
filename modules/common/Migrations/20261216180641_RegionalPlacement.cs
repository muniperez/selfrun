using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Selfrun.Common.Migrations
{
    /// <inheritdoc />
    public partial class RegionalPlacement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "environment_placement_configurations",
                columns: table => new
                {
                    app_id = table.Column<string>(type: "text", nullable: false),
                    organization_id = table.Column<string>(type: "text", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_environment_placement_configurations", x => x.app_id);
                    table.UniqueConstraint("AK_environment_placement_configurations_app_id_organization_id", x => new { x.app_id, x.organization_id });
                    table.CheckConstraint("ck_environment_placement_revision", "revision > 0");
                    table.ForeignKey(
                        name: "FK_environment_placement_configurations_apps_organization_id_a~",
                        columns: x => new { x.organization_id, x.app_id },
                        principalTable: "apps",
                        principalColumns: new[] { "organization_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "environment_placements",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    app_id = table.Column<string>(type: "text", nullable: false),
                    organization_id = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    normalized_name = table.Column<string>(type: "text", nullable: false),
                    position = table.Column<int>(type: "integer", nullable: false),
                    desired_count = table.Column<int>(type: "integer", nullable: false),
                    active = table.Column<bool>(type: "boolean", nullable: false),
                    plan_id = table.Column<string>(type: "text", nullable: false),
                    plan_revision = table.Column<long>(type: "bigint", nullable: false),
                    provider_account_id = table.Column<string>(type: "text", nullable: false),
                    provider_type = table.Column<string>(type: "text", nullable: false),
                    region = table.Column<string>(type: "text", nullable: false),
                    sku = table.Column<string>(type: "text", nullable: false),
                    image = table.Column<string>(type: "text", nullable: true),
                    build_platform = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_environment_placements", x => x.id);
                    table.UniqueConstraint("AK_environment_placements_id_app_id_organization_id", x => new { x.id, x.app_id, x.organization_id });
                    table.CheckConstraint("ck_environment_placement_count", "desired_count > 0");
                    table.ForeignKey(
                        name: "FK_environment_placements_environment_placement_configurations~",
                        columns: x => new { x.app_id, x.organization_id },
                        principalTable: "environment_placement_configurations",
                        principalColumns: new[] { "app_id", "organization_id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "environment_targets",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    app_id = table.Column<string>(type: "text", nullable: false),
                    organization_id = table.Column<string>(type: "text", nullable: false),
                    placement_id = table.Column<string>(type: "text", nullable: false),
                    ordinal = table.Column<int>(type: "integer", nullable: false),
                    desired = table.Column<bool>(type: "boolean", nullable: false),
                    server_instance_id = table.Column<string>(type: "text", nullable: true),
                    serving_deployment_id = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    health = table.Column<string>(type: "text", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_environment_targets", x => x.id);
                    table.UniqueConstraint("AK_environment_targets_id_placement_id_app_id_organization_id", x => new { x.id, x.placement_id, x.app_id, x.organization_id });
                    table.CheckConstraint("ck_environment_target_ordinal", "ordinal > 0");
                    table.ForeignKey(
                        name: "FK_environment_targets_environment_placements_placement_id_app~",
                        columns: x => new { x.placement_id, x.app_id, x.organization_id },
                        principalTable: "environment_placements",
                        principalColumns: new[] { "id", "app_id", "organization_id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "deployment_targets",
                columns: table => new
                {
                    deployment_id = table.Column<string>(type: "text", nullable: false),
                    target_id = table.Column<string>(type: "text", nullable: false),
                    app_id = table.Column<string>(type: "text", nullable: false),
                    organization_id = table.Column<string>(type: "text", nullable: false),
                    placement_id = table.Column<string>(type: "text", nullable: false),
                    placement_revision = table.Column<long>(type: "bigint", nullable: false),
                    placement_name = table.Column<string>(type: "text", nullable: false),
                    placement_position = table.Column<int>(type: "integer", nullable: false),
                    desired_count = table.Column<int>(type: "integer", nullable: false),
                    target_ordinal = table.Column<int>(type: "integer", nullable: false),
                    plan_id = table.Column<string>(type: "text", nullable: false),
                    plan_revision = table.Column<long>(type: "bigint", nullable: false),
                    provider_account_id = table.Column<string>(type: "text", nullable: false),
                    provider_type = table.Column<string>(type: "text", nullable: false),
                    region = table.Column<string>(type: "text", nullable: false),
                    sku = table.Column<string>(type: "text", nullable: false),
                    image = table.Column<string>(type: "text", nullable: true),
                    build_platform = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    failure_code = table.Column<string>(type: "text", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_deployment_targets", x => new { x.deployment_id, x.target_id });
                    table.CheckConstraint("ck_deployment_target_snapshot", "placement_revision > 0 AND plan_revision > 0 AND desired_count > 0 AND target_ordinal > 0");
                    table.ForeignKey(
                        name: "FK_deployment_targets_deployments_deployment_id",
                        column: x => x.deployment_id,
                        principalTable: "deployments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_deployment_targets_environment_targets_target_id_placement_~",
                        columns: x => new { x.target_id, x.placement_id, x.app_id, x.organization_id },
                        principalTable: "environment_targets",
                        principalColumns: new[] { "id", "placement_id", "app_id", "organization_id" });
                });

            migrationBuilder.CreateIndex(
                name: "IX_deployment_targets_target_id_placement_id_app_id_organizati~",
                table: "deployment_targets",
                columns: new[] { "target_id", "placement_id", "app_id", "organization_id" });

            migrationBuilder.CreateIndex(
                name: "IX_environment_placement_configurations_organization_id_app_id",
                table: "environment_placement_configurations",
                columns: new[] { "organization_id", "app_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_environment_placements_app_id_normalized_name",
                table: "environment_placements",
                columns: new[] { "app_id", "normalized_name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_environment_placements_app_id_organization_id",
                table: "environment_placements",
                columns: new[] { "app_id", "organization_id" });

            migrationBuilder.CreateIndex(
                name: "IX_environment_targets_app_id_desired",
                table: "environment_targets",
                columns: new[] { "app_id", "desired" });

            migrationBuilder.CreateIndex(
                name: "IX_environment_targets_placement_id_app_id_organization_id",
                table: "environment_targets",
                columns: new[] { "placement_id", "app_id", "organization_id" });

            migrationBuilder.CreateIndex(
                name: "IX_environment_targets_placement_id_ordinal",
                table: "environment_targets",
                columns: new[] { "placement_id", "ordinal" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_environment_targets_server_instance_id",
                table: "environment_targets",
                column: "server_instance_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "deployment_targets");

            migrationBuilder.DropTable(
                name: "environment_targets");

            migrationBuilder.DropTable(
                name: "environment_placements");

            migrationBuilder.DropTable(
                name: "environment_placement_configurations");
        }
    }
}
