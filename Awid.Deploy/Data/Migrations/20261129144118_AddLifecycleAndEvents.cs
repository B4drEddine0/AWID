using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Awid.Deploy.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddLifecycleAndEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Additive only: three nullable columns (a deployment that existed before is neither stopped nor starting) and a new table. The previous Deploy API ignores all of it,
            // so the migration can run before the new binary and a rollback of the application needs no schema change.
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "start_requested_at",
                table: "deployments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "stop_requested_at",
                table: "deployments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "stopped_by",
                table: "deployments",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "deployment_events",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    deployment_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    deployment_name = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    actor = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    message = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_deployment_events", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_deployment_events_created_at",
                table: "deployment_events",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_deployment_events_deployment_id_id",
                table: "deployment_events",
                columns: new[] { "deployment_id", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_deployment_events_user_id_id",
                table: "deployment_events",
                columns: new[] { "user_id", "id" });

            // The activity history is append-only: what happened to a deployment cannot be rewritten or erased through the application after the fact (a trigger refuses every UPDATE and DELETE).
            migrationBuilder.Sql(@"
CREATE FUNCTION deployment_events_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'deployment_events is append-only';
END
$$;
CREATE TRIGGER trg_deployment_events_append_only BEFORE UPDATE OR DELETE ON deployment_events FOR EACH ROW EXECUTE FUNCTION deployment_events_append_only();");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "deployment_events");

            migrationBuilder.Sql("DROP FUNCTION IF EXISTS deployment_events_append_only();");

            migrationBuilder.DropColumn(
                name: "start_requested_at",
                table: "deployments");

            migrationBuilder.DropColumn(
                name: "stop_requested_at",
                table: "deployments");

            migrationBuilder.DropColumn(
                name: "stopped_by",
                table: "deployments");
        }
    }
}
