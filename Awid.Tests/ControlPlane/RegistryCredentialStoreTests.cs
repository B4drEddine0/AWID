using Awid.ControlPlane.Data;
using Awid.ControlPlane.Registry;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Awid.Tests.ControlPlane;

/// <summary>
/// The registry credential store against a REAL PostgreSQL database with the real migration applied (a skip is not a pass). Each test gets a throwaway database.
/// What is pinned here: the one-open-credential guarantee (by lock AND by index), the 409 / 429 / 503 decision order, every compare-and-set transition, the janitor's
/// claim (no double claim, lapsed leases), the back-off, and that the schema's own constraints reject what the code never writes.
/// </summary>
public sealed class RegistryCredentialStoreTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly RegistryIssuanceLimits Limits = new(PerUserPerHour: 6, MaxLive: 60);

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly PostgresTestDatabase _database;

        private Fixture(PostgresTestDatabase database) => _database = database;

        public static async Task<Fixture> CreateAsync()
        {
            var database = await PostgresTestDatabase.CreateAsync();
            await using var db = Open(database.ConnectionString);
            await db.Database.MigrateAsync();   // the REAL migration, so a broken migration fails here
            return new Fixture(database);
        }

        private static AwidDbContext Open(string connectionString) =>
            new(new DbContextOptionsBuilder<AwidDbContext>().UseNpgsql(connectionString).UseSnakeCaseNamingConvention().Options);

        public AwidDbContext Open() => Open(_database.ConnectionString);

        public async Task<Guid> AddUserAsync()
        {
            await using var db = Open();
            var id = Guid.NewGuid();
            db.Users.Add(new User { Id = id, Email = $"{id:N}@example.test", PasswordHash = "x", CreatedAt = T0 });
            await db.SaveChangesAsync();
            return id;
        }

        public async Task<RegistryCredential> RowAsync(Guid id)
        {
            await using var db = Open();
            return await db.RegistryCredentials.AsNoTracking().SingleAsync(c => c.Id == id);
        }

        public async Task<int> RowCountAsync(Guid? userId = null)
        {
            await using var db = Open();
            return await db.RegistryCredentials.CountAsync(c => userId == null || c.UserId == userId);
        }

        /// <summary>Opens one credential for a fresh user and returns (user, id).</summary>
        public async Task<(Guid User, Guid Id)> OpenOneAsync(DateTimeOffset? now = null, RegistryIssuanceLimits? limits = null)
        {
            var user = await AddUserAsync();
            await using var db = Open();
            var result = await new RegistryCredentialStore(db).OpenAsync(user, now ?? T0, limits ?? Limits, default);
            Assert.Equal(RegistryOpenOutcome.Created, result.Outcome);
            return (user, result.Credential!.Id);
        }

        public ValueTask DisposeAsync() => _database.DisposeAsync();
    }

    // ---- opening ----------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Open_inserts_a_pending_row_whose_names_and_namespace_derive_from_server_side_ids()
    {
        await using var f = await Fixture.CreateAsync();
        var user = await f.AddUserAsync();
        await using var db = f.Open();

        var result = await new RegistryCredentialStore(db).OpenAsync(user, T0, Limits, default);

        Assert.Equal(RegistryOpenOutcome.Created, result.Outcome);
        var row = await f.RowAsync(result.Credential!.Id);
        Assert.Equal(RegistryCredentialStates.Pending, row.State);
        Assert.Equal(user, row.UserId);
        Assert.Equal(T0, row.RequestedAt);
        Assert.Equal(RegistryNaming.TokenName(row.Id), row.TokenName);
        Assert.Equal(RegistryNaming.ScopeMapName(row.Id), row.ScopeMapName);
        Assert.Equal(RegistryNaming.PasswordName, row.PasswordName);
        Assert.Equal(user.ToString("D"), row.RepositoryPrefix);
        Assert.Null(row.IssuedAt);
        Assert.Null(row.ExpiresAt);
        Assert.Equal(7, row.Id.Version);   // time-ordered ids: the table reads in issuance order
    }

    [PostgresFact]
    public async Task An_open_credential_answers_409_and_consumes_no_attempt_however_often_it_is_asked()
    {
        await using var f = await Fixture.CreateAsync();
        var (user, id) = await f.OpenOneAsync();
        await using var db = f.Open();
        var store = new RegistryCredentialStore(db);

        for (var i = 0; i < 20; i++)
        {
            var again = await store.OpenAsync(user, T0.AddSeconds(i), Limits with { PerUserPerHour = 2 }, default);
            Assert.Equal(RegistryOpenOutcome.AlreadyOpen, again.Outcome);
            Assert.Equal(id, again.Credential!.Id);
        }

        Assert.Equal(1, await f.RowCountAsync(user));   // nothing was inserted, so nothing counts against the hourly budget
        Assert.True(await store.BeginRevokeAsync(id, RegistryRevokeReasons.RevokedByUser, T0, default));
        Assert.Equal(RegistryOpenOutcome.Created, (await store.OpenAsync(user, T0.AddMinutes(1), Limits with { PerUserPerHour = 2 }, default)).Outcome);
    }

    [PostgresFact]
    public async Task An_active_credential_past_its_expiry_is_retired_and_the_attempt_proceeds()
    {
        await using var f = await Fixture.CreateAsync();
        var (user, id) = await f.OpenOneAsync();
        await using var db = f.Open();
        var store = new RegistryCredentialStore(db);
        Assert.True(await store.MarkActiveAsync(id, T0, T0.AddMinutes(30), default));

        Assert.Equal(RegistryOpenOutcome.AlreadyOpen, (await store.OpenAsync(user, T0.AddMinutes(29), Limits, default)).Outcome);
        var next = await store.OpenAsync(user, T0.AddMinutes(31), Limits, default);

        Assert.Equal(RegistryOpenOutcome.Created, next.Outcome);
        Assert.NotEqual(id, next.Credential!.Id);
        var old = await f.RowAsync(id);
        Assert.Equal(RegistryCredentialStates.Revoking, old.State);
        Assert.Equal(RegistryRevokeReasons.Expired, old.RevokeReason);
        Assert.Equal(T0.AddMinutes(31), old.RevokeRequestedAt);
    }

    [PostgresFact]
    public async Task The_hourly_budget_counts_every_attempt_in_the_rolling_hour_and_reports_when_a_slot_frees()
    {
        await using var f = await Fixture.CreateAsync();
        var user = await f.AddUserAsync();
        await using var db = f.Open();
        var store = new RegistryCredentialStore(db);

        for (var i = 0; i < 6; i++)
        {
            var opened = await store.OpenAsync(user, T0.AddMinutes(i), Limits, default);
            Assert.Equal(RegistryOpenOutcome.Created, opened.Outcome);
            Assert.True(await store.BeginRevokeAsync(opened.Credential!.Id, RegistryRevokeReasons.RevokedByUser, T0.AddMinutes(i), default));
        }

        var limited = await store.OpenAsync(user, T0.AddMinutes(6), Limits, default);
        Assert.Equal(RegistryOpenOutcome.RateLimited, limited.Outcome);
        Assert.Equal(TimeSpan.FromMinutes(54), limited.RetryAfter);   // the oldest attempt (T0) leaves the window at T0 + 1 h
        Assert.Equal(6, await f.RowCountAsync(user));                 // a refusal inserts nothing

        // RetryAfter is exact: a second before the oldest attempt leaves the window it is still refused, and at that moment one more is allowed.
        Assert.Equal(RegistryOpenOutcome.RateLimited, (await store.OpenAsync(user, T0.AddMinutes(60).AddSeconds(-1), Limits, default)).Outcome);
        Assert.Equal(RegistryOpenOutcome.Created, (await store.OpenAsync(user, T0.AddMinutes(60), Limits, default)).Outcome);
    }

    [PostgresFact]
    public async Task The_budget_is_per_user_and_the_cap_is_registry_wide_and_counts_everything_not_closed()
    {
        await using var f = await Fixture.CreateAsync();
        var tight = new RegistryIssuanceLimits(PerUserPerHour: 6, MaxLive: 2);
        var (_, first) = await f.OpenOneAsync(limits: tight);
        var (_, second) = await f.OpenOneAsync(limits: tight);
        var third = await f.AddUserAsync();
        await using var db = f.Open();
        var store = new RegistryCredentialStore(db);

        Assert.Equal(RegistryOpenOutcome.AtCapacity, (await store.OpenAsync(third, T0, tight, default)).Outcome);

        // A revoking credential still exists in Azure: it keeps its slot until it is closed.
        Assert.True(await store.BeginRevokeAsync(first, RegistryRevokeReasons.RevokedByUser, T0, default));
        Assert.Equal(RegistryOpenOutcome.AtCapacity, (await store.OpenAsync(third, T0, tight, default)).Outcome);

        Assert.True(await store.RecordTokenDeletedAsync(first, T0, default));
        Assert.True(await store.RecordScopeMapDeletedAsync(first, T0, default));
        Assert.True(await store.CloseAsync(first, T0, default));
        Assert.Equal(RegistryOpenOutcome.Created, (await store.OpenAsync(third, T0, tight, default)).Outcome);
        Assert.Equal(RegistryOpenOutcome.AtCapacity, (await store.OpenAsync(await f.AddUserAsync(), T0, tight, default)).Outcome);
        Assert.Equal(RegistryCredentialStates.Pending, (await f.RowAsync(second)).State);
    }

    [PostgresFact]
    public async Task Twelve_simultaneous_requests_from_one_user_produce_exactly_one_credential()
    {
        await using var f = await Fixture.CreateAsync();
        var user = await f.AddUserAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async _ =>
        {
            await using var db = f.Open();
            return await new RegistryCredentialStore(db).OpenAsync(user, T0, Limits, default);
        }));

        Assert.Equal(1, results.Count(r => r.Outcome == RegistryOpenOutcome.Created));
        Assert.Equal(11, results.Count(r => r.Outcome == RegistryOpenOutcome.AlreadyOpen));
        Assert.Single(results.Select(r => r.Credential!.Id).Distinct());
        Assert.Equal(1, await f.RowCountAsync(user));
    }

    [PostgresFact]
    public async Task Twenty_users_racing_for_five_slots_get_exactly_five()
    {
        await using var f = await Fixture.CreateAsync();
        var users = new List<Guid>();
        for (var i = 0; i < 20; i++) users.Add(await f.AddUserAsync());
        var limits = Limits with { MaxLive = 5 };

        var results = await Task.WhenAll(users.Select(async u =>
        {
            await using var db = f.Open();
            return await new RegistryCredentialStore(db).OpenAsync(u, T0, limits, default);
        }));

        Assert.Equal(5, results.Count(r => r.Outcome == RegistryOpenOutcome.Created));
        Assert.Equal(15, results.Count(r => r.Outcome == RegistryOpenOutcome.AtCapacity));
        Assert.Equal(5, await f.RowCountAsync());
    }

    // ---- compare-and-set transitions --------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Marking_active_works_once_and_only_from_pending()
    {
        await using var f = await Fixture.CreateAsync();
        var (_, id) = await f.OpenOneAsync();
        await using var db = f.Open();
        var store = new RegistryCredentialStore(db);

        Assert.True(await store.MarkActiveAsync(id, T0.AddSeconds(5), T0.AddMinutes(30), default));
        Assert.False(await store.MarkActiveAsync(id, T0.AddSeconds(6), T0.AddMinutes(60), default));   // a second issuance cannot overwrite the first
        var row = await f.RowAsync(id);
        Assert.Equal(RegistryCredentialStates.Active, row.State);
        Assert.Equal(T0.AddSeconds(5), row.IssuedAt);
        Assert.Equal(T0.AddMinutes(30), row.ExpiresAt);
    }

    [PostgresFact]
    public async Task If_the_janitor_got_there_first_the_issuing_request_loses_and_must_not_return_the_password()
    {
        await using var f = await Fixture.CreateAsync();
        var (_, id) = await f.OpenOneAsync();
        await using var db = f.Open();
        var store = new RegistryCredentialStore(db);

        Assert.Equal(1, await store.AbandonStalePendingAsync(T0.AddMinutes(3), TimeSpan.FromMinutes(2), default));

        Assert.False(await store.MarkActiveAsync(id, T0.AddMinutes(3), T0.AddMinutes(33), default));
        Assert.Equal(RegistryRevokeReasons.Abandoned, (await f.RowAsync(id)).RevokeReason);
    }

    [PostgresFact]
    public async Task Revoke_for_user_is_idempotent_for_the_owner_and_indistinguishable_for_everyone_else()
    {
        await using var f = await Fixture.CreateAsync();
        var (owner, id) = await f.OpenOneAsync();
        var stranger = await f.AddUserAsync();
        await using var db = f.Open();
        var store = new RegistryCredentialStore(db);

        Assert.Equal(new RegistryRevokeResult(RegistryRevokeOutcome.NotFound, null), await store.RevokeForUserAsync(stranger, id, T0, default));
        Assert.Equal(new RegistryRevokeResult(RegistryRevokeOutcome.NotFound, null), await store.RevokeForUserAsync(owner, Guid.NewGuid(), T0, default));
        Assert.Equal(new RegistryRevokeResult(RegistryRevokeOutcome.NotFound, null), await store.RevokeForUserAsync(stranger, null, T0, default));
        Assert.Equal(RegistryCredentialStates.Pending, (await f.RowAsync(id)).State);   // none of the above touched it

        Assert.Equal(new RegistryRevokeResult(RegistryRevokeOutcome.Revoked, id), await store.RevokeForUserAsync(owner, null, T0.AddMinutes(1), default));
        Assert.Equal(new RegistryRevokeResult(RegistryRevokeOutcome.AlreadyRevoking, id), await store.RevokeForUserAsync(owner, id, T0.AddMinutes(2), default));
        var row = await f.RowAsync(id);
        Assert.Equal(RegistryCredentialStates.Revoking, row.State);
        Assert.Equal(RegistryRevokeReasons.RevokedByUser, row.RevokeReason);
        Assert.Equal(T0.AddMinutes(1), row.RevokeRequestedAt);   // the second call did not rewrite it
        Assert.Equal(T0.AddMinutes(1), row.NextAttemptAt);       // due for the janitor at once
        Assert.Equal(RegistryOpenOutcome.Created, (await store.OpenAsync(owner, T0.AddMinutes(3), Limits, default)).Outcome);   // the open slot is free again immediately
    }

    [PostgresFact]
    public async Task Revoke_all_takes_every_open_credential_and_nothing_else()
    {
        await using var f = await Fixture.CreateAsync();
        var (_, pending) = await f.OpenOneAsync();
        var (_, active) = await f.OpenOneAsync();
        var (_, revoking) = await f.OpenOneAsync();
        await using var db = f.Open();
        var store = new RegistryCredentialStore(db);
        Assert.True(await store.MarkActiveAsync(active, T0, T0.AddMinutes(30), default));
        Assert.True(await store.BeginRevokeAsync(revoking, RegistryRevokeReasons.Failed, T0, default));

        Assert.Equal(2, await store.RevokeAllOpenAsync(T0.AddMinutes(1), default));

        Assert.Equal(RegistryRevokeReasons.Operator, (await f.RowAsync(pending)).RevokeReason);
        Assert.Equal(RegistryRevokeReasons.Operator, (await f.RowAsync(active)).RevokeReason);
        Assert.Equal(RegistryRevokeReasons.Failed, (await f.RowAsync(revoking)).RevokeReason);   // an earlier reason is never overwritten
        Assert.Equal(0, await store.RevokeAllOpenAsync(T0.AddMinutes(2), default));
    }

    // ---- janitor ----------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Expiry_and_abandonment_use_their_grace_and_timeout_exactly()
    {
        await using var f = await Fixture.CreateAsync();
        var (_, active) = await f.OpenOneAsync();
        var (_, pending) = await f.OpenOneAsync();
        await using var db = f.Open();
        var store = new RegistryCredentialStore(db);
        Assert.True(await store.MarkActiveAsync(active, T0, T0.AddMinutes(30), default));
        var grace = TimeSpan.FromMinutes(2);
        var timeout = TimeSpan.FromMinutes(2);

        Assert.Equal(0, await store.ExpireDueAsync(T0.AddMinutes(32).AddSeconds(-1), grace, default));
        Assert.Equal(0, await store.AbandonStalePendingAsync(T0.AddMinutes(2).AddSeconds(-1), timeout, default));
        Assert.Equal(1, await store.ExpireDueAsync(T0.AddMinutes(32), grace, default));
        Assert.Equal(1, await store.AbandonStalePendingAsync(T0.AddMinutes(2), timeout, default));

        Assert.Equal(RegistryRevokeReasons.Expired, (await f.RowAsync(active)).RevokeReason);
        Assert.Equal(RegistryRevokeReasons.Abandoned, (await f.RowAsync(pending)).RevokeReason);
        Assert.Equal(0, await store.ExpireDueAsync(T0.AddHours(5), grace, default));   // idempotent
    }

    [PostgresFact]
    public async Task Claiming_takes_only_due_revoking_rows_and_a_claimed_row_cannot_be_claimed_again_until_its_lease_lapses()
    {
        await using var f = await Fixture.CreateAsync();
        var (_, due) = await f.OpenOneAsync();
        var (_, later) = await f.OpenOneAsync();
        var (_, stillOpen) = await f.OpenOneAsync();
        await using var db = f.Open();
        var store = new RegistryCredentialStore(db);
        Assert.True(await store.BeginRevokeAsync(due, RegistryRevokeReasons.Expired, T0, default));
        Assert.True(await store.BeginRevokeAsync(later, RegistryRevokeReasons.Expired, T0, default));
        Assert.True(await store.RecordCleanupFailureAsync(later, "boom", T0, default));   // now waiting for its back-off

        var first = await store.ClaimDueAsync(T0, 20, TimeSpan.FromMinutes(2), default);
        Assert.Equal([due], first.Select(c => c.Id));
        Assert.Empty(await store.ClaimDueAsync(T0.AddSeconds(1), 20, TimeSpan.FromSeconds(1), default));   // `due` is leased; `later` is still inside its 5 s back-off
        Assert.Equal(RegistryCredentialStates.Pending, (await f.RowAsync(stillOpen)).State);

        // The lease lapsed (a crashed claimer costs nothing) and the back-off has passed: both are due again.
        var again = (await store.ClaimDueAsync(T0.AddMinutes(2), 20, TimeSpan.FromMinutes(2), default)).Select(c => c.Id).ToList();
        Assert.Equal(2, again.Count);
        Assert.Contains(due, again);
        Assert.Contains(later, again);
    }

    [PostgresFact]
    public async Task Concurrent_janitors_never_claim_the_same_row_and_the_batch_limit_holds()
    {
        await using var f = await Fixture.CreateAsync();
        var ids = new List<Guid>();
        await using (var db = f.Open())
        {
            var store = new RegistryCredentialStore(db);
            for (var i = 0; i < 30; i++)
            {
                var (_, id) = await f.OpenOneAsync(T0.AddSeconds(i));
                Assert.True(await store.BeginRevokeAsync(id, RegistryRevokeReasons.Expired, T0, default));
                ids.Add(id);
            }
        }

        var claims = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var db = f.Open();
            return (await new RegistryCredentialStore(db).ClaimDueAsync(T0.AddMinutes(1), 10, TimeSpan.FromMinutes(2), default)).Select(c => c.Id).ToList();
        }));

        var all = claims.SelectMany(c => c).ToList();
        Assert.Equal(all.Count, all.Distinct().Count());   // no row twice
        Assert.All(claims, c => Assert.True(c.Count <= 10));
        Assert.Equal(30, all.Count);                        // 4 x 10 >= 30: everything was claimed by someone
    }

    [PostgresFact]
    public async Task Cleanup_steps_are_recorded_one_at_a_time_and_closing_needs_both()
    {
        await using var f = await Fixture.CreateAsync();
        var (_, id) = await f.OpenOneAsync();
        await using var db = f.Open();
        var store = new RegistryCredentialStore(db);
        Assert.False(await store.RecordTokenDeletedAsync(id, T0, default));   // not revoking yet: nothing may be recorded
        Assert.True(await store.BeginRevokeAsync(id, RegistryRevokeReasons.RevokedByUser, T0, default));

        Assert.False(await store.CloseAsync(id, T0, default));
        Assert.True(await store.RecordTokenDeletedAsync(id, T0.AddSeconds(1), default));
        Assert.False(await store.CloseAsync(id, T0, default));                 // the scope map is still there
        Assert.True(await store.RecordScopeMapDeletedAsync(id, T0.AddSeconds(2), default));
        Assert.True(await store.RecordTokenDeletedAsync(id, T0.AddSeconds(9), default));   // repeating a step is harmless...
        Assert.Equal(T0.AddSeconds(1), (await f.RowAsync(id)).TokenDeletedAt);             // ...and keeps the first timestamp
        Assert.True(await store.CloseAsync(id, T0.AddSeconds(3), default));

        var row = await f.RowAsync(id);
        Assert.Equal(RegistryCredentialStates.Closed, row.State);
        Assert.Equal(T0.AddSeconds(3), row.ClosedAt);
        Assert.Null(row.LeaseUntil);
        Assert.False(await store.CloseAsync(id, T0, default));
        Assert.False(await store.BeginRevokeAsync(id, RegistryRevokeReasons.Operator, T0, default));   // closed is final
    }

    [PostgresFact]
    public async Task Failures_back_off_exponentially_store_a_sanitized_error_and_release_the_lease_and_success_resets_it_all()
    {
        await using var f = await Fixture.CreateAsync();
        var (_, id) = await f.OpenOneAsync();
        await using var db = f.Open();
        var store = new RegistryCredentialStore(db);
        Assert.True(await store.BeginRevokeAsync(id, RegistryRevokeReasons.Expired, T0, default));
        Assert.Single(await store.ClaimDueAsync(T0, 20, TimeSpan.FromMinutes(2), default));

        Assert.True(await store.RecordCleanupFailureAsync(id, "HTTP 503\r\nfrom   ARM\t" + new string('x', 2000), T0, default));
        var first = await f.RowAsync(id);
        Assert.Equal(1, first.CleanupAttempts);
        Assert.Equal(T0.AddSeconds(5), first.NextAttemptAt);
        Assert.Null(first.LeaseUntil);
        Assert.StartsWith("HTTP 503 from ARM xxx", first.LastError);
        Assert.Equal(512, first.LastError!.Length);
        Assert.DoesNotContain('\n', first.LastError);

        Assert.True(await store.RecordCleanupFailureAsync(id, "again", T0.AddSeconds(5), default));
        Assert.Equal(T0.AddSeconds(15), (await f.RowAsync(id)).NextAttemptAt);   // +10 s

        Assert.True(await store.RecordTokenDeletedAsync(id, T0.AddMinutes(1), default));
        var healed = await f.RowAsync(id);
        Assert.Equal(0, healed.CleanupAttempts);
        Assert.Null(healed.LastError);
        Assert.Null(healed.NextAttemptAt);
    }

    // ---- reads, settings, constraints -------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Counts_and_the_oldest_waiting_revocation_are_reported()
    {
        await using var f = await Fixture.CreateAsync();
        var (_, a) = await f.OpenOneAsync();
        var (_, b) = await f.OpenOneAsync();
        await f.OpenOneAsync();
        await using var db = f.Open();
        var store = new RegistryCredentialStore(db);
        Assert.Equal(0, (await store.GetCountsAsync(T0, default)).Active);   // a state with no rows reads as 0, not as missing
        Assert.True(await store.MarkActiveAsync(a, T0, T0.AddMinutes(30), default));
        Assert.True(await store.BeginRevokeAsync(b, RegistryRevokeReasons.Failed, T0.AddMinutes(1), default));

        var counts = await store.GetCountsAsync(T0.AddMinutes(11), default);

        Assert.Equal(new RegistryCounts(Pending: 1, Active: 1, Revoking: 1, Closed: 0, OldestRevoking: TimeSpan.FromMinutes(10)), counts);
    }

    [PostgresFact]
    public async Task The_pause_flag_defaults_to_off_persists_and_truncates_the_note()
    {
        await using var f = await Fixture.CreateAsync();
        await using var db = f.Open();
        var store = new RegistryCredentialStore(db);
        Assert.False((await store.GetSettingsAsync(default)).IssuancePaused);

        await store.SetPausedAsync(true, new string('n', 400), T0, default);
        await store.SetPausedAsync(true, "second write is an update, not a second row", T0.AddMinutes(1), default);

        await using var other = f.Open();   // a different connection: it survives, it is not process memory
        var settings = await new RegistryCredentialStore(other).GetSettingsAsync(default);
        Assert.True(settings.IssuancePaused);
        Assert.Equal(T0.AddMinutes(1), settings.PausedAt ?? default);
        Assert.Equal("second write is an update, not a second row", settings.Note);
        await store.SetPausedAsync(false, null, T0.AddMinutes(2), default);
        var resumed = await new RegistryCredentialStore(other).GetSettingsAsync(default);
        Assert.False(resumed.IssuancePaused);
        Assert.Null(resumed.PausedAt);
        await store.SetPausedAsync(true, new string('n', 400), T0.AddMinutes(3), default);
        Assert.Equal(256, (await new RegistryCredentialStore(other).GetSettingsAsync(default)).Note!.Length);
    }

    [PostgresFact]
    public async Task The_schema_itself_refuses_a_second_open_credential_a_bad_state_and_a_second_settings_row()
    {
        await using var f = await Fixture.CreateAsync();
        var (user, _) = await f.OpenOneAsync();

        // Bypass the store entirely: the partial unique index is the backstop for a writer that forgets the lock.
        await using (var db = f.Open())
        {
            var id = Guid.NewGuid();
            db.RegistryCredentials.Add(new RegistryCredential
            {
                Id = id, UserId = user, State = RegistryCredentialStates.Active, RequestedAt = T0,
                TokenName = RegistryNaming.TokenName(id), ScopeMapName = RegistryNaming.ScopeMapName(id), PasswordName = "password1", RepositoryPrefix = user.ToString("D"),
            });
            var violation = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.True(violation.IsUniqueViolation());
        }

        await using (var db = f.Open())
        {
            var id = Guid.NewGuid();
            db.RegistryCredentials.Add(new RegistryCredential
            {
                Id = id, UserId = user, State = "bogus", RequestedAt = T0,
                TokenName = RegistryNaming.TokenName(id), ScopeMapName = RegistryNaming.ScopeMapName(id), PasswordName = "password1", RepositoryPrefix = user.ToString("D"),
            });
            var violation = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, ((PostgresException)violation.InnerException!).SqlState);
        }

        await using (var db = f.Open())
        {
            db.RegistrySettings.Add(new RegistrySettings { Id = 2, UpdatedAt = T0 });
            var violation = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, ((PostgresException)violation.InnerException!).SqlState);
        }
    }

    [PostgresFact]
    public async Task A_user_with_credential_rows_cannot_be_deleted_out_from_under_the_janitor()
    {
        await using var f = await Fixture.CreateAsync();
        var (user, _) = await f.OpenOneAsync();
        await using var db = f.Open();

        var violation = await Assert.ThrowsAsync<DbUpdateException>(async () =>
        {
            db.Users.Remove(await db.Users.SingleAsync(u => u.Id == user));
            await db.SaveChangesAsync();
        });

        // ON DELETE RESTRICT: the delete is refused. PostgreSQL 18 (the version the project runs on) reports "restrict_violation" (23001); PostgreSQL 16 reports the generic
        // foreign-key code (23503) for the same refusal. Either way the row is protected, which is what this test is about.
        Assert.Contains(((PostgresException)violation.InnerException!).SqlState, new[] { PostgresErrorCodes.RestrictViolation, PostgresErrorCodes.ForeignKeyViolation });
    }

    [PostgresFact]
    public async Task Retention_purges_closed_credentials_after_thirty_days_and_nothing_else()
    {
        await using var f = await Fixture.CreateAsync();
        var (_, old) = await f.OpenOneAsync();
        var (_, recent) = await f.OpenOneAsync();
        var (_, open) = await f.OpenOneAsync();
        await using var db = f.Open();
        var store = new RegistryCredentialStore(db);
        foreach (var (id, closedAt) in new[] { (old, T0), (recent, T0.AddDays(20)) })
        {
            Assert.True(await store.BeginRevokeAsync(id, RegistryRevokeReasons.Expired, T0, default));
            Assert.True(await store.RecordTokenDeletedAsync(id, T0, default));
            Assert.True(await store.RecordScopeMapDeletedAsync(id, T0, default));
            Assert.True(await store.CloseAsync(id, closedAt, default));
        }

        var retention = new Awid.ControlPlane.Services.RetentionService(db, Microsoft.Extensions.Options.Options.Create(new Awid.ControlPlane.ControlPlaneOptions()), new FixedClock(T0.AddDays(31)));
        await retention.PurgeAsync(default);

        await using var check = f.Open();
        var left = await check.RegistryCredentials.Select(c => c.Id).ToListAsync();
        Assert.DoesNotContain(old, left);
        Assert.Contains(recent, left);
        Assert.Contains(open, left);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
