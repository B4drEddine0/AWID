using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Awid.ControlPlane.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDeploySupport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ---- Extend usage_daily with Deploy metrics ----------------------------------------
            // Both columns are nullable: existing tunnel-only rows have no Deploy data (NULL).
            migrationBuilder.AddColumn<long>(
                name: "compute_minutes",
                table: "usage_daily",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "deploy_bandwidth_bytes",
                table: "usage_daily",
                type: "bigint",
                nullable: true);

            // ---- beta_entitlements table -------------------------------------------------------
            migrationBuilder.CreateTable(
                name: "beta_entitlements",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    product = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    granted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    granted_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_beta_entitlements", x => x.id);
                    table.ForeignKey(
                        name: "fk_beta_entitlements_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            // One active grant per user per product at a time.
            migrationBuilder.CreateIndex(
                name: "ix_beta_entitlements_user_id_product",
                table: "beta_entitlements",
                columns: new[] { "user_id", "product" },
                unique: true,
                filter: "revoked_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "beta_entitlements");

            migrationBuilder.DropColumn(name: "compute_minutes", table: "usage_daily");
            migrationBuilder.DropColumn(name: "deploy_bandwidth_bytes", table: "usage_daily");
        }
    }
}
