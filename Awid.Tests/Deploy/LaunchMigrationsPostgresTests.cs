using Awid.ControlPlane.Data;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Awid.Tests.Deploy;

/// <summary>
/// The two 0.3.0 migrations against a real database: each applies on top of the previous release's schema with existing rows, keeps them, can be reverted (Down) and applied again.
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
}
