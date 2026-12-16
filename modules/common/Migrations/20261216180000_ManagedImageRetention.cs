using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Selfrun.Common.Data;

namespace Selfrun.Common.Migrations;

[DbContext(typeof(SelfrunDbContext))]
[Migration("20261216180000_ManagedImageRetention")]
public sealed class ManagedImageRetention : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(
            name: "last_successful_service_set_json", table: "deployments", type: "text", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "last_successful_service_set_json", table: "deployments");
}
