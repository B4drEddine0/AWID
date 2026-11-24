using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Awid.ControlPlane.Data;
using Awid.ControlPlane.Registry;
using Awid.ControlPlane.Services;
using Awid.Gateway.ControlPlane;
using Awid.Gateway.Registry;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Awid.Tests.Gateway;

/// <summary>
/// The operator's controls (<c>/api/operator/registry/*</c>) and the registry metrics, through the real Gateway against PostgreSQL and the strict fake Azure: who may call them,
/// that pause stops NEW issuance at once and for every instance (it lives in the database) without taking away a user's own revoke, that revoke-all makes every open credential
/// stop working (and wins against an issuance in flight), what the status reports, and that every action is audited, counted and secret-free.
/// </summary>
public sealed class RegistryOperatorTests
{
    private const string OperatorSecret = "operator-secret-for-tests";

    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record TestUser(Guid Id, ApiClient Client, string Bearer);

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(FakeAzure azure, ControlPlaneHost host)
        {
            Azure = azure;
            Host = host;
        }

        public FakeAzure Azure { get; }

        public ControlPlaneHost Host { get; }

        public static async Task<Fixture> StartAsync(bool registryEnabled = true, bool operatorConfigured = true)
        {
            var azure = await FakeAzure.StartAsync();
            var settings = new Dictionary<string, string?>();
            if (operatorConfigured) settings["Gateway:OperatorTokenSha256"] = Sha256(OperatorSecret);
            if (registryEnabled)
            {
                settings["Gateway:Registry:Enabled"] = "true";
                settings["Gateway:Registry:SubscriptionId"] = FakeAzure.Subscription;
                settings["Gateway:Registry:ResourceGroup"] = FakeAzure.ResourceGroup;
                settings["Gateway:Registry:RegistryName"] = FakeAzure.RegistryName;
                settings["Gateway:Registry:LoginServer"] = "awiddeploy.azurecr.io";
                settings["Gateway:Registry:ManagedIdentityClientId"] = FakeAzure.ClientId;
            }

            var endpoints = RegistryIssuerHarness.TestEndpoints(azure.BaseUri, azure.BaseUri);
            var host = await ControlPlaneHost.StartAsync(settings, configureServices: s =>
            {
                s.AddSingleton(endpoints);
                s.AddSingleton(new RegistryJanitorOptions { Run = false });   // passes are driven by hand so the assertions see the rows as the operator left them
            });
            return new Fixture(azure, host);
        }

        public async Task<TestUser> UserAsync(string name)
        {
            var email = $"{name}@example.test";
            var client = await Host.CreateUserAsync(email);
            await using var scope = Host.Gateway.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
            var user = await db.Users.SingleAsync(u => u.Email == email);
            db.BetaEntitlements.Add(new BetaEntitlement { Id = Guid.NewGuid(), UserId = user.Id, Product = "deploy", GrantedAt = DateTimeOffset.UtcNow });
            var token = await scope.ServiceProvider.GetRequiredService<AccessTokenService>().CreateAsync(user.Id, "operator test", DateTimeOffset.UtcNow.AddDays(1), null, CancellationToken.None);
            await db.SaveChangesAsync();
            return new TestUser(user.Id, client, token!.Secret);
        }

        public HttpClient Operator(string? secret = OperatorSecret)
        {
            var http = new HttpClient { BaseAddress = Host.Gateway.BaseUri, Timeout = TimeSpan.FromSeconds(60) };
            if (secret is not null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            return http;
        }

        public async Task<T> DbAsync<T>(Func<AwidDbContext, Task<T>> action)
        {
            await using var scope = Host.Gateway.Services.CreateAsyncScope();
            return await action(scope.ServiceProvider.GetRequiredService<AwidDbContext>());
        }

        public Task<List<RegistryCredential>> RowsAsync() => DbAsync(db => db.RegistryCredentials.AsNoTracking().OrderBy(c => c.RequestedAt).ToListAsync());

        public Task<HttpResponseMessage> Issue(TestUser user) => user.Client.Http.PostAsync("/api/registry/credentials", null);

        public RegistryCredentialJanitor Janitor => Host.Gateway.Services.GetRequiredService<RegistryCredentialJanitor>();

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await Azure.DisposeAsync();
        }
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    // ---- who may call them ------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Without_an_operator_token_configured_or_with_the_registry_off_the_operator_endpoints_do_not_exist()
    {
        foreach (var (registry, operatorToken) in new[] { (true, false), (false, true) })
        {
            await using var f = await Fixture.StartAsync(registryEnabled: registry, operatorConfigured: operatorToken);
            using var op = f.Operator();

            Assert.Equal(HttpStatusCode.NotFound, (await op.GetAsync("/api/operator/registry")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await op.PostAsync("/api/operator/registry/pause", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await op.PostAsync("/api/operator/registry/resume", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await op.PostAsync("/api/operator/registry/revoke-all", null)).StatusCode);
            Assert.False((await f.DbAsync(db => db.RegistrySettings.AnyAsync())), "nothing may be written");
        }
    }

    [PostgresFact]
    public async Task Only_the_operator_token_is_accepted_not_a_users_session_not_a_users_cli_token_not_a_wrong_secret()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");

        foreach (var http in new[] { f.Operator(null), f.Operator("wrong-secret"), f.Operator(alice.Bearer), alice.Client.Http })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/operator/registry")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync("/api/operator/registry/pause", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync("/api/operator/registry/resume", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync("/api/operator/registry/revoke-all", null)).StatusCode);
        }

        Assert.False(await f.DbAsync(db => db.RegistrySettings.AnyAsync()));

        // And the operator token is not a user credential either.
        using var op = f.Operator();
        Assert.Equal(HttpStatusCode.Unauthorized, (await op.GetAsync("/api/registry")).StatusCode);
    }

    // ---- status -----------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Status_reports_the_pause_flag_counts_by_state_the_oldest_waiting_revocation_and_the_janitors_last_runs()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        var bob = await f.UserAsync("bob");
        using var op = f.Operator();

        var idle = await Json(await op.GetAsync("/api/operator/registry"));
        Assert.False(idle.GetProperty("paused").GetBoolean());
        Assert.Equal(0, idle.GetProperty("counts").GetProperty("live").GetInt32());
        Assert.Equal(JsonValueKind.Null, idle.GetProperty("oldestRevokingSeconds").ValueKind);
        Assert.Equal(JsonValueKind.Null, idle.GetProperty("janitor").GetProperty("lastPassAt").ValueKind);
        Assert.Equal(60, idle.GetProperty("maxLiveCredentials").GetInt32());

        Assert.Equal(HttpStatusCode.Created, (await f.Issue(alice)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await f.Issue(bob)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await bob.Client.Http.DeleteAsync("/api/registry/credentials/current")).StatusCode);
        await f.DbAsync(db => db.RegistryCredentials.Where(c => c.UserId == bob.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.RevokeRequestedAt, DateTimeOffset.UtcNow.AddMinutes(-7))));
        await op.PostAsJsonAsync("/api/operator/registry/pause", new { note = "  drill\r\nin progress  " });

        var busy = await op.GetAsync("/api/operator/registry");
        Assert.Equal("no-store", busy.Headers.CacheControl!.ToString());
        var body = await Json(busy);
        Assert.True(body.GetProperty("paused").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, body.GetProperty("pausedAt").ValueKind);
        Assert.Equal("drill in progress", body.GetProperty("note").GetString());
        var counts = body.GetProperty("counts");
        Assert.Equal((0, 1, 1, 0, 2), (counts.GetProperty("pending").GetInt32(), counts.GetProperty("active").GetInt32(), counts.GetProperty("revoking").GetInt32(), counts.GetProperty("closed").GetInt32(), counts.GetProperty("live").GetInt32()));
        Assert.InRange(body.GetProperty("oldestRevokingSeconds").GetInt64(), 400, 460);

        await f.Janitor.RunOnceAsync(default);
        var afterPass = await Json(await op.GetAsync("/api/operator/registry"));
        Assert.NotEqual(JsonValueKind.Null, afterPass.GetProperty("janitor").GetProperty("lastPassAt").ValueKind);
        Assert.Equal(1, afterPass.GetProperty("counts").GetProperty("closed").GetInt32());   // bob's revoked credential was cleaned up
    }

    // ---- pause and resume -------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Pause_stops_new_issuance_at_once_leaves_existing_credentials_and_revocation_alone_and_resume_restores_it()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        var bob = await f.UserAsync("bob");
        using var op = f.Operator();
        Assert.Equal(HttpStatusCode.Created, (await f.Issue(alice)).StatusCode);

        var paused = await op.PostAsync("/api/operator/registry/pause", null);
        Assert.Equal(HttpStatusCode.OK, paused.StatusCode);
        Assert.True((await Json(paused)).GetProperty("paused").GetBoolean());
        var refused = await f.Issue(bob);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal("REGISTRY_PAUSED", (await Json(refused)).GetProperty("code").GetString());
        Assert.Empty((await f.RowsAsync()).Where(r => r.UserId == bob.Id));
        Assert.True((await Json(await alice.Client.Http.GetAsync("/api/registry"))).GetProperty("paused").GetBoolean());   // users can see why

        // What was already issued keeps working until it expires or is revoked, and a user can still destroy their own.
        Assert.Equal("active", (await Json(await alice.Client.Http.GetAsync("/api/registry"))).GetProperty("activeCredential").GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.OK, (await op.PostAsync("/api/operator/registry/pause", null)).StatusCode);   // idempotent
        Assert.Equal(HttpStatusCode.NoContent, (await alice.Client.Http.DeleteAsync("/api/registry/credentials/current")).StatusCode);

        var resumed = await op.PostAsync("/api/operator/registry/resume", null);
        Assert.False((await Json(resumed)).GetProperty("paused").GetBoolean());
        Assert.Equal(HttpStatusCode.Created, (await f.Issue(bob)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await op.PostAsync("/api/operator/registry/resume", null)).StatusCode);   // idempotent
    }

    [PostgresFact]
    public async Task The_pause_is_state_in_the_database_not_memory_of_the_instance_that_received_it()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        using var op = f.Operator();
        await op.PostAsync("/api/operator/registry/pause", null);

        // Read back through a fresh scope and connection: the flag is state in PostgreSQL, not memory of the process that received the pause, so any instance sees it.
        await using var other = f.Host.Gateway.Services.CreateAsyncScope();
        var settings = await other.ServiceProvider.GetRequiredService<RegistryCredentialStore>().GetSettingsAsync(default);
        Assert.True(settings.IssuancePaused);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await f.Issue(alice)).StatusCode);
    }

    [PostgresFact]
    public async Task A_malformed_pause_body_is_a_400_and_changes_nothing_and_an_oversized_note_is_cut()
    {
        await using var f = await Fixture.StartAsync();
        using var op = f.Operator();

        using var bad = new StringContent("{not json", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostAsync("/api/operator/registry/pause", bad)).StatusCode);
        Assert.False((await f.DbAsync(db => db.RegistrySettings.AnyAsync(s => s.IssuancePaused))));

        using var huge = new StringContent("{\"note\":\"" + new string('x', 20_000) + "\"}", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostAsync("/api/operator/registry/pause", huge)).StatusCode);
        Assert.False(await f.DbAsync(db => db.RegistrySettings.AnyAsync(s => s.IssuancePaused)));

        await op.PostAsJsonAsync("/api/operator/registry/pause", new { note = new string('n', 1000) });   // sent chunked: no Content-Length
        Assert.Equal(256, (await f.DbAsync(db => db.RegistrySettings.SingleAsync())).Note!.Length);
        Assert.Equal(HttpStatusCode.OK, (await op.PostAsync("/api/operator/registry/pause", null)).StatusCode);   // no body at all: a pause without a note
        Assert.Null((await f.DbAsync(db => db.RegistrySettings.SingleAsync())).Note);
    }

    // ---- revoke-all -------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Revoke_all_marks_every_open_credential_wakes_the_janitor_and_the_azure_tokens_are_deleted()
    {
        await using var f = await Fixture.StartAsync();
        var users = new List<TestUser>();
        foreach (var name in new[] { "alice", "bob", "carol" }) users.Add(await f.UserAsync(name));
        foreach (var u in users) Assert.Equal(HttpStatusCode.Created, (await f.Issue(u)).StatusCode);
        var dave = await f.UserAsync("dave");
        Assert.Equal(HttpStatusCode.Created, (await f.Issue(dave)).StatusCode);
        await dave.Client.Http.DeleteAsync("/api/registry/credentials/current");   // already revoking by the user: keeps its own reason
        var erin = await f.UserAsync("erin");
        await f.DbAsync(async db => (await new RegistryCredentialStore(db).OpenAsync(erin.Id, DateTimeOffset.UtcNow, new RegistryIssuanceLimits(6, 60), default)).Outcome);   // pending (an issuance in flight)
        using var op = f.Operator();
        var signal = f.Host.Gateway.Services.GetRequiredService<RegistryJanitorSignal>();
        while (signal.IsPending) await signal.WaitAsync(TimeSpan.Zero, default);

        var response = await op.PostAsync("/api/operator/registry/revoke-all", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(4, (await Json(response)).GetProperty("revoked").GetInt32());   // 3 active + 1 pending
        var rows = await f.RowsAsync();
        Assert.All(rows, r => Assert.Equal(RegistryCredentialStates.Revoking, r.State));
        Assert.Equal(4, rows.Count(r => r.RevokeReason == RegistryRevokeReasons.Operator));
        Assert.Equal(RegistryRevokeReasons.RevokedByUser, rows.Single(r => r.UserId == dave.Id).RevokeReason);
        Assert.True(signal.IsPending);
        Assert.Equal(0, (await Json(await op.PostAsync("/api/operator/registry/revoke-all", null))).GetProperty("revoked").GetInt32());   // nothing left to revoke

        // The janitor deletes what Azure holds: the passwords stop working because their tokens are gone.
        var pass = await f.Janitor.RunOnceAsync(default);
        Assert.Equal(5, pass.Closed);
        Assert.Empty(f.Azure.Tokens);
        Assert.Empty(f.Azure.ScopeMaps);
    }

    [PostgresFact]
    public async Task Revoke_all_beats_an_issuance_that_is_still_in_flight_and_no_password_escapes()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        using var op = f.Operator();
        f.Azure.Intercept = r =>
        {
            if (r.Method == "POST" && r.Path.EndsWith("generateCredentials"))
                op.PostAsync("/api/operator/registry/revoke-all", null).GetAwaiter().GetResult();   // the operator hits the switch while Azure generates the password
            return null;
        };

        var response = await f.Issue(alice);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain(f.Azure.Password, await response.Content.ReadAsStringAsync());
        Assert.Equal(RegistryRevokeReasons.Operator, Assert.Single(await f.RowsAsync()).RevokeReason);
    }

    // ---- audit ------------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Every_operator_action_is_audited_without_a_user_a_secret_or_the_note()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        await f.Issue(alice);
        using var op = f.Operator();

        await op.PostAsJsonAsync("/api/operator/registry/pause", new { note = "contains-a-private-reason" });
        await op.PostAsync("/api/operator/registry/revoke-all", null);
        await op.PostAsync("/api/operator/registry/resume", null);

        var events = await f.DbAsync(db => db.AuditEvents.AsNoTracking().Where(a => a.Type.StartsWith("registry.") && a.Type != AuditTypes.RegistryCredentialIssued).OrderBy(a => a.Id).ToListAsync());
        Assert.Equal([AuditTypes.RegistryPaused, AuditTypes.RegistryRevokeAll, AuditTypes.RegistryResumed], events.Select(e => e.Type));
        Assert.All(events, e => Assert.Null(e.UserId));
        Assert.All(events, e => Assert.NotNull(e.IpAddress));
        Assert.Equal("revoked=1", events[1].Detail);
        Assert.All(events, e => Assert.DoesNotContain("private-reason", e.Detail ?? ""));
        Assert.All(events, e => Assert.DoesNotContain(OperatorSecret, e.Detail ?? ""));
    }

    // ---- metrics ----------------------------------------------------------------------------------------------------------------

    private sealed record Measured(string Instrument, double Value, Dictionary<string, string> Tags);

    private sealed class Collector : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<Measured> _measured = [];

        public Collector(IMeterFactory scope)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Scope == scope && instrument.Name.StartsWith("awid.registry.", StringComparison.Ordinal)) listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>(Record);
            _listener.SetMeasurementEventCallback<int>((i, v, t, s) => Record(i, v, t, s));
            _listener.SetMeasurementEventCallback<double>((i, v, t, s) => Record(i, v, t, s));
            _listener.Start();
        }

        private void Record<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) where T : struct
        {
            var map = tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString() ?? "");
            lock (_measured) _measured.Add(new Measured(instrument.Name, Convert.ToDouble((object)value), map));
        }

        public void Observe() => _listener.RecordObservableInstruments();

        public List<Measured> All { get { lock (_measured) return [.. _measured]; } }

        public double Sum(string instrument, string tag, string value) =>
            All.Where(m => m.Instrument == instrument && m.Tags.GetValueOrDefault(tag) == value).Sum(m => m.Value);

        public void Dispose() => _listener.Dispose();
    }

    [PostgresFact]
    public async Task The_metrics_count_every_outcome_and_the_gauges_follow_the_janitors_view_and_no_tag_names_a_user()
    {
        await using var f = await Fixture.StartAsync();
        using var metrics = new Collector(f.Host.Gateway.Services.GetRequiredService<IMeterFactory>());
        var alice = await f.UserAsync("alice");
        var bob = await f.UserAsync("bob");
        var carol = await f.UserAsync("carol");
        using var op = f.Operator();

        await f.Issue(alice);                                                              // issued
        await f.Issue(alice);                                                              // conflict
        await op.PostAsync("/api/operator/registry/pause", null);
        await f.Issue(bob);                                                                // paused
        await op.PostAsync("/api/operator/registry/resume", null);
        await f.Issue(bob);                                                                // issued
        f.Azure.Intercept = r => r.Path.StartsWith("/metadata") || r.Method != "PUT" ? null : new FakeReply(503);
        await f.Issue(carol);                                                              // unavailable (+ revoked: failed)
        f.Azure.Intercept = null;
        await alice.Client.Http.DeleteAsync("/api/registry/credentials/current");          // revoked_by_user
        await op.PostAsync("/api/operator/registry/revoke-all", null);                     // operator: bob

        Assert.Equal(2, metrics.Sum("awid.registry.issuance", "outcome", "issued"));
        Assert.Equal(1, metrics.Sum("awid.registry.issuance", "outcome", "conflict"));
        Assert.Equal(1, metrics.Sum("awid.registry.issuance", "outcome", "paused"));
        Assert.Equal(1, metrics.Sum("awid.registry.issuance", "outcome", "unavailable"));
        Assert.Equal(1, metrics.Sum("awid.registry.revocations", "reason", "revoked_by_user"));
        Assert.Equal(1, metrics.Sum("awid.registry.revocations", "reason", "failed"));
        Assert.Equal(1, metrics.Sum("awid.registry.revocations", "reason", "operator"));

        await f.Janitor.RunOnceAsync(default);                                             // cleans 3 revoking rows and snapshots the table
        Assert.Equal(3, metrics.Sum("awid.registry.cleanups", "result", "closed"));
        await op.PostAsync("/api/operator/registry/pause", null);
        await f.Janitor.RunOnceAsync(default);
        metrics.Observe();
        var latest = metrics.All.Where(m => m.Instrument == "awid.registry.credentials").TakeLast(4).ToDictionary(m => m.Tags["state"], m => (int)m.Value);
        Assert.Equal(new Dictionary<string, int> { ["pending"] = 0, ["active"] = 0, ["revoking"] = 0, ["closed"] = 3 }, latest);
        Assert.Equal(1, metrics.All.Last(m => m.Instrument == "awid.registry.paused").Value);
        Assert.Equal(0, metrics.All.Last(m => m.Instrument == "awid.registry.revoking.oldest_age").Value);

        // Fixed vocabularies only: no tag key beyond these, and no value that looks like an id or a name.
        var allowedKeys = new[] { "outcome", "reason", "result", "finding", "state" };
        Assert.All(metrics.All, m => Assert.All(m.Tags, t =>
        {
            Assert.Contains(t.Key, allowedKeys);
            Assert.DoesNotMatch(new Regex("[0-9a-f]{8}-[0-9a-f]{4}|awid-[ts]-|@|azurecr"), t.Value);
        }));
    }

    [Fact]
    public void Every_issuance_status_has_a_distinct_metric_outcome_name()
    {
        var names = Enum.GetValues<RegistryIssueStatus>().Select(RegistryMetrics.OutcomeName).ToList();

        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.All(names, n => Assert.Matches("^[a-z_]+$", n));
        Assert.Contains("conflict", names);
    }

    [Fact]
    public void Before_the_first_janitor_pass_the_gauges_report_nothing_misleading()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRegistryIssuer();
        using var provider = services.BuildServiceProvider();
        using var collector = new Collector(provider.GetRequiredService<IMeterFactory>());
        _ = provider.GetRequiredService<RegistryMetrics>();   // creates the instruments

        collector.Observe();

        Assert.DoesNotContain(collector.All, m => m.Instrument == "awid.registry.credentials");   // no snapshot yet: no per-state numbers that could be mistaken for zero
        Assert.All(collector.All, m => Assert.Equal(0, m.Value));
    }
}
