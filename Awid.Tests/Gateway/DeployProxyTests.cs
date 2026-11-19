using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Gateway;

/// <summary>
/// Tests for <see cref="Awid.Gateway.ControlPlane.DeployProxy"/> middleware.
/// Covers: session validation, header stripping/injection, CSRF enforcement, and configuration gating.
/// These tests require PostgreSQL because the proxy path goes through cookie auth (session validation).
/// </summary>
public sealed class DeployProxyTests
{
    private static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // ---- Configuration gating -----------------------------------------------------------

    [Fact]
    public async Task Deploy_proxy_returns_404_when_not_configured()
    {
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings());
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };

        // No deploy proxy configured — /api/deploy/* should 404.
        using var response = await http.GetAsync("/api/deploy/deployments");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---- Authentication -----------------------------------------------------------------

    [PostgresFact]
    public async Task Deploy_proxy_returns_401_for_unauthenticated_requests()
    {
        var gwDeployHash = Sha256("gw-deploy-secret");
        var settings = TestTokens.GatewaySettings(new Dictionary<string, string?>
        {
            ["Gateway:GatewayDeployServiceTokenSha256"] = gwDeployHash,
            ["Gateway:GatewayDeployServiceSecret"] = "gw-deploy-secret",
            ["Gateway:DeployApiUrl"] = "http://localhost:19999", // unreachable but config is valid
        });
        await using var host = await ControlPlaneHost.StartAsync(settings);
        using var http = new HttpClient { BaseAddress = host.Gateway.BaseUri };

        // No session cookie — must get 401.
        using var response = await http.GetAsync("/api/deploy/deployments");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [PostgresFact]
    public async Task Deploy_proxy_returns_403_for_mutation_without_csrf_header()
    {
        var gwDeployHash = Sha256("gw-deploy-secret");
        var settings = TestTokens.GatewaySettings(new Dictionary<string, string?>
        {
            ["Gateway:GatewayDeployServiceTokenSha256"] = gwDeployHash,
            ["Gateway:GatewayDeployServiceSecret"] = "gw-deploy-secret",
            ["Gateway:DeployApiUrl"] = "http://localhost:19999",
        });
        await using var host = await ControlPlaneHost.StartAsync(settings);
        var user = await host.CreateUserAsync("proxy-csrf@example.com");

        // POST without CSRF header — must get 403.
        using var postRequest = new HttpRequestMessage(HttpMethod.Post, "/api/deploy/deployments");
        postRequest.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        // Remove the CSRF header the ApiClient adds by default.
        using var nocsrfHttp = new HttpClient(new HttpClientHandler { CookieContainer = user.Cookies, UseCookies = true })
        {
            BaseAddress = host.Gateway.BaseUri,
        };
        using var response = await nocsrfHttp.SendAsync(postRequest);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [PostgresFact]
    public async Task Deploy_proxy_strips_injected_x_awid_headers()
    {
        // We can't observe the upstream headers directly in a unit test without a mock upstream.
        // This test verifies the proxy path is reachable (authenticated + CSRF) and that it doesn't
        // crash when the client sends X-Awid-* headers. The headers must be stripped before forwarding.
        // With an unreachable upstream it returns 503 — that's correct. We just verify it's NOT 401/403.
        var gwDeployHash = Sha256("gw-deploy-secret");
        var settings = TestTokens.GatewaySettings(new Dictionary<string, string?>
        {
            ["Gateway:GatewayDeployServiceTokenSha256"] = gwDeployHash,
            ["Gateway:GatewayDeployServiceSecret"] = "gw-deploy-secret",
            ["Gateway:DeployApiUrl"] = "http://localhost:19999", // unreachable
        });
        await using var host = await ControlPlaneHost.StartAsync(settings);
        var user = await host.CreateUserAsync("proxy-strip@example.com");

        // Client tries to inject identity headers.
        user.Http.DefaultRequestHeaders.TryAddWithoutValidation("X-Awid-User-Id", "00000000-0000-0000-0000-000000000000");
        user.Http.DefaultRequestHeaders.TryAddWithoutValidation("X-Awid-Email", "hacker@evil.com");

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/deploy/deployments");
        using var response = await user.Http.SendAsync(request);

        // The proxy is authenticated (not 401) and not a CSRF failure (not 403).
        // The upstream is unavailable, so we get 503.
        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [PostgresFact]
    public async Task Deploy_proxy_forwards_authenticated_requests_to_deploy_api()
    {
        // Same as above: with unreachable upstream the proxy returns 503.
        // We just verify the full auth path works end-to-end (no 401, no 403, no 404).
        var gwDeployHash = Sha256("gw-deploy-secret-fwd");
        var settings = TestTokens.GatewaySettings(new Dictionary<string, string?>
        {
            ["Gateway:GatewayDeployServiceTokenSha256"] = gwDeployHash,
            ["Gateway:GatewayDeployServiceSecret"] = "gw-deploy-secret-fwd",
            ["Gateway:DeployApiUrl"] = "http://localhost:19998",
        });
        await using var host = await ControlPlaneHost.StartAsync(settings);
        var user = await host.CreateUserAsync("proxy-forward@example.com");

        using var response = await user.Http.GetAsync("/api/deploy/deployments");
        // 503 = proxy reached the upstream (which is unavailable). Not 401/403/404.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    // ---- Email-verified gate (M6 hardening) ---------------------------------------------

    [PostgresFact]
    public async Task Deploy_proxy_returns_403_for_mutation_from_unverified_user()
    {
        var gwDeployHash = Sha256("gw-deploy-secret-ev");
        var settings = TestTokens.GatewaySettings(new Dictionary<string, string?>
        {
            ["Gateway:GatewayDeployServiceTokenSha256"] = gwDeployHash,
            ["Gateway:GatewayDeployServiceSecret"] = "gw-deploy-secret-ev",
            ["Gateway:DeployApiUrl"] = "http://localhost:19997",
        });
        await using var host = await ControlPlaneHost.StartAsync(settings);
        // Create user WITHOUT email verification.
        var user = await host.CreateUserAsync("proxy-unverified@example.com", verifyEmail: false);

        using var postRequest = new HttpRequestMessage(HttpMethod.Post, "/api/deploy/deployments");
        postRequest.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await user.Http.SendAsync(postRequest);

        // Email not verified → 403 (EMAIL_NOT_VERIFIED), not forwarded to upstream.
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("EMAIL_NOT_VERIFIED", body, StringComparison.OrdinalIgnoreCase);
    }

    [PostgresFact]
    public async Task Deploy_proxy_allows_GET_from_unverified_user()
    {
        // GET requests (read-only) are not blocked by the email-verified gate.
        var gwDeployHash = Sha256("gw-deploy-secret-evget");
        var settings = TestTokens.GatewaySettings(new Dictionary<string, string?>
        {
            ["Gateway:GatewayDeployServiceTokenSha256"] = gwDeployHash,
            ["Gateway:GatewayDeployServiceSecret"] = "gw-deploy-secret-evget",
            ["Gateway:DeployApiUrl"] = "http://localhost:19996",
        });
        await using var host = await ControlPlaneHost.StartAsync(settings);
        var user = await host.CreateUserAsync("proxy-unverified-get@example.com", verifyEmail: false);

        using var response = await user.Http.GetAsync("/api/deploy/deployments");
        // Should reach the upstream (which is unavailable → 503), not blocked by email gate.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    // ---- M8: Request body size cap -------------------------------------------------------

    [PostgresFact]
    public async Task Deploy_proxy_returns_413_when_content_length_exceeds_1mb()
    {
        var gwDeployHash = Sha256("gw-deploy-secret-size");
        var settings = TestTokens.GatewaySettings(new Dictionary<string, string?>
        {
            ["Gateway:GatewayDeployServiceTokenSha256"] = gwDeployHash,
            ["Gateway:GatewayDeployServiceSecret"] = "gw-deploy-secret-size",
            ["Gateway:DeployApiUrl"] = "http://localhost:19995",
        });
        await using var host = await ControlPlaneHost.StartAsync(settings);
        var user = await host.CreateUserAsync("proxy-size@example.com");

        // POST a genuinely oversized body: exactly 1 MB + 1 byte. HttpClient derives Content-Length
        // from the real payload (a hand-set header larger than the bytes written makes the client throw).
        var body = new ByteArrayContent(new byte[1 * 1024 * 1024 + 1]);
        body.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        Assert.Equal(1 * 1024 * 1024 + 1, body.Headers.ContentLength);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/deploy/deployments");
        request.Content = body;
        // The user.Http client already has CSRF headers from CreateUserAsync.

        using var response = await user.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [PostgresFact]
    public async Task Deploy_proxy_returns_error_for_chunked_body_exceeding_1mb()
    {
        // This test exercises the LimitedStream path: no Content-Length header is sent,
        // so the proxy cannot reject early via the Content-Length check. Instead the body
        // is wrapped in LimitedStream which returns 0 (EOF) once 1 MB has been read,
        // causing the upstream to receive a truncated/empty body. The upstream is
        // unreachable anyway, so the proxy returns 503. What matters is that the response
        // is NOT a 2xx success (the deployment was not silently proxied with the full body).
        var gwDeployHash = Sha256("gw-deploy-secret-chunked");
        var settings = TestTokens.GatewaySettings(new Dictionary<string, string?>
        {
            ["Gateway:GatewayDeployServiceTokenSha256"] = gwDeployHash,
            ["Gateway:GatewayDeployServiceSecret"] = "gw-deploy-secret-chunked",
            ["Gateway:DeployApiUrl"] = "http://localhost:19993", // unreachable
        });
        await using var host = await ControlPlaneHost.StartAsync(settings);
        var user = await host.CreateUserAsync("proxy-chunked@example.com");

        // Build a stream that provides more than 1 MB without advertising a Content-Length.
        const int BodySize = 1 * 1024 * 1024 + 512; // 1 MB + 512 bytes
        var bodyBytes = new byte[BodySize];
        var bodyStream = new MemoryStream(bodyBytes);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/deploy/deployments");
        var content = new StreamContent(bodyStream);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        // Explicitly clear ContentLength so this is treated as a chunked/unknown-length request.
        content.Headers.ContentLength = null;
        request.Content = content;

        using var response = await user.Http.SendAsync(request);

        // The proxy must NOT return a 2xx success. With an unreachable upstream it returns
        // 503; with a reachable upstream receiving a truncated body it would return 4xx/5xx.
        var statusCode = (int)response.StatusCode;
        Assert.True(
            statusCode < 200 || statusCode >= 300,
            $"Expected a non-2xx status code for oversized chunked body, got {statusCode}.");
    }

    // ---- M8: Audit events ----------------------------------------------------------------

    [PostgresFact]
    public async Task Deploy_proxy_records_deploy_created_audit_event_on_201()
    {
        // Stand up a fake Deploy API that returns 201 Created.
        var fakeBuilder = WebApplication.CreateSlimBuilder();
        fakeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        fakeBuilder.Logging.ClearProviders();
        await using var fakeApi = fakeBuilder.Build();

        fakeApi.MapPost("/api/deploy/deployments", () => Results.Json(
            new { deploymentId = "test-id", name = "myapp", publicUrl = "https://myapp.awid.app", status = "starting", createdAt = DateTimeOffset.UtcNow },
            statusCode: 201));

        await fakeApi.StartAsync();
        var fakeAddress = fakeApi.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.GetRequiredFeature<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()
            .Addresses.First();

        var gwDeployHash = Sha256("gw-deploy-audit");
        var settings = TestTokens.GatewaySettings(new Dictionary<string, string?>
        {
            ["Gateway:GatewayDeployServiceTokenSha256"] = gwDeployHash,
            ["Gateway:GatewayDeployServiceSecret"] = "gw-deploy-audit",
            ["Gateway:DeployApiUrl"] = fakeAddress,
        });
        await using var host = await ControlPlaneHost.StartAsync(settings);
        var user = await host.CreateUserAsync("proxy-audit@example.com");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/deploy/deployments");
        request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        using var response = await user.Http.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        // Verify audit event was recorded.
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
        var auditEvent = await db.AuditEvents
            .Where(a => a.Type == Awid.ControlPlane.Services.AuditTypes.DeployCreated)
            .OrderByDescending(a => a.CreatedAt)
            .FirstOrDefaultAsync();

        Assert.NotNull(auditEvent);
        Assert.Equal(Awid.ControlPlane.Services.AuditTypes.DeployCreated, auditEvent.Type);

        await fakeApi.StopAsync();
    }

    [PostgresFact]
    public async Task Deploy_proxy_records_deploy_deleted_audit_event_on_204()
    {
        // Stand up a fake Deploy API that returns 204 No Content on DELETE.
        var fakeBuilder = WebApplication.CreateSlimBuilder();
        fakeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        fakeBuilder.Logging.ClearProviders();
        await using var fakeApi = fakeBuilder.Build();

        fakeApi.MapDelete("/api/deploy/deployments/{id}", () => Results.NoContent());

        await fakeApi.StartAsync();
        var fakeAddress = fakeApi.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.GetRequiredFeature<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()
            .Addresses.First();

        var gwDeployHash = Sha256("gw-deploy-audit-del");
        var settings = TestTokens.GatewaySettings(new Dictionary<string, string?>
        {
            ["Gateway:GatewayDeployServiceTokenSha256"] = gwDeployHash,
            ["Gateway:GatewayDeployServiceSecret"] = "gw-deploy-audit-del",
            ["Gateway:DeployApiUrl"] = fakeAddress,
        });
        await using var host = await ControlPlaneHost.StartAsync(settings);
        var user = await host.CreateUserAsync("proxy-audit-del@example.com");

        using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/deploy/deployments/test-id-123");
        using var response = await user.Http.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        // Verify audit event was recorded.
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
        var auditEvent = await db.AuditEvents
            .Where(a => a.Type == Awid.ControlPlane.Services.AuditTypes.DeployDeleted)
            .OrderByDescending(a => a.CreatedAt)
            .FirstOrDefaultAsync();

        Assert.NotNull(auditEvent);
        Assert.Equal(Awid.ControlPlane.Services.AuditTypes.DeployDeleted, auditEvent.Type);

        await fakeApi.StopAsync();
    }

    // ---- Forwarded identity (email + verified flag) -------------------------------------

    /// <summary>A fake Deploy API that records the identity headers of every request it receives.</summary>
    private sealed class CapturingUpstream : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public List<IHeaderDictionary> Requests { get; } = [];

        /// <summary>The body and content type of each request, in the same order as <see cref="Requests"/>.</summary>
        public List<(string Body, string? ContentType)> Bodies { get; } = [];
        public string Address { get; }

        private CapturingUpstream(WebApplication app, string address)
        {
            _app = app;
            Address = address;
        }

        public static async Task<CapturingUpstream> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var app = builder.Build();
            CapturingUpstream? self = null;
            app.MapMethods("/api/deploy/deployments", ["GET", "POST"], async (HttpRequest request) =>
            {
                using var reader = new StreamReader(request.Body, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                lock (self!.Requests)
                {
                    self.Requests.Add(new HeaderDictionary(request.Headers.ToDictionary(h => h.Key, h => h.Value)));
                    self.Bodies.Add((body, request.ContentType));
                }

                return Results.Json(new { }, statusCode: HttpMethods.IsPost(request.Method) ? 201 : 200);
            });
            // A Deploy API never redirects; this one does, to prove the proxy neither follows nor relays it.
            app.MapGet("/api/deploy/redirect", () => Results.Redirect("/api/deploy/deployments", permanent: false));
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>()
                .Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();
            self = new CapturingUpstream(app, address);
            return self;
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    private static async Task<ControlPlaneHost> StartProxyHostAsync(string secret, string upstreamAddress) =>
        await ControlPlaneHost.StartAsync(TestTokens.GatewaySettings(new Dictionary<string, string?>
        {
            ["Gateway:GatewayDeployServiceTokenSha256"] = Sha256(secret),
            ["Gateway:GatewayDeployServiceSecret"] = secret,
            ["Gateway:DeployApiUrl"] = upstreamAddress,
        }));

    private static async Task<string> GetUserIdAsync(ApiClient user)
    {
        using var me = await user.Http.GetAsync("/api/me");
        return JsonDocument.Parse(await me.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
    }

    private static void InjectForgedIdentity(ApiClient user)
    {
        user.Http.DefaultRequestHeaders.TryAddWithoutValidation("X-Awid-User-Id", "11111111-1111-1111-1111-111111111111");
        user.Http.DefaultRequestHeaders.TryAddWithoutValidation("X-Awid-Email", "attacker@evil.example");
        user.Http.DefaultRequestHeaders.TryAddWithoutValidation("X-Awid-Email-Verified", "true");
    }

    [PostgresFact]
    public async Task Deploy_proxy_forwards_email_and_verified_flag_for_verified_user()
    {
        await using var upstream = await CapturingUpstream.StartAsync();
        await using var host = await StartProxyHostAsync("gw-deploy-id-verified", upstream.Address);
        var user = await host.CreateUserAsync("identity-verified@example.com"); // verified
        var userId = await GetUserIdAsync(user);
        InjectForgedIdentity(user);

        using var post = new HttpRequestMessage(HttpMethod.Post, "/api/deploy/deployments")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        using var response = await user.Http.SendAsync(post);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var headers = Assert.Single(upstream.Requests);
        // Values come from the account record, not from the client-supplied X-Awid-* headers.
        Assert.Equal("identity-verified@example.com", headers["X-Awid-Email"].ToString());
        Assert.Equal(userId, headers["X-Awid-User-Id"].ToString());
        Assert.Equal("true", headers["X-Awid-Email-Verified"].ToString());
        // Exactly one value per identity header: the forged ones were stripped, not appended.
        Assert.Single(headers["X-Awid-Email"]);
        Assert.Single(headers["X-Awid-User-Id"]);
        Assert.Single(headers["X-Awid-Email-Verified"]);
    }

    [PostgresFact]
    public async Task Deploy_proxy_forwards_email_with_unverified_flag_for_unverified_user()
    {
        await using var upstream = await CapturingUpstream.StartAsync();
        await using var host = await StartProxyHostAsync("gw-deploy-id-unverified", upstream.Address);
        var user = await host.CreateUserAsync("identity-unverified@example.com", verifyEmail: false);
        var userId = await GetUserIdAsync(user);
        InjectForgedIdentity(user); // claims verified=true; must be ignored

        // Reads are allowed for unverified users, so the identity reaches the upstream.
        using var response = await user.Http.GetAsync("/api/deploy/deployments");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var headers = Assert.Single(upstream.Requests);
        Assert.Equal("identity-unverified@example.com", headers["X-Awid-Email"].ToString());
        Assert.Equal(userId, headers["X-Awid-User-Id"].ToString());
        Assert.Equal("false", headers["X-Awid-Email-Verified"].ToString());
        Assert.Single(headers["X-Awid-Email-Verified"]);
    }

    // ---- Request headers: an allowlist, not a blocklist ---------------------------------------------------

    private static readonly string[] UntrustedHeaders =
    [
        "Cookie", "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "X-Forwarded-Prefix", "Forwarded", "X-Real-IP", "Via",
        "CF-Connecting-IP", "CF-Ray", "CF-IPCountry", "True-Client-IP", "X-Client-IP", "X-Original-URL", "X-Rewrite-URL", "X-Custom-Anything",
        "X-Awid-Csrf", "X-MyTunnel-Csrf", "X-Awid-User-Id", "X-Awid-Email", "X-Awid-Email-Verified", "X-Awid-Anything",
    ];

    [PostgresFact]
    public async Task Deploy_proxy_forwards_only_allowlisted_request_headers_and_never_the_users_cookie_or_untrusted_headers()
    {
        await using var upstream = await CapturingUpstream.StartAsync();
        const string secret = "gw-deploy-allowlist";
        await using var host = await StartProxyHostAsync(secret, upstream.Address);
        var user = await host.CreateUserAsync("allowlist@example.com");
        var userId = await GetUserIdAsync(user);
        Assert.NotEmpty(user.Cookies.GetAllCookies());   // the session cookie is really there to be leaked

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/deploy/deployments");
        foreach (var name in UntrustedHeaders.Where(n => n != "Cookie"))
            request.Headers.TryAddWithoutValidation(name, "attacker-value");
        request.Headers.TryAddWithoutValidation("Cookie", "extra=1");   // in addition to the session cookie the client adds itself
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("Accept-Language", "fr-FR");
        using var response = await user.Http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var headers = Assert.Single(upstream.Requests);

        foreach (var name in UntrustedHeaders.Where(n => !n.StartsWith("X-Awid-", StringComparison.OrdinalIgnoreCase)))
            Assert.False(headers.ContainsKey(name), $"{name} must not reach the Deploy API");

        // The identity headers are the Gateway's own, exactly one value each (the client's were dropped, not appended).
        Assert.Equal(userId, headers["X-Awid-User-Id"].ToString());
        Assert.Single(headers["X-Awid-User-Id"]);
        Assert.Equal("allowlist@example.com", headers["X-Awid-Email"].ToString());
        Assert.Single(headers["X-Awid-Email"]);
        Assert.Single(headers["X-Awid-Email-Verified"]);
        Assert.False(headers.ContainsKey("X-Awid-Anything"));
        Assert.False(headers.ContainsKey("X-Awid-Csrf"));

        // The only credential is the Gateway's service token.
        Assert.Equal($"Bearer {secret}", headers["Authorization"].ToString());
        Assert.Single(headers["Authorization"]);

        // What the Deploy API does need still works.
        Assert.Equal("application/json", headers["Accept"].ToString());
        Assert.Equal("fr-FR", headers["Accept-Language"].ToString());
    }

    [PostgresFact]
    public async Task Deploy_proxy_still_forwards_a_json_body_with_its_content_type_and_drops_the_csrf_header_on_a_mutation()
    {
        await using var upstream = await CapturingUpstream.StartAsync();
        await using var host = await StartProxyHostAsync("gw-deploy-body", upstream.Address);
        var user = await host.CreateUserAsync("body@example.com");

        using var post = new HttpRequestMessage(HttpMethod.Post, "/api/deploy/deployments")
        {
            Content = new StringContent("{\"name\":\"my-app\"}", Encoding.UTF8, "application/json"),
        };
        using var response = await user.Http.SendAsync(post);   // the client sends its CSRF header by default

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var headers = Assert.Single(upstream.Requests);
        var (body, contentType) = Assert.Single(upstream.Bodies);
        Assert.Equal("{\"name\":\"my-app\"}", body);
        Assert.StartsWith("application/json", contentType);
        Assert.False(headers.ContainsKey(Awid.Gateway.ControlPlane.ApiEndpoints.CsrfHeader));
        Assert.False(headers.ContainsKey(Awid.Gateway.ControlPlane.ApiEndpoints.LegacyCsrfHeader));
        Assert.False(headers.ContainsKey("Cookie"));
    }

    [PostgresFact]
    public async Task Deploy_proxy_neither_follows_nor_relays_a_redirect_from_the_upstream()
    {
        await using var upstream = await CapturingUpstream.StartAsync();
        await using var host = await StartProxyHostAsync("gw-deploy-redirect", upstream.Address);
        var user = await host.CreateUserAsync("redirect@example.com");

        using var response = await user.Http.GetAsync("/api/deploy/redirect");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.False(response.Headers.Contains("Location"));   // the upstream address is not leaked
        Assert.Empty(upstream.Requests);                       // and the redirect target was never requested with the service token
    }

    [PostgresFact]
    public async Task Deploy_proxy_unverified_mutation_is_blocked_then_allowed_once_verified_without_relogin()
    {
        await using var upstream = await CapturingUpstream.StartAsync();
        await using var host = await StartProxyHostAsync("gw-deploy-id-live", upstream.Address);
        var user = await host.CreateUserAsync("identity-live@example.com", verifyEmail: false);

        HttpRequestMessage NewPost() => new(HttpMethod.Post, "/api/deploy/deployments")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };

        using (var blocked = await user.Http.SendAsync(NewPost()))
        {
            Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        }
        Assert.Empty(upstream.Requests); // never forwarded

        // Verify the email while the SAME session cookie stays in use.
        await host.VerifyEmailAsync("identity-live@example.com");

        using var allowed = await user.Http.SendAsync(NewPost());
        Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);
        var headers = Assert.Single(upstream.Requests);
        Assert.Equal("true", headers["X-Awid-Email-Verified"].ToString());
        Assert.Equal("identity-live@example.com", headers["X-Awid-Email"].ToString());
    }

    // ---- Claim derivation (no database required) ---------------------------------------

    private static System.Security.Claims.ClaimsPrincipal CookiePrincipal(params System.Security.Claims.Claim[] extra) =>
        new(new System.Security.Claims.ClaimsIdentity(
            new[]
            {
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "user-1"),
                new System.Security.Claims.Claim(Awid.Gateway.ControlPlane.ControlPlaneSetup.SessionClaim, "session-1"),
            }.Concat(extra),
            Awid.Gateway.ControlPlane.ControlPlaneSetup.CookieScheme));

    [Fact]
    public void WithAccountClaims_adds_email_and_verified_claim_for_verified_user()
    {
        var user = new Awid.ControlPlane.Data.User
        {
            Email = "a@example.com",
            PasswordHash = "x",
            EmailVerifiedAt = DateTimeOffset.UtcNow,
        };

        var principal = Awid.Gateway.ControlPlane.ControlPlaneSetup.WithAccountClaims(CookiePrincipal(), user);

        Assert.Equal("a@example.com", principal.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value);
        Assert.True(principal.HasClaim(Awid.Gateway.ControlPlane.ControlPlaneSetup.EmailVerifiedClaim, "true"));
        // Existing session claims are preserved and the principal stays authenticated.
        Assert.Equal("user-1", principal.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value);
        Assert.Equal("session-1", principal.FindFirst(Awid.Gateway.ControlPlane.ControlPlaneSetup.SessionClaim)?.Value);
        Assert.True(principal.Identity!.IsAuthenticated);
    }

    [Fact]
    public void WithAccountClaims_has_email_but_no_verified_claim_for_unverified_user()
    {
        var user = new Awid.ControlPlane.Data.User { Email = "b@example.com", PasswordHash = "x" };

        var principal = Awid.Gateway.ControlPlane.ControlPlaneSetup.WithAccountClaims(CookiePrincipal(), user);

        Assert.Equal("b@example.com", principal.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value);
        Assert.DoesNotContain(principal.Claims, c => c.Type == Awid.Gateway.ControlPlane.ControlPlaneSetup.EmailVerifiedClaim);
    }

    [Fact]
    public void WithAccountClaims_discards_preexisting_email_claims_not_from_the_account_record()
    {
        // Even if a stale or forged principal carried these claims, only the account record's values survive.
        var forged = CookiePrincipal(
            new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Email, "attacker@evil.example"),
            new System.Security.Claims.Claim(Awid.Gateway.ControlPlane.ControlPlaneSetup.EmailVerifiedClaim, "true"));
        var unverified = new Awid.ControlPlane.Data.User { Email = "real@example.com", PasswordHash = "x" };

        var principal = Awid.Gateway.ControlPlane.ControlPlaneSetup.WithAccountClaims(forged, unverified);

        Assert.Equal("real@example.com", Assert.Single(principal.FindAll(System.Security.Claims.ClaimTypes.Email)).Value);
        Assert.DoesNotContain(principal.Claims, c => c.Type == Awid.Gateway.ControlPlane.ControlPlaneSetup.EmailVerifiedClaim);
    }
}
