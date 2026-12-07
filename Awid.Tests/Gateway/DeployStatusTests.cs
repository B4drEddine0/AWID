using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Gateway;

/// <summary>
/// Tests for <c>GET /api/me/deploy</c>: returns the user's Deploy entitlements
/// so the dashboard can show/hide the Deploy section.
/// </summary>
public sealed class DeployStatusTests
{
    private static readonly string OperatorToken = "operator-secret-for-deploy-status";
    private static readonly string OperatorHash =
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OperatorToken))).ToLowerInvariant();

    private static Dictionary<string, string?> Settings() =>
        new() { ["Gateway:OperatorTokenSha256"] = OperatorHash };

    [PostgresFact]
    public async Task Deploy_status_returns_betaAccess_false_for_user_without_entitlement()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var user = await host.CreateUserAsync("deploy-no-beta@example.com");

        using var response = await user.Http.GetAsync("/api/me/deploy");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.False(body.GetProperty("betaAccess").GetBoolean());
        Assert.Equal(0, body.GetProperty("maxDeployments").GetInt32());
    }

    [PostgresFact]
    public async Task A_beta_grant_no_longer_gives_deploy_access_but_a_paid_plan_grant_does()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var user = await host.CreateUserAsync("deploy-with-beta@example.com");

        // Get the user's ID from /api/me
        using var meResponse = await user.Http.GetAsync("/api/me");
        var me = JsonDocument.Parse(await meResponse.Content.ReadAsStringAsync()).RootElement;
        var userId = me.GetProperty("id").GetString()!;

        // Operator grants deploy access
        using var opHttp = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        opHttp.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", OperatorToken);
        opHttp.DefaultRequestHeaders.Add("X-Awid-Csrf", "1");

        using var grantResponse = await opHttp.PostAsJsonAsync("/api/operator/beta-entitlements",
            new { userId, product = "deploy" });
        // A new grant creates the entitlement: 201 Created.
        Assert.Equal(HttpStatusCode.Created, grantResponse.StatusCode);

        // Granting again is idempotent: 200 OK, no duplicate entitlement.
        using var repeatGrant = await opHttp.PostAsJsonAsync("/api/operator/beta-entitlements",
            new { userId, product = "deploy" });
        Assert.Equal(HttpStatusCode.OK, repeatGrant.StatusCode);

        // The beta allowlist no longer grants AWID Deploy, which requires a paid plan: the entry is kept, but the status says there is no access.
        using (var deployResponse = await user.Http.GetAsync("/api/me/deploy"))
        {
            Assert.Equal(HttpStatusCode.OK, deployResponse.StatusCode);
            var body = JsonDocument.Parse(await deployResponse.Content.ReadAsStringAsync()).RootElement;
            Assert.False(body.GetProperty("betaAccess").GetBoolean());
            Assert.Equal("none", body.GetProperty("access").GetString());
            Assert.Equal(0, body.GetProperty("maxDeployments").GetInt32());
        }

        // An operator's grant of a PAID plan does grant it.
        using var subscription = await opHttp.PostAsJsonAsync("/api/operator/subscriptions",
            new { userId, product = "deploy", plan = "starter", startsAt = DateTimeOffset.UtcNow.AddMinutes(-1), endsAt = DateTimeOffset.UtcNow.AddDays(30) });
        Assert.Equal(HttpStatusCode.Created, subscription.StatusCode);
        using (var deployResponse = await user.Http.GetAsync("/api/me/deploy"))
        {
            var body = JsonDocument.Parse(await deployResponse.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("subscription", body.GetProperty("access").GetString());
            Assert.Equal(3, body.GetProperty("maxDeployments").GetInt32());
            Assert.Equal(512, body.GetProperty("maxMemoryMb").GetInt32());
            Assert.Equal(0.25, body.GetProperty("maxCpuCores").GetDouble());
            Assert.Equal(1024, body.GetProperty("maxDiskMb").GetInt32());
        }
    }

    [PostgresFact]
    public async Task Deploy_status_returns_betaAccess_false_after_revocation()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var user = await host.CreateUserAsync("deploy-revoked@example.com");

        using var meResponse = await user.Http.GetAsync("/api/me");
        var me = JsonDocument.Parse(await meResponse.Content.ReadAsStringAsync()).RootElement;
        var userId = me.GetProperty("id").GetString()!;

        using var opHttp = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        opHttp.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", OperatorToken);
        opHttp.DefaultRequestHeaders.Add("X-Awid-Csrf", "1");

        // Grant then revoke
        await opHttp.PostAsJsonAsync("/api/operator/beta-entitlements", new { userId, product = "deploy" });
        await opHttp.DeleteAsync($"/api/operator/beta-entitlements/{userId}/deploy");

        using var deployResponse = await user.Http.GetAsync("/api/me/deploy");
        var body = JsonDocument.Parse(await deployResponse.Content.ReadAsStringAsync()).RootElement;
        Assert.False(body.GetProperty("betaAccess").GetBoolean());
    }

    [PostgresFact]
    public async Task Deploy_status_returns_401_when_not_logged_in()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        using var anon = new HttpClient { BaseAddress = host.Gateway.BaseUri };

        using var response = await anon.GetAsync("/api/me/deploy");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
