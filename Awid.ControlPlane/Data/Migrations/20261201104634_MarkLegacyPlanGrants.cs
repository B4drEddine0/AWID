using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Awid.ControlPlane.Data.Migrations
{
    /// <inheritdoc />
    public partial class MarkLegacyPlanGrants : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "legacy_entitlement",
                table: "subscriptions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // Mark, ONCE, the subscriptions that existed before plans did. AddAdministrationAndBilling turned each of them into an administrator's grant and set its
            // created_at to its starts_at (the column did not exist before; see that migration). That is the signature matched here, together with what such a row
            // cannot be:
            //   * a payment (source 'payment', a provider, an amount),
            //   * an administrator's grant made through the administration API (it always writes external_ref 'admin grant by <email>'),
            //   * an operator's grant made since (POST /api/operator/subscriptions writes created_at from its own clock reading, after a database round trip, never
            //     equal to starts_at).
            // In production this runs in the same upgrade as AddAdministrationAndBilling (neither was applied before the 2026-12-01 plan revision), so every row that
            // exists here was created before plans existed. Application code never sets the flag; a grant replaced or expired later simply stops granting.
            migrationBuilder.Sql("""
                UPDATE subscriptions
                   SET legacy_entitlement = TRUE
                 WHERE source = 'admin'
                   AND provider IS NULL
                   AND amount_minor = 0
                   AND created_at = starts_at
                   AND (external_ref IS NULL OR external_ref NOT LIKE 'admin grant by %');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "legacy_entitlement",
                table: "subscriptions");
        }
    }
}
