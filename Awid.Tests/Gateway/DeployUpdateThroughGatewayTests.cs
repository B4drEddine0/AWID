using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Awid.ControlPlane.Services;
using Awid.Gateway;
using Awid.Gateway.ControlPlane;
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
using Microsoft.Extensions.Options;

namespace Awid.Tests.Gateway;

/// <summary>
/// Stage 4: an in-place update (<c>PUT /api/deploy/deployments/{id}</c>) behind the REAL Gateway proxy (real session or CLI-token authentication, CSRF and email gates, a real
/// database for the audit trail) in front of a fake Deploy API that records everything it receives. The Gateway must authenticate, gate and rate-limit the update, forward
/// the owner's identity (never a forged one), hand the Deploy API's answer back unchanged, audit what it saw (and say "unconfirmed" - never "failed" - when it saw nothing),
/// and never repeat the request.
/// </summary>
public sealed class DeployUpdateThroughGatewayTests
{
    private const string ServiceSecret = "gw-update-secret";
    private const string Path1 = "/api/deploy/deployments/a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private const string Path2 = "/api/deploy/deployments/b1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";

    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static readonly object UpdateBody = new
    {
        name = "my-app", imageRef = "registry.example.com/u/app@sha256:" + new string('b', 64),
        port = 9090, memoryMb = 384, cpuCores = 0.5, diskMb = 1024, healthCheckPath = "/ready",
        envVars = new Dictionary<string, string> { ["MODE"] = "new" },
    };

    // ---- a Deploy API that records what the Gateway sends ----------------------------------------------------------------------------------

    private sealed record Call(string Method, string Path, Dictionary<string, string> Headers, string Body);

    private sealed class FakeDeploy : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public List<Call> Calls { get; } = [];
        public string Url { get; }

        /// <summary>The answer to the n-th (1-based) request; the default is a 200 with a small JSON body.</summary>
        public Func<int, Call, CancellationToken, Task<IResult>> Answer { get; set; } = (_, _, _) => Task.FromResult(Results.Json(new { deploymentId = "x", status = "starting" }));

        private FakeDeploy(WebApplication app, string url) { _app = app; Url = url; }

        public IEnumerable<Call> Puts => Snapshot().Where(c => c.Method == "PUT");

        public List<Call> Snapshot() { lock (Calls) return [.. Calls]; }

        public static async Task<FakeDeploy> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var app = builder.Build();
            FakeDeploy? self = null;
            var n = 0;
            app.Map("/api/deploy/{**rest}", async (HttpContext context) =>
            {
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                var call = new Call(context.Request.Method, context.Request.Path, context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase), await reader.ReadToEndAsync());
                int index;
                lock (self!.Calls) { self.Calls.Add(call); index = ++n; }
                return await self.Answer(index, call, context.RequestAborted);
            });
            await app.StartAsync();
            var url = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();
            self = new FakeDeploy(app, url);
            return self;
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    private static Dictionary<string, string?> GatewayWith(string deployApiUrl, string? updateTimeout = null, string? createTimeout = null)
    {
        var s = new Dictionary<string, string?>
        {
            ["Gateway:GatewayDeployServiceTokenSha256"] = Sha256(ServiceSecret),
            ["Gateway:GatewayDeployServiceSecret"] = ServiceSecret,
            ["Gateway:DeployApiUrl"] = deployApiUrl,
        };
        if (updateTimeout is not null) s["Gateway:DeployUpdateTimeout"] = updateTimeout;
        if (createTimeout is not null) s["Gateway:DeployCreateTimeout"] = createTimeout;
        return s;
    }

    private sealed record Audit(string Type, string? Detail, Guid? UserId);

    private static async Task<List<Audit>> AuditAsync(ControlPlaneHost host)
    {
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
        return await db.AuditEvents.AsNoTracking().Where(a => a.Type.StartsWith("deploy.")).OrderBy(a => a.CreatedAt).Select(a => new Audit(a.Type, a.Detail, a.UserId)).ToListAsync();
    }

    private static async Task<List<string>> AuditTypesAsync(ControlPlaneHost host) => (await AuditAsync(host)).Select(a => a.Type).ToList();

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await condition()) return;
            await Task.Delay(50);
        }
        Assert.True(await condition(), "the condition was not reached in time");
    }

    private static async Task<string> UserIdAsync(ApiClient user)
    {
        using var me = await user.Http.GetAsync("/api/me");
        return JsonDocument.Parse(await me.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient http, string path = Path1, object? body = null, CancellationToken ct = default) =>
        http.PutAsync(path, JsonContent.Create(body ?? UpdateBody), ct);

    private sealed record IssuedToken(string Secret, Guid UserId);

    private static async Task<IssuedToken> IssueTokenAsync(ControlPlaneHost host, string email)
    {
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
        var user = await db.Users.SingleAsync(u => u.Email == email.ToLowerInvariant());
        var created = await scope.ServiceProvider.GetRequiredService<AccessTokenService>().CreateAsync(
            user.Id, "update test", DateTimeOffset.UtcNow + TimeSpan.FromDays(1), null, CancellationToken.None);
        return new IssuedToken(created!.Secret, user.Id);
    }

    private static HttpClient CliLike(ControlPlaneHost host, string bearer, bool csrf = true)
    {
        var http = new HttpClient { BaseAddress = host.Gateway.BaseUri, Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (csrf) http.DefaultRequestHeaders.Add(ApiEndpoints.CsrfHeader, "1");
        return http;
    }

    // ---- authentication, gates, identity -------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task An_update_reaches_the_deploy_api_as_a_PUT_with_its_body_the_owners_identity_and_the_service_secret_and_the_answer_comes_back_unchanged()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync("upd-ok@example.com");
        var userId = await UserIdAsync(user);
        upstream.Answer = (_, _, _) => Task.FromResult(Results.Json(new { deploymentId = "a1", name = "my-app", status = "starting" }));

        using var response = await PutAsync(user.Http);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("my-app", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("name").GetString());
        var call = Assert.Single(upstream.Snapshot());
        Assert.Equal(("PUT", Path1), (call.Method, call.Path));
        Assert.Equal(userId, call.Headers["X-Awid-User-Id"]);
        Assert.Equal("upd-ok@example.com", call.Headers["X-Awid-Email"]);
        Assert.Equal("true", call.Headers["X-Awid-Email-Verified"]);
        Assert.Equal($"Bearer {ServiceSecret}", call.Headers["Authorization"]);                  // the Gateway's own credential
        Assert.StartsWith("application/json", call.Headers["Content-Type"]);
        Assert.False(call.Headers.ContainsKey("Cookie"));                                         // the user's credentials never leave the Gateway
        Assert.False(call.Headers.ContainsKey(ApiEndpoints.CsrfHeader));
        var sent = JsonDocument.Parse(call.Body).RootElement;
        Assert.Equal(("my-app", 9090, "/ready"), (sent.GetProperty("name").GetString(), sent.GetProperty("port").GetInt32(), sent.GetProperty("healthCheckPath").GetString()));
    }

    [PostgresFact]
    public async Task Identity_headers_supplied_by_the_client_are_replaced_by_the_owner_of_the_session_and_a_body_cannot_name_another_owner()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync("upd-forge@example.com");
        var userId = await UserIdAsync(user);
        user.Http.DefaultRequestHeaders.TryAddWithoutValidation("X-Awid-User-Id", "11111111-1111-1111-1111-111111111111");
        user.Http.DefaultRequestHeaders.TryAddWithoutValidation("X-Awid-Email", "attacker@evil.example");
        user.Http.DefaultRequestHeaders.TryAddWithoutValidation("X-Awid-Email-Verified", "false");

        using var response = await PutAsync(user.Http, body: new { name = "my-app", ownerId = "11111111-1111-1111-1111-111111111111", userId = "11111111-1111-1111-1111-111111111111" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var call = Assert.Single(upstream.Snapshot());
        Assert.Equal(userId, call.Headers["X-Awid-User-Id"]);                                     // identity is the Gateway's, from the session
        Assert.Equal("upd-forge@example.com", call.Headers["X-Awid-Email"]);
        Assert.Equal("true", call.Headers["X-Awid-Email-Verified"]);
        Assert.Equal($"Bearer {ServiceSecret}", call.Headers["Authorization"]);
    }

    [PostgresFact]
    public async Task Two_users_updating_are_each_forwarded_as_themselves()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var alice = await host.CreateUserAsync("upd-alice@example.com");
        using var bob = await host.CreateUserAsync("upd-bob@example.com");
        var aliceId = await UserIdAsync(alice);
        var bobId = await UserIdAsync(bob);

        await Task.WhenAll(PutAsync(alice.Http, Path1), PutAsync(bob.Http, Path1));            // both name the SAME deployment: whose it is is the Deploy API's business, the identity is theirs

        Assert.Equal(new[] { aliceId, bobId }.Order(), upstream.Snapshot().Select(c => c.Headers["X-Awid-User-Id"]).Order());
        Assert.Equal(new HashSet<Guid> { Guid.Parse(aliceId), Guid.Parse(bobId) }, (await AuditAsync(host)).Select(a => a.UserId!.Value).ToHashSet());
    }

    [PostgresFact]
    public async Task An_unauthenticated_update_is_401_and_never_forwarded_or_audited()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var anonymous = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        anonymous.DefaultRequestHeaders.Add(ApiEndpoints.CsrfHeader, "1");

        using var response = await PutAsync(anonymous);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(upstream.Snapshot());
        Assert.Empty(await AuditAsync(host));
    }

    [PostgresFact]
    public async Task An_update_without_the_csrf_header_is_403_even_with_a_valid_session_and_never_forwarded()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync("upd-csrf@example.com");
        using var noCsrf = new HttpClient(new HttpClientHandler { CookieContainer = user.Cookies, UseCookies = true }) { BaseAddress = host.Gateway.BaseUri };

        using var response = await PutAsync(noCsrf);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(upstream.Snapshot());
        Assert.Empty(await AuditAsync(host));
    }

    [PostgresFact]
    public async Task An_update_by_a_user_whose_email_is_not_verified_is_403_until_it_is_and_never_forwarded_before()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync("upd-unverified@example.com", verifyEmail: false);

        using var refused = await PutAsync(user.Http);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("EMAIL_NOT_VERIFIED", await refused.Content.ReadAsStringAsync());
        Assert.Empty(upstream.Snapshot());

        await host.VerifyEmailAsync("upd-unverified@example.com");                                // no new login needed
        using var allowed = await PutAsync(user.Http);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Single(upstream.Snapshot());
    }

    [PostgresFact]
    public async Task A_cli_token_updates_as_its_owner_and_a_token_of_one_user_never_speaks_for_another()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var alice = await host.CreateUserAsync("upd-tok-alice@example.com");
        using var bob = await host.CreateUserAsync("upd-tok-bob@example.com");
        var aliceToken = await IssueTokenAsync(host, "upd-tok-alice@example.com");
        var bobToken = await IssueTokenAsync(host, "upd-tok-bob@example.com");

        using (var a = CliLike(host, aliceToken.Secret))
        {
            a.DefaultRequestHeaders.TryAddWithoutValidation("X-Awid-User-Id", bobToken.UserId.ToString());   // a forged identity next to alice's token
            using var response = await PutAsync(a);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        using (var b = CliLike(host, bobToken.Secret)) Assert.Equal(HttpStatusCode.OK, (await PutAsync(b)).StatusCode);

        var seen = upstream.Snapshot();
        Assert.Equal([aliceToken.UserId.ToString(), bobToken.UserId.ToString()], seen.Select(c => c.Headers["X-Awid-User-Id"]).ToArray());
        Assert.All(seen, c => Assert.Equal($"Bearer {ServiceSecret}", c.Headers["Authorization"]));
        Assert.DoesNotContain(aliceToken.Secret, string.Join(' ', seen.SelectMany(c => c.Headers.Values)));   // the user's token never reaches the Deploy API
    }

    [PostgresFact]
    public async Task A_cli_update_without_csrf_or_with_an_invalid_token_is_refused_before_anything_is_forwarded()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync("upd-tok-bad@example.com");
        var token = await IssueTokenAsync(host, "upd-tok-bad@example.com");

        using (var noCsrf = CliLike(host, token.Secret, csrf: false)) Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(noCsrf)).StatusCode);
        using (var wrong = CliLike(host, "awid_not_a_token")) Assert.Equal(HttpStatusCode.Unauthorized, (await PutAsync(wrong)).StatusCode);
        using (var validCookieInvalidToken = CliLike(host, "awid_not_a_token"))
        {
            // A valid session cookie next to an invalid token must not rescue the request.
            var cookieHeader = user.Cookies.GetCookieHeader(host.Gateway.BaseUri);
            validCookieInvalidToken.DefaultRequestHeaders.Add("Cookie", cookieHeader);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PutAsync(validCookieInvalidToken)).StatusCode);
        }

        Assert.Empty(upstream.Snapshot());
        Assert.Empty(await AuditAsync(host));
    }

    [PostgresFact]
    public async Task A_body_over_one_megabyte_is_413_and_never_forwarded_or_audited()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync("upd-big@example.com");
        using var content = new StringContent(new string('x', 1024 * 1024 + 10), Encoding.UTF8, "application/json");

        using var response = await user.Http.PutAsync(Path1, content);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(upstream.Snapshot());
        Assert.Empty(await AuditAsync(host));
    }

    // ---- what the Deploy API answers reaches the caller as it is ----------------------------------------------------------------------------

    [PostgresTheory]
    [InlineData(400)]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(422)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    public async Task The_status_body_and_headers_of_every_answer_reach_the_caller_unchanged(int status)
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync($"upd-pass-{status}@example.com");
        upstream.Answer = (_, _, _) => Task.FromResult<IResult>(new HeaderResult(status, "{\"title\":\"Update refused\",\"detail\":\"previous version was restored\"}"));

        using var response = await PutAsync(user.Http);

        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("previous version was restored", await response.Content.ReadAsStringAsync());
        Assert.Equal("7", response.Headers.GetValues("Retry-After").Single());
        Assert.Equal("kept", response.Headers.GetValues("X-Update-Note").Single());
        Assert.Single(upstream.Snapshot());                                                      // never repeated
    }

    private sealed class HeaderResult(int status, string json) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = status;
            httpContext.Response.ContentType = "application/problem+json";
            httpContext.Response.Headers["Retry-After"] = "7";
            httpContext.Response.Headers["X-Update-Note"] = "kept";
            await httpContext.Response.WriteAsync(json);
        }
    }

    // ---- audit --------------------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task A_successful_update_is_audited_as_updated_with_the_path_the_status_and_the_user()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync("upd-audit@example.com");
        var userId = Guid.Parse(await UserIdAsync(user));

        using var response = await PutAsync(user.Http);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var audit = Assert.Single(await AuditAsync(host));
        Assert.Equal(AuditTypes.DeployUpdated, audit.Type);
        Assert.Equal($"{Path1} status=200", audit.Detail);
        Assert.Equal(userId, audit.UserId);
    }

    [PostgresTheory]
    [InlineData(409)]
    [InlineData(422)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    public async Task A_refused_or_failed_update_is_audited_as_failed_with_its_status(int status)
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync($"upd-auditfail-{status}@example.com");
        upstream.Answer = (_, _, _) => Task.FromResult(Results.Problem("no", statusCode: status));

        using var response = await PutAsync(user.Http);

        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        var audit = Assert.Single(await AuditAsync(host));
        Assert.Equal(AuditTypes.DeployUpdateFailed, audit.Type);
        Assert.Equal($"{Path1} status={status}", audit.Detail);
    }

    [PostgresTheory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    public async Task An_update_the_deploy_api_rejected_on_its_face_is_not_audited(int status)
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync($"upd-auditnone-{status}@example.com");
        upstream.Answer = (_, _, _) => Task.FromResult(Results.Problem("no", statusCode: status));

        using var response = await PutAsync(user.Http);

        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        Assert.Empty(await AuditAsync(host));
    }

    [PostgresFact]
    public async Task Only_updates_of_a_deployment_are_audited_as_updates_not_other_puts_or_other_paths()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync("upd-paths@example.com");

        await PutAsync(user.Http, "/api/deploy/deployments");                                      // the collection
        await PutAsync(user.Http, Path1 + "/logs");                                                // a sub-resource
        await PutAsync(user.Http, "/api/deploy/other");

        Assert.Equal(3, upstream.Snapshot().Count);                                               // forwarded as before ...
        Assert.Empty(await AuditAsync(host));                                                      // ... but they are not updates
    }

    [Theory]
    [InlineData("/api/deploy/deployments/abc", true)]
    [InlineData("/api/deploy/deployments/abc/", true)]
    [InlineData("/API/Deploy/Deployments/abc", true)]
    [InlineData("/api/deploy/deployments", false)]
    [InlineData("/api/deploy/deployments/", false)]
    [InlineData("/api/deploy/deployments/abc/logs", false)]
    [InlineData("/api/deploy/deploymentsabc", false)]
    [InlineData("/api/deploy/other/abc", false)]
    public void Only_a_single_segment_below_the_collection_is_an_update_path(string path, bool expected) =>
        Assert.Equal(expected, DeployProxy.IsDeploymentItemPath(new PathString(path)));

    // ---- the proxy timeout and updates that outlast it ----------------------------------------------------------------------------------------

    [Fact]
    public void An_update_gets_its_own_timeout_and_everything_else_keeps_the_old_ones()
    {
        var options = new GatewayOptions { DeployUpdateTimeout = TimeSpan.FromSeconds(70), DeployCreateTimeout = TimeSpan.FromSeconds(80) };

        Assert.Equal(TimeSpan.FromSeconds(70), DeployProxy.TimeoutFor(streaming: false, update: true, options));
        Assert.Equal(TimeSpan.FromSeconds(80), DeployProxy.TimeoutFor(streaming: false, update: false, options, create: true));
        Assert.Equal(TimeSpan.FromSeconds(30), DeployProxy.TimeoutFor(streaming: false, update: false, options));   // delete, status, list
        Assert.Equal(TimeSpan.FromMinutes(30), DeployProxy.TimeoutFor(streaming: true, update: false, options));    // log tails
        Assert.Equal(TimeSpan.FromSeconds(90), new GatewayOptions().DeployUpdateTimeout);                           // the defaults
        Assert.Equal(TimeSpan.FromSeconds(90), new GatewayOptions().DeployCreateTimeout);
    }

    [Theory]
    [InlineData("00:00:00", false)]
    [InlineData("00:11:00", false)]
    [InlineData("00:00:01", true)]
    [InlineData("00:02:00", true)]
    [InlineData("00:10:00", true)]
    public async Task The_update_timeout_must_be_between_one_second_and_ten_minutes(string value, bool starts)
    {
        var overrides = new Dictionary<string, string?> { ["Gateway:DeployUpdateTimeout"] = value };
        if (starts)
        {
            await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings(overrides));
            return;
        }
        var e = await Assert.ThrowsAsync<OptionsValidationException>(() => GatewayHost.StartAsync(TestTokens.GatewaySettings(overrides)));
        Assert.Contains("Gateway:DeployUpdateTimeout", e.Message);
    }

    [Theory]
    [InlineData("00:00:00", false)]
    [InlineData("00:11:00", false)]
    [InlineData("-00:00:05", false)]
    [InlineData("00:00:01", true)]
    [InlineData("00:01:30", true)]
    [InlineData("00:10:00", true)]
    public async Task The_create_timeout_must_be_between_one_second_and_ten_minutes(string value, bool starts)
    {
        var overrides = new Dictionary<string, string?> { ["Gateway:DeployCreateTimeout"] = value };
        if (starts)
        {
            await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings(overrides));
            return;
        }
        var e = await Assert.ThrowsAsync<OptionsValidationException>(() => GatewayHost.StartAsync(TestTokens.GatewaySettings(overrides)));
        Assert.Contains("Gateway:DeployCreateTimeout", e.Message);
    }

    [PostgresFact]
    public async Task An_update_that_takes_longer_than_the_timeout_is_a_504_that_says_the_outcome_is_unknown_and_is_audited_as_unconfirmed_never_as_failed_and_is_not_repeated()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url, updateTimeout: "00:00:01"));
        using var user = await host.CreateUserAsync("upd-slow@example.com");
        upstream.Answer = async (_, _, ct) => { await Task.Delay(TimeSpan.FromSeconds(10), ct); return Results.Json(new { }); };

        using var response = await PutAsync(user.Http);

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("unknown", body.GetProperty("outcome").GetString());
        Assert.Contains("status", body.GetProperty("detail").GetString());                         // points the caller at the deployment's status
        Assert.Equal("15", response.Headers.GetValues("Retry-After").Single());
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        var audit = Assert.Single(await AuditAsync(host));
        Assert.Equal(AuditTypes.DeployUpdateUnconfirmed, audit.Type);
        Assert.Equal($"{Path1} timeout", audit.Detail);
        Assert.Single(upstream.Snapshot());                                                      // sent once, never again
    }

    [PostgresFact]
    public async Task A_create_has_its_own_timeout_independent_of_the_update_one_and_the_Gateway_does_not_repeat_it()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url, updateTimeout: "00:00:10", createTimeout: "00:00:01"));
        using var user = await host.CreateUserAsync("create-slow@example.com");
        upstream.Answer = async (_, _, ct) => { await Task.Delay(TimeSpan.FromSeconds(3), ct); return Results.Json(new { }); };

        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var create = await user.Http.PostAsync("/api/deploy/deployments", JsonContent.Create(new { }));
        var createdAfter = watch.Elapsed;
        using var update = await PutAsync(user.Http);                                    // 3 s upstream, 10 s update limit: answered

        Assert.Equal(HttpStatusCode.GatewayTimeout, create.StatusCode);                  // stopped waiting at ITS limit (1 s), not at the update's (10 s) or the old fixed 30 s
        Assert.True(createdAfter < TimeSpan.FromSeconds(2.9), $"the create waited {createdAfter}");
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Equal(1, upstream.Snapshot().Count(c => c.Method == "POST"));             // sent once, never again
    }

    [PostgresFact]
    public async Task An_update_within_the_timeout_that_outlasts_the_old_30_second_style_default_is_simply_answered()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url, updateTimeout: "00:00:10"));
        using var user = await host.CreateUserAsync("upd-medium@example.com");
        upstream.Answer = async (_, _, ct) => { await Task.Delay(TimeSpan.FromSeconds(2), ct); return Results.Json(new { status = "starting" }); };

        using var response = await PutAsync(user.Http);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([AuditTypes.DeployUpdated], await AuditTypesAsync(host));
    }

    [PostgresFact]
    public async Task A_deploy_api_that_cannot_be_reached_is_a_503_that_does_not_claim_the_update_failed_and_is_audited_as_unconfirmed()
    {
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith("http://127.0.0.1:19997"));
        using var user = await host.CreateUserAsync("upd-down@example.com");

        using var response = await PutAsync(user.Http);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("unknown", body.GetProperty("outcome").GetString());
        Assert.Equal("30", response.Headers.GetValues("Retry-After").Single());
        var audit = Assert.Single(await AuditAsync(host));
        Assert.Equal((AuditTypes.DeployUpdateUnconfirmed, $"{Path1} upstream_unreachable"), (audit.Type, audit.Detail));
    }

    [PostgresFact]
    public async Task A_caller_that_goes_away_during_an_update_leaves_an_unconfirmed_audit_entry_and_the_request_is_not_repeated()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync("upd-gone@example.com");
        var arrived = new TaskCompletionSource();
        upstream.Answer = async (_, _, ct) => { arrived.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return Results.Json(new { }); };
        using var cts = new CancellationTokenSource();

        var request = PutAsync(user.Http, ct: cts.Token);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        await UntilAsync(async () => (await AuditTypesAsync(host)).Count == 1);
        var audit = Assert.Single(await AuditAsync(host));
        Assert.Equal((AuditTypes.DeployUpdateUnconfirmed, $"{Path1} client_disconnected"), (audit.Type, audit.Detail));
        Assert.Single(upstream.Snapshot());
    }

    // ---- rate limiting --------------------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task The_sixth_update_in_a_minute_is_429_with_retry_after_is_not_forwarded_or_audited_and_the_budget_is_per_user_and_not_per_deployment()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync("upd-rate@example.com");
        using var other = await host.CreateUserAsync("upd-rate-other@example.com");

        for (var i = 0; i < DeployRateLimiter.PermitsPerMinute; i++)
            Assert.Equal(HttpStatusCode.OK, (await PutAsync(user.Http, i % 2 == 0 ? Path1 : Path2)).StatusCode);   // two deployments share the budget

        using var limited = await PutAsync(user.Http, Path1);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("60", limited.Headers.GetValues("Retry-After").Single());
        Assert.Contains("rate limit", await limited.Content.ReadAsStringAsync());
        Assert.Equal(5, upstream.Snapshot().Count);                                              // the sixth never reached the Deploy API
        Assert.Equal(5, (await AuditTypesAsync(host)).Count(t => t == AuditTypes.DeployUpdated));
        Assert.Equal(5, (await AuditAsync(host)).Count);                                          // ... and the refusal is not an audit entry (it did nothing)

        // Reads are not limited; another user has their own budget.
        Assert.Equal(HttpStatusCode.OK, (await user.Http.GetAsync("/api/deploy/deployments")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(other.Http)).StatusCode);
    }

    [PostgresFact]
    public async Task Updates_and_creates_have_separate_budgets()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync("upd-sep@example.com");

        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.OK, (await PutAsync(user.Http)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PutAsync(user.Http)).StatusCode);

        // A user who has used up the updates can still create ...
        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.OK, (await user.Http.PostAsync("/api/deploy/deployments", JsonContent.Create(new { }))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await user.Http.PostAsync("/api/deploy/deployments", JsonContent.Create(new { }))).StatusCode);

        // ... and the other way round: the creates did not take an update permit (the updates were already empty, so look at a fresh user).
        using var fresh = await host.CreateUserAsync("upd-sep2@example.com");
        for (var i = 0; i < 5; i++) await fresh.Http.PostAsync("/api/deploy/deployments", JsonContent.Create(new { }));
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(fresh.Http)).StatusCode);
    }

    [PostgresFact]
    public async Task Requests_refused_at_an_earlier_gate_cost_no_update_budget()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync("upd-cheap@example.com");
        using var noCsrf = new HttpClient(new HttpClientHandler { CookieContainer = user.Cookies, UseCookies = true }) { BaseAddress = host.Gateway.BaseUri };

        for (var i = 0; i < 10; i++) Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(noCsrf)).StatusCode);   // CSRF gate first
        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.OK, (await PutAsync(user.Http)).StatusCode);          // the full budget is still there
    }

    [PostgresFact]
    public async Task Concurrent_updates_from_one_user_are_limited_exactly_the_budget_gets_through()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync("upd-burst@example.com");

        var responses = await Task.WhenAll(Enumerable.Range(0, 14).Select(_ => PutAsync(user.Http)));

        Assert.Equal(DeployRateLimiter.PermitsPerMinute, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(14 - DeployRateLimiter.PermitsPerMinute, responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
        Assert.Equal(DeployRateLimiter.PermitsPerMinute, upstream.Snapshot().Count);
        Assert.Equal(DeployRateLimiter.PermitsPerMinute, (await AuditAsync(host)).Count);
    }

    // ---- concurrent and repeated updates ------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Concurrent_updates_of_one_deployment_get_the_deploy_apis_answers_one_200_and_the_rest_409_each_audited_as_what_it_was()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync("upd-concurrent@example.com");
        var gate = new TaskCompletionSource();
        // As the real Deploy API: one update runs, the others are refused at once while it does.
        upstream.Answer = async (n, _, _) =>
        {
            if (n == 1) { await gate.Task; return Results.Json(new { status = "starting" }); }
            return Results.Problem("Another update of this deployment is still in progress.", statusCode: 409);
        };

        var first = PutAsync(user.Http);
        await UntilAsync(() => Task.FromResult(upstream.Snapshot().Count == 1));
        var others = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => PutAsync(user.Http)));
        Assert.All(others, r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        gate.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);

        Assert.Equal(5, upstream.Snapshot().Count);                                              // every request forwarded exactly once
        var types = await AuditTypesAsync(host);
        Assert.Equal(1, types.Count(t => t == AuditTypes.DeployUpdated));
        Assert.Equal(4, types.Count(t => t == AuditTypes.DeployUpdateFailed));
        Assert.All((await AuditAsync(host)).Where(a => a.Type == AuditTypes.DeployUpdateFailed), a => Assert.Equal($"{Path1} status=409", a.Detail));
    }

    [PostgresFact]
    public async Task Repeated_identical_updates_are_each_forwarded_and_audited_the_gateway_neither_caches_nor_deduplicates_nor_retries()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync("upd-repeat@example.com");
        upstream.Answer = (n, _, _) => Task.FromResult(n == 2 ? Results.Problem("restored", statusCode: 502) : Results.Json(new { status = "starting" }));

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++) statuses.Add((await PutAsync(user.Http)).StatusCode);

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.BadGateway, HttpStatusCode.OK, HttpStatusCode.OK], statuses);   // a 502 is handed back, not retried
        Assert.Equal(4, upstream.Snapshot().Count);
        Assert.Equal([AuditTypes.DeployUpdated, AuditTypes.DeployUpdateFailed, AuditTypes.DeployUpdated, AuditTypes.DeployUpdated], await AuditTypesAsync(host));
    }

    [PostgresFact]
    public async Task Creates_and_deletes_are_audited_exactly_as_before()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(GatewayWith(upstream.Url));
        using var user = await host.CreateUserAsync("upd-regress@example.com");
        upstream.Answer = (_, call, _) => Task.FromResult(call.Method switch
        {
            "POST" => Results.Json(new { deploymentId = "x" }, statusCode: 201),
            "DELETE" => Results.NoContent(),
            _ => Results.Problem("no", statusCode: 503),
        });

        Assert.Equal(HttpStatusCode.Created, (await user.Http.PostAsync("/api/deploy/deployments", JsonContent.Create(new { }))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await user.Http.DeleteAsync(Path1)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await user.Http.GetAsync("/api/deploy/deployments")).StatusCode);

        Assert.Equal([AuditTypes.DeployCreated, AuditTypes.DeployDeleted], await AuditTypesAsync(host));
    }
}
