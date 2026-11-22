using System.Text.Json;
using Awid.ControlPlane.Registry;
using Awid.Gateway.Registry;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Gateway;

/// <summary>
/// The contract between <see cref="AcrRegistryIssuer"/> and Azure Resource Manager, against a strict fake: exact URLs, api-version, request bodies; every shape of long-running
/// operation; and the security properties (confinement to the user's namespace, the bearer token never leaving ARM, no secret in any message or log, bounded behaviour under
/// failure, throttling and hostile responses).
/// </summary>
public sealed class AcrRegistryIssuerTests
{
    private static readonly string Registry = FakeAzure.RegistryPath;

    private static JsonElement Body(FakeRequest r) => JsonDocument.Parse(r.Body).RootElement;

    private static string Utc(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    // ---- the contract -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Issuing_makes_exactly_three_arm_calls_with_the_documented_urls_api_version_and_bodies()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        var request = h.NewRequest();

        var credential = await h.Issuer.IssueAsync(request, default);

        var calls = h.Azure.ArmRequests;
        Assert.Equal(3, calls.Count);
        Assert.Equal(("PUT", $"{Registry}/scopeMaps/{request.ScopeMapName}", "api-version=2025-04-01"), (calls[0].Method, calls[0].Path, calls[0].Query));
        Assert.Equal(("PUT", $"{Registry}/tokens/{request.TokenName}", "api-version=2025-04-01"), (calls[1].Method, calls[1].Path, calls[1].Query));
        Assert.Equal(("POST", $"{Registry}/generateCredentials", "api-version=2025-04-01"), (calls[2].Method, calls[2].Path, calls[2].Query));
        Assert.All(calls, c => Assert.Equal($"Bearer {h.Azure.AccessToken}", c.Authorization));

        // 1. scope map: read and write on the user's namespace, nothing else
        var scopeMap = Body(calls[0]);
        Assert.Equal(["properties"], scopeMap.EnumerateObject().Select(p => p.Name));
        var actions = scopeMap.GetProperty("properties").GetProperty("actions").EnumerateArray().Select(a => a.GetString()).ToList();
        Assert.Equal(
            [$"repositories/{request.Namespace}/*/content/read", $"repositories/{request.Namespace}/*/content/write"],
            actions);
        Assert.Equal(["actions", "description"], scopeMap.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order());

        // 2. token: bound to that scope map by its full resource id, enabled
        var token = Body(calls[1]).GetProperty("properties");
        Assert.Equal(["scopeMapId", "status"], token.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal($"{Registry}/scopeMaps/{request.ScopeMapName}", token.GetProperty("scopeMapId").GetString());
        Assert.Equal("enabled", token.GetProperty("status").GetString());

        // 3. one named password with an explicit expiry (without a name Azure would generate both slots)
        var generate = Body(calls[2]);
        Assert.Equal(["expiry", "name", "tokenId"], generate.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal($"{Registry}/tokens/{request.TokenName}", generate.GetProperty("tokenId").GetString());
        Assert.Equal(Utc(request.ExpiresAt), generate.GetProperty("expiry").GetString());
        Assert.Equal("password1", generate.GetProperty("name").GetString());

        Assert.Equal(request.TokenName, credential.Username);
        Assert.Equal(h.Azure.Password, credential.Password);
        Assert.Equal(DateTimeOffset.Parse(Utc(request.ExpiresAt)), credential.ExpiresAt);
        Assert.Equal(1, h.Azure.ImdsCalls);   // one token served all three calls
        Assert.Contains(request.ScopeMapName, h.Azure.ScopeMaps.Keys);
        Assert.Contains(request.TokenName, h.Azure.Tokens.Keys);
    }

    [Fact]
    public async Task The_expiry_azure_reports_is_the_one_the_caller_gets()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        var request = h.NewRequest();
        var shorter = Utc(request.ExpiresAt.AddMinutes(-10));
        h.Azure.Intercept = r => r.Method == "POST"
            ? new FakeReply(200, JsonSerializer.Serialize(new { username = request.TokenName, passwords = new[] { new { name = "password1", expiry = shorter, value = "pw" } } }))
            : null;

        var credential = await h.Issuer.IssueAsync(request, default);

        Assert.Equal(DateTimeOffset.Parse(shorter), credential.ExpiresAt);
    }

    [Fact]
    public async Task Two_users_get_two_independent_scope_maps_each_confined_to_its_own_namespace()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        var alice = h.NewRequest();
        var bob = h.NewRequest();

        await h.Issuer.IssueAsync(alice, default);
        await h.Issuer.IssueAsync(bob, default);

        var maps = h.Azure.ScopeMaps;
        Assert.Equal(2, maps.Count);
        Assert.Contains(alice.Namespace, maps[alice.ScopeMapName]);
        Assert.DoesNotContain(bob.Namespace, maps[alice.ScopeMapName]);
        Assert.Contains(bob.Namespace, maps[bob.ScopeMapName]);
        Assert.DoesNotContain(alice.Namespace, maps[bob.ScopeMapName]);
        Assert.NotEqual(alice.Namespace, bob.Namespace);
    }

    // ---- nothing unvalidated reaches a URL or a body ------------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("*")]
    [InlineData("../other")]
    [InlineData("11111111-2222-3333-4444-55555555555")]                          // one digit short
    [InlineData("11111111222233334444555555555555")]                             // no hyphens
    [InlineData("AAAAAAAA-2222-3333-4444-555555555555")]                         // upper case is not the canonical form
    [InlineData("11111111-2222-3333-4444-555555555555/other")]
    [InlineData(" 11111111-2222-3333-4444-555555555555")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task A_namespace_that_is_not_a_canonical_user_id_is_refused_before_anything_is_sent(string ns)
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        var request = h.NewRequest() with { Namespace = ns };

        await Assert.ThrowsAsync<ArgumentException>(() => h.Issuer.IssueAsync(request, default));

        Assert.Empty(h.Azure.Requests);
    }

    [Fact]
    public async Task Names_the_feature_does_not_create_are_refused_before_anything_is_sent()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        var good = h.NewRequest();

        foreach (var bad in new[]
        {
            good with { TokenName = "someone-elses-token" },
            good with { ScopeMapName = "_repositories_push" },
            good with { TokenName = good.TokenName + "/../x" },
            good with { ScopeMapName = good.TokenName },                  // a token name in the scope-map slot
            good with { PasswordName = "password2" },
        })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => h.Issuer.IssueAsync(bad, default));
        }

        await Assert.ThrowsAsync<ArgumentException>(() => h.Issuer.DeleteTokenAsync("_repositories_pull", default));
        await Assert.ThrowsAsync<ArgumentException>(() => h.Issuer.DeleteScopeMapAsync("_repositories_pull", default));
        await Assert.ThrowsAsync<ArgumentException>(() => h.Issuer.DeleteScopeMapAsync(good.TokenName, default));
        Assert.Empty(h.Azure.Requests);
    }

    // ---- long-running operations, every shape ------------------------------------------------------------------------------------

    public static IEnumerable<object[]> LroCombinations()
    {
        foreach (var put in new[] { FakeLro.Sync, FakeLro.AsyncOperation, FakeLro.LocationOnly, FakeLro.ProvisioningState })
        {
            foreach (var generate in new[] { FakeLro.Sync, FakeLro.AsyncOperation, FakeLro.LocationOnly })
                yield return [put, generate];
        }
    }

    [Theory]
    [MemberData(nameof(LroCombinations))]
    public async Task Issuing_completes_whichever_way_azure_chooses_to_finish_each_operation(FakeLro put, FakeLro generate)
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.PutMode = put;
        h.Azure.GenerateMode = generate;
        h.Azure.PollsBeforeDone = 3;
        var request = h.NewRequest();

        var credential = await h.Issuer.IssueAsync(request, default);

        Assert.Equal(h.Azure.Password, credential.Password);
        Assert.Equal(request.TokenName, credential.Username);
        var calls = h.Azure.ArmRequests;
        var polls = calls.Where(c => c.Method == "GET").ToList();
        if (put == FakeLro.Sync && generate == FakeLro.Sync) Assert.Empty(polls);
        else Assert.NotEmpty(polls);
        Assert.All(calls, c => Assert.Equal($"Bearer {h.Azure.AccessToken}", c.Authorization));   // every poll is authenticated too
        if (generate == FakeLro.AsyncOperation) Assert.Contains(polls, c => c.Path.Contains("/operationStatuses/") ) ;
        if (generate != FakeLro.Sync) Assert.Contains(polls, c => c.Path.Contains("/operationResults/"));   // the result is read from Location
    }

    [Theory]
    [InlineData(FakeLro.Sync)]
    [InlineData(FakeLro.AsyncOperation)]
    [InlineData(FakeLro.LocationOnly)]
    public async Task Deleting_completes_in_every_shape_and_a_missing_resource_counts_as_deleted(FakeLro mode)
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        var request = h.NewRequest();
        await h.Issuer.IssueAsync(request, default);
        h.Azure.DeleteMode = mode;

        await h.Issuer.DeleteTokenAsync(request.TokenName, default);
        await h.Issuer.DeleteScopeMapAsync(request.ScopeMapName, default);
        Assert.Empty(h.Azure.Tokens);
        Assert.Empty(h.Azure.ScopeMaps);

        await h.Issuer.DeleteTokenAsync(request.TokenName, default);        // 404: already gone is success
        await h.Issuer.DeleteScopeMapAsync(request.ScopeMapName, default);
        Assert.All(h.Azure.ArmRequests.Where(c => c.Method == "DELETE"), c => Assert.Equal("api-version=2025-04-01", c.Query));
    }

    [Theory]
    [InlineData(FakeLro.AsyncOperation)]
    [InlineData(FakeLro.LocationOnly)]
    [InlineData(FakeLro.ProvisioningState)]
    public async Task An_operation_that_ends_as_failed_is_a_rejection_and_its_message_text_is_never_repeated(FakeLro mode)
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.PutMode = mode;
        h.Azure.FailOperations = true;

        var e = await Assert.ThrowsAnyAsync<RegistryIssuerException>(() => h.Issuer.IssueAsync(h.NewRequest(), default));

        Assert.True(e.Kind is RegistryIssuerFailure.Rejected or RegistryIssuerFailure.Unavailable, $"unexpected kind {e.Kind}");
        Assert.DoesNotContain("hunter2", e.ToString());                  // the fake's error message quotes secret-looking text
        Assert.DoesNotContain("eyJhbGciOi", e.ToString());
        Assert.All(h.Logs.Lines, line => Assert.DoesNotContain("hunter2", line));
    }

    [Fact]
    public async Task An_operation_that_never_finishes_is_given_up_after_the_poll_limit()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync(e => e with { MaxPolls = 5 });
        h.Azure.PutMode = FakeLro.AsyncOperation;
        h.Azure.PollsBeforeDone = 1000;

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Issuer.IssueAsync(h.NewRequest(), default));

        Assert.Equal(RegistryIssuerFailure.Unavailable, e.Kind);
        Assert.Equal(5, h.Azure.ArmRequests.Count(c => c.Path.Contains("/operationStatuses/")));
    }

    // ---- the bearer token never leaves ARM ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(FakeLro.AsyncOperation)]
    [InlineData(FakeLro.LocationOnly)]
    public async Task A_poll_url_on_another_origin_is_rejected_and_never_contacted(FakeLro mode)
    {
        await using var attacker = await FakeAzure.StartAsync();
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.PutMode = mode;
        h.Azure.LinkOrigin = attacker.BaseUri;

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Issuer.IssueAsync(h.NewRequest(), default));

        Assert.Equal(RegistryIssuerFailure.Protocol, e.Kind);
        Assert.Empty(attacker.Requests);                                  // not one byte, and therefore not the bearer token, went there
        Assert.Single(h.Azure.ArmRequests);                               // and nothing was done after the bad response
    }

    public static IEnumerable<object[]> HostileLocations()
    {
        yield return ["https://management.azure.com/subscriptions/11111111-2222-3333-4444-555555555555/providers/x"];     // the real ARM, but not our configured origin
        yield return ["http://user:password@{HOSTPORT}/subscriptions/11111111-2222-3333-4444-555555555555/providers/x"];      // credentials in the URL
        yield return ["{BASE}/subscriptions/99999999-9999-9999-9999-999999999999/providers/x"];                           // another subscription
        yield return ["{BASE}/other/path"];                                                                                // outside /subscriptions/{ours}/
        yield return ["{BASE}/subscriptions/11111111-2222-3333-4444-555555555555/providers/x#fragment"];
        yield return ["ftp://127.0.0.1/subscriptions/11111111-2222-3333-4444-555555555555/x"];
        yield return ["http://[::1]:1/subscriptions/11111111-2222-3333-4444-555555555555/x"];
    }

    [Theory]
    [MemberData(nameof(HostileLocations))]
    public async Task A_location_that_is_not_on_the_configured_origin_and_subscription_is_not_followed(string template)
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        var hostile = template.Replace("{BASE}", h.Azure.BaseUri.GetLeftPart(UriPartial.Authority)).Replace("{HOSTPORT}", h.Azure.BaseUri.Authority);
        h.Azure.Intercept = r => r.Method == "PUT" ? new FakeReply(202, null, new Dictionary<string, string> { ["Location"] = hostile }) : null;

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Issuer.IssueAsync(h.NewRequest(), default));

        Assert.Equal(RegistryIssuerFailure.Protocol, e.Kind);
        Assert.Single(h.Azure.ArmRequests);
        Assert.DoesNotContain("password", e.Message);                     // the URL is not echoed into the message
    }

    [Fact]
    public async Task A_redirect_is_never_followed()
    {
        await using var attacker = await FakeAzure.StartAsync();
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.Intercept = r => r.Method == "PUT" ? new FakeReply(307, null, new Dictionary<string, string> { ["Location"] = new Uri(attacker.BaseUri, r.PathAndQuery).ToString() }) : null;

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Issuer.IssueAsync(h.NewRequest(), default));

        Assert.Equal(RegistryIssuerFailure.Protocol, e.Kind);
        Assert.Empty(attacker.Requests);
    }

    [Fact]
    public async Task A_202_without_any_status_location_is_a_protocol_error()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.Intercept = r => r.Method == "PUT" ? new FakeReply(202) : null;

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Issuer.IssueAsync(h.NewRequest(), default));

        Assert.Equal(RegistryIssuerFailure.Protocol, e.Kind);
    }

    // ---- failures, throttling, retries ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Transient_server_errors_are_retried_with_the_same_request_and_then_succeed()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        var failures = 2;
        h.Azure.Intercept = r => r.Method == "PUT" && r.Path.Contains("/scopeMaps/") && Interlocked.Decrement(ref failures) >= 0 ? new FakeReply(503) : null;

        await h.Issuer.IssueAsync(h.NewRequest(), default);

        var scopeMapPuts = h.Azure.ArmRequests.Where(c => c.Method == "PUT" && c.Path.Contains("/scopeMaps/")).ToList();
        Assert.Equal(3, scopeMapPuts.Count);
        Assert.Single(scopeMapPuts.Select(p => p.Body).Distinct());       // identical retries
    }

    [Fact]
    public async Task A_server_that_keeps_failing_is_reported_as_unavailable_after_exactly_the_configured_attempts()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.Intercept = r => r.Path.StartsWith("/metadata") ? null : new FakeReply(503, """{"error":{"code":"ServiceUnavailable","message":"leaky"}}""");

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Issuer.IssueAsync(h.NewRequest(), default));

        Assert.Equal(RegistryIssuerFailure.Unavailable, e.Kind);
        Assert.Equal(503, e.StatusCode);
        Assert.Equal("ServiceUnavailable", e.ArmErrorCode);
        Assert.DoesNotContain("leaky", e.Message);
        Assert.Equal(h.Endpoints.MaxAttempts, h.Azure.ArmRequests.Count);
    }

    [Fact]
    public async Task A_short_retry_after_is_honoured_and_a_long_one_is_reported_at_once_instead_of_slept_through()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        var seen = 0;
        h.Azure.Intercept = r => r.Method == "PUT" && r.Path.Contains("/scopeMaps/") && Interlocked.Increment(ref seen) == 1
            ? new FakeReply(429, null, new Dictionary<string, string> { ["Retry-After"] = "0" })
            : null;
        await h.Issuer.IssueAsync(h.NewRequest(), default);               // retried after "0 s" and succeeded

        await using var slow = await RegistryIssuerHarness.CreateAsync();
        slow.Azure.Intercept = r => r.Path.StartsWith("/metadata") ? null : new FakeReply(429, null, new Dictionary<string, string> { ["Retry-After"] = "60" });
        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => slow.Issuer.IssueAsync(slow.NewRequest(), default));

        Assert.Equal(RegistryIssuerFailure.Throttled, e.Kind);
        Assert.Equal(TimeSpan.FromSeconds(60), e.RetryAfter);
        Assert.Single(slow.Azure.ArmRequests);                            // no sleeping through the caller's deadline
    }

    [Fact]
    public async Task A_401_triggers_one_token_refresh_and_a_retry_and_a_second_401_is_an_authorization_failure()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        var stale = h.Azure.AccessToken;
        var rotated = false;
        h.Azure.Intercept = r =>
        {
            if (r.Path.StartsWith("/metadata") || rotated) return null;
            rotated = true;
            h.Azure.RotateAccessToken();                                  // the token that was cached is no longer accepted
            return new FakeReply(401, """{"error":{"code":"ExpiredAuthenticationToken"}}""");
        };

        await h.Issuer.IssueAsync(h.NewRequest(), default);
        Assert.Equal(2, h.Azure.ImdsCalls);
        Assert.NotEqual(stale, h.Azure.AccessToken);

        await using var denied = await RegistryIssuerHarness.CreateAsync();
        denied.Azure.Intercept = r => r.Path.StartsWith("/metadata") ? null : new FakeReply(401, """{"error":{"code":"InvalidAuthenticationToken"}}""");
        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => denied.Issuer.IssueAsync(denied.NewRequest(), default));
        Assert.Equal(RegistryIssuerFailure.Unauthorized, e.Kind);
        Assert.Equal(2, denied.Azure.ArmRequests.Count);                  // one retry, not a loop
        Assert.Equal(2, denied.Azure.ImdsCalls);
    }

    [Theory]
    [InlineData(403, "AuthorizationFailed", RegistryIssuerFailure.Unauthorized)]
    [InlineData(400, "InvalidParameter", RegistryIssuerFailure.Rejected)]
    [InlineData(404, "ResourceNotFound", RegistryIssuerFailure.Rejected)]
    [InlineData(409, "Conflict", RegistryIssuerFailure.Rejected)]
    public async Task Client_errors_are_not_retried_and_carry_only_status_and_the_short_error_code(int status, string code, RegistryIssuerFailure kind)
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.Intercept = r => r.Path.StartsWith("/metadata") ? null : new FakeReply(status, JsonSerializer.Serialize(new { error = new { code, message = "contains the password hunter2" } }));

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Issuer.IssueAsync(h.NewRequest(), default));

        Assert.Equal(kind, e.Kind);
        Assert.Equal(status, e.StatusCode);
        Assert.Equal(code, e.ArmErrorCode);
        Assert.Single(h.Azure.ArmRequests);
        Assert.DoesNotContain("hunter2", e.ToString());
    }

    [Fact]
    public async Task An_error_code_with_unsafe_characters_is_dropped_not_repeated()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.Intercept = r => r.Path.StartsWith("/metadata") ? null : new FakeReply(400, """{"error":{"code":"Bad Code\r\nInjected: header","message":"x"}}""");

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Issuer.IssueAsync(h.NewRequest(), default));

        Assert.Null(e.ArmErrorCode);
        Assert.DoesNotContain("Injected", e.Message);
    }

    [Fact]
    public async Task An_unreachable_arm_is_unavailable_after_the_configured_attempts()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync(armBaseOverride: new Uri("http://127.0.0.1:1"));

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Issuer.IssueAsync(h.NewRequest(), default));

        Assert.Equal(RegistryIssuerFailure.Unavailable, e.Kind);
        Assert.Equal(1, h.Azure.ImdsCalls);                               // the token was still obtained once and reused across the retries
    }

    [Fact]
    public async Task A_slow_arm_times_out_per_request_and_the_callers_cancellation_wins_over_everything()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync(e => e with { RequestTimeout = TimeSpan.FromMilliseconds(150), MaxAttempts = 2 });
        h.Azure.Intercept = r => r.Path.StartsWith("/metadata") ? null : new FakeReply(200, "{}", Delay: TimeSpan.FromSeconds(5));

        var timedOut = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Issuer.IssueAsync(h.NewRequest(), default));
        Assert.Equal(RegistryIssuerFailure.Unavailable, timedOut.Kind);
        Assert.Equal(2, h.Azure.ArmRequests.Count);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(60));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Issuer.IssueAsync(h.NewRequest(), cts.Token));   // not wrapped, not retried as a "timeout"
    }

    [Fact]
    public async Task A_failure_after_the_first_step_leaves_what_exists_for_the_janitor_and_creates_nothing_more()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.Intercept = r => r.Method == "PUT" && r.Path.Contains("/tokens/") ? new FakeReply(400, """{"error":{"code":"InvalidParameter"}}""") : null;
        var request = h.NewRequest();

        await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Issuer.IssueAsync(request, default));

        Assert.Contains(request.ScopeMapName, h.Azure.ScopeMaps.Keys);   // created: the caller's row names it so it is deleted
        Assert.Empty(h.Azure.Tokens);
        Assert.DoesNotContain(h.Azure.ArmRequests, c => c.Path.EndsWith("generateCredentials"));
    }

    // ---- what Azure answers is never trusted ------------------------------------------------------------------------------------

    public static IEnumerable<object[]> BadCredentialResults() =>
    [
        ["not json"],
        ["[]"],
        ["{}"],
        ["""{"username":"x"}"""],
        ["""{"passwords":[{"name":"password1","value":"pw"}]}"""],
        ["""{"username":"{TOKEN}","passwords":[]}"""],
        ["""{"username":"{TOKEN}","passwords":[{"name":"password2","value":"pw"}]}"""],
        ["""{"username":"{TOKEN}","passwords":[{"name":"password1","value":""}]}"""],
        ["""{"username":"{TOKEN}","passwords":[{"name":"password1"}]}"""],
        ["""{"username":"some-other-token","passwords":[{"name":"password1","value":"pw"}]}"""],   // a credential for a different principal
    ];

    [Theory]
    [MemberData(nameof(BadCredentialResults))]
    public async Task A_generate_result_that_is_not_exactly_our_token_with_one_password_is_refused(string template)
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        var request = h.NewRequest();
        h.Azure.Intercept = r => r.Method == "POST" ? new FakeReply(200, template.Replace("{TOKEN}", request.TokenName)) : null;

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Issuer.IssueAsync(request, default));

        Assert.Equal(RegistryIssuerFailure.Protocol, e.Kind);
        Assert.DoesNotContain("pw", e.Message);
    }

    [Fact]
    public async Task An_oversized_response_is_refused_and_not_echoed()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync(e => e with { MaxResponseBytes = 1024 });
        h.Azure.Intercept = r => r.Method == "PUT" ? new FakeReply(200, "{\"x\":\"" + new string('A', 8192) + "\"}") : null;

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Issuer.IssueAsync(h.NewRequest(), default));

        Assert.DoesNotContain("AAAA", e.ToString());
    }

    // ---- secrets stay out of everything ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Neither_the_password_nor_the_access_token_ever_reaches_a_log_line_or_an_exception_text()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        var ok = await h.Issuer.IssueAsync(h.NewRequest(), default);
        Assert.DoesNotContain(h.Azure.Password, ok.ToString());           // the credential hides its own password

        // Failures that happen AFTER the password was generated, and a hostile body that repeats both secrets.
        h.Azure.Intercept = r => r.Method == "POST"
            ? new FakeReply(500, JsonSerializer.Serialize(new { error = new { code = "InternalServerError", message = $"{h.Azure.Password} {h.Azure.AccessToken}" } }))
            : null;
        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Issuer.IssueAsync(h.NewRequest(), default));

        foreach (var secret in new[] { h.Azure.Password, h.Azure.AccessToken })
        {
            Assert.DoesNotContain(secret, e.ToString());
            Assert.All(h.Logs.Lines, line => Assert.DoesNotContain(secret, line));
        }
    }

    // ---- listing (reconcile) ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Listing_follows_every_page_and_includes_azures_own_system_entries()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.PageSize = 2;
        var ours = Enumerable.Range(0, 3).Select(_ => h.NewRequest()).ToList();
        foreach (var r in ours) await h.Issuer.IssueAsync(r, default);
        h.Azure.SeedScopeMap("_repositories_push");
        h.Azure.SeedScopeMap("_repositories_pull");
        h.Azure.SeedToken("someone-elses-token");

        var scopeMaps = await h.Issuer.ListScopeMapNamesAsync(default);
        var tokens = await h.Issuer.ListTokenNamesAsync(default);

        Assert.Equal(5, scopeMaps.Count);
        Assert.Contains("_repositories_push", scopeMaps);
        Assert.Equal(4, tokens.Count);
        Assert.Equal(ours.Select(r => r.TokenName).Order(), tokens.Where(RegistryNaming.IsOurToken).Order());
        Assert.True(h.Azure.ArmRequests.Count(c => c.Method == "GET" && c.Path.EndsWith("/scopeMaps")) >= 3);   // 5 names, 2 per page
        Assert.All(h.Azure.ArmRequests.Where(c => c.Method == "GET"), c => Assert.Contains("api-version=2025-04-01", c.Query));
    }

    [Fact]
    public async Task A_next_page_link_on_another_origin_is_not_followed()
    {
        await using var attacker = await FakeAzure.StartAsync();
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.PageSize = 1;
        h.Azure.SeedToken("tokenaaaaa");
        h.Azure.SeedToken("tokenbbbbb");
        h.Azure.LinkOrigin = attacker.BaseUri;

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Issuer.ListTokenNamesAsync(default));

        Assert.Equal(RegistryIssuerFailure.Protocol, e.Kind);
        Assert.Empty(attacker.Requests);
    }

    [Fact]
    public async Task A_response_without_a_value_array_is_refused()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.Intercept = r => r.Method == "GET" && !r.Path.StartsWith("/metadata") ? new FakeReply(200, """{"nope":[]}""") : null;

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Issuer.ListTokenNamesAsync(default));

        Assert.Equal(RegistryIssuerFailure.Protocol, e.Kind);
    }
}
