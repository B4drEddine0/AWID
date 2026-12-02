using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Awid.Deploy.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCustomDomains : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "custom_domains",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    deployment_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    hostname = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    verification_token = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    verified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    activated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    removed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    removed_reason = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    last_checked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    ownership_confirmed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    routing_confirmed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ownership_lost_since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    suspension = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    suspended_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    certificate_status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    certificate_not_after = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    certificate_checked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    certificate_detail = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_custom_domains", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_custom_domains_deployment_id_removed_at",
                table: "custom_domains",
                columns: new[] { "deployment_id", "removed_at" });

            migrationBuilder.CreateIndex(
                name: "ux_custom_domains_user_hostname_open",
                table: "custom_domains",
                columns: new[] { "user_id", "hostname" },
                unique: true,
                filter: "removed_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ux_custom_domains_verified_hostname",
                table: "custom_domains",
                column: "hostname",
                unique: true,
                filter: "removed_at IS NULL AND verified_at IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "custom_domains");
        }
    }
}
