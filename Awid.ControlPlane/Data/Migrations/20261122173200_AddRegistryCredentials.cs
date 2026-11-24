using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Awid.ControlPlane.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRegistryCredentials : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "registry_credentials",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    issued_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    token_name = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    scope_map_name = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    password_name = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    repository_prefix = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    revoke_reason = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    revoke_requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    token_deleted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    scope_map_deleted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    cleanup_attempts = table.Column<int>(type: "integer", nullable: false),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_registry_credentials", x => x.id);
                    table.CheckConstraint("ck_registry_credentials_state", "state IN ('pending', 'active', 'revoking', 'closed')");
                    table.ForeignKey(
                        name: "fk_registry_credentials_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "registry_settings",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    issuance_paused = table.Column<bool>(type: "boolean", nullable: false),
                    paused_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    note = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_registry_settings", x => x.id);
                    table.CheckConstraint("ck_registry_settings_singleton", "id = 1");
                });

            migrationBuilder.CreateIndex(
                name: "ix_registry_credentials_active_expires",
                table: "registry_credentials",
                column: "expires_at",
                filter: "state = 'active'");

            migrationBuilder.CreateIndex(
                name: "ix_registry_credentials_revoking_next_attempt",
                table: "registry_credentials",
                column: "next_attempt_at",
                filter: "state = 'revoking'");

            migrationBuilder.CreateIndex(
                name: "ix_registry_credentials_scope_map_name",
                table: "registry_credentials",
                column: "scope_map_name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_registry_credentials_token_name",
                table: "registry_credentials",
                column: "token_name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_registry_credentials_user_id_requested_at",
                table: "registry_credentials",
                columns: new[] { "user_id", "requested_at" });

            migrationBuilder.CreateIndex(
                name: "ux_registry_credentials_user_open",
                table: "registry_credentials",
                column: "user_id",
                unique: true,
                filter: "state IN ('pending', 'active')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "registry_credentials");

            migrationBuilder.DropTable(
                name: "registry_settings");
        }
    }
}
