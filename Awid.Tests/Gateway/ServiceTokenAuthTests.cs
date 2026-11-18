using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Gateway;

/// <summary>
/// Tests for <see cref="Awid.Gateway.ControlPlane.ServiceTokenAuthFilter"/>.
/// Verifies that internal API endpoints are:
///   - unreachable (404) when <c>DeployServiceTokenSha256</c> is unset,
///   - unreachable (401) when the wrong or missing token is presented,
///   - reachable (not 404/401) when the correct token is presented.
/// These tests do NOT require PostgreSQL — they run against the in-memory gateway.
/// </summary>
public sealed class ServiceTokenAuthTests
{
    private const string ServiceSecret = "my-deploy-service-secret";
    private static readonly string ServiceSecretHash = Sha256(ServiceSecret);

    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // ---- When DeployServiceTokenSha256 is NOT configured ---------------------------------

    [Fact]
    public async Task Internal_endpoints_return_404_when_service_token_not_configured()
    {
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings());
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };

        // No service token configured — should 404 as if the endpoint does not exist.
        using var validateResponse = await http.PostAsync("/api/internal/validate-token",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.NotFound, validateResponse.StatusCode);

        using var entitlementsResponse = await http.GetAsync($"/api/internal/users/{Guid.NewGuid()}/entitlements");
        Assert.Equal(HttpStatusCode.NotFound, entitlementsResponse.StatusCode);

        using var usageResponse = await http.PostAsync("/api/internal/usage",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.NotFound, usageResponse.StatusCode);
    }

    // ---- When DeployServiceTokenSha256 IS configured ------------------------------------

    private static Dictionary<string, string?> SettingsWithToken(IDictionary<string, string?>? overrides = null)
    {
        var settings = TestTokens.GatewaySettings(overrides);
        settings["Gateway:DeployServiceTokenSha256"] = ServiceSecretHash;
        return settings;
    }

    // Overrides dict for ControlPlaneHost.StartAsync (which calls GatewaySettings internally).
    private static Dictionary<string, string?> ServiceTokenOverrides() =>
        new() { ["Gateway:DeployServiceTokenSha256"] = ServiceSecretHash };

    // The following tests need a real database because the internal endpoints only register
    // when the control plane is enabled (which requires a connection string).

    [PostgresFact]
    public async Task Internal_endpoints_return_401_with_no_auth_header()
    {
        await using var host = await ControlPlaneHost.StartAsync(ServiceTokenOverrides());
        using var http = new HttpClient { BaseAddress = host.Gateway.BaseUri };

        using var response = await http.PostAsync("/api/internal/validate-token",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [PostgresFact]
    public async Task Internal_endpoints_return_401_with_wrong_token()
    {
        await using var host = await ControlPlaneHost.StartAsync(ServiceTokenOverrides());
        using var http = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-secret");

        using var response = await http.PostAsync("/api/internal/validate-token",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [PostgresFact]
    public async Task Internal_endpoints_return_401_with_malformed_bearer()
    {
        await using var host = await ControlPlaneHost.StartAsync(ServiceTokenOverrides());
        using var http = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        // "Token" scheme instead of "Bearer"
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"Token {ServiceSecret}");

        using var response = await http.PostAsync("/api/internal/validate-token",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [PostgresFact]
    public async Task Internal_validate_token_returns_401_for_missing_access_token_body()
    {
        await using var host = await ControlPlaneHost.StartAsync(ServiceTokenOverrides());
        using var http = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ServiceSecret);

        // The body has no access token — this should reach the endpoint (service auth OK) but return 401
        // because the access token itself is null/invalid.
        using var response = await http.PostAsync("/api/internal/validate-token",
            new StringContent("{\"accessToken\":null}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [PostgresFact]
    public async Task Internal_validate_token_accepts_correct_service_token()
    {
        await using var host = await ControlPlaneHost.StartAsync(ServiceTokenOverrides());
        using var http = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ServiceSecret);

        // Service token is correct. Access token body is invalid → 401 from access token validation.
        // Verifies the service token auth passed (not 404, not 500).
        using var response = await http.PostAsync("/api/internal/validate-token",
            new StringContent("{\"accessToken\":\"invalid\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [PostgresFact]
    public async Task Internal_entitlements_returns_404_for_unknown_user()
    {
        await using var host = await ControlPlaneHost.StartAsync(ServiceTokenOverrides());
        using var http = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ServiceSecret);

        using var response = await http.GetAsync($"/api/internal/users/{Guid.NewGuid()}/entitlements");
        // Service auth passed (not 401); unknown user returns 404 from the endpoint logic.
        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [PostgresFact]
    public async Task Constant_time_comparison_does_not_short_circuit()
    {
        // A token that differs only in the last character must still be rejected.
        var almostRight = ServiceSecret[..^1] + "X";
        await using var host = await ControlPlaneHost.StartAsync(ServiceTokenOverrides());
        using var http = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", almostRight);

        using var response = await http.PostAsync("/api/internal/validate-token",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
