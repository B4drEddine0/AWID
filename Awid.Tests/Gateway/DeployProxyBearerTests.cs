using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Awid.ControlPlane.Services;
using Awid.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Awid.Tests.Gateway;

/// <summary>
/// Stage 1.4: CLI bearer authentication at the Gateway's deploy proxy, through the real Gateway (real session and token validation, CSRF and email gates, a
/// real database). The identity the Deploy API sees is the validated token owner, whatever the client sends; an invalid token is a 401 even next to a valid
/// cookie; only the deploy proxy accepts bearer tokens.
/// </summary>
public sealed class DeployProxyBearerTests
{
    private const string ServiceSecret = "gw-bearer-secret";

    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>What the Deploy API received from the Gateway.</summary>
    private sealed record Upstream(string Method, string Path, Dictionary<string, string> Headers);

    private static async Task<(WebApplication Api, string Url, List<Upstream> Seen)> StartFakeDeployApiAsync(int status = 200)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var api = builder.Build();
        var seen = new List<Upstream>();
        api.Map("/api/deploy/{**rest}", (HttpContext context) =>
        {
            lock (seen) seen.Add(new Upstream(context.Request.Method, context.Request.Path, context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase)));
            // Shaped like the real Deploy API where the CLI parses the answer: a list for the collection, 204 for a delete.
            if (status == 200 && context.Request.Method == "GET" && context.Request.Path.Value == "/api/deploy/deployments") return Results.Json(Array.Empty<object>());
            if (status == 200 && context.Request.Method == "DELETE") return Results.NoContent();
            return Results.Json(new { ok = true }, statusCode: status);
        });
        await api.StartAsync();
        var url = api.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();
        return (api, url, seen);
    }

    private static Dictionary<string, string?> GatewayWith(string deployApiUrl) => new()
    {
        ["Gateway:GatewayDeployServiceTokenSha256"] = Sha256(ServiceSecret),
        ["Gateway:GatewayDeployServiceSecret"] = ServiceSecret,
        ["Gateway:DeployApiUrl"] = deployApiUrl,
    };

    private sealed record IssuedToken(string Secret, Guid TokenId, Guid UserId);

    private static async Task<IssuedToken> IssueTokenAsync(ControlPlaneHost host, string email, TimeSpan? lifetime = null)
    {
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
        var user = await db.Users.SingleAsync(u => u.Email == email.ToLowerInvariant());
        var created = await scope.ServiceProvider.GetRequiredService<AccessTokenService>().CreateAsync(
            user.Id, "bearer test", DateTimeOffset.UtcNow + (lifetime ?? TimeSpan.FromDays(1)), null, CancellationToken.None);
        return new IssuedToken(created!.Secret, created.Token.Id, user.Id);
    }

    /// <summary>A client with NO cookie: only what the CLI sends.</summary>
    private static HttpClient CliLike(ControlPlaneHost host, string? bearer, bool csrf = true)
    {
        var http = new HttpClient { BaseAddress = host.Gateway.BaseUri, Timeout = TimeSpan.FromSeconds(30) };
        if (bearer is not null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (csrf) http.DefaultRequestHeaders.Add(Awid.Gateway.ControlPlane.ApiEndpoints.CsrfHeader, "1");
        return http;
    }

    private static string Header(Upstream u, string name) => u.Headers.TryGetValue(name, out var v) ? v : "";

    // ---- a valid token -----------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task A_valid_token_reaches_the_deploy_api_as_the_token_owner_with_the_service_secret()
    {
        var (api, url, seen) = await StartFakeDeployApiAsync();
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
        using var user = await host.CreateUserAsync("bearer-ok@example.com");
        var token = await IssueTokenAsync(host, "bearer-ok@example.com");
        using var cli = CliLike(host, token.Secret);

        using var get = await cli.GetAsync("/api/deploy/deployments");
        using var delete = await cli.DeleteAsync("/api/deploy/deployments/dep-1");

        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.Equal(2, seen.Count);
        foreach (var u in seen)
        {
            Assert.Equal(token.UserId.ToString(), Header(u, "X-Awid-User-Id"));
            Assert.Equal("bearer-ok@example.com", Header(u, "X-Awid-Email"));
            Assert.Equal("true", Header(u, "X-Awid-Email-Verified"));
            Assert.Equal($"Bearer {ServiceSecret}", Header(u, "Authorization"));   // the Gateway's own credential, never the user's token
            Assert.DoesNotContain(token.Secret, string.Join(' ', u.Headers.Values));
        }
    }

    [PostgresFact]
    public async Task Identity_headers_and_authorization_supplied_by_the_client_never_reach_the_deploy_api()
    {
        var (api, url, seen) = await StartFakeDeployApiAsync();
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
        using var user = await host.CreateUserAsync("bearer-forge@example.com");
        var token = await IssueTokenAsync(host, "bearer-forge@example.com");
        using var cli = CliLike(host, token.Secret);
        cli.DefaultRequestHeaders.TryAddWithoutValidation("X-Awid-User-Id", "99999999-9999-9999-9999-999999999999");
        cli.DefaultRequestHeaders.TryAddWithoutValidation("X-Awid-Email", "admin@evil.example");
        cli.DefaultRequestHeaders.TryAddWithoutValidation("X-Awid-Email-Verified", "false");

        using var response = await cli.GetAsync("/api/deploy/deployments");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var upstream = Assert.Single(seen);
        Assert.Equal(token.UserId.ToString(), Header(upstream, "X-Awid-User-Id"));        // the token's owner, not the forged one
        Assert.Equal("bearer-forge@example.com", Header(upstream, "X-Awid-Email"));
        Assert.Equal("true", Header(upstream, "X-Awid-Email-Verified"));
    }

    [PostgresFact]
    public async Task A_token_of_one_user_cannot_speak_for_another()
    {
        var (api, url, seen) = await StartFakeDeployApiAsync();
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
        using var alice = await host.CreateUserAsync("bearer-alice@example.com");
        using var bob = await host.CreateUserAsync("bearer-bob@example.com");
        var aliceToken = await IssueTokenAsync(host, "bearer-alice@example.com");
        var bobToken = await IssueTokenAsync(host, "bearer-bob@example.com");

        using (var a = CliLike(host, aliceToken.Secret)) await a.GetAsync("/api/deploy/deployments");
        using (var b = CliLike(host, bobToken.Secret)) await b.GetAsync("/api/deploy/deployments");

        Assert.Equal([aliceToken.UserId.ToString(), bobToken.UserId.ToString()], seen.Select(u => Header(u, "X-Awid-User-Id")).ToArray());
    }

    // ---- invalid tokens ---------------------------------------------------------------------------------------------------------------

    private async Task AssertRejectedAsync(ControlPlaneHost host, List<Upstream> seen, string? bearer, string why)
    {
        using var cli = CliLike(host, bearer);
        using var response = await cli.GetAsync("/api/deploy/deployments");
        Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{why}: got {(int)response.StatusCode}");
        Assert.Empty(seen);                                                                  // never forwarded
    }

    [PostgresFact]
    public async Task Tokens_that_are_malformed_unknown_or_of_another_kind_are_401_and_never_forwarded()
    {
        var (api, url, seen) = await StartFakeDeployApiAsync();
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
        using var user = await host.CreateUserAsync("bearer-bad@example.com");
        var good = await IssueTokenAsync(host, "bearer-bad@example.com");
        var prefixOnly = good.Secret[..good.Secret.LastIndexOf('_')];

        await AssertRejectedAsync(host, seen, "garbage", "garbage");
        await AssertRejectedAsync(host, seen, "mt_", "bare prefix");
        await AssertRejectedAsync(host, seen, prefixOnly + "_", "right prefix, empty secret");
        await AssertRejectedAsync(host, seen, good.Secret + "x", "right token with an extra character");
        await AssertRejectedAsync(host, seen, good.Secret[..^1] + (good.Secret[^1] == 'A' ? 'B' : 'A'), "right prefix, wrong last character");
        await AssertRejectedAsync(host, seen, new string('a', 200), "over-long");
        await AssertRejectedAsync(host, seen, ServiceSecret, "the Gateway's own service secret");
        await AssertRejectedAsync(host, seen, "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.x", "a JWT-shaped token");
        await AssertRejectedAsync(host, seen, "", "empty bearer");
    }

    [PostgresFact]
    public async Task An_expired_token_is_401()
    {
        var (api, url, seen) = await StartFakeDeployApiAsync();
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
        using var user = await host.CreateUserAsync("bearer-exp@example.com");
        var expired = await IssueTokenAsync(host, "bearer-exp@example.com", lifetime: TimeSpan.FromMinutes(-5));

        await AssertRejectedAsync(host, seen, expired.Secret, "expired");
    }

    [PostgresFact]
    public async Task A_revoked_token_is_401_from_the_moment_it_is_revoked()
    {
        var (api, url, seen) = await StartFakeDeployApiAsync();
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
        using var user = await host.CreateUserAsync("bearer-rev@example.com");
        var token = await IssueTokenAsync(host, "bearer-rev@example.com");
        using (var before = CliLike(host, token.Secret)) Assert.Equal(HttpStatusCode.OK, (await before.GetAsync("/api/deploy/deployments")).StatusCode);

        using (var revoke = await user.Http.DeleteAsync($"/api/tokens/{token.TokenId}")) Assert.True(revoke.IsSuccessStatusCode);

        seen.Clear();
        await AssertRejectedAsync(host, seen, token.Secret, "revoked");
    }

    [PostgresFact]
    public async Task A_token_of_a_disabled_user_is_401()
    {
        var (api, url, seen) = await StartFakeDeployApiAsync();
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
        using var user = await host.CreateUserAsync("bearer-dis@example.com");
        var token = await IssueTokenAsync(host, "bearer-dis@example.com");
        await using (var scope = host.Gateway.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
            await db.Users.Where(u => u.Id == token.UserId).ExecuteUpdateAsync(s => s.SetProperty(u => u.DisabledAt, DateTimeOffset.UtcNow));
        }

        await AssertRejectedAsync(host, seen, token.Secret, "disabled user");
    }

    [PostgresFact]
    public async Task A_401_names_the_bearer_scheme()
    {
        var (api, url, _) = await StartFakeDeployApiAsync();
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
        using var cli = CliLike(host, "garbage");

        using var response = await cli.GetAsync("/api/deploy/deployments");

        Assert.Contains("Bearer", response.Headers.WwwAuthenticate.ToString());
    }

    // ---- authorisation that is NOT satisfied by a valid token ------------------------------------------------------------------------------

    [PostgresFact]
    public async Task A_token_of_an_unverified_user_may_read_but_not_mutate()
    {
        var (api, url, seen) = await StartFakeDeployApiAsync();
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
        using var user = await host.CreateUserAsync("bearer-unverified@example.com", verifyEmail: false);
        var token = await IssueTokenAsync(host, "bearer-unverified@example.com");
        using var cli = CliLike(host, token.Secret);

        using var read = await cli.GetAsync("/api/deploy/deployments");
        using var write = await cli.PostAsync("/api/deploy/deployments", new StringContent("{}", Encoding.UTF8, "application/json"));
        using var delete = await cli.DeleteAsync("/api/deploy/deployments/dep-1");

        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        Assert.Contains("EMAIL_NOT_VERIFIED", await write.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
        Assert.Single(seen);                                                                  // only the read was forwarded
    }

    [PostgresFact]
    public async Task A_mutation_without_the_csrf_header_is_403_even_with_a_valid_token()
    {
        var (api, url, seen) = await StartFakeDeployApiAsync();
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
        using var user = await host.CreateUserAsync("bearer-csrf@example.com");
        var token = await IssueTokenAsync(host, "bearer-csrf@example.com");
        using var cli = CliLike(host, token.Secret, csrf: false);

        using var response = await cli.DeleteAsync("/api/deploy/deployments/dep-1");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(seen);
    }

    [PostgresFact]
    public async Task What_the_deploy_api_decides_about_the_user_is_passed_back_unchanged()
    {
        // No beta access (403) and another user's deployment (404) are the Deploy API's answers, derived from the identity the Gateway injected.
        foreach (var status in new[] { 403, 404, 409 })
        {
            var (api, url, _) = await StartFakeDeployApiAsync(status);
            await using var _a = api;
            await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
            using var user = await host.CreateUserAsync("bearer-pass@example.com");
            var token = await IssueTokenAsync(host, "bearer-pass@example.com");
            using var cli = CliLike(host, token.Secret);

            using var response = await cli.GetAsync("/api/deploy/deployments/dep-of-someone-else");

            Assert.Equal(status, (int)response.StatusCode);
        }
    }

    // ---- cookies, and the one place bearer is accepted -----------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task The_cookie_session_still_works_exactly_as_before()
    {
        var (api, url, seen) = await StartFakeDeployApiAsync();
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
        using var user = await host.CreateUserAsync("cookie-ok@example.com");

        using var response = await user.Http.GetAsync("/api/deploy/deployments");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("cookie-ok@example.com", Header(Assert.Single(seen), "X-Awid-Email"));
    }

    [PostgresFact]
    public async Task A_valid_cookie_does_not_rescue_an_invalid_bearer_token()
    {
        var (api, url, seen) = await StartFakeDeployApiAsync();
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
        using var user = await host.CreateUserAsync("both-bad@example.com");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/deploy/deployments");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "mt_nonsense_nonsense");

        using var response = await user.Http.SendAsync(request);   // the session cookie IS valid

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(seen);
    }

    [PostgresFact]
    public async Task A_valid_token_governs_even_next_to_another_users_cookie()
    {
        var (api, url, seen) = await StartFakeDeployApiAsync();
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
        using var carol = await host.CreateUserAsync("both-carol@example.com");
        using var dave = await host.CreateUserAsync("both-dave@example.com");
        var daveToken = await IssueTokenAsync(host, "both-dave@example.com");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/deploy/deployments");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", daveToken.Secret);

        using var response = await carol.Http.SendAsync(request);   // carol's cookie, dave's token

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(daveToken.UserId.ToString(), Header(Assert.Single(seen), "X-Awid-User-Id"));   // exactly one identity: the token's
    }

    [PostgresFact]
    public async Task Bearer_tokens_are_accepted_by_no_other_endpoint_than_the_deploy_proxy()
    {
        var (api, url, _) = await StartFakeDeployApiAsync();
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
        using var user = await host.CreateUserAsync("bearer-scope@example.com");
        var token = await IssueTokenAsync(host, "bearer-scope@example.com");
        using var cli = CliLike(host, token.Secret);

        foreach (var (method, path) in new[]
        {
            (HttpMethod.Get, "/api/tokens"), (HttpMethod.Get, "/api/me"), (HttpMethod.Post, "/api/auth/logout"),
            (HttpMethod.Post, "/api/tokens"), (HttpMethod.Post, "/api/account/password"), (HttpMethod.Get, "/api/projects"), (HttpMethod.Get, "/api/audit"),
            (HttpMethod.Post, "/api/device/ABCD-EFGH/approve"), (HttpMethod.Delete, "/api/tunnels/x"),
        })
        {
            using var request = new HttpRequestMessage(method, path);
            if (method != HttpMethod.Get) request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var response = await cli.SendAsync(request);
            Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
                $"{method} {path} answered {(int)response.StatusCode} to a bearer token: account endpoints must stay cookie-only");
        }
    }

    // ---- guessing is throttled ---------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Repeated_failed_attempts_from_one_address_are_refused_with_429_before_any_token_is_looked_up()
    {
        var (api, url, seen) = await StartFakeDeployApiAsync();
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
        using var user = await host.CreateUserAsync("bearer-throttle@example.com");
        var good = await IssueTokenAsync(host, "bearer-throttle@example.com");

        using var bad = CliLike(host, "mt_wrongwrong_wrong");
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < Awid.Gateway.ControlPlane.BearerFailureLimiter.PermitLimit + 5; i++)
            statuses.Add((await bad.GetAsync("/api/deploy/deployments")).StatusCode);

        Assert.Equal(Awid.Gateway.ControlPlane.BearerFailureLimiter.PermitLimit, statuses.Count(s => s == HttpStatusCode.Unauthorized));
        Assert.Equal(5, statuses.Count(s => s == HttpStatusCode.TooManyRequests));

        // Once over budget even a CORRECT token from that address waits (the budget protects the lookup itself) ...
        using var goodCli = CliLike(host, good.Secret);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await goodCli.GetAsync("/api/deploy/deployments")).StatusCode);
        Assert.Empty(seen);
    }

    [PostgresFact]
    public async Task Successful_requests_are_never_charged_to_the_failure_budget()
    {
        var (api, url, seen) = await StartFakeDeployApiAsync();
        await using var _a = api;
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
        using var user = await host.CreateUserAsync("bearer-heavy@example.com");
        var token = await IssueTokenAsync(host, "bearer-heavy@example.com");
        using var cli = CliLike(host, token.Secret);

        for (var i = 0; i < Awid.Gateway.ControlPlane.BearerFailureLimiter.PermitLimit * 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await cli.GetAsync("/api/deploy/deployments")).StatusCode);

        Assert.Equal(Awid.Gateway.ControlPlane.BearerFailureLimiter.PermitLimit * 3, seen.Count);
    }

    // ---- the real CLI, end to end ---------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task The_real_cli_signs_in_with_the_device_flow_and_deploys_through_the_gateway()
    {
        var configDir = Path.Combine(Path.GetTempPath(), "awid-tests-bearer-cli", Guid.NewGuid().ToString("N"));
        try
        {
            var (api, url, seen) = await StartFakeDeployApiAsync();
            await using var _a = api;
            var settings = GatewayWith(url);
            settings["ControlPlane:DevicePollInterval"] = "00:00:01";
            await using var host = await ControlPlaneHost.StartAsync(settings);
            using var browser = await host.CreateUserAsync("bearer-cli@example.com");
            var gateway = host.Gateway.BaseUri.GetLeftPart(UriPartial.Authority);

            bool OpenBrowser(Uri uri)
            {
                var code = Uri.UnescapeDataString(uri.Query.Split("code=")[1]);
                _ = Task.Run(async () => (await browser.Http.PostAsync($"/api/device/{code}/approve", null)).EnsureSuccessStatusCode());
                return true;
            }

            var loginOut = new StringWriter();
            var loginErr = new StringWriter();
            Assert.Equal(Awid.Cli.ExitCodes.Success, await new Awid.Cli.CliApp(loginOut, loginErr, new Awid.Cli.Configuration.CliSettings(configDir), OpenBrowser)
                .RunAsync(["login", "--gateway", gateway], CancellationToken.None));

            var output = new StringWriter();
            var error = new StringWriter();
            var cli = new Awid.Cli.CliApp(output, error, new Awid.Cli.Configuration.CliSettings(configDir), _ => false);

            var list = await cli.RunAsync(["deploy", "list", "--gateway", gateway], CancellationToken.None);
            var delete = await cli.RunAsync(["deploy", "delete", "dep-1", "--gateway", gateway], CancellationToken.None);

            Assert.True(list == Awid.Cli.ExitCodes.Success, output + error.ToString());
            Assert.True(delete == Awid.Cli.ExitCodes.Success, output + error.ToString());
            Assert.Equal(["GET", "DELETE"], seen.Select(u => u.Method).ToArray());
            Assert.All(seen, u => Assert.Equal("bearer-cli@example.com", Header(u, "X-Awid-Email")));
        }
        finally { if (Directory.Exists(configDir)) Directory.Delete(configDir, recursive: true); }
    }

    [PostgresFact]
    public async Task The_real_cli_tells_the_user_to_sign_in_again_when_the_token_is_rejected()
    {
        var configDir = Path.Combine(Path.GetTempPath(), "awid-tests-bearer-cli2", Guid.NewGuid().ToString("N"));
        try
        {
            var (api, url, _) = await StartFakeDeployApiAsync();
            await using var _a = api;
            await using var host = await ControlPlaneHost.StartAsync(GatewayWith(url));
            var gateway = host.Gateway.BaseUri.GetLeftPart(UriPartial.Authority);
            var output = new StringWriter();
            var error = new StringWriter();
            var env = new Dictionary<string, string> { ["AWID_TOKEN"] = "mt_wrongwrong_wrong" };
            var cli = new Awid.Cli.CliApp(output, error, new Awid.Cli.Configuration.CliSettings(configDir, n => env.GetValueOrDefault(n)), _ => false);

            var code = await cli.RunAsync(["deploy", "list", "--gateway", gateway], CancellationToken.None);

            Assert.Equal(Awid.Cli.ExitCodes.Error, code);
            Assert.Contains("awid login", error.ToString());
        }
        finally { if (Directory.Exists(configDir)) Directory.Delete(configDir, recursive: true); }
    }
}
