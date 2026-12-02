using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Awid.Tests.Deploy;

/// <summary>
/// The Deploy API's two plan limits below the HTTP layer: which deployments count as ACTIVE (running) and as SAVED (kept), the fallback for a Core that sends only the older
/// single count, and the real repository's atomic checks against PostgreSQL, also when creations and starts of one user race. The PostgreSQL tests are skipped when
/// AWID_TEST_POSTGRES is unset.
/// </summary>
public sealed class DeployPlanLimitTests
{
    private static readonly Guid User = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Other = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow.AddHours(-1);

    private static Deployment Row(Guid user, string id, string state) => new()
    {
        DeploymentId = id, UserId = user, Name = $"app-{id}", ImageRef = "r/a@sha256:" + new string('a', 64), PublicUrl = $"https://app-{id}.awid.tech",
        Status = state switch { "stopped" => DeploymentRepository.StatusStopped, "stopping" => DeploymentRepository.StatusStopping, "start-failed" => DeploymentRepository.StatusFailed,
            "deleted" => DeploymentRepository.StatusStopped, "crashlooping" => DeploymentRepository.StatusCrashLooping, _ => DeploymentRepository.StatusRunning },
        CreatedAt = T0, CreationCompletedAt = T0, Port = 8080, MemoryMb = 256, CpuCores = 0.1, DiskMb = 512, HealthCheckPath = "/health", EnvVarsJson = "{}",
        StopRequestedAt = state is "stopped" or "stopping" or "start-failed" or "starting-again" ? T0 : null,
        StoppedBy = state is "stopped" or "stopping" or "start-failed" or "starting-again" ? Lifecycle.ByOwner : null,
        StartRequestedAt = state == "starting-again" ? T0.AddMinutes(1) : null,
        StoppedAt = state == "deleted" ? T0 : null,
        DeleteConfirmedAt = state == "deleted" ? T0 : null,
    };

    // ---- what counts ------------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("running", true, true)]
    [InlineData("crashlooping", true, true)]          // it runs (and restarts): it uses its resources
    [InlineData("stopping", true, true)]              // its stop is not confirmed: the container still exists
    [InlineData("starting-again", true, true)]        // a start of a stopped deployment is in progress
    [InlineData("stopped", false, true)]              // stopped: kept, but no container, no CPU, memory or disk
    [InlineData("start-failed", false, true)]         // a start that failed leaves it stopped
    [InlineData("deleted", false, false)]
    public void A_deployment_counts_as_active_only_while_it_runs_and_as_saved_until_it_is_deleted(string state, bool active, bool saved)
    {
        var row = Row(User, "x", state);
        Assert.Equal((active, saved), (Lifecycle.IsActive(row), Lifecycle.IsSaved(row)));
    }

    [Fact]
    public void A_core_that_predates_the_two_counts_keeps_the_old_rule_every_kept_deployment_may_run()
    {
        var old = new DeployEntitlements { MaxDeployments = 2, MaxMemoryMb = 256, MaxCpuCores = 0.5, MaxDiskMb = 512 };
        Assert.Equal((2, 2), (old.SavedProjectLimit, old.ActiveDeploymentLimit));

        var current = old with { MaxActiveDeployments = 1, MaxSavedProjects = 3 };
        Assert.Equal((3, 1), (current.SavedProjectLimit, current.ActiveDeploymentLimit));

        // A running limit above the saved one cannot be used (a deployment must exist to run): it is capped.
        Assert.Equal(3, (current with { MaxActiveDeployments = 9 }).ActiveDeploymentLimit);
    }

    [Fact]
    public async Task The_in_memory_repository_applies_the_same_rules_saved_first_then_active()
    {
        var repo = new FakeDeploymentRepository();
        foreach (var row in new[] { Row(User, "s1", "stopped"), Row(User, "r1", "running"), Row(Other, "o1", "running") }) repo.Seed(row);

        Assert.Equal(CreateOutcome.ActiveDeploymentLimitReached, await repo.TryCreateAsync(Row(User, "n1", "running"), maxSavedProjects: 3, maxActiveDeployments: 1, default));
        Assert.Equal(CreateOutcome.SavedProjectLimitReached, await repo.TryCreateAsync(Row(User, "n1", "running"), maxSavedProjects: 2, maxActiveDeployments: 5, default));
        Assert.Equal(CreateOutcome.Created, await repo.TryCreateAsync(Row(User, "n1", "running"), maxSavedProjects: 3, maxActiveDeployments: 2, default));
        Assert.False(await repo.TryCreateAsync(Row(User, "n2", "running"), maxDeployments: 3, default));   // the older single count: 3 kept, so no fourth

        var start = await repo.TryBeginStartAsync("s1", User, DateTimeOffset.UtcNow, maxActiveDeployments: 2, default);
        Assert.Equal(LifecycleBeginOutcome.ActiveLimitReached, start.Outcome);
        Assert.Null((await repo.GetAsync("s1", default))!.StartRequestedAt);                          // refused: nothing changed
        Assert.Equal(LifecycleBeginOutcome.Started, (await repo.TryBeginStartAsync("s1", ownerId: null, DateTimeOffset.UtcNow, maxActiveDeployments: 2, default)).Outcome);   // an administrator is not bound by the plan
    }

    // ---- the real repository ----------------------------------------------------------------------------------------------------------------

    private static async Task<(PostgresTestDatabase TestDb, DeployDbContext Db)> DatabaseAsync(params Deployment[] seed)
    {
        var testDb = await PostgresTestDatabase.CreateAsync();
        var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        await db.Database.MigrateAsync();
        db.Deployments.AddRange(seed);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (testDb, db);
    }

    [PostgresFact]
    public async Task The_database_counts_running_and_kept_deployments_separately_and_a_stopped_one_keeps_its_slot()
    {
        var (testDb, db) = await DatabaseAsync(Row(User, "r1", "running"), Row(User, "s1", "stopped"), Row(User, "d1", "deleted"), Row(Other, "o1", "running"));
        await using var _ = testDb;
        await using var __ = db;
        var repo = new DeploymentRepository(db);

        // Kept: r1 and s1 (d1 is deleted); running: r1.
        Assert.Equal(CreateOutcome.ActiveDeploymentLimitReached, await repo.TryCreateAsync(Row(User, "n1", "running"), 3, 1, default));
        Assert.Equal(CreateOutcome.SavedProjectLimitReached, await repo.TryCreateAsync(Row(User, "n1", "running"), 2, 5, default));
        Assert.Equal(CreateOutcome.Created, await repo.TryCreateAsync(Row(User, "n1", "running"), 3, 2, default));
        Assert.Equal(CreateOutcome.SavedProjectLimitReached, await repo.TryCreateAsync(Row(User, "n2", "running"), 3, 9, default));

        // A start is bound by the running limit (r1 and n1 run now), not by the saved one; nothing changes when it is refused.
        Assert.Equal(LifecycleBeginOutcome.ActiveLimitReached, (await repo.TryBeginStartAsync("s1", User, DateTimeOffset.UtcNow, 2, default)).Outcome);
        Assert.Null((await repo.GetAsync("s1", default))!.StartRequestedAt);
        Assert.Equal(LifecycleBeginOutcome.Started, (await repo.TryBeginStartAsync("s1", User, DateTimeOffset.UtcNow, 3, default)).Outcome);

        // Nothing was deleted to make room at any point, and another user's deployments were never counted.
        Assert.Equal(3, await db.Deployments.CountAsync(d => d.UserId == User && d.StoppedAt == null));
        Assert.Equal(1, await db.Deployments.CountAsync(d => d.UserId == Other));
    }

    [PostgresFact]
    public async Task Racing_creations_and_starts_of_one_user_never_run_more_than_the_limit()
    {
        // Two stopped deployments to start, and room to create more: with a running limit of 2, whatever the order, at most 2 may end up running.
        var (testDb, seedDb) = await DatabaseAsync(Row(User, "s1", "stopped"), Row(User, "s2", "stopped"));
        await using var _ = testDb;
        await seedDb.DisposeAsync();

        var tasks = new List<Task<bool>>();
        for (var i = 0; i < 6; i++)
        {
            var n = i;
            tasks.Add(Task.Run(async () =>
            {
                await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
                var repo = new DeploymentRepository(db);
                return n < 2
                    ? (await repo.TryBeginStartAsync(n == 0 ? "s1" : "s2", User, DateTimeOffset.UtcNow, 2, default)).Outcome == LifecycleBeginOutcome.Started
                    : await repo.TryCreateAsync(Row(User, $"c{n}", "running"), 10, 2, default) == CreateOutcome.Created;
            }));
        }
        var won = (await Task.WhenAll(tasks)).Count(x => x);

        await using var check = PostgresDeployDatabase.Open(testDb.ConnectionString);
        var rows = await check.Deployments.AsNoTracking().Where(d => d.UserId == User).ToListAsync();
        Assert.Equal(2, won);
        Assert.Equal(2, rows.Count(Lifecycle.IsActive));
    }
}
