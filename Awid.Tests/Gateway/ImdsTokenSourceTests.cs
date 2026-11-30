using Awid.Gateway.Registry;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Gateway;

/// <summary>The managed-identity token source against the fake Instance Metadata Service: what it asks for, what it caches, what it refuses, and that the token stays out of messages and logs.</summary>
public sealed class ImdsTokenSourceTests
{
    [Fact]
    public async Task It_asks_imds_for_the_arm_audience_and_the_configured_identity_with_the_metadata_header()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();

        var token = await h.Tokens.GetTokenAsync(default);

        Assert.Equal(h.Azure.AccessToken, token);
        var request = Assert.Single(h.Azure.ImdsRequests);
        Assert.Equal("GET", request.Method);
        Assert.Equal("/metadata/identity/oauth2/token", request.Path);
        Assert.Equal("true", request.Metadata);
        var query = System.Web.HttpUtility.ParseQueryString(request.Query);
        Assert.Equal("2018-02-01", query["api-version"]);
        Assert.Equal("https://management.azure.com/", query["resource"]);
        Assert.Equal(FakeAzure.ClientId, query["client_id"]);   // always named: a VM with a second identity cannot make the Gateway act as the wrong one
        Assert.Null(request.Authorization);                      // nothing about the Gateway is sent to IMDS
    }

    [Fact]
    public async Task A_token_is_cached_and_refreshed_five_minutes_before_it_expires()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.ImdsExpiresInSeconds = 3600;
        var first = await h.Tokens.GetTokenAsync(default);

        h.Azure.RotateAccessToken();
        h.Clock.Advance(TimeSpan.FromMinutes(54));
        Assert.Equal(first, await h.Tokens.GetTokenAsync(default));   // still cached
        Assert.Equal(1, h.Azure.ImdsCalls);

        h.Clock.Advance(TimeSpan.FromMinutes(2));                     // now inside the five-minute margin
        var second = await h.Tokens.GetTokenAsync(default);

        Assert.NotEqual(first, second);
        Assert.Equal(h.Azure.AccessToken, second);
        Assert.Equal(2, h.Azure.ImdsCalls);
    }

    [Fact]
    public async Task A_short_lived_token_is_not_refetched_on_every_call()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.ImdsExpiresInSeconds = 240;   // shorter than the refresh margin

        await h.Tokens.GetTokenAsync(default);
        await h.Tokens.GetTokenAsync(default);
        await h.Tokens.GetTokenAsync(default);

        Assert.Equal(1, h.Azure.ImdsCalls);
    }

    [Fact]
    public async Task Concurrent_callers_share_one_fetch()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.ImdsDelay = TimeSpan.FromMilliseconds(150);   // long enough that all twenty callers are waiting at once

        var tokens = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => h.Tokens.GetTokenAsync(default)));

        Assert.All(tokens, t => Assert.Equal(h.Azure.AccessToken, t));
        Assert.Equal(1, h.Azure.ImdsCalls);
    }

    [Fact]
    public async Task Invalidate_drops_only_the_token_that_was_rejected()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        var old = await h.Tokens.GetTokenAsync(default);

        h.Azure.RotateAccessToken();
        h.Tokens.Invalidate("some-other-token");                         // not the cached one: ignored
        Assert.Equal(old, await h.Tokens.GetTokenAsync(default));
        Assert.Equal(1, h.Azure.ImdsCalls);

        h.Tokens.Invalidate(old);
        var fresh = await h.Tokens.GetTokenAsync(default);
        Assert.Equal(h.Azure.AccessToken, fresh);
        Assert.NotEqual(old, fresh);

        h.Tokens.Invalidate(old);                                        // a burst of 401s for the OLD token must not throw away the NEW one
        Assert.Equal(fresh, await h.Tokens.GetTokenAsync(default));
        Assert.Equal(2, h.Azure.ImdsCalls);
    }

    [Fact]
    public async Task Identity_not_found_is_a_configuration_error_that_is_not_retried()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync(clientId: "00000000-1111-2222-3333-444444444444");

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Tokens.GetTokenAsync(default));

        Assert.Equal(RegistryIssuerFailure.Unauthorized, e.Kind);
        Assert.Equal(400, e.StatusCode);
        Assert.Equal(1, h.Azure.ImdsCalls);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(410)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task Transient_imds_statuses_are_retried_and_then_succeed(int status)
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        var failures = 2;
        h.Azure.Intercept = _ => Interlocked.Decrement(ref failures) >= 0 ? new FakeReply(status) : null;

        var token = await h.Tokens.GetTokenAsync(default);

        Assert.Equal(h.Azure.AccessToken, token);
        Assert.Equal(3, h.Azure.ImdsRequests.Count);   // (ImdsCalls counts only the fake's own answers; an intercepted reply bypasses it)
    }

    /// <summary>
    /// The mechanism behind a request count one higher than the failures scripted: an answer slower than the per-attempt timeout is a timeout (retried), and the fake still records
    /// the request it answered late. Pinned here so the counting tests above can rely on the harness's generous per-request timeout instead.
    /// </summary>
    [Fact]
    public async Task An_answer_slower_than_the_per_attempt_timeout_is_retried_and_the_late_request_still_counts()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync(e => e with { ImdsRequestTimeout = TimeSpan.FromMilliseconds(200) });
        var first = 1;
        h.Azure.Intercept = _ => Interlocked.Decrement(ref first) >= 0 ? new FakeReply(503, Delay: TimeSpan.FromSeconds(1)) : null;

        var token = await h.Tokens.GetTokenAsync(default);

        Assert.Equal(h.Azure.AccessToken, token);
        Assert.Equal(2, h.Azure.ImdsRequests.Count);
    }

    [Fact]
    public async Task A_persistently_failing_imds_is_reported_as_unavailable_after_the_configured_attempts()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.Intercept = _ => new FakeReply(503);

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Tokens.GetTokenAsync(default));

        Assert.Equal(RegistryIssuerFailure.Unavailable, e.Kind);
        Assert.Equal(h.Endpoints.ImdsAttempts, h.Azure.ImdsRequests.Count);
    }

    [Fact]
    public async Task A_slow_imds_times_out_and_the_caller_s_cancellation_is_not_mistaken_for_it()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync(e => e with { ImdsRequestTimeout = TimeSpan.FromMilliseconds(100), ImdsAttempts = 2 });
        h.Azure.Intercept = _ => new FakeReply(200, "{}", Delay: TimeSpan.FromSeconds(5));

        var timedOut = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Tokens.GetTokenAsync(default));
        Assert.Equal(RegistryIssuerFailure.Unavailable, timedOut.Kind);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Tokens.GetTokenAsync(cts.Token));
    }

    public static IEnumerable<object[]> MalformedResponses() =>
    [
        ["not json at all"],
        ["{}"],
        ["""{"access_token":"","token_type":"Bearer","expires_on":"9999999999"}"""],
        ["""{"access_token":"t","token_type":"Basic","expires_on":"9999999999"}"""],
        ["""{"access_token":"t","token_type":"Bearer","resource":"https://vault.azure.net","expires_on":"9999999999"}"""],
        ["""{"access_token":"t","token_type":"Bearer","client_id":"00000000-0000-0000-0000-000000000001","expires_on":"9999999999"}"""],
        ["""{"access_token":"t","token_type":"Bearer"}"""],
        ["""{"access_token":"t","token_type":"Bearer","expires_on":"12345"}"""],
        ["""{"access_token":"t","token_type":"Bearer","expires_on":"-1"}"""],
    ];

    [Theory]
    [MemberData(nameof(MalformedResponses))]
    public async Task A_response_that_is_not_a_usable_arm_token_for_the_configured_identity_is_refused(string body)
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.Intercept = _ => new FakeReply(200, body);

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Tokens.GetTokenAsync(default));

        Assert.Equal(RegistryIssuerFailure.Protocol, e.Kind);
        Assert.DoesNotContain("access_token", e.Message);
    }

    [Fact]
    public async Task A_token_for_a_different_resource_or_identity_is_never_cached_or_returned()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.Intercept = _ => new FakeReply(200, """{"access_token":"stolen-looking-token","token_type":"Bearer","client_id":"00000000-0000-0000-0000-000000000001","expires_on":"9999999999"}""");
        await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Tokens.GetTokenAsync(default));

        h.Azure.Intercept = null;
        Assert.Equal(h.Azure.AccessToken, await h.Tokens.GetTokenAsync(default));
    }

    [Fact]
    public async Task Redirects_are_not_followed_so_the_metadata_header_never_travels_with_a_redirect()
    {
        await using var other = await FakeAzure.StartAsync();
        await using var h = await RegistryIssuerHarness.CreateAsync();
        h.Azure.Intercept = _ => new FakeReply(307, null, new Dictionary<string, string> { ["Location"] = new Uri(other.BaseUri, "/metadata/identity/oauth2/token").ToString() });

        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Tokens.GetTokenAsync(default));

        Assert.Equal(RegistryIssuerFailure.Protocol, e.Kind);
        Assert.Empty(other.Requests);
    }

    [Fact]
    public async Task The_token_never_appears_in_a_log_line_or_an_exception_message()
    {
        await using var h = await RegistryIssuerHarness.CreateAsync();
        var token = await h.Tokens.GetTokenAsync(default);
        h.Tokens.Invalidate(token);
        h.Azure.Intercept = _ => new FakeReply(503, $$"""{"access_token":"{{token}}"}""");
        var e = await Assert.ThrowsAsync<RegistryIssuerException>(() => h.Tokens.GetTokenAsync(default));

        Assert.DoesNotContain(token, e.ToString());
        Assert.All(h.Logs.Lines, line => Assert.DoesNotContain(token, line));
    }
}
