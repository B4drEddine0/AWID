using System.Net;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Deploy;

/// <summary>
/// The update flow against the REAL repository (PostgreSQL: row locks, revision-guarded writes, the partial index), with only the Runtime Manager faked. Each updater gets its own
/// DbContext, as each request does in production. Skipped when AWID_TEST_POSTGRES is unset (a skip is not a pass).
/// </summary>
public sealed class DeploymentUpdaterPostgresTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private static readonly Guid User = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string OldImage = "registry.example.com/22222222-2222-2222-2222-222222222222/app@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string NewImage = "registry.example.com/22222222-2222-2222-2222-222222222222/app@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private sealed class Fixture(PostgresTestDatabase testDb) : IAsyncDisposable
    {
        public string ConnectionString => testDb.ConnectionString;
        public FakeRuntimeClient Runtime { get; } = new();

        public static async Task<Fixture> CreateAsync()
        {
            var testDb = await PostgresTestDatabase.CreateAsync();
            await using (var db = PostgresDeployDatabase.Open(testDb.ConnectionString)) await db.Database.MigrateAsync();
            return new Fixture(testDb);
        }

        public async Task SeedAsync()
        {
            await using var db = PostgresDeployDatabase.Open(ConnectionString);
            db.Deployments.Add(new Deployment
            {
                DeploymentId = Id, UserId = User, Name = "test-app", ImageRef = OldImage, PublicUrl = "https://test-app.awid.tech",
                Status = DeploymentRepository.StatusRunning, CreatedAt = DateTimeOffset.UtcNow.AddHours(-1), CreationCompletedAt = DateTimeOffset.UtcNow.AddHours(-1),
                Port = 8080, MemoryMb = 256, CpuCores = 0.25, DiskMb = 512, HealthCheckPath = "/health", EnvVarsJson = "{\"MODE\":\"old\"}",
            });
            await db.SaveChangesAsync();
        }

        public async Task<Deployment> ReadAsync()
        {
            await using var db = PostgresDeployDatabase.Open(ConnectionString);
            return await db.Deployments.AsNoTracking().SingleAsync(d => d.DeploymentId == Id);
        }

        /// <summary>An updater with its own DbContext (one per "request") and its own tracker (one per "process").</summary>
        public (DeploymentUpdater Updater, DeployDbContext Db, UpdateTracker Tracker) NewUpdater(UpdateTracker? tracker = null)
        {
            var db = PostgresDeployDatabase.Open(ConnectionString);
            var repo = new DeploymentRepository(db);
            var time = TimeProvider.System;
            tracker ??= new UpdateTracker(time);
            var updater = new DeploymentUpdater(repo, Runtime, new DeletionConfirmer(repo, Runtime, time, NullLogger<DeletionConfirmer>.Instance), tracker,
                TestEnvironment.Shared, Options.Create(new DeployOptions()), time, NullLogger<DeploymentUpdater>.Instance);
            return (updater, db, tracker);
        }

        public ValueTask DisposeAsync() => testDb.DisposeAsync();
    }

    private static DeploymentConfig Next() => new(NewImage, 9090, 384, 0.5, 1024, "/ready", "{\"MODE\":\"new\"}");

    private static StartResponse Applied(StartRequest r) => new()
    {
        DeploymentId = r.DeploymentId, ContainerId = "n1", PublicUrl = "https://test-app.awid.tech",
        AppliedMemoryMb = 300, AppliedCpuCores = 0.4, AppliedDiskMb = 800, AppliedPidsLimit = 128,
    };

    private static void AssertOld(Deployment row)
    {
        Assert.Equal((OldImage, 8080, 256, 0.25, 512, "/health", "{\"MODE\":\"old\"}"), (row.ImageRef, row.Port, row.MemoryMb, row.CpuCores, row.DiskMb, row.HealthCheckPath, row.EnvVarsJson));
        Assert.Null(row.UpdateStartedAt);
        Assert.Null(row.PreviousConfigJson);
        Assert.Null(row.StoppedAt);
        Assert.Null(row.DeleteConfirmedAt);
    }

    [PostgresFact]
    public async Task A_successful_update_keeps_the_new_configuration_with_the_limits_that_were_applied_and_drops_the_saved_one()
    {
        await using var f = await Fixture.CreateAsync();
        await f.SeedAsync();
        f.Runtime.ReplaceBehavior = (r, _) => Task.FromResult(Applied(r));
        var (updater, db, _) = f.NewUpdater();
        await using var dbScope = db;

        var outcome = await updater.UpdateAsync(User, Id, "test-app", Next(), default);

        Assert.Equal(UpdateKind.Updated, outcome.Kind);
        var row = await f.ReadAsync();
        Assert.Equal((NewImage, 9090, 300, 0.4, 800, "/ready", DeploymentRepository.StatusStarting), (row.ImageRef, row.Port, row.MemoryMb, row.CpuCores, row.DiskMb, row.HealthCheckPath, row.Status));
        Assert.Null(row.UpdateStartedAt);
        Assert.Null(row.PreviousConfigJson);
        Assert.NotNull(row.UpdatedAt);
        Assert.Equal(1, row.Revision);
        Assert.Null(row.StoppedAt);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_update_restores_the_previous_configuration_exactly_and_the_row_stays_wanted(bool rolledBack)
    {
        await using var f = await Fixture.CreateAsync();
        await f.SeedAsync();
        f.Runtime.ReplaceBehavior = (_, _) => Task.FromException<StartResponse>(new RuntimeException("rejected", HttpStatusCode.BadGateway, "pull failed") { RolledBack = rolledBack });
        var (updater, db, _) = f.NewUpdater();
        await using var dbScope = db;

        var outcome = await updater.UpdateAsync(User, Id, "test-app", Next(), default);

        Assert.Equal(rolledBack ? UpdateKind.RolledBack : UpdateKind.NotRestored, outcome.Kind);
        var row = await f.ReadAsync();
        AssertOld(row);
        Assert.Equal(rolledBack ? DeploymentRepository.StatusStarting : DeploymentRepository.StatusFailed, row.Status);
        Assert.Contains("pull failed", row.LastError);
        Assert.Empty(f.Runtime.StopCalls);
    }

    [PostgresFact]
    public async Task Updates_from_several_processes_at_once_begin_exactly_once()
    {
        await using var f = await Fixture.CreateAsync();
        await f.SeedAsync();
        var inReplace = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        f.Runtime.ReplaceBehavior = async (r, _) => { inReplace.TrySetResult(); await release.Task; return Applied(r); };

        // Six "processes": each has its own tracker, so only the database can keep them apart.
        var updaters = Enumerable.Range(0, 6).Select(_ => f.NewUpdater()).ToList();
        try
        {
            var tasks = updaters.Select(u => Task.Run(() => u.Updater.UpdateAsync(User, Id, "test-app", Next(), default))).ToList();
            await inReplace.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await Task.Delay(500);                                                                // the five that lost have finished by now; the winner waits for the gate
            Assert.Equal(5, tasks.Count(t => t.IsCompleted));

            release.SetResult();
            var outcomes = await Task.WhenAll(tasks);

            Assert.Equal(1, outcomes.Count(o => o.Kind == UpdateKind.Updated));
            Assert.All(outcomes.Where(o => o.Kind != UpdateKind.Updated), o => Assert.Equal((UpdateKind.Refused, UpdateBeginOutcome.AlreadyUpdating), (o.Kind, o.Begin)));
            Assert.Single(f.Runtime.ReplaceCalls);
            var row = await f.ReadAsync();
            Assert.Equal((NewImage, 1), (row.ImageRef, row.Revision));
            Assert.Null(row.UpdateStartedAt);
        }
        finally
        {
            foreach (var u in updaters) await u.Db.DisposeAsync();
        }
    }

    [PostgresFact]
    public async Task An_update_left_open_by_a_dead_process_is_rolled_back_by_the_next_one_and_the_deployment_survives()
    {
        await using var f = await Fixture.CreateAsync();
        await f.SeedAsync();

        // The dead process: it began (new configuration on the row, old one saved) and died.
        await using (var db = PostgresDeployDatabase.Open(f.ConnectionString))
        {
            var begin = await new DeploymentRepository(db).TryBeginUpdateAsync(Id, User, Next(), DateTimeOffset.UtcNow.AddMinutes(-5), default);
            Assert.Equal(UpdateBeginOutcome.Started, begin.Outcome);
        }
        var open = await f.ReadAsync();
        Assert.NotNull(open.UpdateStartedAt);
        Assert.Equal(NewImage, open.ImageRef);

        // The next process.
        f.Runtime.SetStatus(Id, DeployTestData.RuntimeStatus(Id, DeploymentStatus.Running));
        var (updater, db2, _) = f.NewUpdater();
        await using var dbScope = db2;

        var resolved = await updater.RecoverInterruptedAsync(default);

        Assert.Equal(1, resolved);
        var call = Assert.Single(f.Runtime.ReplaceCalls);
        Assert.Equal((OldImage, 8080, "/health"), (call.ImageRef, call.Port, call.HealthCheckPath));
        var row = await f.ReadAsync();
        AssertOld(row);
        Assert.Equal(DeploymentRepository.StatusStarting, row.Status);
        Assert.Empty(f.Runtime.StopCalls);
    }

    [PostgresFact]
    public async Task A_delete_that_lands_during_the_update_wins_in_the_database_too()
    {
        await using var f = await Fixture.CreateAsync();
        await f.SeedAsync();
        f.Runtime.ReplaceBehavior = async (r, _) =>
        {
            await using var other = PostgresDeployDatabase.Open(f.ConnectionString);
            await new DeploymentRepository(other).RequestDeletionAsync(Id, DateTimeOffset.UtcNow, DeploymentRepository.StatusDeleting, null, default);
            return Applied(r);
        };
        var (updater, db, _) = f.NewUpdater();
        await using var dbScope = db;

        var outcome = await updater.UpdateAsync(User, Id, "test-app", Next(), default);

        Assert.Equal(UpdateKind.Deleted, outcome.Kind);
        var row = await f.ReadAsync();
        Assert.NotNull(row.StoppedAt);
        Assert.NotNull(row.DeleteConfirmedAt);                                                  // the update asked for the teardown again and it was confirmed
        Assert.Null(row.UpdatedAt);
        Assert.Single(f.Runtime.StopCalls);
    }
}
