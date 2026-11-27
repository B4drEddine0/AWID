using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Awid.Deploy.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddBuildVariables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Additive only: one nullable column holding the NAMES (never values) of the build-time variables a CLI push reported. NULL means "not reported", which is what every existing
            // deployment has. The previous Deploy API ignores the column, so the migration can run first and a rollback of the application needs no schema change.
            migrationBuilder.AddColumn<string>(
                name: "build_vars_json",
                table: "deployments",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "build_vars_json",
                table: "deployments");
        }
    }
}
