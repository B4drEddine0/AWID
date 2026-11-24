using System.Net;
using Awid.ControlPlane.Data;
using Awid.ControlPlane.Registry;
using Awid.ControlPlane.Services;
using Awid.Gateway;
using Awid.Gateway.Registry;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Gateway;

/// <summary>
/// The registry janitor against a real PostgreSQL database and the strict fake Azure, with a clock the test moves. What is pinned: it only ever cleans up what the database
/// says is <c>revoking</c> (an active credential is never deleted); it resumes after a crash at exactly the unfinished step; failures back off and are retried; several
/// janitors never double-process a row; reconciliation deletes only what is provably ours and already closed.
/// </summary>
public sealed class RegistryJanitorTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly PostgresTestDatabase _database;

        private Fixture(PostgresTestDatabase database, FakeAzure azure, ServiceProvider provider, ManualClock clock, CapturingLoggerProvider logs)
        {
            _database = database;
            Azure = azure;
            Provider = provider;
            Clock = clock;
            Logs = logs;
        }

        public FakeAzure Azure { get; }

        public ServiceProvider Provider { get; }

        public ManualClock Clock { get; }

        public CapturingLoggerProvider Logs { get; }

        public RegistryCredentialJanitor Janitor => Provider.GetRequiredService<RegistryCredentialJanitor>();

        public RegistryJanitorSignal Signal => Provider.GetRequiredService<RegistryJanitorSignal>();

        public IRegistryIssuer Issuer => Provider.GetRequiredService<IRegistryIssuer>();

        public static async Task<Fixture> StartAsync(Action<RegistryOptions>? tune = null, RegistryJanitorOptions? janitorOptions = null, bool enabled = true)
        {
            var database = await PostgresTestDatabase.CreateAsync();
            await using (var migrate = Open(database.ConnectionString)) await migrate.Database.MigrateAsync();
            var azure = await FakeAzure.StartAsync();
            azure.ImdsExpiresInSeconds = 24 * 3600;   // the clock jumps by hours in some tests: the cached identity token must outlive them
            var logs = new CapturingLoggerProvider();
            var clock = new ManualClock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));   // whole seconds: PostgreSQL stores microseconds
            var registry = new RegistryOptions
            {
                Enabled = enabled,
                SubscriptionId = FakeAzure.Subscription,
                ResourceGroup = FakeAzure.ResourceGroup,
                RegistryName = FakeAzure.RegistryName,
                LoginServer = "awiddeploy.azurecr.io",
                ManagedIdentityClientId = FakeAzure.ClientId,
            };
            tune?.Invoke(registry);

            var services = new ServiceCollection();
            services.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(RegistryIssuerHarness.TestEndpoints(azure.BaseUri, azure.BaseUri));
            services.AddSingleton<IOptions<GatewayOptions>>(Options.Create(new GatewayOptions { Registry = registry }));
            services.AddDbContext<AwidDbContext>(o => o.UseNpgsql(database.ConnectionString).UseSnakeCaseNamingConvention());
            services.AddScoped<RegistryCredentialStore>();
            services.AddSingleton(janitorOptions ?? new RegistryJanitorOptions { Run = false });
            services.AddSingleton<RegistryJanitorState>();
            services.AddRegistryIssuer();
            services.AddSingleton<RegistryCredentialJanitor>();
            return new Fixture(database, azure, services.BuildServiceProvider(), clock, logs);
        }

        private static AwidDbContext Open(string cs) => new(new DbContextOptionsBuilder<AwidDbContext>().UseNpgsql(cs).UseSnakeCaseNamingConvention().Options);

        public AwidDbContext Open() => Open(_database.ConnectionString);

        public async Task<Guid> UserAsync()
        {
            await using var db = Open();
            var id = Guid.NewGuid();
            db.Users.Add(new User { Id = id, Email = $"{id:N}@example.test", PasswordHash = "x", CreatedAt = Clock.GetUtcNow() });
            await db.SaveChangesAsync();
            return id;
        }

        /// <summary>A credential row in the given state, with its token and scope map really present in the fake Azure (except pending, which has the row only).</summary>
        public async Task<RegistryCredential> CredentialAsync(string state, string? reason = null, bool inAzure = true)
        {
            var user = await UserAsync();
            await using var db = Open();
            var store = new RegistryCredentialStore(db);
            var row = (await store.OpenAsync(user, Clock.GetUtcNow(), new RegistryIssuanceLimits(6, 1000), default)).Credential!;
            if (inAzure)
            {
                await Issuer.IssueAsync(new RegistryIssueRequest(row.Id, row.RepositoryPrefix, row.TokenName, row.ScopeMapName, row.PasswordName, Clock.GetUtcNow().AddMinutes(30)), default);
            }

            if (state != RegistryCredentialStates.Pending)
            {
                Assert.True(await store.MarkActiveAsync(row.Id, Clock.GetUtcNow(), Clock.GetUtcNow().AddMinutes(30), default));
                if (state == RegistryCredentialStates.Revoking || state == RegistryCredentialStates.Closed)
                    Assert.True(await store.BeginRevokeAsync(row.Id, reason ?? RegistryRevokeReasons.RevokedByUser, Clock.GetUtcNow(), default));
                if (state == RegistryCredentialStates.Closed)
                {
                    Assert.True(await store.RecordTokenDeletedAsync(row.Id, Clock.GetUtcNow(), default));
                    Assert.True(await store.RecordScopeMapDeletedAsync(row.Id, Clock.GetUtcNow(), default));
                    Assert.True(await store.CloseAsync(row.Id, Clock.GetUtcNow(), default));
                }
            }

            return await RowAsync(row.Id);
        }

        public async Task<RegistryCredential> RowAsync(Guid id)
        {
            await using var db = Open();
            return await db.RegistryCredentials.AsNoTracking().SingleAsync(c => c.Id == id);
        }

        public IReadOnlyList<FakeRequest> Deletes => [.. Azure.ArmRequests.Where(r => r.Method == "DELETE")];

        public async ValueTask DisposeAsync()
        {
            await Provider.DisposeAsync();
            await Azure.DisposeAsync();
            await _database.DisposeAsync();
        }
    }

    private static string NameOf(FakeRequest request) => request.Path[(request.Path.LastIndexOf('/') + 1)..];

    // ---- cleanup of a revoking credential -----------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task A_revoking_credential_has_its_token_deleted_then_its_scope_map_and_is_then_closed()
    {
        await using var f = await Fixture.StartAsync();
        var row = await f.CredentialAsync(RegistryCredentialStates.Revoking);

        var pass = await f.Janitor.RunOnceAsync(default);

        Assert.Equal(new RegistryJanitorPass(0, 0, 1, 1, 0, false), pass);
        Assert.Equal([row.TokenName, row.ScopeMapName], f.Deletes.Select(NameOf));   // token first: a scope map cannot be left behind a live token
        Assert.Empty(f.Azure.Tokens);
        Assert.Empty(f.Azure.ScopeMaps);
        var closed = await f.RowAsync(row.Id);
        Assert.Equal(RegistryCredentialStates.Closed, closed.State);
        Assert.NotNull(closed.TokenDeletedAt);
        Assert.NotNull(closed.ScopeMapDeletedAt);
        Assert.NotNull(closed.ClosedAt);
        Assert.Null(closed.LeaseUntil);
        Assert.NotNull(f.Provider.GetRequiredService<RegistryJanitorState>().LastPassAt);
    }

    [PostgresFact]
    public async Task An_active_credential_is_never_touched_and_expiry_plus_grace_is_what_retires_it()
    {
        await using var f = await Fixture.StartAsync();
        var active = await f.CredentialAsync(RegistryCredentialStates.Active);

        Assert.Equal(new RegistryJanitorPass(0, 0, 0, 0, 0, false), await f.Janitor.RunOnceAsync(default));
        f.Clock.Advance(TimeSpan.FromMinutes(31));                        // expired (30 min), still inside the 2 min grace
        Assert.Equal(new RegistryJanitorPass(0, 0, 0, 0, 0, false), await f.Janitor.RunOnceAsync(default));
        Assert.Empty(f.Deletes);
        Assert.Equal(RegistryCredentialStates.Active, (await f.RowAsync(active.Id)).State);

        f.Clock.Advance(TimeSpan.FromMinutes(1.5));                       // grace passed: retired and cleaned up in the same pass
        var pass = await f.Janitor.RunOnceAsync(default);

        Assert.Equal(new RegistryJanitorPass(1, 0, 1, 1, 0, false), pass);
        var closed = await f.RowAsync(active.Id);
        Assert.Equal(RegistryCredentialStates.Closed, closed.State);
        Assert.Equal(RegistryRevokeReasons.Expired, closed.RevokeReason);
        Assert.Equal(2, f.Deletes.Count);
    }

    [PostgresFact]
    public async Task A_pending_credential_is_left_alone_while_its_request_may_still_be_running_and_cleaned_up_once_abandoned()
    {
        await using var f = await Fixture.StartAsync();
        var pending = await f.CredentialAsync(RegistryCredentialStates.Pending);   // row and Azure resources, never activated

        f.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(new RegistryJanitorPass(0, 0, 0, 0, 0, false), await f.Janitor.RunOnceAsync(default));
        Assert.Empty(f.Deletes);

        f.Clock.Advance(TimeSpan.FromMinutes(1.5));                       // older than the 2 minute pending timeout
        var pass = await f.Janitor.RunOnceAsync(default);

        Assert.Equal(new RegistryJanitorPass(0, 1, 1, 1, 0, false), pass);
        var row = await f.RowAsync(pending.Id);
        Assert.Equal(RegistryRevokeReasons.Abandoned, row.RevokeReason);
        Assert.Equal(RegistryCredentialStates.Closed, row.State);
        Assert.Empty(f.Azure.Tokens);
    }

    // ---- crash recovery, idempotence ----------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task After_a_crash_the_cleanup_resumes_at_the_unfinished_step()
    {
        await using var f = await Fixture.StartAsync();
        var afterToken = await f.CredentialAsync(RegistryCredentialStates.Revoking);
        var afterBoth = await f.CredentialAsync(RegistryCredentialStates.Revoking);
        // Crash 1: the token was deleted (and recorded) but the process died before the scope map.
        await f.Issuer.DeleteTokenAsync(afterToken.TokenName, default);
        await using (var db = f.Open()) Assert.True(await new RegistryCredentialStore(db).RecordTokenDeletedAsync(afterToken.Id, f.Clock.GetUtcNow(), default));
        // Crash 2: both were deleted and recorded but the row was never closed.
        await f.Issuer.DeleteTokenAsync(afterBoth.TokenName, default);
        await f.Issuer.DeleteScopeMapAsync(afterBoth.ScopeMapName, default);
        await using (var db = f.Open())
        {
            var store = new RegistryCredentialStore(db);
            Assert.True(await store.RecordTokenDeletedAsync(afterBoth.Id, f.Clock.GetUtcNow(), default));
            Assert.True(await store.RecordScopeMapDeletedAsync(afterBoth.Id, f.Clock.GetUtcNow(), default));
        }

        var before = f.Deletes.Count;
        var pass = await f.Janitor.RunOnceAsync(default);

        Assert.Equal(2, pass.Closed);
        var newDeletes = f.Deletes.Skip(before).Select(NameOf).ToList();
        Assert.Equal([afterToken.ScopeMapName], newDeletes);              // only the unfinished step; nothing is deleted twice
        Assert.Equal(RegistryCredentialStates.Closed, (await f.RowAsync(afterToken.Id)).State);
        Assert.Equal(RegistryCredentialStates.Closed, (await f.RowAsync(afterBoth.Id)).State);
    }

    [PostgresFact]
    public async Task Resources_that_are_already_gone_count_as_deleted()
    {
        await using var f = await Fixture.StartAsync();
        var row = await f.CredentialAsync(RegistryCredentialStates.Revoking, inAzure: false);   // never existed in Azure (or deleted by hand)

        var pass = await f.Janitor.RunOnceAsync(default);

        Assert.Equal(1, pass.Closed);
        var closed = await f.RowAsync(row.Id);
        Assert.Equal(RegistryCredentialStates.Closed, closed.State);
        Assert.Null(closed.LastError);
    }

    // ---- failure, back-off, early stop --------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task A_failing_delete_backs_off_exponentially_keeps_a_safe_error_and_succeeds_when_azure_recovers()
    {
        await using var f = await Fixture.StartAsync();
        var row = await f.CredentialAsync(RegistryCredentialStates.Revoking);
        f.Azure.Intercept = r => r.Method == "DELETE" ? new FakeReply(503, """{"error":{"code":"ServiceUnavailable","message":"secret internal detail"}}""") : null;

        var first = await f.Janitor.RunOnceAsync(default);
        Assert.Equal(new RegistryJanitorPass(0, 0, 1, 0, 1, false), first);
        var failed = await f.RowAsync(row.Id);
        Assert.Equal(RegistryCredentialStates.Revoking, failed.State);
        Assert.Equal(1, failed.CleanupAttempts);
        Assert.Equal(f.Clock.GetUtcNow() + TimeSpan.FromSeconds(5), failed.NextAttemptAt);
        Assert.Null(failed.LeaseUntil);
        Assert.Contains("503", failed.LastError);
        Assert.DoesNotContain("secret internal detail", failed.LastError);

        Assert.Equal(0, (await f.Janitor.RunOnceAsync(default)).Claimed);   // still inside the back-off
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        await f.Janitor.RunOnceAsync(default);
        Assert.Equal(f.Clock.GetUtcNow() + TimeSpan.FromSeconds(10), (await f.RowAsync(row.Id)).NextAttemptAt);   // doubled
        f.Clock.Advance(TimeSpan.FromSeconds(10));
        await f.Janitor.RunOnceAsync(default);
        Assert.Equal(f.Clock.GetUtcNow() + TimeSpan.FromSeconds(20), (await f.RowAsync(row.Id)).NextAttemptAt);

        f.Azure.Intercept = null;
        f.Clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(1, (await f.Janitor.RunOnceAsync(default)).Closed);
        var healed = await f.RowAsync(row.Id);
        Assert.Equal(RegistryCredentialStates.Closed, healed.State);
        Assert.Equal(0, healed.CleanupAttempts);
        Assert.All(f.Logs.Lines, line => Assert.DoesNotContain("secret internal detail", line));
    }

    [PostgresFact]
    public async Task Three_failures_in_a_row_end_the_pass_instead_of_timing_out_row_by_row()
    {
        await using var f = await Fixture.StartAsync();
        var rows = new List<RegistryCredential>();
        for (var i = 0; i < 10; i++) rows.Add(await f.CredentialAsync(RegistryCredentialStates.Revoking));
        f.Azure.Intercept = r => r.Method == "DELETE" ? new FakeReply(403, """{"error":{"code":"AuthorizationFailed"}}""") : null;

        var pass = await f.Janitor.RunOnceAsync(default);

        Assert.Equal(new RegistryJanitorPass(0, 0, 10, 0, 3, true), pass);
        Assert.Equal(3, f.Deletes.Count);                                  // not 10 (or 30)
        var untouched = 0;
        foreach (var r in rows) if ((await f.RowAsync(r.Id)).CleanupAttempts == 0) untouched++;
        Assert.Equal(7, untouched);                                        // they keep their place (their lease lapses and they are retried)
    }

    [PostgresFact]
    public async Task A_pass_takes_at_most_twenty_rows_and_the_next_pass_takes_the_rest()
    {
        await using var f = await Fixture.StartAsync();
        for (var i = 0; i < 25; i++) await f.CredentialAsync(RegistryCredentialStates.Revoking, inAzure: false);

        Assert.Equal(20, (await f.Janitor.RunOnceAsync(default)).Closed);
        Assert.Equal(5, (await f.Janitor.RunOnceAsync(default)).Closed);
        Assert.Equal(0, (await f.Janitor.RunOnceAsync(default)).Claimed);
    }

    [PostgresFact]
    public async Task Two_janitors_running_at_once_never_process_the_same_credential()
    {
        await using var f = await Fixture.StartAsync();
        for (var i = 0; i < 12; i++) await f.CredentialAsync(RegistryCredentialStates.Revoking);
        var second = ActivatorUtilities.CreateInstance<RegistryCredentialJanitor>(f.Provider);   // genuinely separate instances, as on two Gateway hosts
        var third = ActivatorUtilities.CreateInstance<RegistryCredentialJanitor>(f.Provider);

        var passes = await Task.WhenAll(f.Janitor.RunOnceAsync(default), second.RunOnceAsync(default), third.RunOnceAsync(default));

        Assert.Equal(12, passes.Sum(p => p.Closed));
        Assert.Equal(12, f.Deletes.Count(r => r.Path.Contains("/tokens/")));        // each token deleted exactly once
        Assert.Equal(12, f.Deletes.Count(r => r.Path.Contains("/scopeMaps/")));
    }

    [PostgresFact]
    public async Task A_credential_stuck_for_over_an_hour_is_logged_as_an_error_with_its_id()
    {
        await using var f = await Fixture.StartAsync();
        var row = await f.CredentialAsync(RegistryCredentialStates.Revoking);
        f.Azure.Intercept = r => r.Method == "DELETE" ? new FakeReply(503) : null;
        f.Clock.Advance(TimeSpan.FromHours(2));

        await f.Janitor.RunOnceAsync(default);

        Assert.Contains(f.Logs.Lines, l => l.StartsWith("Error") && l.Contains(row.Id.ToString()) && l.Contains("waiting"));
    }

    // ---- reconcile ----------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Reconcile_deletes_only_what_is_ours_and_closed_and_reports_but_keeps_what_has_no_row()
    {
        await using var f = await Fixture.StartAsync();
        f.Azure.PageSize = 2;
        var closed = await f.CredentialAsync(RegistryCredentialStates.Closed, inAzure: false);
        f.Azure.SeedToken(closed.TokenName);                              // leaked: Azure holds them although the row is closed
        f.Azure.SeedScopeMap(closed.ScopeMapName);
        var revoking = await f.CredentialAsync(RegistryCredentialStates.Revoking);
        var active = await f.CredentialAsync(RegistryCredentialStates.Active);
        var pending = await f.CredentialAsync(RegistryCredentialStates.Pending);
        var strayToken = RegistryNaming.TokenName(Guid.NewGuid());
        var strayScopeMap = RegistryNaming.ScopeMapName(Guid.NewGuid());
        f.Azure.SeedToken(strayToken);                                     // ours by name, but no row
        f.Azure.SeedScopeMap(strayScopeMap);
        foreach (var foreign in new[] { "_repositories_push", "_repositories_pull", "someone-elses-token", "awid-t-" + new string('A', 32), "awid-s-short" })
        {
            f.Azure.SeedToken(foreign);
            f.Azure.SeedScopeMap(foreign);
        }

        var result = await f.Janitor.ReconcileAsync(default);

        Assert.Equal(new RegistryReconcileResult(Listed: 2 + 2 * 3 + 2, LeakedDeleted: 2, Unknown: 2, UnknownDeleted: 0), result);
        Assert.Equal([closed.TokenName, closed.ScopeMapName], f.Deletes.Select(NameOf));   // exactly those two, nothing else
        Assert.DoesNotContain(closed.TokenName, f.Azure.Tokens.Keys);
        foreach (var kept in new[] { revoking, active, pending }) Assert.Contains(kept.TokenName, f.Azure.Tokens.Keys);
        Assert.Contains(strayToken, f.Azure.Tokens.Keys);                  // reported, not deleted
        Assert.Contains(strayScopeMap, f.Azure.ScopeMaps.Keys);
        Assert.Contains("_repositories_push", f.Azure.ScopeMaps.Keys);
        Assert.Contains("someone-elses-token", f.Azure.Tokens.Keys);
        Assert.Equal(2, f.Logs.Lines.Count(l => l.StartsWith("Critical") && (l.Contains(strayToken) || l.Contains(strayScopeMap))));
        var state = f.Provider.GetRequiredService<RegistryJanitorState>();
        Assert.Equal((2, 2), (state.LastReconcileLeaked, state.LastReconcileUnknown));
        Assert.NotNull(state.LastReconcileAt);
    }

    [PostgresFact]
    public async Task With_remove_unknown_resources_on_strays_of_ours_are_deleted_and_foreign_resources_still_never_are()
    {
        await using var f = await Fixture.StartAsync(r => r.RemoveUnknownResources = true);
        var strayToken = RegistryNaming.TokenName(Guid.NewGuid());
        var strayScopeMap = RegistryNaming.ScopeMapName(Guid.NewGuid());
        f.Azure.SeedToken(strayToken);
        f.Azure.SeedScopeMap(strayScopeMap);
        f.Azure.SeedToken("someone-elses-token");
        f.Azure.SeedScopeMap("_repositories_push");

        var result = await f.Janitor.ReconcileAsync(default);

        Assert.Equal(new RegistryReconcileResult(2, 0, 2, 2), result);
        Assert.Equal(["someone-elses-token"], f.Azure.Tokens.Keys);
        Assert.Equal(["_repositories_push"], f.Azure.ScopeMaps.Keys);
    }

    [PostgresFact]
    public async Task Reconcile_changes_nothing_when_azure_holds_only_resources_of_live_credentials()
    {
        await using var f = await Fixture.StartAsync();
        await f.CredentialAsync(RegistryCredentialStates.Active);
        await f.CredentialAsync(RegistryCredentialStates.Revoking);

        var result = await f.Janitor.ReconcileAsync(default);

        Assert.Equal(new RegistryReconcileResult(4, 0, 0, 0), result);
        Assert.Empty(f.Deletes);
    }

    // ---- the background service ---------------------------------------------------------------------------------------------------

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, int seconds = 15)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end)
        {
            if (await condition()) return true;
            await Task.Delay(50);
        }

        return false;
    }

    [PostgresFact]
    public async Task A_nudge_wakes_the_background_janitor_at_once()
    {
        await using var f = await Fixture.StartAsync(janitorOptions: new RegistryJanitorOptions { Run = true, StartupDelay = TimeSpan.Zero });
        await f.Janitor.StartAsync(default);
        try
        {
            var row = await f.CredentialAsync(RegistryCredentialStates.Revoking);
            f.Signal.Nudge();                                              // the next scheduled pass is JanitorInterval (30 s) away

            Assert.True(await WaitUntilAsync(async () => (await f.RowAsync(row.Id)).State == RegistryCredentialStates.Closed), "the nudge did not start a pass");
            Assert.Empty(f.Azure.Tokens);
        }
        finally
        {
            await f.Janitor.StopAsync(default);
        }
    }

    [PostgresFact]
    public async Task The_background_janitor_does_nothing_when_the_registry_is_disabled_or_it_is_switched_off()
    {
        foreach (var (enabled, run) in new[] { (false, true), (true, false) })
        {
            await using var f = await Fixture.StartAsync(janitorOptions: new RegistryJanitorOptions { Run = run, StartupDelay = TimeSpan.Zero }, enabled: enabled);
            var row = await f.CredentialAsync(RegistryCredentialStates.Revoking);
            f.Azure.Intercept = null;
            var before = f.Azure.ArmRequests.Count;
            await f.Janitor.StartAsync(default);
            f.Signal.Nudge();
            await Task.Delay(500);
            await f.Janitor.StopAsync(default);

            Assert.Equal(RegistryCredentialStates.Revoking, (await f.RowAsync(row.Id)).State);
            Assert.Equal(before, f.Azure.ArmRequests.Count);
        }
    }

    [PostgresFact]
    public async Task Through_the_real_gateway_a_revoked_credential_disappears_from_azure_without_anyone_running_anything()
    {
        await using var azure = await FakeAzure.StartAsync();
        var settings = new Dictionary<string, string?>
        {
            ["Gateway:Registry:Enabled"] = "true",
            ["Gateway:Registry:SubscriptionId"] = FakeAzure.Subscription,
            ["Gateway:Registry:ResourceGroup"] = FakeAzure.ResourceGroup,
            ["Gateway:Registry:RegistryName"] = FakeAzure.RegistryName,
            ["Gateway:Registry:LoginServer"] = "awiddeploy.azurecr.io",
            ["Gateway:Registry:ManagedIdentityClientId"] = FakeAzure.ClientId,
        };
        var endpoints = RegistryIssuerHarness.TestEndpoints(azure.BaseUri, azure.BaseUri);
        await using var host = await ControlPlaneHost.StartAsync(settings, configureServices: s =>
        {
            s.AddSingleton(endpoints);
            s.AddSingleton(new RegistryJanitorOptions { Run = true, StartupDelay = TimeSpan.Zero });
        });
        var alice = await host.CreateUserAsync("alice@example.test");
        await using (var scope = host.Gateway.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
            var user = await db.Users.SingleAsync(u => u.Email == "alice@example.test");
            db.BetaEntitlements.Add(new BetaEntitlement { Id = Guid.NewGuid(), UserId = user.Id, Product = "deploy", GrantedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.Created, (await alice.Http.PostAsync("/api/registry/credentials", null)).StatusCode);
        Assert.Single(azure.Tokens);
        Assert.Equal(HttpStatusCode.NoContent, (await alice.Http.DeleteAsync("/api/registry/credentials/current")).StatusCode);

        Assert.True(await WaitUntilAsync(() => Task.FromResult(azure.Tokens.Count == 0 && azure.ScopeMaps.Count == 0)), "the janitor did not delete the revoked credential's Azure resources");
        await using var check = host.Gateway.Services.CreateAsyncScope();
        var row = await check.ServiceProvider.GetRequiredService<AwidDbContext>().RegistryCredentials.AsNoTracking().SingleAsync();
        Assert.True(await WaitUntilAsync(async () =>
        {
            await using var s = host.Gateway.Services.CreateAsyncScope();
            return (await s.ServiceProvider.GetRequiredService<AwidDbContext>().RegistryCredentials.AsNoTracking().SingleAsync()).State == RegistryCredentialStates.Closed;
        }));
        Assert.Equal(RegistryRevokeReasons.RevokedByUser, row.RevokeReason);
    }
}
