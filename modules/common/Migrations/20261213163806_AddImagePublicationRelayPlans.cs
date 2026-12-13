using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Selfrun.Common.Migrations
{
    /// <inheritdoc />
    public partial class AddImagePublicationRelayPlans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "image_publication_relay_plans",
                columns: table => new
                {
                    publication_id = table.Column<string>(type: "text", nullable: false),
                    manifest_bytes = table.Column<byte[]>(type: "bytea", nullable: false),
                    expected_manifest_digest = table.Column<string>(type: "text", nullable: false),
                    manifest_size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    manifest_import_state = table.Column<string>(type: "text", nullable: false),
                    config_bytes = table.Column<byte[]>(type: "bytea", nullable: false),
                    config_digest = table.Column<string>(type: "text", nullable: false),
                    config_size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    config_media_type = table.Column<string>(type: "text", nullable: false),
                    config_import_state = table.Column<string>(type: "text", nullable: false),
                    total_size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    reserved_bytes = table.Column<long>(type: "bigint", nullable: false),
                    charged_bytes = table.Column<long>(type: "bigint", nullable: false),
                    object_prefix = table.Column<string>(type: "text", nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    sealed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    lease_token = table.Column<string>(type: "text", nullable: true),
                    lease_owner = table.Column<string>(type: "text", nullable: true),
                    lease_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    attempt_count = table.Column<int>(type: "integer", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_image_publication_relay_plans", x => x.publication_id);
                    table.ForeignKey(
                        name: "FK_image_publication_relay_plans_image_publications_publicatio~",
                        column: x => x.publication_id,
                        principalTable: "image_publications",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "image_publication_relay_blobs",
                columns: table => new
                {
                    publication_id = table.Column<string>(type: "text", nullable: false),
                    digest = table.Column<string>(type: "text", nullable: false),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    media_type = table.Column<string>(type: "text", nullable: false),
                    object_key = table.Column<string>(type: "text", nullable: true),
                    upload_id = table.Column<string>(type: "text", nullable: true),
                    multipart_completed = table.Column<bool>(type: "boolean", nullable: false),
                    import_state = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_image_publication_relay_blobs", x => new { x.publication_id, x.digest });
                    table.ForeignKey(
                        name: "FK_image_publication_relay_blobs_image_publication_relay_plans~",
                        column: x => x.publication_id,
                        principalTable: "image_publication_relay_plans",
                        principalColumn: "publication_id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_image_publication_relay_plans_state_lease_expires_at_create~",
                table: "image_publication_relay_plans",
                columns: new[] { "state", "lease_expires_at", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "image_publication_relay_blobs");

            migrationBuilder.DropTable(
                name: "image_publication_relay_plans");
        }
    }
}
