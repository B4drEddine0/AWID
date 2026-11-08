using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Awid.ControlPlane;
using Awid.Gateway;
using Awid.Gateway.ControlPlane;

namespace Awid.Tests.Gateway;

/// <summary>
/// Unit tests for <see cref="TurnstileService"/>.
/// No real HTTP calls are made — a fake <see cref="IHttpClientFactory"/> drives each scenario.
/// </summary>
public sealed class TurnstileServiceTests
{
    // ---- Helpers ------------------------------------------------------------------

    private static TurnstileService Build(
        string? secretKey,
        HttpStatusCode httpStatus = HttpStatusCode.OK,
        string httpBody = """{"success":true}""",
        string publicDomain = "awid.dev")
    {
        var controlPlane = Options.Create(new ControlPlaneOptions { TurnstileSecretKey = secretKey });
        var gateway = Options.Create(new GatewayOptions { PublicDomain = publicDomain });
        return new TurnstileService(
            FakeFactory(httpStatus, httpBody),
            controlPlane,
            gateway,
            NullLogger<TurnstileService>.Instance);
    }

    private static IHttpClientFactory FakeFactory(HttpStatusCode status, string json) =>
        new FakeHttpClientFactory(new HttpClient(new FakeHttpHandler(status, json)));

    // ---- IsEnabled ---------------------------------------------------------------

    [Fact]
    public void IsEnabled_false_when_key_is_null() => Assert.False(Build(null).IsEnabled);

    [Fact]
    public void IsEnabled_false_when_key_is_whitespace() => Assert.False(Build("   ").IsEnabled);

    [Fact]
    public void IsEnabled_true_when_key_is_set() => Assert.True(Build("0x123").IsEnabled);

    // ---- Key not configured: always pass through ---------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("some-token")]
    public async Task Returns_passed_when_key_not_configured(string? token)
    {
        Assert.Equal(TurnstileResult.Passed, await Build(null).ValidateAsync(token, null, default));
    }

    // ---- Key configured, token absent: immediate reject --------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Returns_failed_when_key_set_but_no_token(string? token)
    {
        // No HTTP call is made in this path; a broken handler would not affect the result.
        Assert.Equal(TurnstileResult.Failed, await Build("secret").ValidateAsync(token, null, default));
    }

    // ---- Cloudflare response: success --------------------------------------------

    [Fact]
    public async Task Returns_passed_when_cloudflare_success_no_hostname()
    {
        // Cloudflare omits "hostname" for localhost/test mode; must still accept.
        var svc = Build("secret", httpBody: """{"success":true}""");
        Assert.Equal(TurnstileResult.Passed, await svc.ValidateAsync("tok", null, default));
    }

    [Fact]
    public async Task Returns_passed_when_cloudflare_success_hostname_matches()
    {
        var svc = Build("secret", httpBody: """{"success":true,"hostname":"awid.dev"}""");
        Assert.Equal(TurnstileResult.Passed, await svc.ValidateAsync("tok", "1.2.3.4", default));
    }

    [Fact]
    public async Task Returns_passed_when_hostname_comparison_is_case_insensitive()
    {
        var svc = Build("secret", publicDomain: "Awid.Dev", httpBody: """{"success":true,"hostname":"awid.dev"}""");
        Assert.Equal(TurnstileResult.Passed, await svc.ValidateAsync("tok", null, default));
    }

    // ---- Cloudflare response: failure --------------------------------------------

    [Fact]
    public async Task Returns_failed_when_cloudflare_success_false()
    {
        var svc = Build("secret", httpBody: """{"success":false,"error-codes":["invalid-input-response"]}""");
        Assert.Equal(TurnstileResult.Failed, await svc.ValidateAsync("bad-tok", null, default));
    }

    [Fact]
    public async Task Returns_failed_on_hostname_mismatch()
    {
        // Token was issued on a different site — must not be reused here.
        var svc = Build("secret", httpBody: """{"success":true,"hostname":"evil.example.com"}""");
        Assert.Equal(TurnstileResult.Failed, await svc.ValidateAsync("tok-from-evil", "1.2.3.4", default));
    }

    // ---- Failure modes: fail closed (Cloudflare unreachable → 503, not silently allowed) ---------

    [Fact]
    public async Task Returns_unavailable_on_non_success_http_status()
    {
        // A 503 from Cloudflare returns Unavailable so the caller returns 503 to the browser;
        // the check is not bypassed silently.
        var svc = Build("secret", httpStatus: HttpStatusCode.ServiceUnavailable, httpBody: "");
        Assert.Equal(TurnstileResult.Unavailable, await svc.ValidateAsync("tok", null, default));
    }

    [Fact]
    public async Task Returns_unavailable_on_network_error()
    {
        var cp = Options.Create(new ControlPlaneOptions { TurnstileSecretKey = "secret" });
        var gw = Options.Create(new GatewayOptions { PublicDomain = "awid.dev" });
        var svc = new TurnstileService(
            new FakeHttpClientFactory(new HttpClient(new ThrowingHandler())),
            cp, gw, NullLogger<TurnstileService>.Instance);
        Assert.Equal(TurnstileResult.Unavailable, await svc.ValidateAsync("tok", null, default));
    }

    // ---- Siteverify URL regression -----------------------------------------------

    [Fact]
    public async Task Posts_to_v0_siteverify_endpoint()
    {
        // Regression: the backend previously used /v1/siteverify (404). The correct path is /v0/siteverify.
        var capturing = new CapturingHandler(HttpStatusCode.OK, """{"success":true}""");
        var cp = Options.Create(new ControlPlaneOptions { TurnstileSecretKey = "secret" });
        var gw = Options.Create(new GatewayOptions { PublicDomain = "awid.dev" });
        var svc = new TurnstileService(
            new FakeHttpClientFactory(new HttpClient(capturing)),
            cp, gw, NullLogger<TurnstileService>.Instance);

        await svc.ValidateAsync("tok", null, default);

        Assert.NotNull(capturing.LastRequestUri);
        Assert.Equal(
            "https://challenges.cloudflare.com/turnstile/v0/siteverify",
            capturing.LastRequestUri!.AbsoluteUri);
    }

    // ---- Fakes -------------------------------------------------------------------

    private sealed class FakeHttpHandler(HttpStatusCode status, string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
    }

    /// <summary>Like <see cref="FakeHttpHandler"/> but also records the request URI for assertion.</summary>
    private sealed class CapturingHandler(HttpStatusCode status, string json) : HttpMessageHandler
    {
        public Uri? LastRequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastRequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("Simulated network failure");
    }

    private sealed class FakeHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
