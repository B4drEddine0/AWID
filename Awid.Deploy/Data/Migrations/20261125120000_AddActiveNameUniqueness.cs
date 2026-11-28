using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Awid.Deploy.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddActiveNameUniqueness : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // A user may have only one ACTIVE deployment per name (the name is the deployment's address). Deleted deployments (stopped_at set) do not count and keep their rows.
            //
            // Existing duplicates are NEVER resolved by this migration: choosing which of two deployments of a user to keep is not something a schema change may do to someone's data.
            // If there are any, the migration FAILS before it changes anything (the Deploy API then does not start, and says which users and names), and the operator deletes the
            // extra deployments (through the API as the user, or the operator takedown) and starts it again. To check beforehand, run the read-only query in docs/deploy-operations.md.
            migrationBuilder.Sql(
                """
                DO $$
                DECLARE duplicates text;
                BEGIN
                    SELECT string_agg(format('user %s, name %s: %s active', user_id, name, n), '; ') INTO duplicates
                    FROM (SELECT user_id, name, count(*) AS n FROM deployments WHERE stopped_at IS NULL GROUP BY user_id, name HAVING count(*) > 1 ORDER BY user_id, name LIMIT 10) AS d;
                    IF duplicates IS NOT NULL THEN
                        RAISE EXCEPTION 'Cannot enforce unique active deployment names: some users have several active deployments with the same name (first ones: %). Delete the extra deployments, then start the Deploy API again.', duplicates;
                    END IF;
                END
                $$;
                """);

            migrationBuilder.CreateIndex(
                name: "ux_deployments_user_name_active",
                table: "deployments",
                columns: new[] { "user_id", "name" },
                unique: true,
                filter: "stopped_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_deployments_user_name_active",
                table: "deployments");
        }
    }
}
