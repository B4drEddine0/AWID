using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Awid.Deploy.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialDeploy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "deployments",
                columns: table => new
                {
                    deployment_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    image_ref = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    public_url = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    stopped_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    restart_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    port = table.Column<int>(type: "integer", nullable: false, defaultValue: 8080),
                    memory_mb = table.Column<int>(type: "integer", nullable: false, defaultValue: 256),
                    cpu_cores = table.Column<double>(type: "double precision", nullable: false, defaultValue: 0.25),
                    disk_mb = table.Column<int>(type: "integer", nullable: false, defaultValue: 512),
                    health_check_path = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, defaultValue: "/health"),
                    env_vars_json = table.Column<string>(type: "text", nullable: false, defaultValue: "{}"),
                    last_usage_reported_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_deployments", x => x.deployment_id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_deployments_user_id_stopped_at",
                table: "deployments",
                columns: new[] { "user_id", "stopped_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "deployments");
        }
    }
}
