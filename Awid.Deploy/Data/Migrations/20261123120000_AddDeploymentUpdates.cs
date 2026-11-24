using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Awid.Deploy.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDeploymentUpdates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Existing rows: revision 0, never updated, no update in progress, nothing saved. Nothing else about them changes (StoppedAt in particular).
            migrationBuilder.AddColumn<int>(
                name: "revision",
                table: "deployments",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // Every row that exists now started before this migration: it counts as created. (Only rows made by the new create handler start with a null marker.)
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "creation_completed_at",
                table: "deployments",
                type: "timestamp with time zone",
                nullable: true);
            migrationBuilder.Sql("UPDATE deployments SET creation_completed_at = created_at;");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "updated_at",
                table: "deployments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "update_started_at",
                table: "deployments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "previous_config_json",
                table: "deployments",
                type: "text",
                nullable: true);

            // The recovery of interrupted updates looks for "wanted, update marker set"; a partial index keeps that query cheap however many rows are idle.
            migrationBuilder.Sql("CREATE INDEX ix_deployments_update_in_progress ON deployments (update_started_at) WHERE update_started_at IS NOT NULL AND stopped_at IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX IF EXISTS ix_deployments_update_in_progress;");
            migrationBuilder.DropColumn(name: "creation_completed_at", table: "deployments");
            migrationBuilder.DropColumn(name: "previous_config_json", table: "deployments");
            migrationBuilder.DropColumn(name: "update_started_at", table: "deployments");
            migrationBuilder.DropColumn(name: "updated_at", table: "deployments");
            migrationBuilder.DropColumn(name: "revision", table: "deployments");
        }
    }
}
