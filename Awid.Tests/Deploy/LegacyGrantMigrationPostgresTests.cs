using Awid.ControlPlane.Data;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Awid.Tests.Deploy;

/// <summary>
/// The migration <c>MarkLegacyPlanGrants</c> marks, once, exactly the subscriptions that existed before plans did (turned into administrator's grants by
/// <c>AddAdministrationAndBilling</c>), and never an ordinary administrator's grant, an operator's grant made since, or a payment. Skipped when AWID_TEST_POSTGRES is unset.
/// </summary>
public sealed class LegacyGrantMigrationPostgresTests
{
    private const string PrePlan = "20261122173200_AddRegistryCredentials";            // the schema before plans existed
    private const string Conversion = "20261129145107_AddAdministrationAndBilling";
    private const string BeforeMarking = "20261130130933_AddPaymentProviderEvents";

    private static IMigrator Migrator(DbContext db) => Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<IMigrator>(db);

    private static AwidDbContext Open(string connectionString) =>
        new(new DbContextOptionsBuilder<AwidDbContext>().UseNpgsql(connectionString).UseSnakeCaseNamingConvention().Options);

    private static async Task<HashSet<string>> MarkedAsync(AwidDbContext db) =>
        [.. await db.Database.SqlQueryRaw<string>("SELECT id::text AS \"Value\" FROM subscriptions WHERE legacy_entitlement").ToListAsync()];

    private static async Task SeedPrePlanAsync(AwidDbContext db) => await db.Database.ExecuteSqlRawAsync("""
        INSERT INTO users (id, email, password_hash, created_at) VALUES ('10000000-0000-0000-0000-000000000001', 'old-pro@example.com', 'x', now());
        INSERT INTO users (id, email, password_hash, created_at) VALUES ('10000000-0000-0000-0000-000000000002', 'old-starter@example.com', 'x', now());
        INSERT INTO subscriptions (id, user_id, product, plan, starts_at, ends_at, external_ref)
            VALUES ('20000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000001', 'deploy', 'pro', '2026-11-01T00:00:00Z', '2027-11-01T00:00:00Z', 'contract 42');
        INSERT INTO subscriptions (id, user_id, product, plan, starts_at, ends_at)
            VALUES ('20000000-0000-0000-0000-000000000002', '10000000-0000-0000-0000-000000000002', 'deploy', 'starter', '2026-11-15T00:00:00Z', '2026-12-15T00:00:00Z');
        """);

    /// <summary>What every later code path writes: an administrator's grant (administration API), an operator's grant, and a verified payment.</summary>
    private static async Task SeedLaterRowsAsync(AwidDbContext db) => await db.Database.ExecuteSqlRawAsync("""
        INSERT INTO users (id, email, password_hash, created_at) VALUES ('10000000-0000-0000-0000-000000000003', 'new@example.com', 'x', now());
        -- the administration API: created_at = starts_at, external_ref 'admin grant by ...'
        INSERT INTO subscriptions (id, user_id, product, plan, starts_at, ends_at, created_at, source, amount_minor, external_ref)
            VALUES ('30000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000003', 'deploy', 'pro', '2026-11-30T10:00:00Z', '2027-11-30T10:00:00Z', '2026-11-30T10:00:00Z', 'admin', 0, 'admin grant by admin@example.com');
        -- the operator API: created_at from its own clock, after a database round trip
        INSERT INTO subscriptions (id, user_id, product, plan, starts_at, ends_at, created_at, source, amount_minor, external_ref)
            VALUES ('30000000-0000-0000-0000-000000000002', '10000000-0000-0000-0000-000000000003', 'deploy', 'business', '2026-11-30T10:00:00.000100Z', '2027-11-30T10:00:00Z', '2026-11-30T10:00:00.004200Z', 'admin', 0, 'partner');
        -- a verified payment
        INSERT INTO subscriptions (id, user_id, product, plan, starts_at, ends_at, created_at, source, amount_minor, currency, provider, provider_subscription_ref)
            VALUES ('30000000-0000-0000-0000-000000000003', '10000000-0000-0000-0000-000000000003', 'deploy', 'starter', '2026-11-30T11:00:00Z', '2026-12-30T11:00:00Z', '2026-11-30T11:00:00Z', 'payment', 500, 'USD', 'paddle', 'sub_1');
        """);

    private static readonly string[] PrePlanIds = ["20000000-0000-0000-0000-000000000001", "20000000-0000-0000-0000-000000000002"];

    [PostgresFact]
    public async Task In_one_upgrade_from_before_plans_every_existing_subscription_is_marked_and_nothing_written_afterwards_is()
    {
        // Production's path: neither the conversion nor the marking has run; the upgrade applies both.
        await using var testDb = await PostgresTestDatabase.CreateAsync();
        await using var db = Open(testDb.ConnectionString);
        await Migrator(db).MigrateAsync(PrePlan);
        await SeedPrePlanAsync(db);

        await Migrator(db).MigrateAsync();
        Assert.Equal(PrePlanIds.ToHashSet(), await MarkedAsync(db));

        // What the application writes afterwards is never marked (the flag defaults to false and no code sets it).
        await SeedLaterRowsAsync(db);
        Assert.Equal(PrePlanIds.ToHashSet(), await MarkedAsync(db));
    }

    [PostgresFact]
    public async Task With_the_conversion_applied_earlier_only_the_converted_rows_are_marked_not_ordinary_grants_operator_grants_or_payments()
    {
        // A database that ran the conversion earlier and has gained ordinary rows since (a development or test database), then gets the marking.
        await using var testDb = await PostgresTestDatabase.CreateAsync();
        await using var db = Open(testDb.ConnectionString);
        await Migrator(db).MigrateAsync(PrePlan);
        await SeedPrePlanAsync(db);
        await Migrator(db).MigrateAsync(BeforeMarking);
        await SeedLaterRowsAsync(db);

        await Migrator(db).MigrateAsync();
        Assert.Equal(PrePlanIds.ToHashSet(), await MarkedAsync(db));

        // Down removes the column and nothing else; up again marks the same rows.
        await Migrator(db).MigrateAsync(BeforeMarking);
        Assert.Equal(0, await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM information_schema.columns WHERE table_name = 'subscriptions' AND column_name = 'legacy_entitlement'").SingleAsync());
        Assert.Equal(5, await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM subscriptions").SingleAsync());
        await Migrator(db).MigrateAsync();
        Assert.Equal(PrePlanIds.ToHashSet(), await MarkedAsync(db));
        Assert.Contains(Conversion, await db.Database.GetAppliedMigrationsAsync());
        Assert.False(db.Database.HasPendingModelChanges(), "the model snapshot does not match the entity model");
    }
}
