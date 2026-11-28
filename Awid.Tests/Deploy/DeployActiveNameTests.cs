using System.Net;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using static Awid.Tests.Deploy.DeployTestData;

namespace Awid.Tests.Deploy;

/// <summary>
/// A user has at most one ACTIVE deployment of a name (a deleted one frees it). The API answers a duplicate with a 409 before anything is started; the database enforces it with a
/// partial unique index (so two requests racing cannot both win); and the migration that adds the index refuses to run - and deletes nothing - when duplicates already exist.
/// </summary>
public sealed class DeployActiveNameTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid UserA = Guid.Parse("11111111-aaaa-aaaa-aaaa-111111111111");
    private static readonly Guid UserB = Guid.Parse("22222222-bbbb-bbbb-bbbb-222222222222");

    // ---- the API (in-memory repository with the real semantics) -------------------------------------------------------------------

    private static Task<HttpResponseMessage> CreateAsync(DeployApp app, string name = "my-app", Guid? user = null) =>
        app.Client.SendAsync(app.Request(HttpMethod.Post, "/api/deploy/deployments", DeployApp.ValidBody(name, user), user));

    [Fact]
    public async Task A_second_active_deployment_with_the_same_name_is_a_409_that_says_so_and_is_never_started()
    {
        await using var app = DeployApp.Start();
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(app)).StatusCode);

        var second = await CreateAsync(app);

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var text = await second.Content.ReadAsStringAsync();
        Assert.Contains("Name already in use", text);
        Assert.Contains("You already have a deployment named 'my-app'", text);
        Assert.DoesNotContain("limit", text, StringComparison.OrdinalIgnoreCase);                // it is the name, not the quota
        Assert.Single(app.Repo.All);
        Assert.Single(app.Runtime.StartCalls);
    }

    [Fact]
    public async Task A_name_is_free_again_once_its_deployment_is_deleted_and_other_names_were_never_affected()
    {
        await using var app = DeployApp.Start();
        var created = JsonDocument.Parse(await (await CreateAsync(app)).Content.ReadAsStringAsync()).RootElement.GetProperty("deploymentId").GetString();
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(app, "other-app")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await app.Client.SendAsync(app.Request(HttpMethod.Delete, $"/api/deploy/deployments/{created}"))).StatusCode);

        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(app)).StatusCode);
        Assert.Equal(2, (await app.Repo.GetForUserAsync(DeployApp.UserId, default)).Count);
    }

    [Fact]
    public async Task A_deployment_whose_start_failed_does_not_keep_its_name()
    {
        await using var app = DeployApp.Start();
        app.Runtime.Available = false;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await CreateAsync(app)).StatusCode);   // terminal: stopped at once
        app.Runtime.Available = true;

        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(app)).StatusCode);
    }

    [Fact]
    public async Task Racing_creations_of_one_name_produce_exactly_one_deployment()
    {
        await using var app = DeployApp.Start(maxDeployments: 10);

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => CreateAsync(app)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.Equal(5, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Single(app.Repo.All);
    }

    // ---- the database ---------------------------------------------------------------------------------------------------------------

    private static Deployment Live(Guid user, string id, string name, bool stopped = false) => new()
    {
        DeploymentId = id, UserId = user, Name = name, ImageRef = "r/a@sha256:" + new string('a', 64), PublicUrl = $"https://{name}.awid.tech",
        Status = stopped ? DeploymentRepository.StatusStopped : DeploymentRepository.StatusRunning, CreatedAt = T0, CreationCompletedAt = T0,
        StoppedAt = stopped ? T0 : null, Port = 8080, MemoryMb = 256, CpuCores = 0.25, DiskMb = 512, HealthCheckPath = "/health", EnvVarsJson = "{}",
    };

    [PostgresFact]
    public async Task The_repository_refuses_a_second_active_name_and_accepts_it_for_another_user_or_after_the_first_is_stopped()
    {
        var testDb = await PostgresTestDatabase.CreateAsync();
        try
        {
            await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
            await db.Database.MigrateAsync();
            var repo = new DeploymentRepository(db);

            Assert.True(await repo.TryCreateAsync(Live(UserA, "a1", "web"), 5, default));
            await Assert.ThrowsAsync<DeploymentNameInUseException>(() => repo.TryCreateAsync(Live(UserA, "a2", "web"), 5, default));
            Assert.True(await repo.TryCreateAsync(Live(UserB, "b1", "web"), 5, default));          // another user: the index is per user (hostnames are guarded by the Runtime Manager)
            Assert.True(await repo.TryCreateAsync(Live(UserA, "a3", "api"), 5, default));

            await repo.RequestDeletionAsync("a1", T0, DeploymentRepository.StatusDeleting, null, default);
            Assert.True(await repo.TryCreateAsync(Live(UserA, "a4", "web"), 5, default));          // freed the moment the delete is recorded

            Assert.Equal(0, await db.Deployments.CountAsync(d => d.DeploymentId == "a2"));          // the refused one was not stored
        }
        finally { await testDb.DisposeAsync(); }
    }

    [PostgresFact]
    public async Task Racing_creations_of_one_name_in_the_database_produce_exactly_one_row_and_the_rest_are_name_conflicts_not_crashes()
    {
        var testDb = await PostgresTestDatabase.CreateAsync();
        try
        {
            await using (var setup = PostgresDeployDatabase.Open(testDb.ConnectionString)) await setup.Database.MigrateAsync();

            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
            {
                await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
                try { return await new DeploymentRepository(db).TryCreateAsync(Live(UserA, $"race{i}", "same-name"), 10, default) ? "created" : "quota"; }
                catch (DeploymentNameInUseException) { return "name"; }
            }));

            Assert.Equal(1, results.Count(r => r == "created"));
            Assert.Equal(7, results.Count(r => r == "name"));
            await using var check = PostgresDeployDatabase.Open(testDb.ConnectionString);
            Assert.Equal(1, await check.Deployments.CountAsync(d => d.Name == "same-name" && d.StoppedAt == null));
        }
        finally { await testDb.DisposeAsync(); }
    }

    [PostgresFact]
    public async Task The_index_itself_refuses_a_duplicate_even_when_it_is_written_around_the_repository()
    {
        var testDb = await PostgresTestDatabase.CreateAsync();
        try
        {
            await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
            await db.Database.MigrateAsync();
            db.Deployments.Add(Live(UserA, "x1", "dup"));
            await db.SaveChangesAsync();

            await using var other = PostgresDeployDatabase.Open(testDb.ConnectionString);
            other.Deployments.Add(Live(UserA, "x2", "dup"));
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.UniqueViolation, ((PostgresException)failure.InnerException!).SqlState);
            Assert.Equal("ux_deployments_user_name_active", ((PostgresException)failure.InnerException!).ConstraintName);

            await using var third = PostgresDeployDatabase.Open(testDb.ConnectionString);
            third.Deployments.Add(Live(UserA, "x3", "dup", stopped: true));                        // a stopped one is not an active one
            await third.SaveChangesAsync();
        }
        finally { await testDb.DisposeAsync(); }
    }

    // ---- the migration --------------------------------------------------------------------------------------------------------------

    private const string Previous = "20261123120000_AddDeploymentUpdates";
    private const string This = "20261125120000_AddActiveNameUniqueness";

    private static Task<int> InsertRawAsync(DeployDbContext db, string id, Guid user, string name, bool stopped = false)
    {
        // Parameterised (the migration under test runs on the schema as it was, which the entity model no longer matches, so the rows are written by hand).
        var url = $"https://{name}.awid.tech";
        const string image = "r/a@sha256:1";
        const string empty = "{}";
        return stopped
            ? db.Database.ExecuteSqlAsync($"INSERT INTO deployments (deployment_id, user_id, name, image_ref, public_url, status, created_at, stopped_at, restart_count, port, memory_mb, cpu_cores, disk_mb, health_check_path, env_vars_json, revision) VALUES ({id}, {user}, {name}, {image}, {url}, 'stopped', now(), now(), 0, 8080, 256, 0.25, 512, '/health', {empty}, 0)")
            : db.Database.ExecuteSqlAsync($"INSERT INTO deployments (deployment_id, user_id, name, image_ref, public_url, status, created_at, restart_count, port, memory_mb, cpu_cores, disk_mb, health_check_path, env_vars_json, revision) VALUES ({id}, {user}, {name}, {image}, {url}, 'running', now(), 0, 8080, 256, 0.25, 512, '/health', {empty}, 0)");
    }

    private static IMigrator Migrator(DeployDbContext db) => Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<IMigrator>(db);

    [PostgresFact]
    public async Task The_migration_adds_the_index_when_there_are_no_duplicates_including_stopped_ones_and_other_users_and_can_be_reverted()
    {
        var testDb = await PostgresTestDatabase.CreateAsync();
        try
        {
            await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
            var migrator = Migrator(db);
            await migrator.MigrateAsync(Previous);
            await InsertRawAsync(db, "r1", UserA, "web");
            await InsertRawAsync(db, "r2", UserA, "web", stopped: true);                            // history: a deleted one of the same name
            await InsertRawAsync(db, "r3", UserA, "web", stopped: true);
            await InsertRawAsync(db, "r4", UserB, "web");                                           // another user's

            await migrator.MigrateAsync(This);

            Assert.Contains("ux_deployments_user_name_active", await db.Database.SqlQueryRaw<string>("SELECT indexname AS \"Value\" FROM pg_indexes WHERE tablename = 'deployments'").ToListAsync());
            Assert.Equal(4, await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM deployments").SingleAsync());   // nothing was removed

            await migrator.MigrateAsync(Previous);                                                  // down
            Assert.DoesNotContain("ux_deployments_user_name_active", await db.Database.SqlQueryRaw<string>("SELECT indexname AS \"Value\" FROM pg_indexes WHERE tablename = 'deployments'").ToListAsync());
            Assert.Equal(4, await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM deployments").SingleAsync());
        }
        finally { await testDb.DisposeAsync(); }
    }

    [PostgresFact]
    public async Task The_migration_refuses_to_run_when_a_user_already_has_two_active_deployments_of_a_name_names_them_and_deletes_nothing()
    {
        var testDb = await PostgresTestDatabase.CreateAsync();
        try
        {
            await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
            var migrator = Migrator(db);
            await migrator.MigrateAsync(Previous);
            await InsertRawAsync(db, "d1", UserA, "twice");
            await InsertRawAsync(db, "d2", UserA, "twice");
            await InsertRawAsync(db, "d3", UserB, "fine");

            var failure = await Assert.ThrowsAnyAsync<Exception>(() => migrator.MigrateAsync(This));

            Assert.Contains("Cannot enforce unique active deployment names", failure.ToString());
            Assert.Contains("twice", failure.ToString());                                           // says which, so the operator can resolve it
            Assert.DoesNotContain("ux_deployments_user_name_active", await db.Database.SqlQueryRaw<string>("SELECT indexname AS \"Value\" FROM pg_indexes WHERE tablename = 'deployments'").ToListAsync());
            Assert.Equal(3, await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM deployments").SingleAsync());   // not one row was deleted or changed
            Assert.DoesNotContain(This, await db.Database.GetAppliedMigrationsAsync());

            // Once the operator has dealt with the duplicate (here: one of the two is deleted), the same migration goes through.
            await db.Database.ExecuteSqlRawAsync("UPDATE deployments SET stopped_at = now(), status = 'stopped' WHERE deployment_id = 'd2'");
            await migrator.MigrateAsync(This);
            Assert.Contains(This, await db.Database.GetAppliedMigrationsAsync());
        }
        finally { await testDb.DisposeAsync(); }
    }
}
