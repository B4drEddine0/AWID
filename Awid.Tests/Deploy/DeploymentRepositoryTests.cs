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

    private static Deployment Make(Guid? userId = null, string? id = null, bool stopped = false) => new()
    {
        DeploymentId = id ?? Guid.NewGuid().ToString("N"),
        UserId = userId ?? Guid.NewGuid(),
        Name = "test-app",
        ImageRef = "registry/app@sha256:abc",
        PublicUrl = "https://test-app.awid.tech",
        Status = stopped ? DeploymentRepository.StatusStopped : DeploymentRepository.StatusRunning,
        CreatedAt = DateTimeOffset.UtcNow,
        StoppedAt = stopped ? DateTimeOffset.UtcNow : null,
    };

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
