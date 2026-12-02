using Awid.ControlPlane.Data;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Awid.Tests.Deploy;

/// <summary>
/// The 0.3.0 migrations and the switch to USD against a real database: each applies on top of the previous schema with existing rows, keeps them, can be reverted (Down) and applied again.
/// Skipped when AWID_TEST_POSTGRES is unset.
/// </summary>
public sealed class LaunchMigrationsPostgresTests
{
    private static IMigrator Migrator(DbContext db) => Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<IMigrator>(db);

    private static Task<int> CountAsync(DbContext db, string sql) => db.Database.SqlQueryRaw<int>(sql).SingleAsync();

    [PostgresFact]
    public async Task The_deploy_migration_keeps_existing_deployments_and_goes_down_and_up_again()
    {
        await using var testDb = await PostgresTestDatabase.CreateAsync();
        await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        var migrator = Migrator(db);
        await migrator.MigrateAsync("20261126130000_AddBuildVariables");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO deployments (deployment_id, user_id, name, image_ref, public_url, status, created_at, creation_completed_at, port, memory_mb, cpu_cores, disk_mb, health_check_path, env_vars_json, restart_count, revision)
            VALUES ('a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1', '22222222-2222-2222-2222-222222222222', 'web', 'r/x@sha256:aa', 'https://web.awid.tech', 'running', now(), now(), 8080, 256, 0.25, 512, '/health', 'dp1:x', 0, 0)
            """);

        await migrator.MigrateAsync("20261129144118_AddLifecycleAndEvents");
        Assert.Equal(1, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM deployments WHERE stop_requested_at IS NULL AND start_requested_at IS NULL AND stopped_by IS NULL AND status = 'running'"));
        Assert.Equal(0, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM deployment_events"));

        await migrator.MigrateAsync("20261126130000_AddBuildVariables");   // down
        Assert.Equal(0, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM information_schema.tables WHERE table_name = 'deployment_events'"));
        Assert.Equal(0, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM pg_proc WHERE proname = 'deployment_events_append_only'"));
        Assert.Equal(1, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM deployments"));

        await migrator.MigrateAsync();   // up again
        Assert.Equal(1, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM pg_trigger WHERE tgname = 'trg_deployment_events_append_only'"));
    }

    [PostgresFact]
    public async Task The_gateway_migration_keeps_existing_subscriptions_granting_and_goes_down_and_up_again()
    {
        await using var testDb = await PostgresTestDatabase.CreateAsync();
        await using var db = new AwidDbContext(new DbContextOptionsBuilder<AwidDbContext>().UseNpgsql(testDb.ConnectionString).UseSnakeCaseNamingConvention().Options);
        var migrator = Migrator(db);
        await migrator.MigrateAsync("20261122173200_AddRegistryCredentials");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO users (id, email, password_hash, created_at) VALUES ('33333333-3333-3333-3333-333333333333', 'old@example.com', 'x', now());
            INSERT INTO subscriptions (id, user_id, product, plan, starts_at, ends_at) VALUES ('44444444-4444-4444-4444-444444444444', '33333333-3333-3333-3333-333333333333', 'deploy', 'pro', '2026-11-01T00:00:00Z', '2027-11-01T00:00:00Z');
            """);

        await migrator.MigrateAsync("20261129145107_AddAdministrationAndBilling");
        // An existing (operator-granted) subscription keeps granting: active, admin, created when it started.
        Assert.Equal(1, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM subscriptions WHERE status = 'active' AND source = 'admin' AND currency = 'MAD' AND created_at = starts_at"));
        Assert.Equal(1, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM users WHERE suspended_at IS NULL AND banned_at IS NULL"));

        await migrator.MigrateAsync("20261122173200_AddRegistryCredentials");   // down
        Assert.Equal(0, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM information_schema.tables WHERE table_name IN ('admin_audit_events', 'invoices', 'payments', 'platform_settings')"));
        Assert.Equal(1, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM subscriptions"));

        await migrator.MigrateAsync();   // up again
        Assert.Equal(1, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM pg_trigger WHERE tgname = 'trg_admin_audit_events_append_only'"));
    }

    [PostgresFact]
    public async Task The_usd_migration_relabels_only_zero_amount_grants_and_changes_no_access()
    {
        await using var testDb = await PostgresTestDatabase.CreateAsync();
        await using var db = new AwidDbContext(new DbContextOptionsBuilder<AwidDbContext>().UseNpgsql(testDb.ConnectionString).UseSnakeCaseNamingConvention().Options);
        var migrator = Migrator(db);
        await migrator.MigrateAsync("20261129145107_AddAdministrationAndBilling");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO users (id, email, password_hash, created_at) VALUES ('55555555-5555-5555-5555-555555555555', 'grant@example.com', 'x', now());
            INSERT INTO subscriptions (id, user_id, product, plan, starts_at, ends_at, created_at) VALUES ('66666666-6666-6666-6666-666666666666', '55555555-5555-5555-5555-555555555555', 'deploy', 'pro', '2026-11-01T00:00:00Z', '2126-11-01T00:00:00Z', now());
            INSERT INTO subscriptions (id, user_id, product, plan, starts_at, ends_at, created_at, source, amount_minor, currency, provider) VALUES ('77777777-7777-7777-7777-777777777777', '55555555-5555-5555-5555-555555555555', 'deploy', 'starter', '2026-11-01T00:00:00Z', '2026-12-01T00:00:00Z', now(), 'payment', 4900, 'MAD', 'legacy');
            """);
        Assert.Equal(2, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM subscriptions WHERE currency = 'MAD'"));   // the old default and an old paid row

        await migrator.MigrateAsync("20261130124419_ChargeInUsd");
        // The grant (nothing charged) now says USD; a row with a paid amount keeps the currency it was paid in. Plans, statuses and periods are untouched.
        Assert.Equal(1, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM subscriptions WHERE id = '66666666-6666-6666-6666-666666666666' AND currency = 'USD' AND plan = 'pro' AND status = 'active' AND source = 'admin' AND ends_at = '2126-11-01T00:00:00Z'"));
        Assert.Equal(1, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM subscriptions WHERE id = '77777777-7777-7777-7777-777777777777' AND currency = 'MAD' AND amount_minor = 4900"));
        Assert.Equal(1, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM information_schema.columns WHERE table_name = 'subscriptions' AND column_name = 'currency' AND column_default LIKE '''USD''%'"));

        await migrator.MigrateAsync("20261129145107_AddAdministrationAndBilling");   // down: the default only
        Assert.Equal(1, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM information_schema.columns WHERE table_name = 'subscriptions' AND column_name = 'currency' AND column_default LIKE '''MAD''%'"));
        Assert.Equal(2, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM subscriptions"));

        await migrator.MigrateAsync();   // up again
        Assert.Equal(1, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM subscriptions WHERE currency = 'MAD'"));
    }

    [PostgresFact]
    public async Task The_payment_events_migration_keeps_subscriptions_and_goes_down_and_up_again()
    {
        await using var testDb = await PostgresTestDatabase.CreateAsync();
        await using var db = new AwidDbContext(new DbContextOptionsBuilder<AwidDbContext>().UseNpgsql(testDb.ConnectionString).UseSnakeCaseNamingConvention().Options);
        var migrator = Migrator(db);
        await migrator.MigrateAsync("20261130124419_ChargeInUsd");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO users (id, email, password_hash, created_at) VALUES ('88888888-8888-8888-8888-888888888888', 'paid@example.com', 'x', now());
            INSERT INTO subscriptions (id, user_id, product, plan, starts_at, ends_at, created_at, source, amount_minor, provider, provider_subscription_ref) VALUES ('99999999-9999-9999-9999-999999999999', '88888888-8888-8888-8888-888888888888', 'deploy', 'pro', now(), now() + interval '30 days', now(), 'payment', 1500, 'paddle', 'sub_1');
            """);

        await migrator.MigrateAsync("20261130130933_AddPaymentProviderEvents");
        Assert.Equal(1, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM subscriptions WHERE provider_customer_ref IS NULL AND provider_event_at IS NULL AND status_reason IS NULL AND status = 'active' AND plan = 'pro'"));
        await db.Database.ExecuteSqlRawAsync("INSERT INTO payment_provider_events (provider, event_id, event_type, occurred_at, received_at, outcome) VALUES ('paddle', 'evt_1', 'transaction.completed', now(), now(), 'applied')");
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlRawAsync(
            "INSERT INTO payment_provider_events (provider, event_id, event_type, occurred_at, received_at, outcome) VALUES ('paddle', 'evt_1', 'transaction.completed', now(), now(), 'applied')"));   // one row per event

        await migrator.MigrateAsync("20261130124419_ChargeInUsd");   // down
        Assert.Equal(0, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM information_schema.tables WHERE table_name = 'payment_provider_events'"));
        Assert.Equal(0, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM information_schema.columns WHERE table_name = 'subscriptions' AND column_name IN ('provider_customer_ref', 'provider_event_at', 'status_reason')"));
        Assert.Equal(1, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM subscriptions"));

        await migrator.MigrateAsync();   // up again
        Assert.Equal(1, await CountAsync(db, "SELECT count(*)::int AS \"Value\" FROM information_schema.tables WHERE table_name = 'payment_provider_events'"));
    }
}
