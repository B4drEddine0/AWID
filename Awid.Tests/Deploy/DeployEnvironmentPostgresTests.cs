using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Deploy;

/// <summary>The environment metadata against the REAL database: the additive migration over existing rows, and the environment-only update under the row lock. Skipped when AWID_TEST_POSTGRES is unset.</summary>
public sealed class DeployEnvironmentPostgresTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private static readonly Guid User = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string Image = "registry.example.com/22222222-2222-2222-2222-222222222222/app@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static Deployment Row(string env, string? meta = null) => new()
    {
        DeploymentId = Id, UserId = User, Name = "test-app", ImageRef = Image, PublicUrl = "https://test-app.awid.tech", Status = DeploymentRepository.StatusRunning,
        CreatedAt = DateTimeOffset.UtcNow.AddHours(-1), CreationCompletedAt = DateTimeOffset.UtcNow.AddHours(-1),
        Port = 8080, MemoryMb = 256, CpuCores = 0.25, DiskMb = 512, HealthCheckPath = "/health", EnvVarsJson = env, EnvMetaJson = meta,
    };

    [PostgresFact]
    public async Task The_migration_only_adds_a_nullable_column_and_leaves_existing_deployments_exactly_as_they_were()
    {
        await using var testDb = await PostgresTestDatabase.CreateAsync();
        await using (var db = PostgresDeployDatabase.Open(testDb.ConnectionString))
        {
            await db.GetService<IMigrator>().MigrateAsync("20261125120000_AddActiveNameUniqueness");   // the schema as it is in production today
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO deployments (deployment_id, user_id, name, image_ref, public_url, status, created_at, port, memory_mb, cpu_cores, disk_mb, health_check_path, env_vars_json, revision, restart_count) " +
                "VALUES ({0}, {1}, 'old-app', {2}, 'https://old-app.awid.tech', 'running', now(), 8080, 256, 0.25, 512, '/health', 'dp1:legacy-ciphertext', 0, 0)", Id, User, Image);
        }

        await using (var db = PostgresDeployDatabase.Open(testDb.ConnectionString))
            await db.Database.MigrateAsync();

        await using var after = PostgresDeployDatabase.Open(testDb.ConnectionString);
        var row = await after.Deployments.AsNoTracking().SingleAsync();
        Assert.Equal(("dp1:legacy-ciphertext", null), (row.EnvVarsJson, row.EnvMetaJson));
        Assert.Empty(await after.Database.GetPendingMigrationsAsync());
        var column = await after.Database.SqlQueryRaw<string>("SELECT is_nullable AS \"Value\" FROM information_schema.columns WHERE table_name = 'deployments' AND column_name = 'env_meta_json'").SingleAsync();
        Assert.Equal("YES", column);
    }

    [PostgresFact]
    public async Task The_migration_can_be_reverted_without_losing_anything_else()
    {
        await using var testDb = await PostgresTestDatabase.CreateAsync();
        await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        await db.Database.MigrateAsync();
        db.Deployments.Add(Row("dp1:x", "{\"plain\":[\"A\"]}"));
        await db.SaveChangesAsync();

        await db.GetService<IMigrator>().MigrateAsync("20261125120000_AddActiveNameUniqueness");

        var count = await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM deployments").SingleAsync();
        var columns = await db.Database.SqlQueryRaw<string>("SELECT column_name AS \"Value\" FROM information_schema.columns WHERE table_name = 'deployments' AND column_name = 'env_meta_json'").ToListAsync();
        Assert.Equal(1, count);
        Assert.Empty(columns);
    }

    [PostgresFact]
    public async Task An_environment_only_update_changes_the_environment_and_the_flags_and_nothing_else_and_can_be_rolled_back_exactly()
    {
        await using var testDb = await PostgresTestDatabase.CreateAsync();
        await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        await db.Database.MigrateAsync();
        db.Deployments.Add(Row("dp1:old", "{\"plain\":[\"LOG\"]}"));
        await db.SaveChangesAsync();
        var repo = new DeploymentRepository(db);

        var begin = await repo.TryBeginUpdateAsync(Id, User, null, DateTimeOffset.UtcNow, CancellationToken.None, environment: new EnvironmentChange("dp1:old", "{\"plain\":[\"LOG\"]}", "dp1:new", null));

        Assert.Equal(UpdateBeginOutcome.Started, begin.Outcome);
        Assert.Equal(("dp1:old", "{\"plain\":[\"LOG\"]}"), (begin.Previous!.EnvVarsJson, begin.Previous.EnvMetaJson));
        Assert.Equal(("dp1:new", null, Image, 8080), (begin.Next!.EnvVarsJson, begin.Next.EnvMetaJson, begin.Next.ImageRef, begin.Next.Port));

        Assert.True(await repo.RollbackUpdateAsync(Id, begin.Revision, DeploymentRepository.StatusRunning, "the new version never became healthy", CancellationToken.None));

        await using var read = PostgresDeployDatabase.Open(testDb.ConnectionString);
        var row = await read.Deployments.AsNoTracking().SingleAsync();
        Assert.Equal(("dp1:old", "{\"plain\":[\"LOG\"]}", null), (row.EnvVarsJson, row.EnvMetaJson, row.UpdateStartedAt));
    }

    [PostgresFact]
    public async Task Of_two_environment_changes_computed_from_the_same_environment_exactly_one_begins()
    {
        await using var testDb = await PostgresTestDatabase.CreateAsync();
        await using (var seed = PostgresDeployDatabase.Open(testDb.ConnectionString))
        {
            await seed.Database.MigrateAsync();
            seed.Deployments.Add(Row("dp1:base"));
            await seed.SaveChangesAsync();
        }

        async Task<UpdateBeginOutcome> TryAsync(string target)
        {
            await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
            return (await new DeploymentRepository(db).TryBeginUpdateAsync(Id, User, null, DateTimeOffset.UtcNow, CancellationToken.None, environment: new EnvironmentChange("dp1:base", null, target, null))).Outcome;
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => TryAsync("dp1:from-" + i))));

        Assert.Equal(1, results.Count(r => r == UpdateBeginOutcome.Started));
        Assert.All(results.Where(r => r != UpdateBeginOutcome.Started), r => Assert.True(r is UpdateBeginOutcome.AlreadyUpdating or UpdateBeginOutcome.EnvironmentChanged));
    }

    [PostgresFact]
    public async Task A_change_computed_from_an_older_environment_is_refused_after_another_update_finished()
    {
        await using var testDb = await PostgresTestDatabase.CreateAsync();
        await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        await db.Database.MigrateAsync();
        db.Deployments.Add(Row("dp1:v1"));
        await db.SaveChangesAsync();
        var repo = new DeploymentRepository(db);

        var first = await repo.TryBeginUpdateAsync(Id, User, null, DateTimeOffset.UtcNow, CancellationToken.None, environment: new EnvironmentChange("dp1:v1", null, "dp1:v2", null));
        Assert.True(await repo.CompleteUpdateAsync(Id, first.Revision, DateTimeOffset.UtcNow, DeploymentRepository.StatusRunning, CancellationToken.None));

        var stale = await repo.TryBeginUpdateAsync(Id, User, null, DateTimeOffset.UtcNow, CancellationToken.None, environment: new EnvironmentChange("dp1:v1", null, "dp1:lost-update", null));

        Assert.Equal(UpdateBeginOutcome.EnvironmentChanged, stale.Outcome);
        await using var read = PostgresDeployDatabase.Open(testDb.ConnectionString);
        Assert.Equal("dp1:v2", (await read.Deployments.AsNoTracking().SingleAsync()).EnvVarsJson);
    }

    [PostgresFact]
    public async Task A_full_update_that_replaces_the_environment_resets_the_flags_and_a_kept_environment_keeps_them()
    {
        await using var testDb = await PostgresTestDatabase.CreateAsync();
        await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        await db.Database.MigrateAsync();
        db.Deployments.Add(Row("dp1:v1", "{\"plain\":[\"LOG\"]}"));
        await db.SaveChangesAsync();
        var repo = new DeploymentRepository(db);
        var next = new DeploymentConfig(Image, 8080, 256, 0.25, 512, "/health", "dp1:replaced");

        var kept = await repo.TryBeginUpdateAsync(Id, User, next, DateTimeOffset.UtcNow, CancellationToken.None, keepEnvironment: true);
        Assert.Equal(("dp1:v1", "{\"plain\":[\"LOG\"]}"), (kept.Next!.EnvVarsJson, kept.Next.EnvMetaJson));
        Assert.True(await repo.CompleteUpdateAsync(Id, kept.Revision, DateTimeOffset.UtcNow, DeploymentRepository.StatusRunning, CancellationToken.None));

        var replaced = await repo.TryBeginUpdateAsync(Id, User, next, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(("dp1:replaced", null), (replaced.Next!.EnvVarsJson, replaced.Next.EnvMetaJson));
        Assert.Equal("{\"plain\":[\"LOG\"]}", replaced.Previous!.EnvMetaJson);   // and the flags come back with a rollback
    }

    [Fact]
    public void A_snapshot_saved_before_the_metadata_existed_is_still_readable_and_has_no_plain_variables()
    {
        // The configuration saved for a rollback by the previous version of the Deploy API has no EnvMetaJson at all.
        var old = "{\"ImageRef\":\"" + Image + "\",\"Port\":8080,\"MemoryMb\":256,\"CpuCores\":0.25,\"DiskMb\":512,\"HealthCheckPath\":\"/health\",\"EnvVarsJson\":\"dp1:x\"}";

        var parsed = DeploymentConfig.TryParse(old);

        Assert.NotNull(parsed);
        Assert.Equal(("dp1:x", null), (parsed!.EnvVarsJson, parsed.EnvMetaJson));
        Assert.Empty(EnvironmentMeta.PlainNames(parsed.EnvMetaJson));
    }
}
