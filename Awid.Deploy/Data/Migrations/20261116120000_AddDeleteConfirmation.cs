using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Awid.Deploy.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDeleteConfirmation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // No back-fill: every row that is already stopped has an UNCONFIRMED teardown (the earlier code marked a row stopped before, and
            // regardless of, the Runtime Manager's answer). They are all retried once; a deployment that is really gone answers 404 and is confirmed.
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "delete_confirmed_at",
                table: "deployments",
                type: "timestamp with time zone",
                nullable: true);

            // The retry loop looks for "stopped but not confirmed"; partial index keeps that query cheap however many confirmed rows pile up.
            migrationBuilder.Sql("CREATE INDEX ix_deployments_pending_delete ON deployments (stopped_at) WHERE stopped_at IS NOT NULL AND delete_confirmed_at IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX IF EXISTS ix_deployments_pending_delete;");
            migrationBuilder.DropColumn(name: "delete_confirmed_at", table: "deployments");
        }
    }
}
