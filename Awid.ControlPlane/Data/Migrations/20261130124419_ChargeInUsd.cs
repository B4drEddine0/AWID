using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Awid.ControlPlane.Data.Migrations
{
    /// <summary>
    /// Plans are charged in US dollars (the payment provider does not support MAD; dirham amounts are only an approximate display). The subscriptions' currency default becomes USD,
    /// and administrators' grants (amount 0: nothing was ever charged) are relabelled USD so that no row names MAD as a charged currency. No amount changes, no subscription changes
    /// its plan, status or period, and invoices and payments are not touched (none exist before a provider is integrated; any that did would keep the currency they were paid in).
    /// Down restores the MAD default only: relabelled grants keep USD (their amount is 0 either way).
    /// </summary>
    public partial class ChargeInUsd : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "currency",
                table: "subscriptions",
                type: "character varying(3)",
                maxLength: 3,
                nullable: false,
                defaultValue: "USD",
                oldClrType: typeof(string),
                oldType: "character varying(3)",
                oldMaxLength: 3,
                oldDefaultValue: "MAD");

            migrationBuilder.Sql("UPDATE subscriptions SET currency = 'USD' WHERE currency = 'MAD' AND source = 'admin' AND amount_minor = 0;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "currency",
                table: "subscriptions",
                type: "character varying(3)",
                maxLength: 3,
                nullable: false,
                defaultValue: "MAD",
                oldClrType: typeof(string),
                oldType: "character varying(3)",
                oldMaxLength: 3,
                oldDefaultValue: "USD");
        }
    }
}
