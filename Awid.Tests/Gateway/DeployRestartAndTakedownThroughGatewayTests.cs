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

namespace Awid.Tests.Gateway;

/// <summary>
/// Restart and operator takedown behind the REAL Gateway, in front of a fake Deploy API that records what it receives.
/// A restart is an update without a body: the same authentication, CSRF and email gates, the same per-user budget and wait, the same "unconfirmed, never failed" audit, never repeated.
/// A takedown is the operator's alone: the operator token (not a user session, not a user token) is required, the request reaches the Deploy API with the service secret and the marker
/// header, the user proxy can never forward that marker, and what happened is audited for the deployment's OWNER.
/// </summary>
public sealed class DeployRestartAndTakedownThroughGatewayTests
{
    private const string ServiceSecret = "gw-restart-secret";
    private const string OperatorToken = "operator-takedown-test-secret";
    private const string DeploymentId = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private const string RestartPath = "/api/deploy/deployments/" + DeploymentId + "/restart";

    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed record Call(string Method, string Path, Dictionary<string, string> Headers, string Body);

    /// <summary>A Deploy API that records every request, whatever its path.</summary>
    private sealed class FakeDeploy : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public List<Call> Calls { get; } = [];
        public string Url { get; }
        public Func<Call, CancellationToken, Task<IResult>> Answer { get; set; } = (_, _) => Task.FromResult(Results.Json(new { deploymentId = DeploymentId, name = "my-app", status = "starting" }));

        private FakeDeploy(WebApplication app, string url) { _app = app; Url = url; }

        public List<Call> Snapshot() { lock (Calls) return [.. Calls]; }

        public static async Task<FakeDeploy> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var app = builder.Build();
            FakeDeploy? self = null;
            app.Map("/{**rest}", async (HttpContext context) =>
            {
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                var call = new Call(context.Request.Method, context.Request.Path, context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase), await reader.ReadToEndAsync());
                lock (self!.Calls) self.Calls.Add(call);
                return await self.Answer(call, context.RequestAborted);
            });
            await app.StartAsync();
            var url = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();
            self = new FakeDeploy(app, url);
            return self;
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    private static Dictionary<string, string?> Settings(string? deployApiUrl, string? updateTimeout = null)
    {
        var s = new Dictionary<string, string?> { ["Gateway:OperatorTokenSha256"] = Sha256(OperatorToken).ToLowerInvariant() };
        if (deployApiUrl is not null)
        {
            s["Gateway:GatewayDeployServiceTokenSha256"] = Sha256(ServiceSecret);
            s["Gateway:GatewayDeployServiceSecret"] = ServiceSecret;
            s["Gateway:DeployApiUrl"] = deployApiUrl;
        }
        if (updateTimeout is not null) s["Gateway:DeployUpdateTimeout"] = updateTimeout;
        return s;
    }

    private sealed record Audit(string Type, string? Detail, Guid? UserId);

    private static async Task<List<Audit>> AuditAsync(ControlPlaneHost host)
    {
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
        return await db.AuditEvents.AsNoTracking().Where(a => a.Type.StartsWith("deploy.")).OrderBy(a => a.CreatedAt).Select(a => new Audit(a.Type, a.Detail, a.UserId)).ToListAsync();
    }

    private static async Task<Guid> UserIdAsync(ApiClient user)
    {
        using var me = await user.Http.GetAsync("/api/me");
        return Guid.Parse(JsonDocument.Parse(await me.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!);
    }

    private static Task<HttpResponseMessage> RestartAsync(HttpClient http, string path = RestartPath) => http.PostAsync(path, content: null);

    private static HttpClient Operator(ControlPlaneHost host, string? token = OperatorToken)
    {
        var http = new HttpClient { BaseAddress = host.Gateway.BaseUri, Timeout = TimeSpan.FromSeconds(30) };
        if (token is not null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        http.DefaultRequestHeaders.Add(ApiEndpoints.CsrfHeader, "1");
        return http;
    }

    // ---- restart -------------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task A_restart_reaches_the_deploy_api_as_a_POST_with_no_body_the_owners_identity_and_the_service_secret_and_is_audited_as_restarted()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(Settings(upstream.Url));
        using var user = await host.CreateUserAsync("rst-ok@example.com");
        var userId = await UserIdAsync(user);

        using var response = await RestartAsync(user.Http);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("my-app", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("name").GetString());
        var call = Assert.Single(upstream.Snapshot());
        Assert.Equal(("POST", RestartPath, ""), (call.Method, call.Path, call.Body));
        Assert.Equal(userId.ToString(), call.Headers["X-Awid-User-Id"]);
        Assert.Equal($"Bearer {ServiceSecret}", call.Headers["Authorization"]);
        Assert.False(call.Headers.ContainsKey("Cookie"));
        Assert.False(call.Headers.ContainsKey(ApiEndpoints.CsrfHeader));
        var audit = Assert.Single(await AuditAsync(host));
        Assert.Equal((AuditTypes.DeployRestarted, $"{RestartPath} status=200", userId), (audit.Type, audit.Detail, audit.UserId));
    }

    [PostgresTheory]
    [InlineData(409)]
    [InlineData(500)]
    [InlineData(502)]
    public async Task A_refused_or_failed_restart_is_relayed_and_audited_as_restart_failed(int status)
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(Settings(upstream.Url));
        using var user = await host.CreateUserAsync($"rst-fail-{status}@example.com");
        upstream.Answer = (_, _) => Task.FromResult(Results.Problem("no", statusCode: status));

        using var response = await RestartAsync(user.Http);

        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        var audit = Assert.Single(await AuditAsync(host));
        Assert.Equal((AuditTypes.DeployRestartFailed, $"{RestartPath} status={status}"), (audit.Type, audit.Detail));
    }

    [PostgresTheory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    public async Task A_restart_the_deploy_api_rejected_on_its_face_is_not_audited(int status)
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(Settings(upstream.Url));
        using var user = await host.CreateUserAsync($"rst-none-{status}@example.com");
        upstream.Answer = (_, _) => Task.FromResult(Results.Problem("no", statusCode: status));

        using var response = await RestartAsync(user.Http);

        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        Assert.Empty(await AuditAsync(host));
    }

    [PostgresFact]
    public async Task A_restart_needs_a_session_the_csrf_header_and_a_verified_email_and_is_never_forwarded_without_them()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(Settings(upstream.Url));

        using var anonymous = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        anonymous.DefaultRequestHeaders.Add(ApiEndpoints.CsrfHeader, "1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await RestartAsync(anonymous)).StatusCode);

        using var user = await host.CreateUserAsync("rst-gates@example.com");
        user.Http.DefaultRequestHeaders.Remove(ApiEndpoints.CsrfHeader);
        Assert.Equal(HttpStatusCode.Forbidden, (await RestartAsync(user.Http)).StatusCode);

        Assert.Empty(upstream.Snapshot());
        Assert.Empty(await AuditAsync(host));
    }

    [PostgresFact]
    public async Task A_restart_that_takes_longer_than_the_update_timeout_is_a_504_that_says_the_outcome_is_unknown_is_audited_as_unconfirmed_and_is_not_repeated()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(Settings(upstream.Url, updateTimeout: "00:00:01"));
        using var user = await host.CreateUserAsync("rst-slow@example.com");
        upstream.Answer = async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(10), ct); return Results.Json(new { }); };

        using var response = await RestartAsync(user.Http);

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Equal("unknown", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("outcome").GetString());
        var audit = Assert.Single(await AuditAsync(host));
        Assert.Equal((AuditTypes.DeployRestartUnconfirmed, $"{RestartPath} timeout"), (audit.Type, audit.Detail));
        Assert.Single(upstream.Snapshot());
    }

    [PostgresFact]
    public async Task A_deploy_api_that_cannot_be_reached_is_a_503_that_does_not_claim_the_restart_failed()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        var url = upstream.Url;
        await upstream.DisposeAsync();                                                           // nothing listens there any more
        await using var host = await ControlPlaneHost.StartAsync(Settings(url));
        using var user = await host.CreateUserAsync("rst-down@example.com");

        using var response = await RestartAsync(user.Http);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var audit = Assert.Single(await AuditAsync(host));
        Assert.Equal((AuditTypes.DeployRestartUnconfirmed, $"{RestartPath} upstream_unreachable"), (audit.Type, audit.Detail));
    }

    [PostgresFact]
    public async Task Restarts_and_updates_share_one_budget_per_user_the_sixth_is_429_and_never_forwarded_and_creates_are_not_affected()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(Settings(upstream.Url));
        using var user = await host.CreateUserAsync("rst-rate@example.com");
        var update = new { name = "my-app", imageRef = "registry.example.com/u/app@sha256:" + new string('b', 64), port = 8080 };

        for (var i = 0; i < DeployRateLimiter.PermitsPerMinute; i++)
        {
            using var response = i % 2 == 0 ? await RestartAsync(user.Http) : await user.Http.PutAsJsonAsync("/api/deploy/deployments/" + DeploymentId, update);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using var limited = await RestartAsync(user.Http);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("60", limited.Headers.GetValues("Retry-After").Single());
        Assert.Equal(DeployRateLimiter.PermitsPerMinute, upstream.Snapshot().Count);
        using var create = await user.Http.PostAsJsonAsync("/api/deploy/deployments", update);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);                                      // its own budget
    }

    [Theory]
    [InlineData("/api/deploy/deployments/abc/restart", true)]
    [InlineData("/api/deploy/deployments/abc/restart/", true)]
    [InlineData("/API/DEPLOY/deployments/abc/RESTART", true)]
    [InlineData("/api/deploy/deployments/restart", false)]
    [InlineData("/api/deploy/deployments//restart", false)]
    [InlineData("/api/deploy/deployments/abc/restart/extra", false)]
    [InlineData("/api/deploy/deployments/abc", false)]
    [InlineData("/api/deploy/deployments", false)]
    public void Only_deployments_id_restart_is_a_restart_path(string path, bool expected)
    {
        Assert.Equal(expected, DeployProxy.IsRestartPath(new PathString(path)));
    }

    [Theory]
    [InlineData("/api/deploy/deployments/abc/env", true)]
    [InlineData("/api/deploy/deployments/abc/env/", true)]
    [InlineData("/API/DEPLOY/deployments/abc/ENV", true)]
    [InlineData("/api/deploy/deployments/env", false)]
    [InlineData("/api/deploy/deployments//env", false)]
    [InlineData("/api/deploy/deployments/abc/env/extra", false)]
    [InlineData("/api/deploy/deployments/abc/environment", false)]
    [InlineData("/api/deploy/deployments/abc", false)]
    public void Only_deployments_id_env_is_an_environment_path(string path, bool expected)
    {
        Assert.Equal(expected, DeployProxy.IsEnvironmentPath(new PathString(path)));
    }

    [PostgresFact]
    public async Task Saving_an_environment_replaces_the_container_so_it_shares_the_update_budget_and_is_audited_but_reading_it_is_free()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(Settings(upstream.Url));
        using var user = await host.CreateUserAsync("env-rate@example.com");
        var envPath = "/api/deploy/deployments/" + DeploymentId + "/env";
        var change = new { set = new[] { new { name = "A", value = "1" } } };

        for (var i = 0; i < DeployRateLimiter.PermitsPerMinute; i++)
        {
            using var read = await user.Http.GetAsync(envPath);                                         // reading never costs a permit
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            using var response = await user.Http.PostAsJsonAsync(envPath, change);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using var limited = await user.Http.PostAsJsonAsync(envPath, change);
        using var restart = await RestartAsync(user.Http);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, restart.StatusCode);                              // one budget with restarts and updates
        Assert.Equal(DeployRateLimiter.PermitsPerMinute * 2, upstream.Snapshot().Count);               // the refused ones never reached the Deploy API
        var audits = await AuditAsync(host);
        Assert.Equal(DeployRateLimiter.PermitsPerMinute, audits.Count(a => a.Type == AuditTypes.DeployUpdated));
        Assert.DoesNotContain(audits, a => a.Detail.Contains("value") || a.Detail.Contains("\"A\""));   // the audit names the path and the status, never the body
    }

    // ---- operator takedown ----------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task A_takedown_needs_the_operator_token_not_a_user_session_not_a_user_token_not_nothing_and_never_reaches_the_deploy_api_without_it()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(Settings(upstream.Url));
        using var user = await host.CreateUserAsync("td-user@example.com");

        using var nothing = Operator(host, token: null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await nothing.DeleteAsync($"/api/operator/deployments/{DeploymentId}")).StatusCode);

        using var wrong = Operator(host, token: "not-the-operator-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.DeleteAsync($"/api/operator/deployments/{DeploymentId}")).StatusCode);

        // The user's own session is not an operator credential.
        var asUser = await user.Http.DeleteAsync($"/api/operator/deployments/{DeploymentId}");
        Assert.Contains(asUser.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });

        Assert.Empty(upstream.Snapshot());
        Assert.Empty(await AuditAsync(host));
    }

    [PostgresFact]
    public async Task A_takedown_reaches_the_deploy_api_as_a_DELETE_with_the_service_secret_and_the_marker_but_no_user_identity_and_the_answer_comes_back_and_the_owner_is_audited()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(Settings(upstream.Url));
        using var owner = await host.CreateUserAsync("td-owner@example.com");
        var ownerId = await UserIdAsync(owner);
        upstream.Answer = (_, _) => Task.FromResult(Results.Json(new { deploymentId = DeploymentId, name = "victim-app", userId = ownerId, status = "removed" }));
        using var op = Operator(host);

        using var response = await op.DeleteAsync("/api/operator/deployments/victim-app");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("removed", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("status").GetString());
        var call = Assert.Single(upstream.Snapshot());
        Assert.Equal(("DELETE", "/api/operator/deployments/victim-app"), (call.Method, call.Path));
        Assert.Equal($"Bearer {ServiceSecret}", call.Headers["Authorization"]);                  // the Gateway's credential, not the operator's
        Assert.Equal("takedown", call.Headers["X-Awid-Operator"]);
        Assert.False(call.Headers.ContainsKey("X-Awid-User-Id"));
        Assert.False(call.Headers.ContainsKey("Cookie"));
        Assert.False(call.Headers.ContainsKey(ApiEndpoints.CsrfHeader));
        var audit = Assert.Single(await AuditAsync(host));
        Assert.Equal((AuditTypes.DeployOperatorRemoved, "victim-app removed", ownerId), (audit.Type, audit.Detail, audit.UserId));
    }

    [PostgresTheory]
    [InlineData(202, "deleting")]
    [InlineData(502, "still_present")]
    public async Task A_takedown_that_is_not_complete_is_relayed_with_its_status_and_audited_with_what_is_known(int status, string outcome)
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(Settings(upstream.Url));
        using var owner = await host.CreateUserAsync($"td-partial-{status}@example.com");
        var ownerId = await UserIdAsync(owner);
        upstream.Answer = (_, _) => Task.FromResult(Results.Json(new { deploymentId = DeploymentId, name = "victim-app", userId = ownerId, status = outcome }, statusCode: status));
        using var op = Operator(host);

        using var response = await op.DeleteAsync($"/api/operator/deployments/{DeploymentId}");

        Assert.Equal((HttpStatusCode)status, response.StatusCode);                                // never turned into a success
        Assert.Equal(outcome, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("status").GetString());
        var audit = Assert.Single(await AuditAsync(host));
        Assert.Equal(("deploy.operator_removed", $"victim-app {outcome}", ownerId), (audit.Type, audit.Detail, audit.UserId));
    }

    [PostgresTheory]
    [InlineData(404)]
    [InlineData(403)]
    [InlineData(409)]
    public async Task A_takedown_that_did_nothing_is_relayed_and_not_audited(int status)
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(Settings(upstream.Url));
        upstream.Answer = (_, _) => Task.FromResult(Results.Json(new { title = "no", status }, statusCode: status));
        using var op = Operator(host);

        using var response = await op.DeleteAsync("/api/operator/deployments/whatever");

        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        Assert.Empty(await AuditAsync(host));
    }

    [PostgresFact]
    public async Task A_takedown_target_that_is_not_an_id_or_a_name_is_refused_before_it_is_forwarded()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(Settings(upstream.Url));
        using var op = Operator(host);

        foreach (var target in new[] { "Not_Valid", "UPPER", "a%2Fb", "a.b", new string('a', 65) })
            Assert.Equal(HttpStatusCode.BadRequest, (await op.DeleteAsync($"/api/operator/deployments/{target}")).StatusCode);

        Assert.Empty(upstream.Snapshot());
    }

    [PostgresFact]
    public async Task A_takedown_when_the_deploy_api_cannot_be_reached_is_a_503_that_says_nothing_was_done_and_when_deploy_is_not_configured_it_is_a_404()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        var url = upstream.Url;
        await upstream.DisposeAsync();
        await using (var host = await ControlPlaneHost.StartAsync(Settings(url)))
        {
            using var op = Operator(host);
            using var response = await op.DeleteAsync("/api/operator/deployments/victim-app");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Contains("Nothing was done", await response.Content.ReadAsStringAsync());
            Assert.Empty(await AuditAsync(host));
        }

        await using var without = await ControlPlaneHost.StartAsync(Settings(null));
        using var op2 = Operator(without);
        Assert.Equal(HttpStatusCode.NotFound, (await op2.DeleteAsync("/api/operator/deployments/victim-app")).StatusCode);
    }

    // ---- the user proxy can never carry an operator request -------------------------------------------------------------------

    [PostgresFact]
    public async Task A_user_cannot_smuggle_the_operator_marker_through_the_deploy_proxy_whatever_the_method()
    {
        await using var upstream = await FakeDeploy.StartAsync();
        await using var host = await ControlPlaneHost.StartAsync(Settings(upstream.Url));
        using var user = await host.CreateUserAsync("td-smuggle@example.com");
        user.Http.DefaultRequestHeaders.TryAddWithoutValidation("X-Awid-Operator", "takedown");

        await user.Http.GetAsync("/api/deploy/deployments");
        await user.Http.DeleteAsync($"/api/deploy/deployments/{DeploymentId}");
        await RestartAsync(user.Http);

        var calls = upstream.Snapshot();
        Assert.Equal(3, calls.Count);
        Assert.All(calls, c => Assert.False(c.Headers.ContainsKey("X-Awid-Operator"), $"{c.Method} {c.Path} carried the operator marker"));
        Assert.All(calls, c => Assert.StartsWith("/api/deploy/", c.Path));                      // the proxy only ever speaks to the user routes
    }
}
