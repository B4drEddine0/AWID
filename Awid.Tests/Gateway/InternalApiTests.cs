using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Gateway;

/// <summary>
/// Integration tests for the internal API endpoints (<c>/api/internal/*</c>).
/// These tests require PostgreSQL because they exercise real token validation and beta entitlements.
/// </summary>
public sealed class InternalApiTests
{
    private const string ServiceSecret = "my-internal-service-secret";
    private static readonly string ServiceSecretHash = Sha256(ServiceSecret);

    private static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static Dictionary<string, string?> Settings(IDictionary<string, string?>? extra = null)
    {
        var s = TestTokens.GatewaySettings(extra);
        s["Gateway:DeployServiceTokenSha256"] = ServiceSecretHash;
        return s;
    }

    private HttpClient CreateServiceClient(GatewayHost gateway)
    {
        var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ServiceSecret);
        return http;
    }

    // ---- validate-token ------------------------------------------------------------------

    [PostgresFact]
    public async Task ValidateToken_returns_user_data_for_valid_mt_token()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var user = await host.CreateUserAsync("internal-test@example.com");
        // Create an access token for this user.
        using var createResponse = await user.Http.PostAsJsonAsync("/api/tokens", new { name = "ci", expiresInDays = (int?)null });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync()).RootElement;
        var secret = created.GetProperty("secret").GetString()!;

        // Validate via the internal endpoint.
        using var http = CreateServiceClient(host.Gateway);
        using var response = await http.PostAsJsonAsync("/api/internal/validate-token", new { accessToken = secret });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("internal-test@example.com", body.GetProperty("email").GetString());
        Assert.True(body.GetProperty("emailVerified").GetBoolean());
        Assert.False(body.TryGetProperty("expiresAt", out _) && body.GetProperty("expiresAt").ValueKind != JsonValueKind.Null);
    }

    [PostgresFact]
    public async Task ValidateToken_returns_401_for_revoked_token()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var user = await host.CreateUserAsync("revoke-test@example.com");
        using var createResponse = await user.Http.PostAsJsonAsync("/api/tokens", new { name = "ci", expiresInDays = (int?)null });
        var created = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync()).RootElement;
        var secret = created.GetProperty("secret").GetString()!;
        var tokenId = created.GetProperty("token").GetProperty("id").GetString()!;

        // Revoke it.
        await user.Http.DeleteAsync($"/api/tokens/{tokenId}");

        using var http = CreateServiceClient(host.Gateway);
        using var response = await http.PostAsJsonAsync("/api/internal/validate-token", new { accessToken = secret });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [PostgresFact]
    public async Task ValidateToken_returns_401_for_invalid_format()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        using var http = CreateServiceClient(host.Gateway);
        using var response = await http.PostAsJsonAsync("/api/internal/validate-token", new { accessToken = "not-an-mt-token" });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ---- entitlements -------------------------------------------------------------------

    [PostgresFact]
    public async Task Entitlements_returns_deploy_null_for_user_not_on_beta_allowlist()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        await host.CreateUserAsync("no-beta@example.com");
        // Get the user's ID.
        await using var scope0 = host.Gateway.Services.CreateAsyncScope();
        var db0 = scope0.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
        var userId = await db0.Users
            .Where(u => u.Email == "no-beta@example.com")
            .Select(u => u.Id)
            .SingleAsync();

        using var http = CreateServiceClient(host.Gateway);
        using var response = await http.GetAsync($"/api/internal/users/{userId}/entitlements");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(userId.ToString(), body.GetProperty("userId").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("deploy").ValueKind);
    }

    [PostgresFact]
    public async Task Entitlements_returns_deploy_entitlements_after_operator_grant()
    {
        var operatorSecret = "op-token";
        var operatorHash = Sha256(operatorSecret);
        await using var host = await ControlPlaneHost.StartAsync(Settings(new Dictionary<string, string?> { ["Gateway:OperatorTokenSha256"] = operatorHash }));
        await host.CreateUserAsync("beta-user@example.com");

        // Find the user ID.
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
        var userId = await db.Users.Where(u => u.Email == "beta-user@example.com").Select(u => u.Id).FirstAsync();

        // The operator grants a PAID plan (AWID Deploy requires one; a beta allowlist entry no longer grants anything).
        using var operatorHttp = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        operatorHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", operatorSecret);
        using var betaResponse = await operatorHttp.PostAsJsonAsync("/api/operator/beta-entitlements",
            new { userId = userId.ToString(), product = "deploy", note = "test cohort" });
        Assert.Equal(HttpStatusCode.Created, betaResponse.StatusCode);
        using (var none = await CreateServiceClient(host.Gateway).GetAsync($"/api/internal/users/{userId}/entitlements"))
            Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(await none.Content.ReadAsStringAsync()).RootElement.GetProperty("deploy").ValueKind);
        using var grantResponse = await operatorHttp.PostAsJsonAsync("/api/operator/subscriptions",
            new { userId = userId.ToString(), product = "deploy", plan = "starter", startsAt = DateTimeOffset.UtcNow.AddMinutes(-1), endsAt = DateTimeOffset.UtcNow.AddDays(30) });
        Assert.Equal(HttpStatusCode.Created, grantResponse.StatusCode);

        // Check entitlements.
        using var http = CreateServiceClient(host.Gateway);
        using var response = await http.GetAsync($"/api/internal/users/{userId}/entitlements");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var deploy = body.GetProperty("deploy");
        Assert.NotEqual(JsonValueKind.Null, deploy.ValueKind);
        Assert.Equal(3, deploy.GetProperty("maxDeployments").GetInt32());   // Starter keeps 3
        Assert.Equal(512, deploy.GetProperty("maxMemoryMb").GetInt32());
        Assert.Equal("subscription", body.GetProperty("access").GetString());
    }

    [PostgresFact]
    public async Task Entitlements_returns_deploy_null_after_operator_revokes()
    {
        var operatorSecret = "op-token-revoke";
        var operatorHash = Sha256(operatorSecret);
        await using var host = await ControlPlaneHost.StartAsync(Settings(new Dictionary<string, string?> { ["Gateway:OperatorTokenSha256"] = operatorHash }));
        await host.CreateUserAsync("revoke-beta@example.com");
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
        var userId = await db.Users.Where(u => u.Email == "revoke-beta@example.com").Select(u => u.Id).FirstAsync();

        using var operatorHttp = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        operatorHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", operatorSecret);

        // Grant, then revoke.
        await operatorHttp.PostAsJsonAsync("/api/operator/beta-entitlements",
            new { userId = userId.ToString(), product = "deploy" });
        using var revokeResponse = await operatorHttp.DeleteAsync($"/api/operator/beta-entitlements/{userId}/deploy");
        Assert.Equal(HttpStatusCode.NoContent, revokeResponse.StatusCode);

        using var http = CreateServiceClient(host.Gateway);
        using var response = await http.GetAsync($"/api/internal/users/{userId}/entitlements");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(JsonValueKind.Null, body.GetProperty("deploy").ValueKind);
    }

    // ---- usage --------------------------------------------------------------------------

    [PostgresFact]
    public async Task RecordUsage_persists_deploy_metrics_in_usage_daily()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        await host.CreateUserAsync("usage-test@example.com");
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
        var userId = await db.Users.Where(u => u.Email == "usage-test@example.com").Select(u => u.Id).FirstAsync();

        using var http = CreateServiceClient(host.Gateway);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        using var response = await http.PostAsJsonAsync("/api/internal/usage", new
        {
            userId = userId.ToString(),
            day = today.ToString("yyyy-MM-dd"),
            deploymentName = "my-app",
            computeMinutes = 10L,
            bandwidthBytes = 1024L,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // Verify persisted.
        await using var scope2 = host.Gateway.Services.CreateAsyncScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
        var row = await db2.UsageDaily.FindAsync(userId, today, "my-app");
        Assert.NotNull(row);
        Assert.Equal(10L, row!.ComputeMinutes);
        Assert.Equal(1024L, row.DeployBandwidthBytes);
    }

    [PostgresFact]
    public async Task RecordUsage_accumulates_on_second_call()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        await host.CreateUserAsync("usage-acc@example.com");
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
        var userId = await db.Users.Where(u => u.Email == "usage-acc@example.com").Select(u => u.Id).FirstAsync();

        using var http = CreateServiceClient(host.Gateway);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var body = new { userId = userId.ToString(), day = today.ToString("yyyy-MM-dd"), deploymentName = "my-app", computeMinutes = 5L, bandwidthBytes = 512L };

        await http.PostAsJsonAsync("/api/internal/usage", body);
        await http.PostAsJsonAsync("/api/internal/usage", body);

        await using var scope2 = host.Gateway.Services.CreateAsyncScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
        var row = await db2.UsageDaily.FindAsync(userId, today, "my-app");
        Assert.Equal(10L, row!.ComputeMinutes);
        Assert.Equal(1024L, row.DeployBandwidthBytes);
    }
}
