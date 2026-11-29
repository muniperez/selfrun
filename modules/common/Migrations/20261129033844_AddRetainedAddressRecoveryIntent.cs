using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Selfrun.Common.Migrations
{
    /// <inheritdoc />
    public partial class AddRetainedAddressRecoveryIntent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "allocation_intent_id",
                table: "environment_retained_addresses",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "last_error_code",
                table: "environment_retained_addresses",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "last_error_message",
                table: "environment_retained_addresses",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "allocation_intent_id",
                table: "environment_retained_addresses");

            migrationBuilder.DropColumn(
                name: "last_error_code",
                table: "environment_retained_addresses");

            migrationBuilder.DropColumn(
                name: "last_error_message",
                table: "environment_retained_addresses");
        }
    }
}
