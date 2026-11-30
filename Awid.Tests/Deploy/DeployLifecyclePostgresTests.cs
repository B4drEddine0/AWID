using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Awid.Tests.Deploy;

/// <summary>
/// Stop and start against the real database: the migration (columns and the append-only history table), the row-locked transitions of <see cref="DeploymentRepository"/>, two
/// concurrent stops of one deployment, and the trigger that refuses to rewrite history. Skipped when AWID_TEST_POSTGRES is unset.
/// </summary>
public sealed class DeployLifecyclePostgresTests
{
    private const string Id = "d1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private static readonly Guid User = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string Image = "registry.example.com/22222222-2222-2222-2222-222222222222/app@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static async Task<PostgresTestDatabase> SeededAsync()
    {
        var testDb = await PostgresTestDatabase.CreateAsync();
        await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        await db.Database.MigrateAsync();
        db.Deployments.Add(new Deployment
        {
            DeploymentId = Id, UserId = User, Name = "test-app", ImageRef = Image, PublicUrl = "https://test-app.awid.tech", Status = DeploymentRepository.StatusRunning,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-1), CreationCompletedAt = DateTimeOffset.UtcNow.AddHours(-1), EnvVarsJson = "dp1:v1",
        });
        await db.SaveChangesAsync();
        return testDb;
    }

    [PostgresFact]
    public async Task Stop_and_start_move_through_their_states_and_never_touch_deletion()
    {
        await using var testDb = await SeededAsync();
        await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        var repo = new DeploymentRepository(db);

        Assert.Equal(LifecycleBeginOutcome.NotFound, (await repo.TryBeginStopAsync(Id, Guid.NewGuid(), Lifecycle.ByOwner, DateTimeOffset.UtcNow, default)).Outcome);
        Assert.Equal(LifecycleBeginOutcome.NotStopped, (await repo.TryBeginStartAsync(Id, User, DateTimeOffset.UtcNow, default)).Outcome);

        Assert.Equal(LifecycleBeginOutcome.Started, (await repo.TryBeginStopAsync(Id, User, Lifecycle.ByOwner, DateTimeOffset.UtcNow, default)).Outcome);
        Assert.Equal(LifecycleBeginOutcome.StillStopping, (await repo.TryBeginStartAsync(Id, User, DateTimeOffset.UtcNow, default)).Outcome);
        Assert.Equal(UpdateBeginOutcome.Stopped, (await repo.TryBeginUpdateAsync(Id, User, null, DateTimeOffset.UtcNow, default)).Outcome);
        await repo.UpdateStatusAsync(Id, DeploymentRepository.StatusRunning, null, default);   // the reconciliation's copy must not overwrite a stopped row
        Assert.True(await repo.CompleteStopAsync(Id, default));
        Assert.Equal(LifecycleBeginOutcome.AlreadyStopped, (await repo.TryBeginStopAsync(Id, User, Lifecycle.ByOwner, DateTimeOffset.UtcNow, default)).Outcome);

        Assert.Equal(LifecycleBeginOutcome.Started, (await repo.TryBeginStartAsync(Id, User, DateTimeOffset.UtcNow, default)).Outcome);
        Assert.Equal(LifecycleBeginOutcome.Busy, (await repo.TryBeginStopAsync(Id, User, Lifecycle.ByOwner, DateTimeOffset.UtcNow, default)).Outcome);
        Assert.True(await repo.FailStartAsync(Id, "the image could not be pulled", default));
        var failed = await repo.GetAsync(Id, default);
        Assert.Equal(("failed", true, (DateTimeOffset?)null), (failed!.Status, failed.StopRequestedAt is not null, failed.StoppedAt));

        Assert.Equal(LifecycleBeginOutcome.Started, (await repo.TryBeginStartAsync(Id, User, DateTimeOffset.UtcNow, default)).Outcome);
        Assert.True(await repo.CompleteStartAsync(Id, DateTimeOffset.UtcNow, default));
        var running = await repo.GetAsync(Id, default);
        Assert.Equal((null, null, null, (DateTimeOffset?)null), (running!.StopRequestedAt, running.StartRequestedAt, running.StoppedBy, running.StoppedAt));
        Assert.NotNull(running.LastUsageReportedAt);

        // An administrator's stop: the owner may not start it.
        Assert.Equal(LifecycleBeginOutcome.Started, (await repo.TryBeginStopAsync(Id, null, Lifecycle.ByAdmin, DateTimeOffset.UtcNow, default)).Outcome);
        await repo.CompleteStopAsync(Id, default);
        Assert.Equal(LifecycleBeginOutcome.StoppedByAdmin, (await repo.TryBeginStartAsync(Id, User, DateTimeOffset.UtcNow, default)).Outcome);
        Assert.Equal(LifecycleBeginOutcome.Started, (await repo.TryBeginStartAsync(Id, null, DateTimeOffset.UtcNow, default)).Outcome);
    }

    [PostgresFact]
    public async Task Two_concurrent_stops_of_one_deployment_take_turns_on_the_row_lock()
    {
        await using var testDb = await SeededAsync();
        async Task<LifecycleBeginOutcome> StopAsync()
        {
            await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
            var outcome = (await new DeploymentRepository(db).TryBeginStopAsync(Id, User, Lifecycle.ByOwner, DateTimeOffset.UtcNow, default)).Outcome;
            if (outcome == LifecycleBeginOutcome.Started) await new DeploymentRepository(db).CompleteStopAsync(Id, default);
            return outcome;
        }

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(StopAsync)));
        Assert.Contains(LifecycleBeginOutcome.Started, outcomes);
        Assert.All(outcomes, o => Assert.Contains(o, new[] { LifecycleBeginOutcome.Started, LifecycleBeginOutcome.AlreadyStopped }));
    }

    [PostgresFact]
    public async Task The_history_is_searchable_and_append_only()
    {
        await using var testDb = await SeededAsync();
        await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        var store = new DeploymentEventStore(db);
        await store.AppendAsync(new DeploymentEvent { DeploymentId = Id, UserId = User, DeploymentName = "test-app", Type = DeploymentEventTypes.Stopped, Actor = "owner", Message = "100% stopped_now", CreatedAt = DateTimeOffset.UtcNow }, default);
        await store.AppendAsync(new DeploymentEvent { DeploymentId = Id, UserId = User, DeploymentName = "test-app", Type = DeploymentEventTypes.Started, Actor = "owner", CreatedAt = DateTimeOffset.UtcNow }, default);

        Assert.Equal(2, (await store.ListAsync(new DeploymentEventQuery { DeploymentId = Id }, default)).Count);
        Assert.Single(await store.ListAsync(new DeploymentEventQuery { Text = "100%" }, default));               // % is searched literally
        Assert.Empty(await store.ListAsync(new DeploymentEventQuery { Text = "stopped%now" }, default));
        Assert.Single(await store.ListAsync(new DeploymentEventQuery { Types = [DeploymentEventTypes.Started] }, default));

        await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("UPDATE deployment_events SET message = 'rewritten'"));
        await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM deployment_events"));
        Assert.Equal(2, await db.DeploymentEvents.CountAsync());
    }

    [PostgresFact]
    public async Task The_admin_search_runs_on_the_database()
    {
        await using var testDb = await SeededAsync();
        await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        var repo = new DeploymentRepository(db);

        Assert.Equal(1, (await repo.SearchAsync(new DeploymentSearch { Text = "TEST" }, default)).Total);
        Assert.Equal(1, (await repo.SearchAsync(new DeploymentSearch { State = "running", UserId = User }, default)).Total);
        Assert.Equal(0, (await repo.SearchAsync(new DeploymentSearch { State = "stopped" }, default)).Total);
        Assert.Equal(0, (await repo.SearchAsync(new DeploymentSearch { Text = "_" }, default)).Total);   // _ is searched literally
    }
}
