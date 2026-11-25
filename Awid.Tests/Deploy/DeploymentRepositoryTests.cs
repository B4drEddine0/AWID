using Awid.Deploy.Data;
using Microsoft.EntityFrameworkCore;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Deploy;

/// <summary>
/// Integration tests for <see cref="DeploymentRepository"/>.
/// Require a live PostgreSQL instance (skipped when AWID_TEST_POSTGRES is unset;
/// a skip is NOT a pass — all tests must run and pass against a real database).
/// Each test gets its own fresh throwaway database with the Deploy migration applied.
/// </summary>
public sealed class DeploymentRepositoryTests
{
    private static async Task<RepoFixture> CreateRepoAsync(CancellationToken ct = default)
    {
        var testDb = await PostgresTestDatabase.CreateAsync();
        var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        await db.Database.MigrateAsync(ct);
        return new RepoFixture(testDb, db);
    }

    private sealed class RepoFixture(PostgresTestDatabase testDb, DeployDbContext db) : IAsyncDisposable
    {
        public DeploymentRepository Repo { get; } = new DeploymentRepository(db);
        public string ConnectionString => testDb.ConnectionString;

        public async ValueTask DisposeAsync()
        {
            await db.DisposeAsync();
            await testDb.DisposeAsync();
        }
    }

    /// <param name="name">Defaults to a name of its own: a user cannot have two ACTIVE deployments of one name.</param>
    private static Deployment Make(Guid? userId = null, string? id = null, bool stopped = false, string? name = null)
    {
        var deploymentId = id ?? Guid.NewGuid().ToString("N");
        name ??= "app-" + deploymentId[..Math.Min(12, deploymentId.Length)];
        return new()
        {
            DeploymentId = deploymentId,
            UserId = userId ?? Guid.NewGuid(),
            Name = name,
            ImageRef = "registry/app@sha256:abc",
            PublicUrl = $"https://{name}.awid.tech",
            Status = stopped ? DeploymentRepository.StatusStopped : DeploymentRepository.StatusRunning,
            CreatedAt = DateTimeOffset.UtcNow,
            StoppedAt = stopped ? DateTimeOffset.UtcNow : null,
        };
    }

    // ---- Create / limit enforcement -------------------------------------------------

    [PostgresFact]
    public async Task TryCreate_inserts_deployment_and_returns_true_under_limit()
    {
        await using var f = await CreateRepoAsync();
        var d = Make();

        var result = await f.Repo.TryCreateAsync(d, maxDeployments: 2, CancellationToken.None);

        Assert.True(result);
        var fetched = await f.Repo.GetAsync(d.DeploymentId, CancellationToken.None);
        Assert.NotNull(fetched);
        Assert.Equal(d.UserId, fetched.UserId);
    }

    [PostgresFact]
    public async Task TryCreate_returns_false_when_at_limit()
    {
        await using var f = await CreateRepoAsync();
        var userId = Guid.NewGuid();
        await f.Repo.TryCreateAsync(Make(userId, "d1"), maxDeployments: 2, CancellationToken.None);
        await f.Repo.TryCreateAsync(Make(userId, "d2"), maxDeployments: 2, CancellationToken.None);

        var third = await f.Repo.TryCreateAsync(Make(userId, "d3"), maxDeployments: 2, CancellationToken.None);

        Assert.False(third);
        Assert.Null(await f.Repo.GetAsync("d3", CancellationToken.None));
    }

    [PostgresFact]
    public async Task TryCreate_does_not_count_stopped_deployments_against_limit()
    {
        await using var f = await CreateRepoAsync();
        var userId = Guid.NewGuid();
        // Stopped deployment should not count toward the limit.
        await f.Repo.TryCreateAsync(Make(userId, "stopped", stopped: true), maxDeployments: 1, CancellationToken.None);

        var result = await f.Repo.TryCreateAsync(Make(userId, "active"), maxDeployments: 1, CancellationToken.None);

        Assert.True(result);
    }

    [PostgresFact]
    public async Task TryCreate_concurrent_requests_enforce_quota_at_limit()
    {
        // Both transactions start with the user ALREADY at quota.
        // The existing row is committed before either starts, so both must return false.
        var testDb = await PostgresTestDatabase.CreateAsync();
        try
        {
            var db0 = PostgresDeployDatabase.Open(testDb.ConnectionString);
            await db0.Database.MigrateAsync();
            var userId = Guid.NewGuid();
            // Pre-create one deployment so the user is at maxDeployments = 1.
            await new DeploymentRepository(db0).TryCreateAsync(Make(userId, "existing"), maxDeployments: 1, CancellationToken.None);
            await db0.DisposeAsync();

            // A barrier ensures both tasks acquire their DB connections before either proceeds,
            // maximising the chance they read the same committed snapshot.
            var barrier = new Barrier(2);

            var t1 = Task.Run(async () =>
            {
                await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
                barrier.SignalAndWait();
                return await new DeploymentRepository(db).TryCreateAsync(
                    Make(userId, "race-a"), maxDeployments: 1, CancellationToken.None);
            });
            var t2 = Task.Run(async () =>
            {
                await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
                barrier.SignalAndWait();
                return await new DeploymentRepository(db).TryCreateAsync(
                    Make(userId, "race-b"), maxDeployments: 1, CancellationToken.None);
            });

            var results = await Task.WhenAll(t1, t2);

            // Both must fail: the existing row is already committed, so the quota count
            // taken under the per-user advisory lock sees it in both transactions.
            Assert.All(results, r => Assert.False(r));
        }
        finally
        {
            await testDb.DisposeAsync();
        }
    }

    [PostgresFact]
    public async Task TryCreate_concurrent_requests_one_slot_remaining_never_exceeds_quota()
    {
        // User has (maxDeployments - 1) active deployments: exactly one slot remains.
        // Two tasks race for that last slot. The quota must be strictly enforced: the per-user
        // advisory lock serialises the creates, and the count taken after the lock is granted
        // (READ COMMITTED, fresh snapshot per statement) sees the winner's committed row.
        const int maxDeployments = 2;
        var testDb = await PostgresTestDatabase.CreateAsync();
        try
        {
            var db0 = PostgresDeployDatabase.Open(testDb.ConnectionString);
            await db0.Database.MigrateAsync();
            var userId = Guid.NewGuid();

            // Seed (maxDeployments - 1) active deployments: one slot remains.
            for (var i = 0; i < maxDeployments - 1; i++)
                await new DeploymentRepository(db0).TryCreateAsync(
                    Make(userId, $"seed-{i}"), maxDeployments, CancellationToken.None);
            await db0.DisposeAsync();

            // Both tasks open their connections, then both release the barrier and
            // enter TryCreateAsync at the same time to maximise transaction overlap.
            var barrier = new Barrier(participantCount: 2);
            var t1 = Task.Run(async () =>
            {
                await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
                barrier.SignalAndWait();
                return await new DeploymentRepository(db).TryCreateAsync(
                    Make(userId, "race-slot-a"), maxDeployments, CancellationToken.None);
            });
            var t2 = Task.Run(async () =>
            {
                await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
                barrier.SignalAndWait();
                return await new DeploymentRepository(db).TryCreateAsync(
                    Make(userId, "race-slot-b"), maxDeployments, CancellationToken.None);
            });

            await Task.WhenAll(t1, t2);

            // Core invariant: active count must never exceed the declared quota.
            await using var verifyDb = PostgresDeployDatabase.Open(testDb.ConnectionString);
            var dbCount = await new DeploymentRepository(verifyDb)
                .CountActiveForUserAsync(userId, CancellationToken.None);
            Assert.True(
                dbCount <= maxDeployments,
                $"Quota exceeded: {dbCount} active deployments but limit is {maxDeployments}.");
        }
        finally
        {
            await testDb.DisposeAsync();
        }
    }

    [PostgresFact]
    public async Task TryCreate_concurrent_different_users_do_not_contend()
    {
        // Advisory locks are keyed per user. Two different users creating concurrently
        // acquire different locks and must not block each other — both should succeed.
        var testDb = await PostgresTestDatabase.CreateAsync();
        try
        {
            var db0 = PostgresDeployDatabase.Open(testDb.ConnectionString);
            await db0.Database.MigrateAsync();
            await db0.DisposeAsync();

            var userA = Guid.NewGuid();
            var userB = Guid.NewGuid();
            var barrier = new Barrier(participantCount: 2);

            var tA = Task.Run(async () =>
            {
                await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
                barrier.SignalAndWait();
                return await new DeploymentRepository(db).TryCreateAsync(
                    Make(userA, "user-a-dep"), maxDeployments: 1, CancellationToken.None);
            });
            var tB = Task.Run(async () =>
            {
                await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
                barrier.SignalAndWait();
                return await new DeploymentRepository(db).TryCreateAsync(
                    Make(userB, "user-b-dep"), maxDeployments: 1, CancellationToken.None);
            });

            var results = await Task.WhenAll(tA, tB);

            // Both creates target different users — different advisory locks — so both succeed.
            Assert.All(results, r => Assert.True(r));
        }
        finally
        {
            await testDb.DisposeAsync();
        }
    }

    [PostgresFact]
    public async Task TryCreate_concurrent_requests_db_count_consistent_with_return_values()
    {
        // Both transactions start with the user at 0 deployments, quota = 1.
        // The advisory lock serialises the two creates: exactly one succeeds and one
        // is blocked until the first commits, then reads count = 1 and returns false.
        // This test verifies that the database count matches the reported successes.
        var testDb = await PostgresTestDatabase.CreateAsync();
        try
        {
            var db0 = PostgresDeployDatabase.Open(testDb.ConnectionString);
            await db0.Database.MigrateAsync();
            await db0.DisposeAsync();

            var userId = Guid.NewGuid();
            var barrier = new Barrier(2);

            var t1 = Task.Run(async () =>
            {
                await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
                barrier.SignalAndWait();
                return await new DeploymentRepository(db).TryCreateAsync(
                    Make(userId, "race-c"), maxDeployments: 1, CancellationToken.None);
            });
            var t2 = Task.Run(async () =>
            {
                await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
                barrier.SignalAndWait();
                return await new DeploymentRepository(db).TryCreateAsync(
                    Make(userId, "race-d"), maxDeployments: 1, CancellationToken.None);
            });

            var results = await Task.WhenAll(t1, t2);
            var reportedSuccesses = results.Count(r => r);

            // DB count must match what was reported — no phantom rows or missing inserts.
            await using var verifyDb = PostgresDeployDatabase.Open(testDb.ConnectionString);
            var dbCount = await new DeploymentRepository(verifyDb)
                .CountActiveForUserAsync(userId, CancellationToken.None);
            Assert.Equal(reportedSuccesses, dbCount);

            // With the advisory lock the second create blocks, then reads count = 1 = quota
            // and returns false. Exactly one must succeed, not two.
            Assert.Equal(1, reportedSuccesses);
        }
        finally
        {
            await testDb.DisposeAsync();
        }
    }

    // ---- Reads -----------------------------------------------------------------------

    [PostgresFact]
    public async Task GetForUser_returns_only_active_deployments_for_that_user()
    {
        await using var f = await CreateRepoAsync();
        var userId = Guid.NewGuid();
        var otherId = Guid.NewGuid();

        await f.Repo.TryCreateAsync(Make(userId, "own-active"), 10, CancellationToken.None);
        await f.Repo.TryCreateAsync(Make(userId, "own-stopped", stopped: true), 10, CancellationToken.None);
        await f.Repo.TryCreateAsync(Make(otherId, "other"), 10, CancellationToken.None);

        var list = await f.Repo.GetForUserAsync(userId, CancellationToken.None);

        Assert.Single(list);
        Assert.Equal("own-active", list[0].DeploymentId);
    }

    [PostgresFact]
    public async Task CountActiveForUser_excludes_stopped_deployments()
    {
        await using var f = await CreateRepoAsync();
        var userId = Guid.NewGuid();
        await f.Repo.TryCreateAsync(Make(userId, "a1"), 10, CancellationToken.None);
        await f.Repo.TryCreateAsync(Make(userId, "a2"), 10, CancellationToken.None);
        await f.Repo.RequestDeletionAsync("a2", DateTimeOffset.UtcNow, DeploymentRepository.StatusStopped, null, CancellationToken.None);

        var count = await f.Repo.CountActiveForUserAsync(userId, CancellationToken.None);

        Assert.Equal(1, count);
    }

    [PostgresFact]
    public async Task GetAllActive_returns_only_non_stopped_records()
    {
        await using var f = await CreateRepoAsync();
        await f.Repo.TryCreateAsync(Make(id: "active1"), 10, CancellationToken.None);
        await f.Repo.TryCreateAsync(Make(id: "active2"), 10, CancellationToken.None);
        await f.Repo.TryCreateAsync(Make(id: "stopped1", stopped: true), 10, CancellationToken.None);

        var active = await f.Repo.GetAllActiveAsync(CancellationToken.None);

        Assert.Equal(2, active.Count);
        Assert.DoesNotContain(active, d => d.DeploymentId == "stopped1");
    }

    // ---- Writes -----------------------------------------------------------------------

    [PostgresFact]
    public async Task RequestDeletion_sets_stopped_at_and_status()
    {
        await using var f = await CreateRepoAsync();
        await f.Repo.TryCreateAsync(Make(id: "dep1"), 10, CancellationToken.None);

        await f.Repo.RequestDeletionAsync("dep1", DateTimeOffset.UtcNow, DeploymentRepository.StatusStopped, null, CancellationToken.None);

        var fetched = await f.Repo.GetAsync("dep1", CancellationToken.None);
        Assert.NotNull(fetched?.StoppedAt);
        Assert.Equal(DeploymentRepository.StatusStopped, fetched.Status);
    }

    [PostgresFact]
    public async Task RequestDeletion_is_idempotent()
    {
        await using var f = await CreateRepoAsync();
        await f.Repo.TryCreateAsync(Make(id: "dep2"), 10, CancellationToken.None);

        var t1 = DateTimeOffset.UtcNow;
        await f.Repo.RequestDeletionAsync("dep2", t1, DeploymentRepository.StatusStopped, null, CancellationToken.None);

        // Second call: WHERE stopped_at IS NULL clause means this is a no-op.
        var t2 = t1.AddMinutes(1);
        await f.Repo.RequestDeletionAsync("dep2", t2, DeploymentRepository.StatusStopped, null, CancellationToken.None);

        var fetched = await f.Repo.GetAsync("dep2", CancellationToken.None);
        // StoppedAt must still be the t1 value (to the second), not overwritten by t2.
        Assert.Equal(DeploymentRepository.StatusStopped, fetched!.Status);
        Assert.Equal(t1.ToUnixTimeSeconds(), fetched.StoppedAt!.Value.ToUnixTimeSeconds());
    }

    [PostgresFact]
    public async Task UpdateStatus_persists_status_and_error()
    {
        await using var f = await CreateRepoAsync();
        await f.Repo.TryCreateAsync(Make(id: "dep3"), 10, CancellationToken.None);

        await f.Repo.UpdateStatusAsync("dep3", DeploymentRepository.StatusFailed, "OOM killed", CancellationToken.None);

        var fetched = await f.Repo.GetAsync("dep3", CancellationToken.None);
        Assert.Equal(DeploymentRepository.StatusFailed, fetched!.Status);
        Assert.Equal("OOM killed", fetched.LastError);
    }

    [PostgresFact]
    public async Task UpdateLastUsageReportedAt_persists_timestamp()
    {
        await using var f = await CreateRepoAsync();
        await f.Repo.TryCreateAsync(Make(id: "dep4"), 10, CancellationToken.None);

        var now = DateTimeOffset.UtcNow;
        await f.Repo.UpdateLastUsageReportedAtAsync("dep4", now, CancellationToken.None);

        var fetched = await f.Repo.GetAsync("dep4", CancellationToken.None);
        Assert.NotNull(fetched!.LastUsageReportedAt);
        Assert.Equal(now.ToUnixTimeSeconds(), fetched.LastUsageReportedAt!.Value.ToUnixTimeSeconds());
    }

    // ---- Restart recovery (reconciliation scenario) ---------------------------------

    [PostgresFact]
    public async Task Deployment_persists_across_db_context_recreation()
    {
        // Simulate a Deploy API restart: create with one context, verify readable with a new one.
        var testDb = await PostgresTestDatabase.CreateAsync();
        try
        {
            // First "process" — create deployment
            {
                var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
                await db.Database.MigrateAsync();
                var repo = new DeploymentRepository(db);
                await repo.TryCreateAsync(Make(id: "restart-test"), 10, CancellationToken.None);
                await db.DisposeAsync();
            }

            // Second "process" — recovery
            {
                var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
                var repo = new DeploymentRepository(db);
                var active = await repo.GetAllActiveAsync(CancellationToken.None);
                Assert.Single(active);
                Assert.Equal("restart-test", active[0].DeploymentId);
                await db.DisposeAsync();
            }
        }
        finally
        {
            await testDb.DisposeAsync();
        }
    }

    // ---- Durable deletion (Stage 1.2, N1) -------------------------------------------

    [PostgresFact]
    public async Task A_status_write_after_the_deployment_stopped_being_wanted_changes_nothing()
    {
        await using var f = await CreateRepoAsync();
        await f.Repo.TryCreateAsync(Make(id: "late1"), 10, CancellationToken.None);
        await f.Repo.RequestDeletionAsync("late1", DateTimeOffset.UtcNow, DeploymentRepository.StatusDeleting, null, CancellationToken.None);

        await f.Repo.UpdateStatusAsync("late1", DeploymentRepository.StatusRunning, "late", CancellationToken.None);   // the create handler finishing after a delete

        var row = await f.Repo.GetAsync("late1", CancellationToken.None);
        Assert.Equal(DeploymentRepository.StatusDeleting, row!.Status);
        Assert.Null(row.LastError);
    }

    [PostgresFact]
    public async Task Rows_can_be_fetched_by_a_set_of_ids_and_unknown_ids_are_ignored()
    {
        await using var f = await CreateRepoAsync();
        await f.Repo.TryCreateAsync(Make(id: "by1"), 10, CancellationToken.None);
        await f.Repo.TryCreateAsync(Make(id: "by2"), 10, CancellationToken.None);
        await f.Repo.TryCreateAsync(Make(id: "by3", stopped: true), 10, CancellationToken.None);

        var rows = await f.Repo.GetByIdsAsync(["by1", "by3", "nope"], CancellationToken.None);

        Assert.Equal(["by1", "by3"], rows.Select(r => r.DeploymentId).OrderBy(x => x).ToArray());
        Assert.Empty(await f.Repo.GetByIdsAsync([], CancellationToken.None));
    }

    [PostgresFact]
    public async Task The_hand_written_migration_matches_the_model_and_creates_the_pending_delete_index()
    {
        await using var f = await CreateRepoAsync();
        await using var db = PostgresDeployDatabase.Open(f.ConnectionString);

        // The snapshot was edited by hand (no design-time tooling here): EF must see no difference between it and the model.
        Assert.False(db.Database.HasPendingModelChanges(), "the model snapshot does not match the entity model");
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Contains("20261116120000_AddDeleteConfirmation", await db.Database.GetAppliedMigrationsAsync());

        var indexes = await db.Database.SqlQueryRaw<string>("SELECT indexname AS \"Value\" FROM pg_indexes WHERE tablename = 'deployments'").ToListAsync();
        Assert.Contains("ix_deployments_pending_delete", indexes);
    }

    [PostgresFact]
    public async Task A_requested_deletion_is_pending_until_the_runtime_manager_confirms_it()
    {
        await using var f = await CreateRepoAsync();
        await f.Repo.TryCreateAsync(Make(id: "del1"), 10, CancellationToken.None);

        await f.Repo.RequestDeletionAsync("del1", DateTimeOffset.UtcNow, DeploymentRepository.StatusDeleting, null, CancellationToken.None);

        var pending = await f.Repo.GetPendingDeletionsAsync(10, CancellationToken.None);
        Assert.Contains(pending, d => d.DeploymentId == "del1");
        var row = await f.Repo.GetAsync("del1", CancellationToken.None);
        Assert.Equal(DeploymentRepository.StatusDeleting, row!.Status);
        Assert.NotNull(row.StoppedAt);                 // no longer counts against the limit ...
        Assert.Null(row.DeleteConfirmedAt);            // ... but the teardown is not confirmed

        await f.Repo.MarkDeleteConfirmedAsync("del1", DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.DoesNotContain(await f.Repo.GetPendingDeletionsAsync(10, CancellationToken.None), d => d.DeploymentId == "del1");
        var done = await f.Repo.GetAsync("del1", CancellationToken.None);
        Assert.Equal(DeploymentRepository.StatusStopped, done!.Status);
        Assert.NotNull(done.DeleteConfirmedAt);
    }

    [PostgresFact]
    public async Task Confirming_a_failed_start_keeps_its_failed_status_and_confirming_twice_changes_nothing()
    {
        await using var f = await CreateRepoAsync();
        await f.Repo.TryCreateAsync(Make(id: "fail1"), 10, CancellationToken.None);
        await f.Repo.RequestDeletionAsync("fail1", DateTimeOffset.UtcNow, DeploymentRepository.StatusFailed, "pull failed", CancellationToken.None);

        var t1 = DateTimeOffset.UtcNow;
        await f.Repo.MarkDeleteConfirmedAsync("fail1", t1, CancellationToken.None);
        await f.Repo.MarkDeleteConfirmedAsync("fail1", t1.AddMinutes(5), CancellationToken.None);

        var row = await f.Repo.GetAsync("fail1", CancellationToken.None);
        Assert.Equal(DeploymentRepository.StatusFailed, row!.Status);
        Assert.Equal("pull failed", row.LastError);
        Assert.Equal(t1.ToUnixTimeSeconds(), row.DeleteConfirmedAt!.Value.ToUnixTimeSeconds());
    }

    [PostgresFact]
    public async Task A_failed_start_stops_counting_against_the_users_limit_at_once()
    {
        await using var f = await CreateRepoAsync();
        var userId = Guid.NewGuid();
        Assert.True(await f.Repo.TryCreateAsync(Make(userId, "slot1"), 1, CancellationToken.None));
        Assert.False(await f.Repo.TryCreateAsync(Make(userId, "slot2"), 1, CancellationToken.None));

        await f.Repo.RequestDeletionAsync("slot1", DateTimeOffset.UtcNow, DeploymentRepository.StatusFailed, "boom", CancellationToken.None);

        Assert.True(await f.Repo.TryCreateAsync(Make(userId, "slot3"), 1, CancellationToken.None));   // the limit slot is free, cleanup still pending
        Assert.Contains(await f.Repo.GetPendingDeletionsAsync(10, CancellationToken.None), d => d.DeploymentId == "slot1");
    }

    [PostgresFact]
    public async Task Pending_deletions_come_oldest_first_and_respect_the_limit()
    {
        await using var f = await CreateRepoAsync();
        var t = DateTimeOffset.UtcNow;
        foreach (var (id, minutes) in new[] { ("p-c", 3), ("p-a", 1), ("p-b", 2) })
        {
            await f.Repo.TryCreateAsync(Make(id: id), 10, CancellationToken.None);
            await f.Repo.RequestDeletionAsync(id, t.AddMinutes(minutes), DeploymentRepository.StatusDeleting, null, CancellationToken.None);
        }

        var firstTwo = await f.Repo.GetPendingDeletionsAsync(2, CancellationToken.None);

        Assert.Equal(["p-a", "p-b"], firstTwo.Select(d => d.DeploymentId).ToArray());
    }

    [PostgresFact]
    public async Task Applied_limits_are_stored()
    {
        await using var f = await CreateRepoAsync();
        await f.Repo.TryCreateAsync(Make(id: "lim1"), 10, CancellationToken.None);

        await f.Repo.UpdateAppliedLimitsAsync("lim1", 128, 0.5, 256, CancellationToken.None);

        var row = await f.Repo.GetAsync("lim1", CancellationToken.None);
        Assert.Equal((128, 0.5, 256), (row!.MemoryMb, row.CpuCores, row.DiskMb));
    }

    // ---- In-place updates (Stage 1) ---------------------------------------------------

    private static readonly DateTimeOffset T0 = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    private const string OldImage = "registry/app@sha256:aaaa";
    private const string NewImage = "registry/app@sha256:bbbb";

    /// <summary>A running deployment with a recognisable configuration (so a restore is distinguishable from a no-op).</summary>
    private static Deployment Live(Guid userId, string id) => new()
    {
        DeploymentId = id, UserId = userId, Name = "my-app-" + id, ImageRef = OldImage, PublicUrl = $"https://my-app-{id}.awid.tech",
        Status = DeploymentRepository.StatusRunning, CreatedAt = T0.AddDays(-3),
        Port = 8080, MemoryMb = 256, CpuCores = 0.25, DiskMb = 512, HealthCheckPath = "/health", EnvVarsJson = "{\"MODE\":\"old\"}",
        CreationCompletedAt = T0.AddDays(-3),
    };

    private static DeploymentConfig Next(string image = NewImage) => new(image, 9090, 512, 0.5, 1024, "/ready", "{\"MODE\":\"new\"}");

    private static DeploymentConfig OldConfig() => new(OldImage, 8080, 256, 0.25, 512, "/health", "{\"MODE\":\"old\"}");

    private static async Task<(Guid User, string Id)> SeedLiveAsync(RepoFixture f, string id = "up1", int maxDeployments = 1)
    {
        var user = Guid.NewGuid();
        Assert.True(await f.Repo.TryCreateAsync(Live(user, id), maxDeployments, CancellationToken.None));
        return (user, id);
    }

    private static DeploymentConfig ConfigOf(Deployment d) => DeploymentConfig.From(d);

    [PostgresFact]
    public async Task Begin_saves_the_old_configuration_writes_the_new_one_and_never_touches_identity_or_the_quota_columns()
    {
        await using var f = await CreateRepoAsync();
        var (user, id) = await SeedLiveAsync(f);

        var result = await f.Repo.TryBeginUpdateAsync(id, user, Next(), T0, CancellationToken.None);

        Assert.Equal(UpdateBeginOutcome.Started, result.Outcome);
        Assert.Equal(1, result.Revision);
        Assert.Equal(OldConfig(), result.Previous);
        var row = (await f.Repo.GetAsync(id, CancellationToken.None))!;
        Assert.Equal(Next(), ConfigOf(row));                                          // intent first: the row holds what was asked for
        Assert.Equal(OldConfig(), DeploymentConfig.TryParse(row.PreviousConfigJson)); // and the way back
        Assert.Equal(DeploymentRepository.StatusUpdating, row.Status);
        Assert.Equal(T0.ToUnixTimeSeconds(), row.UpdateStartedAt!.Value.ToUnixTimeSeconds());
        Assert.Equal(1, row.Revision);
        Assert.Null(row.UpdatedAt);
        Assert.Null(row.LastError);
        // The deployment stays the same deployment, and still counts against the limit.
        Assert.Equal((id, user, $"my-app-{id}", $"https://my-app-{id}.awid.tech"), (row.DeploymentId, row.UserId, row.Name, row.PublicUrl));
        Assert.Equal(T0.AddDays(-3).ToUnixTimeSeconds(), row.CreatedAt.ToUnixTimeSeconds());
        Assert.Null(row.StoppedAt);
        Assert.Null(row.DeleteConfirmedAt);
        Assert.Equal(1, await f.Repo.CountActiveForUserAsync(user, CancellationToken.None));
    }

    [PostgresFact]
    public async Task Begin_is_refused_while_the_first_start_is_still_in_progress_and_accepted_once_it_is_over()
    {
        await using var f = await CreateRepoAsync();
        var user = Guid.NewGuid();
        var creating = Live(user, "creating");
        creating.Status = DeploymentRepository.StatusStarting;
        creating.CreationCompletedAt = null;                                              // what the create handler inserts
        Assert.True(await f.Repo.TryCreateAsync(creating, 5, CancellationToken.None));

        var refused = await f.Repo.TryBeginUpdateAsync("creating", user, Next(), T0, CancellationToken.None);

        Assert.Equal(UpdateBeginOutcome.StillCreating, refused.Outcome);
        var row = (await f.Repo.GetAsync("creating", CancellationToken.None))!;
        Assert.Equal(OldConfig(), ConfigOf(row));                                         // nothing was written
        Assert.Equal((DeploymentRepository.StatusStarting, 0, null), (row.Status, row.Revision, row.UpdateStartedAt));
        Assert.Null(row.PreviousConfigJson);

        await f.Repo.MarkCreationCompletedAsync("creating", T0, CancellationToken.None);
        await f.Repo.MarkCreationCompletedAsync("creating", T0.AddHours(1), CancellationToken.None);   // idempotent: set once
        var after = (await f.Repo.GetAsync("creating", CancellationToken.None))!;
        Assert.Equal(T0.ToUnixTimeSeconds(), after.CreationCompletedAt!.Value.ToUnixTimeSeconds());
        Assert.Equal((DeploymentRepository.StatusStarting, (DateTimeOffset?)null), (after.Status, after.StoppedAt));   // the marker touches nothing else

        Assert.Equal(UpdateBeginOutcome.Started, (await f.Repo.TryBeginUpdateAsync("creating", user, Next(), T0.AddMinutes(1), CancellationToken.None)).Outcome);
    }

    [PostgresFact]
    public async Task Marking_a_creation_as_completed_neither_frees_nor_takes_a_quota_slot()
    {
        await using var f = await CreateRepoAsync();
        var user = Guid.NewGuid();
        var creating = Live(user, "c1");
        creating.CreationCompletedAt = null;
        Assert.True(await f.Repo.TryCreateAsync(creating, 1, CancellationToken.None));

        await f.Repo.MarkCreationCompletedAsync("c1", T0, CancellationToken.None);

        Assert.Equal(1, await f.Repo.CountActiveForUserAsync(user, CancellationToken.None));
    }

    [PostgresFact]
    public async Task Begin_for_a_missing_deployment_or_another_users_deployment_is_not_found_and_changes_nothing()
    {
        await using var f = await CreateRepoAsync();
        var (user, id) = await SeedLiveAsync(f);

        Assert.Equal(UpdateBeginOutcome.NotFound, (await f.Repo.TryBeginUpdateAsync("nope", user, Next(), T0, CancellationToken.None)).Outcome);
        Assert.Equal(UpdateBeginOutcome.NotFound, (await f.Repo.TryBeginUpdateAsync(id, Guid.NewGuid(), Next(), T0, CancellationToken.None)).Outcome);

        var row = (await f.Repo.GetAsync(id, CancellationToken.None))!;
        Assert.Equal(OldConfig(), ConfigOf(row));
        Assert.Equal(DeploymentRepository.StatusRunning, row.Status);
        Assert.Null(row.UpdateStartedAt);
        Assert.Equal(0, row.Revision);
    }

    [PostgresTheory]
    [InlineData("stopped")]
    [InlineData("deleting")]
    [InlineData("failed-start")]
    public async Task Begin_for_a_deployment_that_is_no_longer_wanted_is_refused_and_changes_nothing(string how)
    {
        await using var f = await CreateRepoAsync();
        var (user, id) = await SeedLiveAsync(f, maxDeployments: 5);
        var (status, confirm) = how switch
        {
            "stopped" => (DeploymentRepository.StatusStopped, true),
            "deleting" => (DeploymentRepository.StatusDeleting, false),
            _ => (DeploymentRepository.StatusFailed, false),
        };
        await f.Repo.RequestDeletionAsync(id, T0, status, "gone", CancellationToken.None);
        if (confirm) await f.Repo.MarkDeleteConfirmedAsync(id, T0, CancellationToken.None);
        var before = (await f.Repo.GetAsync(id, CancellationToken.None))!;

        var result = await f.Repo.TryBeginUpdateAsync(id, user, Next(), T0.AddMinutes(1), CancellationToken.None);

        Assert.Equal(UpdateBeginOutcome.NotActive, result.Outcome);
        var after = (await f.Repo.GetAsync(id, CancellationToken.None))!;
        Assert.Equal(ConfigOf(before), ConfigOf(after));
        Assert.Equal((before.Status, before.Revision, before.StoppedAt, before.UpdateStartedAt, before.PreviousConfigJson),
                     (after.Status, after.Revision, after.StoppedAt, after.UpdateStartedAt, after.PreviousConfigJson));
    }

    [PostgresFact]
    public async Task A_second_begin_while_an_update_is_in_progress_is_refused_and_keeps_the_first_updates_state()
    {
        await using var f = await CreateRepoAsync();
        var (user, id) = await SeedLiveAsync(f);
        await f.Repo.TryBeginUpdateAsync(id, user, Next(NewImage), T0, CancellationToken.None);

        var second = await f.Repo.TryBeginUpdateAsync(id, user, Next("registry/app@sha256:cccc"), T0.AddMinutes(1), CancellationToken.None);

        Assert.Equal(UpdateBeginOutcome.AlreadyUpdating, second.Outcome);
        var row = (await f.Repo.GetAsync(id, CancellationToken.None))!;
        Assert.Equal(NewImage, row.ImageRef);                                                   // the first update's target, not overwritten
        Assert.Equal(OldConfig(), DeploymentConfig.TryParse(row.PreviousConfigJson));           // the way back is still the ORIGINAL, not the first update's target
        Assert.Equal(1, row.Revision);
    }

    [PostgresFact]
    public async Task Concurrent_begins_of_the_same_deployment_let_exactly_one_start_and_the_row_holds_that_ones_target()
    {
        const int contenders = 8;
        var testDb = await PostgresTestDatabase.CreateAsync();
        try
        {
            await using (var db0 = PostgresDeployDatabase.Open(testDb.ConnectionString))
            {
                await db0.Database.MigrateAsync();
                Assert.True(await new DeploymentRepository(db0).TryCreateAsync(Live(Guid.Parse("11111111-1111-1111-1111-111111111111"), "race"), 1, CancellationToken.None));
            }

            var user = Guid.Parse("11111111-1111-1111-1111-111111111111");
            var barrier = new Barrier(contenders);
            var tasks = Enumerable.Range(0, contenders).Select(i => Task.Run(async () =>
            {
                await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
                barrier.SignalAndWait();
                var image = $"registry/app@sha256:{i:x4}";
                return (Image: image, Result: await new DeploymentRepository(db).TryBeginUpdateAsync("race", user, Next(image), T0.AddSeconds(i), CancellationToken.None));
            })).ToArray();

            var results = await Task.WhenAll(tasks);

            var winners = results.Where(r => r.Result.Outcome == UpdateBeginOutcome.Started).ToList();
            Assert.Single(winners);
            Assert.All(results.Where(r => r.Result.Outcome != UpdateBeginOutcome.Started), r => Assert.Equal(UpdateBeginOutcome.AlreadyUpdating, r.Result.Outcome));
            await using var verify = PostgresDeployDatabase.Open(testDb.ConnectionString);
            var row = (await new DeploymentRepository(verify).GetAsync("race", CancellationToken.None))!;
            Assert.Equal(winners[0].Image, row.ImageRef);
            Assert.Equal(OldConfig(), DeploymentConfig.TryParse(row.PreviousConfigJson));
            Assert.Equal(1, row.Revision);
        }
        finally
        {
            await testDb.DisposeAsync();
        }
    }

    [PostgresFact]
    public async Task Complete_keeps_the_new_configuration_drops_the_saved_one_and_leaves_the_quota_slot_taken()
    {
        await using var f = await CreateRepoAsync();
        var (user, id) = await SeedLiveAsync(f);
        var begin = await f.Repo.TryBeginUpdateAsync(id, user, Next(), T0, CancellationToken.None);

        var done = await f.Repo.CompleteUpdateAsync(id, begin.Revision, T0.AddMinutes(2), DeploymentRepository.StatusStarting, CancellationToken.None);

        Assert.True(done);
        var row = (await f.Repo.GetAsync(id, CancellationToken.None))!;
        Assert.Equal(Next(), ConfigOf(row));
        Assert.Equal(DeploymentRepository.StatusStarting, row.Status);
        Assert.Null(row.UpdateStartedAt);
        Assert.Null(row.PreviousConfigJson);
        Assert.Null(row.LastError);
        Assert.Equal(T0.AddMinutes(2).ToUnixTimeSeconds(), row.UpdatedAt!.Value.ToUnixTimeSeconds());
        Assert.Equal(1, row.Revision);
        Assert.Null(row.StoppedAt);
        Assert.False(await f.Repo.TryCreateAsync(Live(user, "another"), 1, CancellationToken.None));   // the slot is still taken
    }

    [PostgresFact]
    public async Task Rollback_restores_every_part_of_the_old_configuration_and_never_frees_the_quota_slot()
    {
        await using var f = await CreateRepoAsync();
        var (user, id) = await SeedLiveAsync(f);
        var begin = await f.Repo.TryBeginUpdateAsync(id, user, Next(), T0, CancellationToken.None);

        var rolledBack = await f.Repo.RollbackUpdateAsync(id, begin.Revision, DeploymentRepository.StatusStarting, "image pull failed", CancellationToken.None);

        Assert.True(rolledBack);
        var row = (await f.Repo.GetAsync(id, CancellationToken.None))!;
        Assert.Equal(OldConfig(), ConfigOf(row));                                     // image, port, limits, health path AND environment
        Assert.Equal(DeploymentRepository.StatusStarting, row.Status);
        Assert.Equal("image pull failed", row.LastError);
        Assert.Null(row.UpdateStartedAt);
        Assert.Null(row.PreviousConfigJson);
        Assert.Null(row.UpdatedAt);                                                   // nothing was updated
        Assert.Equal(1, row.Revision);                                                // the attempt happened; the token is spent
        Assert.Equal((id, user, $"my-app-{id}", $"https://my-app-{id}.awid.tech"), (row.DeploymentId, row.UserId, row.Name, row.PublicUrl));
        Assert.Null(row.StoppedAt);
        Assert.Null(row.DeleteConfirmedAt);
        Assert.Equal(1, await f.Repo.CountActiveForUserAsync(user, CancellationToken.None));
        Assert.False(await f.Repo.TryCreateAsync(Live(user, "another"), 1, CancellationToken.None));
        Assert.Empty(await f.Repo.GetPendingDeletionsAsync(10, CancellationToken.None));   // and nothing is queued for deletion
    }

    [PostgresFact]
    public async Task A_failed_update_can_be_followed_by_a_new_one_which_gets_the_next_revision()
    {
        await using var f = await CreateRepoAsync();
        var (user, id) = await SeedLiveAsync(f);
        var first = await f.Repo.TryBeginUpdateAsync(id, user, Next("registry/app@sha256:dead"), T0, CancellationToken.None);
        await f.Repo.RollbackUpdateAsync(id, first.Revision, DeploymentRepository.StatusRunning, "boom", CancellationToken.None);

        var second = await f.Repo.TryBeginUpdateAsync(id, user, Next(), T0.AddMinutes(5), CancellationToken.None);

        Assert.Equal(UpdateBeginOutcome.Started, second.Outcome);
        Assert.Equal(2, second.Revision);
        Assert.Equal(OldConfig(), second.Previous);                                    // the previous configuration is the restored one
        Assert.True(await f.Repo.CompleteUpdateAsync(id, 2, T0.AddMinutes(6), DeploymentRepository.StatusStarting, CancellationToken.None));
        Assert.Equal(Next(), ConfigOf((await f.Repo.GetAsync(id, CancellationToken.None))!));
    }

    [PostgresFact]
    public async Task Complete_and_rollback_do_nothing_when_no_update_is_in_progress()
    {
        await using var f = await CreateRepoAsync();
        var (_, id) = await SeedLiveAsync(f);
        var before = (await f.Repo.GetAsync(id, CancellationToken.None))!;

        Assert.False(await f.Repo.CompleteUpdateAsync(id, 0, T0, DeploymentRepository.StatusRunning, CancellationToken.None));
        Assert.False(await f.Repo.RollbackUpdateAsync(id, 0, DeploymentRepository.StatusRunning, "x", CancellationToken.None));
        Assert.False(await f.Repo.CompleteUpdateAsync("nope", 1, T0, DeploymentRepository.StatusRunning, CancellationToken.None));
        Assert.False(await f.Repo.RollbackUpdateAsync("nope", 1, DeploymentRepository.StatusRunning, "x", CancellationToken.None));

        var after = (await f.Repo.GetAsync(id, CancellationToken.None))!;
        Assert.Equal((before.Status, before.LastError, before.UpdatedAt, before.Revision), (after.Status, after.LastError, after.UpdatedAt, after.Revision));
        Assert.Equal(ConfigOf(before), ConfigOf(after));
    }

    [PostgresFact]
    public async Task A_finished_update_cannot_be_finished_again_in_either_direction()
    {
        await using var f = await CreateRepoAsync();
        var (user, id) = await SeedLiveAsync(f);
        var begin = await f.Repo.TryBeginUpdateAsync(id, user, Next(), T0, CancellationToken.None);
        Assert.True(await f.Repo.CompleteUpdateAsync(id, begin.Revision, T0.AddMinutes(1), DeploymentRepository.StatusStarting, CancellationToken.None));

        Assert.False(await f.Repo.CompleteUpdateAsync(id, begin.Revision, T0.AddMinutes(2), DeploymentRepository.StatusRunning, CancellationToken.None));
        Assert.False(await f.Repo.RollbackUpdateAsync(id, begin.Revision, DeploymentRepository.StatusFailed, "late", CancellationToken.None));   // a late rollback must not undo a success

        var row = (await f.Repo.GetAsync(id, CancellationToken.None))!;
        Assert.Equal(Next(), ConfigOf(row));
        Assert.Equal(DeploymentRepository.StatusStarting, row.Status);
        Assert.Null(row.LastError);
        Assert.Equal(T0.AddMinutes(1).ToUnixTimeSeconds(), row.UpdatedAt!.Value.ToUnixTimeSeconds());
    }

    [PostgresFact]
    public async Task A_stale_handler_cannot_finish_a_newer_update()
    {
        await using var f = await CreateRepoAsync();
        var (user, id) = await SeedLiveAsync(f);
        var first = await f.Repo.TryBeginUpdateAsync(id, user, Next("registry/app@sha256:1111"), T0, CancellationToken.None);
        await f.Repo.RollbackUpdateAsync(id, first.Revision, DeploymentRepository.StatusRunning, "recovered by the reconciliation", CancellationToken.None);
        var second = await f.Repo.TryBeginUpdateAsync(id, user, Next("registry/app@sha256:2222"), T0.AddMinutes(10), CancellationToken.None);

        // The first update's handler wakes up late, holding revision 1.
        Assert.False(await f.Repo.CompleteUpdateAsync(id, first.Revision, T0.AddMinutes(11), DeploymentRepository.StatusStarting, CancellationToken.None));
        Assert.False(await f.Repo.RollbackUpdateAsync(id, first.Revision, DeploymentRepository.StatusFailed, "stale", CancellationToken.None));

        var row = (await f.Repo.GetAsync(id, CancellationToken.None))!;
        Assert.Equal("registry/app@sha256:2222", row.ImageRef);
        Assert.Equal(DeploymentRepository.StatusUpdating, row.Status);
        Assert.NotNull(row.UpdateStartedAt);
        Assert.Equal(second.Revision, row.Revision);
        Assert.True(await f.Repo.CompleteUpdateAsync(id, second.Revision, T0.AddMinutes(12), DeploymentRepository.StatusStarting, CancellationToken.None));   // the real owner still can
    }

    [PostgresFact]
    public async Task A_delete_requested_during_an_update_wins_and_a_late_complete_or_rollback_cannot_bring_the_deployment_back()
    {
        await using var f = await CreateRepoAsync();
        var (user, id) = await SeedLiveAsync(f);
        var begin = await f.Repo.TryBeginUpdateAsync(id, user, Next(), T0, CancellationToken.None);
        await f.Repo.RequestDeletionAsync(id, T0.AddMinutes(1), DeploymentRepository.StatusDeleting, null, CancellationToken.None);

        Assert.False(await f.Repo.CompleteUpdateAsync(id, begin.Revision, T0.AddMinutes(2), DeploymentRepository.StatusRunning, CancellationToken.None));
        Assert.False(await f.Repo.RollbackUpdateAsync(id, begin.Revision, DeploymentRepository.StatusRunning, "x", CancellationToken.None));

        var row = (await f.Repo.GetAsync(id, CancellationToken.None))!;
        Assert.Equal(DeploymentRepository.StatusDeleting, row.Status);
        Assert.NotNull(row.StoppedAt);
        Assert.Equal(0, await f.Repo.CountActiveForUserAsync(user, CancellationToken.None));
        Assert.Contains(await f.Repo.GetPendingDeletionsAsync(10, CancellationToken.None), d => d.DeploymentId == id);   // the delete still goes ahead
        Assert.Empty(await f.Repo.GetInterruptedUpdatesAsync(T0.AddHours(1), 10, CancellationToken.None));             // and is not mistaken for an interrupted update
    }

    [PostgresFact]
    public async Task A_status_write_during_an_update_changes_nothing_and_works_again_after_it()
    {
        await using var f = await CreateRepoAsync();
        var (user, id) = await SeedLiveAsync(f);
        var begin = await f.Repo.TryBeginUpdateAsync(id, user, Next(), T0, CancellationToken.None);

        await f.Repo.UpdateStatusAsync(id, DeploymentRepository.StatusRunning, "reconciliation copied the runtime's momentary status", CancellationToken.None);

        var during = (await f.Repo.GetAsync(id, CancellationToken.None))!;
        Assert.Equal(DeploymentRepository.StatusUpdating, during.Status);
        Assert.Null(during.LastError);

        await f.Repo.CompleteUpdateAsync(id, begin.Revision, T0.AddMinutes(1), DeploymentRepository.StatusStarting, CancellationToken.None);
        await f.Repo.UpdateStatusAsync(id, DeploymentRepository.StatusRunning, null, CancellationToken.None);
        Assert.Equal(DeploymentRepository.StatusRunning, (await f.Repo.GetAsync(id, CancellationToken.None))!.Status);
    }

    [PostgresFact]
    public async Task A_rollback_whose_saved_configuration_is_unreadable_throws_and_leaves_the_marker_for_someone_to_see()
    {
        await using var f = await CreateRepoAsync();
        var (user, id) = await SeedLiveAsync(f);
        var begin = await f.Repo.TryBeginUpdateAsync(id, user, Next(), T0, CancellationToken.None);
        await using (var db = PostgresDeployDatabase.Open(f.ConnectionString))
            await db.Database.ExecuteSqlRawAsync("UPDATE deployments SET previous_config_json = '{{\"imageRef\":null}}'");   // doubled braces: ExecuteSqlRaw formats its text

        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Repo.RollbackUpdateAsync(id, begin.Revision, DeploymentRepository.StatusRunning, "x", CancellationToken.None));

        var row = (await f.Repo.GetAsync(id, CancellationToken.None))!;
        Assert.NotNull(row.UpdateStartedAt);
        Assert.Equal(NewImage, row.ImageRef);                    // nothing was guessed at
        Assert.Contains(await f.Repo.GetInterruptedUpdatesAsync(T0.AddHours(1), 10, CancellationToken.None), d => d.DeploymentId == id);
    }

    [PostgresFact]
    public async Task A_very_long_error_does_not_make_the_rollback_fail()
    {
        await using var f = await CreateRepoAsync();
        var (user, id) = await SeedLiveAsync(f);
        var begin = await f.Repo.TryBeginUpdateAsync(id, user, Next(), T0, CancellationToken.None);

        Assert.True(await f.Repo.RollbackUpdateAsync(id, begin.Revision, DeploymentRepository.StatusRunning, new string('e', 10_000), CancellationToken.None));

        Assert.Equal(2000, (await f.Repo.GetAsync(id, CancellationToken.None))!.LastError!.Length);
    }

    [PostgresFact]
    public async Task Interrupted_updates_are_the_wanted_ones_that_began_before_the_cut_off_oldest_first_and_limited()
    {
        await using var f = await CreateRepoAsync();
        var user = Guid.NewGuid();
        foreach (var (id, minute) in new[] { ("i-c", 30), ("i-a", 10), ("i-b", 20), ("i-new", 55) })
        {
            Assert.True(await f.Repo.TryCreateAsync(Live(user, id), 10, CancellationToken.None));
            await f.Repo.TryBeginUpdateAsync(id, user, Next(), T0.AddMinutes(minute), CancellationToken.None);
        }
        Assert.True(await f.Repo.TryCreateAsync(Live(user, "idle"), 10, CancellationToken.None));   // never updated

        var found = await f.Repo.GetInterruptedUpdatesAsync(T0.AddMinutes(40), 10, CancellationToken.None);
        var limited = await f.Repo.GetInterruptedUpdatesAsync(T0.AddMinutes(40), 2, CancellationToken.None);

        Assert.Equal(["i-a", "i-b", "i-c"], found.Select(d => d.DeploymentId).ToArray());
        Assert.Equal(["i-a", "i-b"], limited.Select(d => d.DeploymentId).ToArray());
    }

    [PostgresFact]
    public async Task The_update_migration_adds_the_columns_and_the_partial_index_and_the_model_matches_it()
    {
        await using var f = await CreateRepoAsync();
        await using var db = PostgresDeployDatabase.Open(f.ConnectionString);

        Assert.False(db.Database.HasPendingModelChanges(), "the model snapshot does not match the entity model");
        Assert.Contains("20261123120000_AddDeploymentUpdates", await db.Database.GetAppliedMigrationsAsync());
        var columns = await db.Database.SqlQueryRaw<string>("SELECT column_name AS \"Value\" FROM information_schema.columns WHERE table_name = 'deployments'").ToListAsync();
        Assert.Contains("revision", columns);
        Assert.Contains("updated_at", columns);
        Assert.Contains("update_started_at", columns);
        Assert.Contains("previous_config_json", columns);
        Assert.Contains("creation_completed_at", columns);
        var indexes = await db.Database.SqlQueryRaw<string>("SELECT indexname AS \"Value\" FROM pg_indexes WHERE tablename = 'deployments'").ToListAsync();
        Assert.Contains("ix_deployments_update_in_progress", indexes);
        Assert.Contains("ix_deployments_pending_delete", indexes);                    // the earlier index is still there
        Assert.Contains("ux_deployments_user_name_active", indexes);                  // the unique active name per user (the migration that follows this one)
        Assert.Contains("20261125120000_AddActiveNameUniqueness", await db.Database.GetAppliedMigrationsAsync());
    }

    [PostgresFact]
    public async Task The_update_migration_leaves_existing_rows_as_they_were_and_can_be_reverted()
    {
        var testDb = await PostgresTestDatabase.CreateAsync();
        try
        {
            const string previous = "20261116120000_AddDeleteConfirmation";
            await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
            var migrator = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>(db);

            await migrator.MigrateAsync(previous);                                        // the schema production has today
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO deployments (deployment_id, user_id, name, image_ref, public_url, status, created_at, restart_count, port, memory_mb, cpu_cores, disk_mb, health_check_path, env_vars_json) " +
                "VALUES ('old-row', gen_random_uuid(), 'legacy', 'r/a@sha256:1', 'https://legacy.awid.tech', 'running', now(), 0, 8080, 256, 0.25, 512, '/health', '{{}}')");

            await migrator.MigrateAsync();                                                // up

            var repo = new DeploymentRepository(db);
            var row = (await repo.GetAsync("old-row", CancellationToken.None))!;
            Assert.Equal((0, null, null, null, "running", null), (row.Revision, row.UpdatedAt, row.UpdateStartedAt, row.PreviousConfigJson, row.Status, row.StoppedAt));
            Assert.Equal(row.CreatedAt.ToUnixTimeSeconds(), row.CreationCompletedAt!.Value.ToUnixTimeSeconds());                 // an existing deployment counts as created
            Assert.Equal(UpdateBeginOutcome.Started, (await repo.TryBeginUpdateAsync("old-row", row.UserId, Next(), T0, CancellationToken.None)).Outcome);   // an existing deployment can be updated

            await migrator.MigrateAsync(previous);                                        // down
            var columns = await db.Database.SqlQueryRaw<string>("SELECT column_name AS \"Value\" FROM information_schema.columns WHERE table_name = 'deployments'").ToListAsync();
            Assert.DoesNotContain("revision", columns);
            Assert.DoesNotContain("previous_config_json", columns);
            Assert.DoesNotContain("update_started_at", columns);
            Assert.DoesNotContain("updated_at", columns);
            Assert.DoesNotContain("creation_completed_at", columns);
            Assert.Equal(1, await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM deployments WHERE deployment_id = 'old-row'").SingleAsync());
        }
        finally
        {
            await testDb.DisposeAsync();
        }
    }

    // ---- DeploymentConfig (no database) -----------------------------------------------

    [Fact]
    public void A_configuration_round_trips_through_its_json()
    {
        Assert.Equal(Next(), DeploymentConfig.TryParse(Next().ToJson()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"imageRef\":null,\"port\":1,\"memoryMb\":1,\"cpuCores\":1,\"diskMb\":1,\"healthCheckPath\":\"/\",\"envVarsJson\":\"{}\"}")]
    [InlineData("{\"imageRef\":\"\",\"port\":1,\"memoryMb\":1,\"cpuCores\":1,\"diskMb\":1,\"healthCheckPath\":\"/\",\"envVarsJson\":\"{}\"}")]
    [InlineData("{\"imageRef\":\"i\",\"port\":1,\"memoryMb\":1,\"cpuCores\":1,\"diskMb\":1,\"healthCheckPath\":null,\"envVarsJson\":\"{}\"}")]
    public void A_saved_configuration_that_is_missing_or_incomplete_is_never_accepted(string? json)
    {
        Assert.Null(DeploymentConfig.TryParse(json));
    }
}

// ---- Test infrastructure for the Deploy DB ------------------------------------------

internal static class PostgresDeployDatabase
{
    public static DeployDbContext Open(string connectionString) =>
        new(new DbContextOptionsBuilder<DeployDbContext>()
            .UseNpgsql(connectionString)
            .UseSnakeCaseNamingConvention()
            .Options);
}
