using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Awid.Deploy.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddEnvironmentMetadata : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Additive only: one nullable column, no default, no rewrite of existing rows. NULL means "no plain variables" (every variable is secret), which is exactly what every existing
            // deployment has, so a deployment created before this column behaves as it always did. The old Deploy API ignores the column, so the migration can run before the new one is started
            // and a rollback of the application needs no schema change.
            migrationBuilder.AddColumn<string>(
                name: "env_meta_json",
                table: "deployments",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "env_meta_json",
                table: "deployments");
        }
    }
}
