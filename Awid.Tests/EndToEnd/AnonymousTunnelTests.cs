using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Awid.Cli.Tunnel;
using Awid.Contracts;
using Awid.Gateway.ControlPlane;
using Awid.Gateway.Tunnels;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.EndToEnd;

/// <summary>Temporary tunnels without an account (Gateway:AnonymousTunnels).</summary>
public sealed class AnonymousTunnelTests
{
    private static Dictionary<string, string?> Anonymous(params (string Key, string Value)[] overrides)
    {
        var settings = new Dictionary<string, string?> { ["Gateway:AnonymousTunnels:Enabled"] = "true" };
        foreach (var (key, value) in overrides)
        {
            settings[$"Gateway:{key}"] = value;
        }

        return TestTokens.GatewaySettings(settings);
    }

    private static HttpClient CreateHttp(GatewayHost gateway) => new() { BaseAddress = gateway.BaseUri, Timeout = TimeSpan.FromSeconds(30) };

    private static async Task<HttpResponseMessage> GetAsync(HttpClient http, string host, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = host;
        return await http.SendAsync(request);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        for (var i = 0; i < 400; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail($"Timed out waiting until {because}.");
    }

    private static Task<RunningTunnel> StartAnonymousAsync(GatewayHost gateway, Uri? origin = null) =>
        RunningTunnel.StartAsync(gateway, origin ?? new Uri("http://localhost:1"), token: null);

    private static async Task<string> RejectionCodeAsync(GatewayHost gateway, string? token = null, string? subdomain = null)
    {
        var ex = await Assert.ThrowsAsync<TunnelRejectedException>(() =>
            RunningTunnel.StartAsync(gateway, new Uri("http://localhost:1"), token: token, subdomain: subdomain));
        return ex.Code;
    }

    [Fact]
    public async Task Anonymous_tunnel_serves_the_local_app_and_its_url_stops_working_on_disconnect()
    {
        await using var gateway = await GatewayHost.StartAsync(Anonymous());
        await using var local = await LocalApp.StartAsync();
        var tunnel = await StartAnonymousAsync(gateway, local.Origin);
        var registration = tunnel.Registration;

        Assert.True(registration.Anonymous);
        Assert.True(Subdomains.IsValid(registration.Subdomain));
        Assert.Equal($"http://{registration.Subdomain}.localhost", registration.PublicUrl);
        Assert.InRange(registration.ExpiresAt!.Value, DateTimeOffset.UtcNow.AddHours(2).AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(2).AddMinutes(1));

        using var http = CreateHttp(gateway);
        using (var response = await GetAsync(http, tunnel.Host, "/echo/hello?x=1"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var echo = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("/echo/hello", echo.GetProperty("path").GetString());
        }

        // Ctrl+C in the CLI = cancelling the client: the allocation is released and the URL is dead.
        await tunnel.DisposeAsync();
        var registry = gateway.Services.GetRequiredService<TunnelRegistry>();
        await WaitUntilAsync(() => registry.Count == 0, "the anonymous tunnel is unregistered");
        using var after = await GetAsync(http, tunnel.Host, "/");
        Assert.Equal(HttpStatusCode.NotFound, after.StatusCode);
        Assert.Equal("tunnel_not_found", after.Headers.GetValues(GatewayErrors.ErrorHeader).Single());
    }

    [Fact]
    public async Task Anonymous_tunnels_are_off_unless_the_operator_enables_them()
    {
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings());
        var ex = await Assert.ThrowsAsync<TunnelRejectedException>(() =>
            RunningTunnel.StartAsync(gateway, new Uri("http://localhost:1"), token: null));
        Assert.Equal(ProtocolErrorCodes.Unauthorized, ex.Code);
        Assert.Contains("requires an account", ex.Message);
    }

    [Fact]
    public async Task Each_anonymous_tunnel_gets_its_own_random_subdomain_and_identity()
    {
        await using var gateway = await GatewayHost.StartAsync(Anonymous());
        await using var first = await StartAnonymousAsync(gateway);
        await using var second = await StartAnonymousAsync(gateway);

        Assert.NotEqual(first.Registration.Subdomain, second.Registration.Subdomain);
        var registry = gateway.Services.GetRequiredService<TunnelRegistry>();
        Assert.True(registry.TryGet(first.Registration.Subdomain, out var a));
        Assert.True(registry.TryGet(second.Registration.Subdomain, out var b));
        Assert.True(a.Principal.IsAnonymous);
        Assert.NotEqual(a.UserId, b.UserId);
        Assert.Equal(2, registry.AnonymousCount); // the awid.tunnels.anonymous gauge

        // Not an account: never a GUID, so it can never match a user's reservations, usage or dashboard.
        Assert.StartsWith("anonymous:", a.UserId);
        Assert.False(Guid.TryParse(a.UserId, out _));
        Assert.Null(a.Principal.CredentialId);
    }

    [Fact]
    public async Task An_authenticated_only_deployment_configured_like_compose_starts_and_works()
    {
        // deploy/docker-compose.yml passes these when deploy/.env leaves the new variables unset.
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings(new Dictionary<string, string?>
        {
            ["Gateway:AnonymousTunnels:Enabled"] = "false",
            ["Gateway:OperatorTokenSha256"] = "",
        }));
        await using var local = await LocalApp.StartAsync();
        await using var tunnel = await RunningTunnel.StartAsync(gateway, local.Origin, TestTokens.TokenA, subdomain: "demo");
        Assert.False(tunnel.Registration.Anonymous);

        using var http = CreateHttp(gateway);
        using (var response = await GetAsync(http, "demo.localhost", "/"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal(ProtocolErrorCodes.Unauthorized, await RejectionCodeAsync(gateway));
        using var operatorCall = await http.DeleteAsync("/api/operator/tunnels/demo");
        Assert.Equal(HttpStatusCode.NotFound, operatorCall.StatusCode);
    }

    [Theory]
    [InlineData("Gateway:AnonymousTunnels:MaxDuration", "8.00:00:00")]
    [InlineData("Gateway:AnonymousTunnels:MaxDuration", "00:00:00")]
    [InlineData("Gateway:AnonymousTunnels:MaxTunnelsPerIp", "0")]
    [InlineData("Gateway:AnonymousTunnels:BlockedNetworks:0", "not-a-network")]
    [InlineData("Gateway:OperatorTokenSha256", "the-token-itself-instead-of-its-digest")]
    public async Task Invalid_anonymous_or_operator_settings_fail_at_startup(string key, string value)
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            GatewayHost.StartAsync(TestTokens.GatewaySettings(new Dictionary<string, string?> { [key] = value })));
        Assert.IsType<Microsoft.Extensions.Options.OptionsValidationException>(ex.GetBaseException(), exactMatch: false);
    }

    [Fact]
    public void Generated_subdomains_are_valid_unpredictable_and_unique()
    {
        var names = Enumerable.Range(0, 10_000).Select(_ => Subdomains.Generate()).ToList();
        Assert.All(names, name => Assert.True(Subdomains.IsValid(name), name));
        Assert.All(names, name => Assert.Equal(12, name.Length)); // 36^12, about 62 bits from RandomNumberGenerator
        Assert.Equal(names.Count, names.Distinct().Count());
    }

    [Theory]
    [InlineData("demo-app")]
    [InlineData("api")]
    public async Task Anonymous_clients_cannot_choose_a_subdomain(string subdomain)
    {
        await using var gateway = await GatewayHost.StartAsync(Anonymous());
        Assert.Equal(ProtocolErrorCodes.LoginRequired, await RejectionCodeAsync(gateway, subdomain: subdomain));
        Assert.Equal(0, gateway.Services.GetRequiredService<TunnelRegistry>().Count);
    }

    [Fact]
    public async Task Authenticated_tunnels_keep_working_and_are_not_temporary()
    {
        await using var gateway = await GatewayHost.StartAsync(Anonymous());
        await using var local = await LocalApp.StartAsync();
        await using var tunnel = await RunningTunnel.StartAsync(gateway, local.Origin, TestTokens.TokenA, subdomain: "demo");

        Assert.False(tunnel.Registration.Anonymous);
        Assert.Null(tunnel.Registration.ExpiresAt);
        Assert.Equal("http://demo.localhost", tunnel.Registration.PublicUrl);
        Assert.True(gateway.Services.GetRequiredService<TunnelRegistry>().TryGet("demo", out var session));
        Assert.Equal(TestTokens.UserA, session.UserId);

        // A wrong token is still rejected; it never silently becomes anonymous on the gateway side.
        Assert.Equal(ProtocolErrorCodes.Unauthorized, await RejectionCodeAsync(gateway, token: "not-a-valid-token"));
    }

    [Fact]
    public async Task Concurrent_anonymous_tunnels_are_limited_per_ip_and_released_on_disconnect()
    {
        await using var gateway = await GatewayHost.StartAsync(Anonymous(("AnonymousTunnels:MaxTunnelsPerIp", "2")));
        var first = await StartAnonymousAsync(gateway);
        await using var second = await StartAnonymousAsync(gateway);
        Assert.Equal(ProtocolErrorCodes.AnonymousLimitReached, await RejectionCodeAsync(gateway));

        // Authenticated tunnels from the same address are not affected.
        await using var authenticated = await RunningTunnel.StartAsync(gateway, new Uri("http://localhost:1"), TestTokens.TokenA);

        await first.DisposeAsync();
        var registry = gateway.Services.GetRequiredService<TunnelRegistry>();
        await WaitUntilAsync(() => registry.Count == 2, "the first anonymous tunnel is released");
        await using var third = await StartAnonymousAsync(gateway);
        Assert.True(third.Registration.Anonymous);
    }

    [Fact]
    public async Task The_gateway_wide_anonymous_limit_is_enforced()
    {
        await using var gateway = await GatewayHost.StartAsync(Anonymous(
            ("AnonymousTunnels:MaxTunnels", "1"), ("AnonymousTunnels:MaxTunnelsPerIp", "5")));
        await using var only = await StartAnonymousAsync(gateway);
        Assert.Equal(ProtocolErrorCodes.AnonymousLimitReached, await RejectionCodeAsync(gateway));
    }

    [Fact]
    public async Task Anonymous_tunnel_creation_is_rate_limited_per_ip()
    {
        await using var gateway = await GatewayHost.StartAsync(Anonymous(
            ("AnonymousTunnels:CreationsPerHourPerIp", "2"), ("AnonymousTunnels:MaxTunnelsPerIp", "10")));
        await using (await StartAnonymousAsync(gateway))
        {
        }

        await using var second = await StartAnonymousAsync(gateway);
        Assert.Equal(ProtocolErrorCodes.RateLimited, await RejectionCodeAsync(gateway));

        // Accounts are not subject to the anonymous allowance.
        await using var authenticated = await RunningTunnel.StartAsync(gateway, new Uri("http://localhost:1"), TestTokens.TokenA);
    }

    [Fact]
    public async Task Anonymous_tunnels_expire_after_their_maximum_duration_and_the_client_stops()
    {
        await using var gateway = await GatewayHost.StartAsync(Anonymous(("AnonymousTunnels:MaxDuration", "00:00:02")));
        await using var local = await LocalApp.StartAsync();
        await using var tunnel = await StartAnonymousAsync(gateway, local.Origin);
        // Lower bound is loose: a slow CI machine may get here after the 2 seconds have passed.
        Assert.InRange(tunnel.Registration.ExpiresAt!.Value, DateTimeOffset.UtcNow.AddSeconds(-30), DateTimeOffset.UtcNow.AddSeconds(3));

        var ex = await Assert.ThrowsAsync<TunnelRejectedException>(() => tunnel.Run.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(ProtocolErrorCodes.TunnelExpired, ex.Code);
        Assert.Equal(1, tunnel.Events.RegistrationCount); // stopped; did not reconnect for a fresh tunnel

        var registry = gateway.Services.GetRequiredService<TunnelRegistry>();
        await WaitUntilAsync(() => registry.Count == 0, "the expired tunnel is cleaned up");
        using var http = CreateHttp(gateway);
        using var response = await GetAsync(http, tunnel.Host, "/");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task A_subdomain_used_anonymously_cannot_be_taken_over_right_after_the_tunnel_ends()
    {
        await using var gateway = await GatewayHost.StartAsync(Anonymous());
        var anonymous = await StartAnonymousAsync(gateway);
        var name = anonymous.Registration.Subdomain;

        // While online, nobody else gets it ...
        Assert.Equal(ProtocolErrorCodes.SubdomainUnavailable, await RejectionCodeAsync(gateway, TestTokens.TokenA, name));

        // ... and after it ends, the publicly shared URL stays unclaimable (quarantine).
        await anonymous.DisposeAsync();
        var registry = gateway.Services.GetRequiredService<TunnelRegistry>();
        await WaitUntilAsync(() => registry.Count == 0, "the anonymous tunnel is released");
        Assert.Equal(ProtocolErrorCodes.SubdomainUnavailable, await RejectionCodeAsync(gateway, TestTokens.TokenA, name));
    }

    [Fact]
    public async Task Anonymous_tunnels_have_their_own_lower_request_rate_limit()
    {
        await using var gateway = await GatewayHost.StartAsync(Anonymous(("AnonymousTunnels:RequestsPerMinutePerTunnel", "2")));
        await using var local = await LocalApp.StartAsync();
        await using var anonymous = await StartAnonymousAsync(gateway, local.Origin);
        await using var authenticated = await RunningTunnel.StartAsync(gateway, local.Origin, TestTokens.TokenA);
        using var http = CreateHttp(gateway);

        for (var i = 0; i < 2; i++)
        {
            using var ok = await GetAsync(http, anonymous.Host, "/");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using var limited = await GetAsync(http, anonymous.Host, "/");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("tunnel_rate_limited", limited.Headers.GetValues(GatewayErrors.ErrorHeader).Single());

        for (var i = 0; i < 3; i++)
        {
            using var ok = await GetAsync(http, authenticated.Host, "/");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }
    }

    [Fact]
    public async Task Blocked_networks_cannot_open_anonymous_tunnels()
    {
        await using var gateway = await GatewayHost.StartAsync(Anonymous(("AnonymousTunnels:BlockedNetworks:0", "127.0.0.0/8")));
        Assert.Equal(ProtocolErrorCodes.AnonymousNotAllowed, await RejectionCodeAsync(gateway));
        await using var authenticated = await RunningTunnel.StartAsync(gateway, new Uri("http://localhost:1"), TestTokens.TokenA);
    }

    [Fact]
    public async Task After_a_gateway_restart_an_anonymous_client_gets_a_new_url_and_the_old_one_is_gone()
    {
        var gateway = await GatewayHost.StartAsync(Anonymous());
        var port = gateway.BaseUri.Port;
        await using var local = await LocalApp.StartAsync();
        await using var tunnel = await StartAnonymousAsync(gateway, local.Origin);
        var oldName = tunnel.Registration.Subdomain;
        var reRegistered = tunnel.Events.NextRegistration;

        await gateway.DisposeAsync();
        await using var restarted = await GatewayHost.StartAsync(Anonymous(), port);

        var registration = await reRegistered.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(registration.Anonymous);
        Assert.NotEqual(oldName, registration.Subdomain);

        using var http = CreateHttp(restarted);
        using (var old = await GetAsync(http, $"{oldName}.localhost", "/"))
        {
            Assert.Equal(HttpStatusCode.NotFound, old.StatusCode);
        }

        using var current = await GetAsync(http, $"{registration.Subdomain}.localhost", "/");
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
    }

    [Fact]
    public async Task Anonymous_limits_use_the_client_ip_only_from_trusted_proxies()
    {
        // Untrusted: X-Forwarded-For is ignored, so both registrations count against 127.0.0.1.
        await using (var direct = await GatewayHost.StartAsync(Anonymous(("AnonymousTunnels:MaxTunnelsPerIp", "1"))))
        {
            await using var first = await RawRegistration.StartAsync(direct, forwardedFor: "198.51.100.1");
            Assert.IsType<RegisteredMessage>(first.Response);
            await using var second = await RawRegistration.StartAsync(direct, forwardedFor: "198.51.100.2");
            Assert.Equal(ProtocolErrorCodes.AnonymousLimitReached, Assert.IsType<RegistrationRejectedMessage>(second.Response).Code);
        }

        // Behind a trusted proxy: each forwarded client address has its own allowance.
        await using var proxied = await GatewayHost.StartAsync(Anonymous(
            ("AnonymousTunnels:MaxTunnelsPerIp", "1"), ("TrustedNetworks:0", "127.0.0.0/8")));
        await using var a = await RawRegistration.StartAsync(proxied, forwardedFor: "198.51.100.1");
        await using var b = await RawRegistration.StartAsync(proxied, forwardedFor: "198.51.100.2");
        await using var a2 = await RawRegistration.StartAsync(proxied, forwardedFor: "198.51.100.1");
        Assert.IsType<RegisteredMessage>(a.Response);
        Assert.IsType<RegisteredMessage>(b.Response);
        Assert.Equal(ProtocolErrorCodes.AnonymousLimitReached, Assert.IsType<RegistrationRejectedMessage>(a2.Response).Code);
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2::/64")]
    [InlineData("::1", "::1")]
    public void Anonymous_sources_group_ipv6_clients_by_64_network(string address, string expected)
    {
        Assert.Equal(expected, AnonymousTunnelPolicy.SourceKey(IPAddress.Parse(address)));
    }

    [Fact]
    public async Task The_operator_can_stop_any_tunnel_and_block_its_network()
    {
        const string operatorToken = "operator-secret-for-tests";
        await using var gateway = await GatewayHost.StartAsync(Anonymous(("OperatorTokenSha256", TestTokens.Sha256(operatorToken))));
        await using var tunnel = await StartAnonymousAsync(gateway);
        using var http = CreateHttp(gateway);
        var path = $"/api/operator/tunnels/{tunnel.Registration.Subdomain}?block=true";

        using (var anonymousCall = await http.DeleteAsync(path))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonymousCall.StatusCode);
        }

        using (var wrong = new HttpRequestMessage(HttpMethod.Delete, path))
        {
            wrong.Headers.Authorization = new("Bearer", "not-the-operator");
            using var response = await http.SendAsync(wrong);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using (var stop = new HttpRequestMessage(HttpMethod.Delete, path))
        {
            stop.Headers.Authorization = new("Bearer", operatorToken);
            using var response = await http.SendAsync(stop);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }

        var ex = await Assert.ThrowsAsync<TunnelRejectedException>(() => tunnel.Run.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(ProtocolErrorCodes.TunnelTerminated, ex.Code);
        Assert.Equal(ProtocolErrorCodes.AnonymousNotAllowed, await RejectionCodeAsync(gateway));
    }

    [Fact]
    public async Task A_tunnel_stopped_by_the_operator_is_gone_and_its_name_quarantined_once_the_call_returns()
    {
        const string operatorToken = "operator-secret-for-tests";
        await using var gateway = await GatewayHost.StartAsync(Anonymous(("OperatorTokenSha256", TestTokens.Sha256(operatorToken))));
        await using var tunnel = await StartAnonymousAsync(gateway);
        var subdomain = tunnel.Registration.Subdomain;
        var registry = gateway.Services.GetRequiredService<TunnelRegistry>();
        var policy = gateway.Services.GetRequiredService<AnonymousTunnelPolicy>();
        using var http = CreateHttp(gateway);

        using (var stop = new HttpRequestMessage(HttpMethod.Delete, $"/api/operator/tunnels/{subdomain}"))
        {
            stop.Headers.Authorization = new("Bearer", operatorToken);
            using var response = await http.SendAsync(stop);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }

        // Immediately, not once the connection has wound down: no longer routed or listed, and its name is not
        // free for an explicit claim in between.
        Assert.DoesNotContain(registry.Snapshot(), s => s.TunnelId == tunnel.Registration.TunnelId);
        Assert.False(registry.TryGet(subdomain, out _));
        Assert.True(policy.IsQuarantined(subdomain));

        var ex = await Assert.ThrowsAsync<TunnelRejectedException>(() => tunnel.Run.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(ProtocolErrorCodes.TunnelTerminated, ex.Code);
        Assert.True(policy.IsQuarantined(subdomain));
    }

    [Fact]
    public async Task Without_an_operator_token_the_operator_endpoint_does_not_exist()
    {
        await using var gateway = await GatewayHost.StartAsync(Anonymous());
        await using var tunnel = await StartAnonymousAsync(gateway);
        using var http = CreateHttp(gateway);
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/operator/tunnels/{tunnel.Registration.Subdomain}");
        request.Headers.Authorization = new("Bearer", "anything");
        using var response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(1, gateway.Services.GetRequiredService<TunnelRegistry>().Count);
    }

    [PostgresFact]
    public async Task Anonymous_tunnels_never_touch_account_resources()
    {
        const string operatorToken = "operator-secret-for-tests";
        await using var host = await ControlPlaneHost.StartAsync(new Dictionary<string, string?>
        {
            ["Gateway:AnonymousTunnels:Enabled"] = "true",
            ["Gateway:OperatorTokenSha256"] = TestTokens.Sha256(operatorToken),
        });
        using var alice = await host.CreateUserAsync("alice@example.com");
        var projectId = (await JsonAsync(await alice.Http.PostAsJsonAsync("/api/projects", new { name = "Site" }))).GetProperty("id").GetString();
        await JsonAsync(await alice.Http.PostAsJsonAsync($"/api/projects/{projectId}/subdomains", new { subdomain = "acme" }));

        // Alice's reserved name is out of reach: anonymous clients cannot ask for it, and the claim policy refuses
        // it for any anonymous principal (that is what generated names are checked against).
        Assert.Equal(ProtocolErrorCodes.LoginRequired, await RejectionCodeAsync(host.Gateway, subdomain: "acme"));
        var claimPolicy = host.Gateway.Services.GetRequiredService<ISubdomainClaimPolicy>();
        Assert.IsType<DbSubdomainClaimPolicy>(claimPolicy);
        Assert.False(await claimPolicy.CanClaimAsync(TunnelPrincipal.Anonymous("203.0.113.7"), "acme", CancellationToken.None));

        // A live anonymous tunnel is nobody's: it is not in Alice's dashboard, and records no usage for her.
        await using var local = await LocalApp.StartAsync();
        await using var tunnel = await StartAnonymousAsync(host.Gateway, local.Origin);
        using (var http = CreateHttp(host.Gateway))
        using (var response = await GetAsync(http, tunnel.Host, "/"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        await host.Gateway.Services.GetRequiredService<UsageAggregator>().FlushAsync(CancellationToken.None);
        Assert.Empty((await JsonAsync(await alice.Http.GetAsync("/api/tunnels"))).EnumerateArray());
        Assert.Empty((await JsonAsync(await alice.Http.GetAsync("/api/usage"))).EnumerateArray());

        // And it cannot be stopped through the account API (it has no owner to authorize).
        using (var stop = await alice.Http.DeleteAsync($"/api/tunnels/{tunnel.Registration.TunnelId}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, stop.StatusCode);
        }

        // With the control plane on (as in production), the operator endpoint is outside the cookie/CSRF API:
        // a signed-in user's cookie does not authorize it, the operator token does.
        using (var asAlice = await alice.Http.DeleteAsync($"/api/operator/tunnels/{tunnel.Registration.Subdomain}"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, asAlice.StatusCode);
        }

        using var operatorHttp = CreateHttp(host.Gateway);
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/operator/tunnels/{tunnel.Registration.Subdomain}");
        request.Headers.Authorization = new("Bearer", operatorToken);
        using var stopped = await operatorHttp.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, stopped.StatusCode);
        var ex = await Assert.ThrowsAsync<TunnelRejectedException>(() => tunnel.Run.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(ProtocolErrorCodes.TunnelTerminated, ex.Code);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        using (response)
        {
            response.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        }
    }

    /// <summary>A bare protocol client, for registrations that need custom handshake headers.</summary>
    private sealed class RawRegistration : IAsyncDisposable
    {
        private readonly ClientWebSocket _webSocket;
        private readonly TunnelSocket _socket;

        private RawRegistration(ClientWebSocket webSocket, TunnelSocket socket, TunnelMessage response)
        {
            _webSocket = webSocket;
            _socket = socket;
            Response = response;
        }

        public TunnelMessage Response { get; }

        public static async Task<RawRegistration> StartAsync(GatewayHost gateway, string forwardedFor)
        {
            var webSocket = new ClientWebSocket();
            webSocket.Options.SetRequestHeader("X-Forwarded-For", forwardedFor);
            await webSocket.ConnectAsync(gateway.WebSocketUri, CancellationToken.None);
            var socket = new TunnelSocket(webSocket);
            await socket.SendAsync(new RegisterMessage(TunnelProtocol.CurrentVersion));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var frame = await socket.ReceiveAsync(timeout.Token);
            return new RawRegistration(webSocket, socket, frame.Message!);
        }

        public async ValueTask DisposeAsync()
        {
            await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done");
            _socket.Dispose();
            _webSocket.Dispose();
        }
    }
}
