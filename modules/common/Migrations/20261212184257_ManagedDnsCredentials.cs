using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Selfrun.Common.Migrations
{
    /// <inheritdoc />
    public partial class ManagedDnsCredentials : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "managed_dns_credentials",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    zone_id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    zone_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    credential_store_provider = table.Column<string>(type: "text", nullable: false),
                    credential_path = table.Column<string>(type: "text", nullable: false),
                    credential_version = table.Column<string>(type: "text", nullable: true),
                    credential_generation = table.Column<string>(type: "text", nullable: false),
                    validation_status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    last_validated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_managed_dns_credentials", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_managed_dns_credentials_provider",
                table: "managed_dns_credentials",
                column: "provider",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "managed_dns_credentials");
        }
    }
}
