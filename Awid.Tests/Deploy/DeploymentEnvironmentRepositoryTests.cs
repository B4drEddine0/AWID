using Awid.Deploy.Data;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Awid.Tests.Deploy;

/// <summary>
/// <see cref="DeploymentRepository.TryBeginUpdateAsync"/> against a real PostgreSQL: which environment an update or a restart ends up with is decided UNDER THE ROW LOCK, from the row as it is
/// then - so an update that leaves the environment out, or a restart, can never write back an older value read before another request committed.
/// </summary>
public sealed class DeploymentEnvironmentRepositoryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid User = Guid.Parse("11111111-aaaa-aaaa-aaaa-111111111111");
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private const string OldImage = "r/a@sha256:aaaa";
    private const string NewImage = "r/a@sha256:bbbb";

    private static async Task<(PostgresTestDatabase Database, DeploymentRepository Repo, DeployDbContext Db)> OpenAsync(string env = "dp1:ORIGINAL")
    {
        var testDb = await PostgresTestDatabase.CreateAsync();
        var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        await db.Database.MigrateAsync();
        var repo = new DeploymentRepository(db);
        Assert.True(await repo.TryCreateAsync(new Deployment
        {
            DeploymentId = Id, UserId = User, Name = "web", ImageRef = OldImage, PublicUrl = "https://web.awid.tech", Status = DeploymentRepository.StatusRunning,
            CreatedAt = T0.AddDays(-1), CreationCompletedAt = T0.AddDays(-1), Port = 8080, MemoryMb = 256, CpuCores = 0.25, DiskMb = 512, HealthCheckPath = "/health", EnvVarsJson = env,
        }, 5, default));
        return (testDb, repo, db);
    }

    private static DeploymentConfig Next(string env) => new(NewImage, 9090, 384, 0.5, 1024, "/ready", env);

    private static async Task<Deployment> ReadAsync(string connectionString)
    {
        await using var db = PostgresDeployDatabase.Open(connectionString);
        return await db.Deployments.AsNoTracking().SingleAsync(d => d.DeploymentId == Id);
    }

    [PostgresFact]
    public async Task An_update_that_keeps_the_environment_takes_everything_else_from_the_request_and_the_environment_from_the_row()
    {
        var (testDb, repo, db) = await OpenAsync("dp1:ORIGINAL");
        try
        {
            var begin = await repo.TryBeginUpdateAsync(Id, User, Next("dp1:FROM-THE-REQUEST"), T0, default, keepEnvironment: true);

            Assert.Equal(UpdateBeginOutcome.Started, begin.Outcome);
            Assert.Equal("dp1:ORIGINAL", begin.Next!.EnvVarsJson);                                  // the effective configuration the caller starts the container with
            Assert.Equal(NewImage, begin.Next.ImageRef);
            var row = await ReadAsync(testDb.ConnectionString);
            Assert.Equal((NewImage, 9090, "dp1:ORIGINAL", DeploymentRepository.StatusUpdating, 1), (row.ImageRef, row.Port, row.EnvVarsJson, row.Status, row.Revision));
            Assert.Equal("dp1:ORIGINAL", DeploymentConfig.TryParse(row.PreviousConfigJson)!.EnvVarsJson);   // and the saved copy for a rollback
            Assert.Equal(OldImage, DeploymentConfig.TryParse(row.PreviousConfigJson)!.ImageRef);
        }
        finally { await db.DisposeAsync(); await testDb.DisposeAsync(); }
    }

    [PostgresFact]
    public async Task An_update_that_does_not_keep_the_environment_replaces_it()
    {
        var (testDb, repo, db) = await OpenAsync("dp1:ORIGINAL");
        try
        {
            var begin = await repo.TryBeginUpdateAsync(Id, User, Next("dp1:FROM-THE-REQUEST"), T0, default, keepEnvironment: false);

            Assert.Equal("dp1:FROM-THE-REQUEST", begin.Next!.EnvVarsJson);
            Assert.Equal("dp1:FROM-THE-REQUEST", (await ReadAsync(testDb.ConnectionString)).EnvVarsJson);
            Assert.Equal("dp1:ORIGINAL", DeploymentConfig.TryParse((await ReadAsync(testDb.ConnectionString)).PreviousConfigJson)!.EnvVarsJson);
        }
        finally { await db.DisposeAsync(); await testDb.DisposeAsync(); }
    }

    [PostgresFact]
    public async Task A_restart_changes_no_configuration_and_saves_it_for_the_rollback()
    {
        var (testDb, repo, db) = await OpenAsync("dp1:ORIGINAL");
        try
        {
            var begin = await repo.TryBeginUpdateAsync(Id, User, next: null, T0, default);

            Assert.Equal(UpdateBeginOutcome.Started, begin.Outcome);
            Assert.Equal(begin.Previous, begin.Next);
            var row = await ReadAsync(testDb.ConnectionString);
            Assert.Equal((OldImage, 8080, 256, "/health", "dp1:ORIGINAL", DeploymentRepository.StatusUpdating, 1), (row.ImageRef, row.Port, row.MemoryMb, row.HealthCheckPath, row.EnvVarsJson, row.Status, row.Revision));
            Assert.NotNull(row.UpdateStartedAt);
            Assert.Equal(begin.Previous, DeploymentConfig.TryParse(row.PreviousConfigJson));

            Assert.True(await repo.CompleteUpdateAsync(Id, begin.Revision, T0.AddSeconds(5), DeploymentRepository.StatusStarting, default));
            Assert.Equal(T0.AddSeconds(5).ToUnixTimeSeconds(), (await ReadAsync(testDb.ConnectionString)).UpdatedAt!.Value.ToUnixTimeSeconds());   // what a client that lost the answer looks at
        }
        finally { await db.DisposeAsync(); await testDb.DisposeAsync(); }
    }

    [PostgresFact]
    public async Task A_restart_that_begins_after_an_update_finished_restarts_the_updated_configuration_not_the_one_read_before()
    {
        var (testDb, repo, db) = await OpenAsync("dp1:ORIGINAL");
        try
        {
            var update = await repo.TryBeginUpdateAsync(Id, User, Next("dp1:UPDATED"), T0, default);
            Assert.True(await repo.CompleteUpdateAsync(Id, update.Revision, T0.AddSeconds(5), DeploymentRepository.StatusRunning, default));

            var restart = await repo.TryBeginUpdateAsync(Id, User, next: null, T0.AddSeconds(10), default);

            Assert.Equal((NewImage, 9090, "dp1:UPDATED"), (restart.Next!.ImageRef, restart.Next.Port, restart.Next.EnvVarsJson));
            Assert.Equal(2, restart.Revision);
        }
        finally { await db.DisposeAsync(); await testDb.DisposeAsync(); }
    }

    [PostgresFact]
    public async Task A_restart_and_an_update_racing_for_one_deployment_take_turns_exactly_one_begins()
    {
        var (testDb, repo, db) = await OpenAsync("dp1:ORIGINAL");
        try
        {
            var outcomes = await Task.WhenAll(Enumerable.Range(0, 6).Select(async i =>
            {
                await using var other = PostgresDeployDatabase.Open(testDb.ConnectionString);
                var r = new DeploymentRepository(other);
                return (await (i % 2 == 0 ? r.TryBeginUpdateAsync(Id, User, null, T0, default) : r.TryBeginUpdateAsync(Id, User, Next("dp1:X"), T0, default, keepEnvironment: true))).Outcome;
            }));

            Assert.Equal(1, outcomes.Count(o => o == UpdateBeginOutcome.Started));
            Assert.Equal(5, outcomes.Count(o => o == UpdateBeginOutcome.AlreadyUpdating));
            Assert.Equal(1, (await ReadAsync(testDb.ConnectionString)).Revision);
        }
        finally { await db.DisposeAsync(); await testDb.DisposeAsync(); }
    }

    [PostgresFact]
    public async Task Restart_and_update_are_refused_for_somebody_elses_deleted_or_unknown_deployments_by_the_same_rules()
    {
        var (testDb, repo, db) = await OpenAsync();
        try
        {
            Assert.Equal(UpdateBeginOutcome.NotFound, (await repo.TryBeginUpdateAsync(Id, Guid.NewGuid(), null, T0, default)).Outcome);
            Assert.Equal(UpdateBeginOutcome.NotFound, (await repo.TryBeginUpdateAsync("ffffffffffffffffffffffffffffffff", User, null, T0, default)).Outcome);
            await repo.RequestDeletionAsync(Id, T0, DeploymentRepository.StatusDeleting, null, default);
            Assert.Equal(UpdateBeginOutcome.NotActive, (await repo.TryBeginUpdateAsync(Id, User, null, T0, default)).Outcome);
            Assert.Equal(0, (await ReadAsync(testDb.ConnectionString)).Revision);
        }
        finally { await db.DisposeAsync(); await testDb.DisposeAsync(); }
    }
}
