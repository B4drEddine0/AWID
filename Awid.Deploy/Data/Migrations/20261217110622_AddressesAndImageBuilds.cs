using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Awid.Deploy.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddressesAndImageBuilds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "build_env_json",
                table: "deployments",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "build_env_meta_json",
                table: "deployments",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "build_env_pending",
                table: "deployments",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "previous_subdomain",
                table: "deployments",
                type: "character varying(63)",
                maxLength: 63,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "previous_subdomain_until",
                table: "deployments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "subdomain",
                table: "deployments",
                type: "character varying(63)",
                maxLength: 63,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "image_builds",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    deployment_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    base_image_ref = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    image_ref = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    error = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    log = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_image_builds", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "saved_sources",
                columns: table => new
                {
                    deployment_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    image_ref = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    file_name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    args_json = table.Column<string>(type: "text", nullable: false),
                    names_json = table.Column<string>(type: "text", nullable: false),
                    saved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_saved_sources", x => x.deployment_id);
                });

            migrationBuilder.CreateIndex(
                name: "ux_deployments_subdomain_active",
                table: "deployments",
                column: "subdomain",
                unique: true,
                filter: "stopped_at IS NULL AND subdomain IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_image_builds_deployment_id_created_at",
                table: "image_builds",
                columns: new[] { "deployment_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_image_builds_status",
                table: "image_builds",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ux_image_builds_open",
                table: "image_builds",
                column: "deployment_id",
                unique: true,
                filter: "status IN ('queued', 'building')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "image_builds");

            migrationBuilder.DropTable(
                name: "saved_sources");

            migrationBuilder.DropIndex(
                name: "ux_deployments_subdomain_active",
                table: "deployments");

            migrationBuilder.DropColumn(
                name: "build_env_json",
                table: "deployments");

            migrationBuilder.DropColumn(
                name: "build_env_meta_json",
                table: "deployments");

            migrationBuilder.DropColumn(
                name: "build_env_pending",
                table: "deployments");

            migrationBuilder.DropColumn(
                name: "previous_subdomain",
                table: "deployments");

            migrationBuilder.DropColumn(
                name: "previous_subdomain_until",
                table: "deployments");

            migrationBuilder.DropColumn(
                name: "subdomain",
                table: "deployments");
        }
    }
}
