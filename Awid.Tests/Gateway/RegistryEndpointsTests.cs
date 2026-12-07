using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Awid.ControlPlane.Data;
using Awid.ControlPlane.Registry;
using Awid.ControlPlane.Services;
using Awid.Gateway.ControlPlane;
using Awid.Gateway.Registry;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Gateway;

/// <summary>
/// <c>/api/registry/*</c> through the REAL Gateway (sessions, bearer tokens, CSRF, rate limiting, entitlements, a real PostgreSQL database) with the issuer talking to a strict fake
/// Azure. The contract pinned here: who may do what and in which order the gates apply, the 201 / 409 / 429 / 503 / 502 answers and their codes, that the namespace is always the
/// authenticated user's, that the password exists in exactly one response body and nowhere else, and that every failure leaves a row the janitor can clean up.
/// </summary>
public sealed class RegistryEndpointsTests
{
    private sealed record TestUser(Guid Id, string Email, ApiClient Client, string Bearer);

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(FakeAzure azure, ControlPlaneHost host)
        {
            Azure = azure;
            Host = host;
        }

        public FakeAzure Azure { get; }

        public ControlPlaneHost Host { get; }

        public static async Task<Fixture> StartAsync(bool enabled = true, params (string Key, string Value)[] settings)
        {
            var azure = await FakeAzure.StartAsync();
            var overrides = new Dictionary<string, string?>();
            if (enabled)
            {
                overrides["Gateway:Registry:Enabled"] = "true";
                overrides["Gateway:Registry:SubscriptionId"] = FakeAzure.Subscription;
                overrides["Gateway:Registry:ResourceGroup"] = FakeAzure.ResourceGroup;
                overrides["Gateway:Registry:RegistryName"] = FakeAzure.RegistryName;
                overrides["Gateway:Registry:LoginServer"] = "awiddeploy.azurecr.io";
                overrides["Gateway:Registry:ManagedIdentityClientId"] = FakeAzure.ClientId;
            }

            foreach (var (key, value) in settings) overrides[$"Gateway:Registry:{key}"] = value;
            var endpoints = RegistryIssuerHarness.TestEndpoints(azure.BaseUri, azure.BaseUri);
            var host = await ControlPlaneHost.StartAsync(overrides, configureServices: services =>
            {
                services.AddSingleton(endpoints);
                services.AddSingleton(new RegistryJanitorOptions { Run = false });   // these tests look at rows the janitor would otherwise clean up at once
            });
            return new Fixture(azure, host);
        }

        public async Task<TestUser> UserAsync(string name, bool verified = true, bool deploy = true)
        {
            var email = $"{name}@example.test";
            var client = await Host.CreateUserAsync(email, verifyEmail: verified);
            await using var scope = Host.Gateway.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
            var user = await db.Users.SingleAsync(u => u.Email == email);
            if (deploy)
                db.Subscriptions.Add(DeployAccess.PaidPlan(user.Id));   // Deploy requires an active paid plan
            var token = await scope.ServiceProvider.GetRequiredService<AccessTokenService>().CreateAsync(user.Id, "registry test", DateTimeOffset.UtcNow.AddDays(1), null, CancellationToken.None);
            await db.SaveChangesAsync();
            return new TestUser(user.Id, email, client, token!.Secret);
        }

        public async Task<T> DbAsync<T>(Func<AwidDbContext, Task<T>> action)
        {
            await using var scope = Host.Gateway.Services.CreateAsyncScope();
            return await action(scope.ServiceProvider.GetRequiredService<AwidDbContext>());
        }

        public Task<List<RegistryCredential>> RowsAsync(Guid? user = null) =>
            DbAsync(db => db.RegistryCredentials.AsNoTracking().Where(c => user == null || c.UserId == user).OrderBy(c => c.RequestedAt).ToListAsync());

        public HttpClient Cli(string? bearer, bool csrf = true)
        {
            var http = new HttpClient { BaseAddress = Host.Gateway.BaseUri, Timeout = TimeSpan.FromSeconds(60) };
            if (bearer is not null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (csrf) http.DefaultRequestHeaders.Add(Awid.Gateway.ControlPlane.ApiEndpoints.CsrfHeader, "1");
            return http;
        }

        public RegistryJanitorSignal Signal => Host.Gateway.Services.GetRequiredService<RegistryJanitorSignal>();

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await Azure.DisposeAsync();
        }
    }

    private static Task<HttpResponseMessage> Issue(HttpClient http) => http.PostAsync("/api/registry/credentials", null);

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<string> Code(HttpResponseMessage response) => (await Json(response)).GetProperty("code").GetString()!;

    // ---- off by default ---------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Everything_answers_404_while_the_registry_is_off_even_for_a_signed_in_user()
    {
        await using var f = await Fixture.StartAsync(enabled: false);
        var alice = await f.UserAsync("alice");
        var anonymous = f.Cli(null);

        foreach (var http in new[] { alice.Client.Http, f.Cli(alice.Bearer), anonymous })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/registry")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Issue(http)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.DeleteAsync("/api/registry/credentials/current")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.DeleteAsync($"/api/registry/credentials/{Guid.NewGuid()}")).StatusCode);
        }

        Assert.Empty(f.Azure.Requests);
        Assert.Empty(await f.RowsAsync());
    }

    // ---- authentication and CSRF ------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Requests_without_valid_credentials_are_401_and_reach_neither_the_database_nor_azure()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        var anonymous = f.Cli(null);

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/registry")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Issue(anonymous)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.DeleteAsync("/api/registry/credentials/current")).StatusCode);

        using var bad = f.Cli("mt_nonsense_nonsense");
        var rejected = await Issue(bad);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Contains("Bearer", rejected.Headers.WwwAuthenticate.ToString());

        // The header governs: a valid cookie does not rescue an invalid token.
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/registry/credentials");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "mt_nonsense_nonsense");
        Assert.Equal(HttpStatusCode.Unauthorized, (await alice.Client.Http.SendAsync(request)).StatusCode);

        Assert.Empty(f.Azure.Requests);
        Assert.Empty(await f.RowsAsync());
    }

    [PostgresFact]
    public async Task Mutations_need_the_csrf_header_but_reads_do_not()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        using var noCsrf = f.Cli(alice.Bearer, csrf: false);

        var post = await Issue(noCsrf);
        var delete = await noCsrf.DeleteAsync("/api/registry/credentials/current");

        Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
        Assert.Equal("CSRF_HEADER_REQUIRED", await Code(post));
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await noCsrf.GetAsync("/api/registry")).StatusCode);
        Assert.Empty(f.Azure.Requests);
    }

    // ---- gates ------------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task An_unverified_email_is_403_before_anything_else_happens()
    {
        await using var f = await Fixture.StartAsync();
        var bob = await f.UserAsync("bob", verified: false);

        var response = await Issue(bob.Client.Http);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("EMAIL_NOT_VERIFIED", await Code(response));
        Assert.Empty(await f.RowsAsync());
        Assert.Empty(f.Azure.Requests);
    }

    [PostgresFact]
    public async Task A_user_without_deploy_access_is_403_and_nothing_is_created()
    {
        await using var f = await Fixture.StartAsync();
        var carol = await f.UserAsync("carol", deploy: false);

        var response = await Issue(carol.Client.Http);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("DEPLOY_ACCESS_REQUIRED", await Code(response));
        Assert.Empty(await f.RowsAsync());
        Assert.Empty(f.Azure.Requests);
    }

    [PostgresFact]
    public async Task A_lapsed_or_unpaid_subscription_is_refused_too()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        await f.DbAsync(db => db.Subscriptions.Where(s => s.UserId == alice.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SubscriptionStatuses.PastDue)));
        Assert.Equal("DEPLOY_ACCESS_REQUIRED", await Code(await Issue(alice.Client.Http)));   // a failed renewal: no new image either
        await f.DbAsync(db => db.Subscriptions.Where(s => s.UserId == alice.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SubscriptionStatuses.Expired)));

        var response = await Issue(alice.Client.Http);

        Assert.Equal("DEPLOY_ACCESS_REQUIRED", await Code(response));
    }

    [PostgresFact]
    public async Task While_paused_issuing_is_503_with_a_retry_after_but_a_user_can_still_revoke_their_own_credential()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        Assert.Equal(HttpStatusCode.Created, (await Issue(alice.Client.Http)).StatusCode);
        var bob = await f.UserAsync("bob");
        await f.DbAsync(async db => { await new RegistryCredentialStore(db).SetPausedAsync(true, "drill", DateTimeOffset.UtcNow, default); return 0; });

        var paused = await Issue(bob.Client.Http);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, paused.StatusCode);
        Assert.Equal("REGISTRY_PAUSED", await Code(paused));
        Assert.Equal("60", paused.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ToString());
        Assert.Empty(await f.RowsAsync(bob.Id));

        // Even with the pause on and the entitlement gone, a user can destroy their own credential.
        await f.DbAsync(db => db.BetaEntitlements.Where(b => b.UserId == alice.Id).ExecuteUpdateAsync(s => s.SetProperty(b => b.RevokedAt, DateTimeOffset.UtcNow)));
        Assert.Equal(HttpStatusCode.NoContent, (await alice.Client.Http.DeleteAsync("/api/registry/credentials/current")).StatusCode);
    }

    // ---- issuing ----------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Issuing_returns_one_password_in_one_body_confined_to_the_callers_own_namespace()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        var other = Guid.NewGuid();
        var before = DateTimeOffset.UtcNow;

        // Anything a client sends is ignored: the namespace is the authenticated user's id.
        using var content = JsonContent.Create(new { userId = other, @namespace = "../x", repositoryPrefix = $"{other}" });
        var response = await alice.Client.Http.PostAsync($"/api/registry/credentials?userId={other}&namespace={other}", content);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        var body = await Json(response);
        var row = Assert.Single(await f.RowsAsync(alice.Id));
        Assert.Equal(RegistryCredentialStates.Active, row.State);
        Assert.Equal(row.Id, body.GetProperty("credentialId").GetGuid());
        Assert.Equal("awiddeploy.azurecr.io", body.GetProperty("registry").GetString());
        Assert.Equal(row.TokenName, body.GetProperty("username").GetString());
        Assert.Equal(f.Azure.Password, body.GetProperty("password").GetString());
        Assert.Equal($"awiddeploy.azurecr.io/{alice.Id:D}", body.GetProperty("repositoryPrefix").GetString());
        var expires = body.GetProperty("expiresAt").GetDateTimeOffset();
        Assert.InRange(expires, before.AddMinutes(29), before.AddMinutes(31));
        Assert.True(Math.Abs((expires - row.ExpiresAt!.Value).TotalSeconds) < 1, "the stored expiry is the one that was returned");

        var scopeMap = f.Azure.ScopeMaps[row.ScopeMapName];
        Assert.Equal($"repositories/{alice.Id:D}/*/content/read,repositories/{alice.Id:D}/*/content/write", scopeMap);
        Assert.DoesNotContain(other.ToString("D"), scopeMap);
    }

    [PostgresFact]
    public async Task A_cli_token_works_exactly_like_the_dashboard_session()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        using var cli = f.Cli(alice.Bearer);

        var response = await Issue(cli);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await cli.GetAsync("/api/registry")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await cli.DeleteAsync("/api/registry/credentials/current")).StatusCode);
    }

    [PostgresFact]
    public async Task The_password_is_stored_nowhere_and_the_audit_trail_records_only_who_and_which_credential()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        var response = await Issue(alice.Client.Http);
        var password = (await Json(response)).GetProperty("password").GetString()!;

        var rows = await f.DbAsync(async db =>
            (await db.Database.SqlQuery<string>($"SELECT row_to_json(t)::text AS \"Value\" FROM registry_credentials t").ToListAsync())
            .Concat(await db.Database.SqlQuery<string>($"SELECT row_to_json(t)::text AS \"Value\" FROM audit_events t").ToListAsync())
            .Concat(await db.Database.SqlQuery<string>($"SELECT row_to_json(t)::text AS \"Value\" FROM registry_settings t").ToListAsync()).ToList());
        Assert.All(rows, r => Assert.DoesNotContain(password, r));
        Assert.All(rows, r => Assert.DoesNotContain(f.Azure.AccessToken, r));

        var credential = Assert.Single(await f.RowsAsync(alice.Id));
        var audit = await f.DbAsync(db => db.AuditEvents.AsNoTracking().Where(a => a.Type == AuditTypes.RegistryCredentialIssued).ToListAsync());
        var issued = Assert.Single(audit);
        Assert.Equal(alice.Id, issued.UserId);
        Assert.Equal(credential.Id.ToString("D"), issued.Detail);
    }

    // ---- 409, 429, capacity ----------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task A_second_request_while_a_credential_is_active_is_409_and_is_never_superseded()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        var first = await Json(await Issue(alice.Client.Http));
        var calls = f.Azure.ArmRequests.Count;

        var second = await Issue(alice.Client.Http);

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var body = await Json(second);
        Assert.Equal("REGISTRY_CREDENTIAL_ACTIVE", body.GetProperty("code").GetString());
        Assert.Equal(first.GetProperty("credentialId").GetGuid(), body.GetProperty("credentialId").GetGuid());
        Assert.Equal(first.GetProperty("expiresAt").GetDateTimeOffset(), body.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.InRange(body.GetProperty("retryAfterSeconds").GetInt32(), 1700, 1801);
        Assert.InRange((int)second.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1700, 1801);
        Assert.DoesNotContain("password", await second.Content.ReadAsStringAsync());
        Assert.Equal(calls, f.Azure.ArmRequests.Count);                  // nothing more went to Azure
        var row = Assert.Single(await f.RowsAsync(alice.Id));            // and no attempt was consumed
        Assert.Equal(RegistryCredentialStates.Active, row.State);
    }

    [PostgresFact]
    public async Task After_a_revoke_a_new_credential_can_be_issued_and_after_expiry_too()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        var first = (await Json(await Issue(alice.Client.Http))).GetProperty("credentialId").GetGuid();

        Assert.Equal(HttpStatusCode.NoContent, (await alice.Client.Http.DeleteAsync($"/api/registry/credentials/{first}")).StatusCode);
        var second = (await Json(await Issue(alice.Client.Http))).GetProperty("credentialId").GetGuid();
        Assert.NotEqual(first, second);

        // The janitor has not run: the second credential simply passes its expiry. The next request retires it and proceeds.
        await f.DbAsync(db => db.RegistryCredentials.Where(c => c.Id == second).ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))));
        var third = await Issue(alice.Client.Http);

        Assert.Equal(HttpStatusCode.Created, third.StatusCode);
        var rows = await f.RowsAsync(alice.Id);
        Assert.Equal(3, rows.Count);
        Assert.Equal(RegistryRevokeReasons.Expired, rows.Single(r => r.Id == second).RevokeReason);
    }

    [PostgresFact]
    public async Task The_seventh_attempt_in_an_hour_is_429_with_a_retry_after_and_other_users_are_unaffected()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        var bob = await f.UserAsync("bob");

        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(HttpStatusCode.Created, (await Issue(alice.Client.Http)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await alice.Client.Http.DeleteAsync("/api/registry/credentials/current")).StatusCode);
        }

        var limited = await Issue(alice.Client.Http);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        var body = await Json(limited);
        Assert.Equal("REGISTRY_RATE_LIMITED", body.GetProperty("code").GetString());
        Assert.InRange(body.GetProperty("retryAfterSeconds").GetInt32(), 3000, 3600);
        Assert.True(limited.Headers.RetryAfter!.Delta!.Value > TimeSpan.FromMinutes(50));
        Assert.Equal(6, (await f.RowsAsync(alice.Id)).Count);
        Assert.Equal(HttpStatusCode.Created, (await Issue(bob.Client.Http)).StatusCode);
    }

    [PostgresFact]
    public async Task The_registry_wide_cap_is_503_with_a_retry_after_and_a_revoking_credential_still_counts()
    {
        await using var f = await Fixture.StartAsync(settings: [("MaxLiveCredentials", "1")]);
        var alice = await f.UserAsync("alice");
        var bob = await f.UserAsync("bob");
        Assert.Equal(HttpStatusCode.Created, (await Issue(alice.Client.Http)).StatusCode);

        var full = await Issue(bob.Client.Http);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, full.StatusCode);
        Assert.Equal("REGISTRY_CAPACITY", await Code(full));
        Assert.NotNull(full.Headers.RetryAfter);

        Assert.Equal(HttpStatusCode.NoContent, (await alice.Client.Http.DeleteAsync("/api/registry/credentials/current")).StatusCode);
        Assert.Equal("REGISTRY_CAPACITY", await Code(await Issue(bob.Client.Http)));   // alice's resources still exist in Azure until the janitor deletes them

        var id = (await f.RowsAsync(alice.Id)).Single().Id;
        await f.DbAsync(async db =>
        {
            var store = new RegistryCredentialStore(db);
            Assert.True(await store.RecordTokenDeletedAsync(id, DateTimeOffset.UtcNow, default));
            Assert.True(await store.RecordScopeMapDeletedAsync(id, DateTimeOffset.UtcNow, default));
            Assert.True(await store.CloseAsync(id, DateTimeOffset.UtcNow, default));
            return 0;
        });
        Assert.Equal(HttpStatusCode.Created, (await Issue(bob.Client.Http)).StatusCode);
    }

    [PostgresFact]
    public async Task Ten_simultaneous_requests_from_one_user_produce_one_credential_and_one_azure_issuance()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Issue(alice.Client.Http)));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(9, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Single(await f.RowsAsync(alice.Id));
        Assert.Single(f.Azure.ArmRequests, r => r.Method == "PUT" && r.Path.Contains("/scopeMaps/"));
        var passwords = new List<string>();
        foreach (var r in responses) passwords.Add(await r.Content.ReadAsStringAsync());
        Assert.Single(passwords, p => p.Contains(f.Azure.Password));   // the password is in exactly one response
    }

    [PostgresFact]
    public async Task A_credential_that_is_still_being_made_is_a_409_without_an_expiry()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        await f.DbAsync(async db => (await new RegistryCredentialStore(db).OpenAsync(alice.Id, DateTimeOffset.UtcNow, new RegistryIssuanceLimits(6, 60), default)).Outcome);

        var response = await Issue(alice.Client.Http);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await Json(response);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("expiresAt").ValueKind);
        Assert.InRange(body.GetProperty("retryAfterSeconds").GetInt32(), 1, 46);
    }

    // ---- failures leave a row the janitor can clean up -------------------------------------------------------------------------

    [PostgresFact]
    public async Task An_azure_outage_is_503_with_a_generic_body_and_the_row_is_revoking_for_the_janitor()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        f.Azure.Intercept = r => r.Path.StartsWith("/metadata") || r.Method != "PUT" ? null : new FakeReply(503, """{"error":{"code":"ServiceUnavailable","message":"secret internal text"}}""");

        var response = await Issue(alice.Client.Http);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("REGISTRY_UNAVAILABLE", await Code(response));
        Assert.NotNull(response.Headers.RetryAfter);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("secret internal text", text);
        Assert.DoesNotContain("ServiceUnavailable", text);
        Assert.DoesNotContain("azurecr", text);
        var row = Assert.Single(await f.RowsAsync(alice.Id));
        Assert.Equal(RegistryCredentialStates.Revoking, row.State);
        Assert.Equal(RegistryRevokeReasons.Failed, row.RevokeReason);
        Assert.True(f.Signal.IsPending);

        // The slot is free at once and the failed attempt counted against the hour.
        f.Azure.Intercept = null;
        Assert.Equal(HttpStatusCode.Created, (await Issue(alice.Client.Http)).StatusCode);
        var status = await Json(await alice.Client.Http.GetAsync("/api/registry"));
        Assert.Equal(2, status.GetProperty("issuance").GetProperty("usedLastHour").GetInt32());
    }

    [PostgresFact]
    public async Task Azure_refusing_the_gateway_is_502_with_a_generic_body_and_a_revoking_row()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        f.Azure.Intercept = r => r.Path.StartsWith("/metadata") ? null : new FakeReply(403, """{"error":{"code":"AuthorizationFailed","message":"client 66666666 is not authorized"}}""");

        var response = await Issue(alice.Client.Http);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("REGISTRY_ERROR", await Code(response));
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("AuthorizationFailed", text);
        Assert.DoesNotContain("66666666", text);
        Assert.Equal(RegistryRevokeReasons.Failed, Assert.Single(await f.RowsAsync(alice.Id)).RevokeReason);
    }

    [PostgresFact]
    public async Task Azure_throttling_with_a_long_retry_after_is_passed_on_as_503_with_that_wait()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        f.Azure.Intercept = r => r.Path.StartsWith("/metadata") ? null : new FakeReply(429, null, new Dictionary<string, string> { ["Retry-After"] = "90" });

        var response = await Issue(alice.Client.Http);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(90), response.Headers.RetryAfter!.Delta);
    }

    [PostgresFact]
    public async Task If_the_janitor_wins_the_race_no_password_is_returned()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        // Just before Azure answers the last call, the row is taken away (abandoned), as the janitor does to a pending row that is too old.
        f.Azure.Intercept = r =>
        {
            if (r.Method != "POST" || !r.Path.EndsWith("generateCredentials")) return null;
            f.DbAsync(db => db.RegistryCredentials.Where(c => c.UserId == alice.Id).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.State, RegistryCredentialStates.Revoking).SetProperty(c => c.RevokeReason, RegistryRevokeReasons.Abandoned))).GetAwaiter().GetResult();
            return null;
        };

        var response = await Issue(alice.Client.Http);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain(f.Azure.Password, await response.Content.ReadAsStringAsync());
        Assert.Equal(RegistryRevokeReasons.Abandoned, Assert.Single(await f.RowsAsync(alice.Id)).RevokeReason);
    }

    [PostgresFact]
    public async Task A_client_that_disconnects_while_the_credential_is_made_gets_nothing_and_the_credential_is_revoked()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        using var gone = new CancellationTokenSource();
        f.Azure.Intercept = r =>
        {
            if (r.Method == "POST" && r.Path.EndsWith("generateCredentials")) gone.Cancel();   // the client goes away just as Azure is generating the password
            return null;
        };

        RegistryIssueResult result;
        await using (var scope = f.Host.Gateway.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<RegistryCredentialService>();
            result = await service.IssueAsync(new ApiCaller(alice.Id, alice.Email, true), "127.0.0.1", gone.Token);
        }

        Assert.Equal(RegistryIssueStatus.ClientGone, result.Status);
        Assert.Null(result.Credential);
        var row = Assert.Single(await f.RowsAsync(alice.Id));
        Assert.Equal(RegistryCredentialStates.Revoking, row.State);
        Assert.Equal(RegistryRevokeReasons.Abandoned, row.RevokeReason);
        Assert.True(f.Signal.IsPending);
        Assert.Empty(await f.DbAsync(db => db.AuditEvents.Where(a => a.Type == AuditTypes.RegistryCredentialIssued).ToListAsync()));   // nothing was issued to anyone
    }

    // ---- status ----------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Status_reports_the_users_namespace_access_limits_and_the_active_credential_and_never_a_password()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        var carol = await f.UserAsync("carol", deploy: false);

        var idle = await Json(await alice.Client.Http.GetAsync("/api/registry"));
        Assert.Equal("awiddeploy.azurecr.io", idle.GetProperty("registry").GetString());
        Assert.Equal(alice.Id.ToString("D"), idle.GetProperty("namespace").GetString());
        Assert.Equal(30, idle.GetProperty("credentialLifetimeMinutes").GetInt32());
        Assert.Equal("subscription", idle.GetProperty("access").GetString());
        Assert.False(idle.GetProperty("paused").GetBoolean());
        Assert.Equal(JsonValueKind.Null, idle.GetProperty("activeCredential").ValueKind);
        Assert.Equal(6, idle.GetProperty("issuance").GetProperty("limitPerHour").GetInt32());
        Assert.Equal(0, idle.GetProperty("issuance").GetProperty("usedLastHour").GetInt32());

        var issued = await Json(await Issue(alice.Client.Http));
        var response = await alice.Client.Http.GetAsync("/api/registry");
        var text = await response.Content.ReadAsStringAsync();
        var busy = JsonDocument.Parse(text).RootElement;
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        var active = busy.GetProperty("activeCredential");
        Assert.Equal(issued.GetProperty("credentialId").GetGuid(), active.GetProperty("credentialId").GetGuid());
        Assert.Equal("active", active.GetProperty("state").GetString());
        Assert.Equal(issued.GetProperty("expiresAt").GetDateTimeOffset(), active.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Equal(1, busy.GetProperty("issuance").GetProperty("usedLastHour").GetInt32());
        Assert.DoesNotContain(f.Azure.Password, text);
        Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);

        await f.DbAsync(async db => { await new RegistryCredentialStore(db).SetPausedAsync(true, null, DateTimeOffset.UtcNow, default); return 0; });
        Assert.True((await Json(await alice.Client.Http.GetAsync("/api/registry"))).GetProperty("paused").GetBoolean());

        // An expired password is not an active credential even before the janitor retires its row.
        await f.DbAsync(db => db.RegistryCredentials.Where(c => c.UserId == alice.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))));
        Assert.Equal(JsonValueKind.Null, (await Json(await alice.Client.Http.GetAsync("/api/registry"))).GetProperty("activeCredential").ValueKind);

        Assert.Equal("none", (await Json(await carol.Client.Http.GetAsync("/api/registry"))).GetProperty("access").GetString());
    }

    // ---- revoke -----------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Revoking_is_idempotent_for_the_owner_a_404_for_anyone_else_and_never_touches_another_users_credential()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");
        var mallory = await f.UserAsync("mallory");
        var id = (await Json(await Issue(alice.Client.Http))).GetProperty("credentialId").GetGuid();

        var stranger = await mallory.Client.Http.DeleteAsync($"/api/registry/credentials/{id}");
        var unknown = await mallory.Client.Http.DeleteAsync($"/api/registry/credentials/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, stranger.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(await stranger.Content.ReadAsStringAsync(), await unknown.Content.ReadAsStringAsync());   // not yours and unknown look the same
        Assert.Equal(HttpStatusCode.NotFound, (await mallory.Client.Http.DeleteAsync("/api/registry/credentials/current")).StatusCode);
        Assert.Equal(RegistryCredentialStates.Active, (await f.RowsAsync(alice.Id)).Single().State);

        Assert.Equal(HttpStatusCode.NoContent, (await alice.Client.Http.DeleteAsync($"/api/registry/credentials/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await alice.Client.Http.DeleteAsync($"/api/registry/credentials/{id}")).StatusCode);   // again: still success
        Assert.Equal(HttpStatusCode.NotFound, (await alice.Client.Http.DeleteAsync("/api/registry/credentials/current")).StatusCode);    // nothing open any more

        var row = (await f.RowsAsync(alice.Id)).Single();
        Assert.Equal(RegistryCredentialStates.Revoking, row.State);
        Assert.Equal(RegistryRevokeReasons.RevokedByUser, row.RevokeReason);
        Assert.NotNull(row.NextAttemptAt);                                   // due for the janitor at once
        Assert.True(f.Signal.IsPending);
        var audit = await f.DbAsync(db => db.AuditEvents.Where(a => a.Type == AuditTypes.RegistryCredentialRevoked).ToListAsync());
        Assert.Equal(id.ToString("D"), Assert.Single(audit).Detail);          // audited once, not once per call
    }

    [PostgresFact]
    public async Task A_malformed_credential_id_never_reaches_the_handler()
    {
        await using var f = await Fixture.StartAsync();
        var alice = await f.UserAsync("alice");

        var response = await alice.Client.Http.DeleteAsync("/api/registry/credentials/not-a-guid");

        Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
    }
}
