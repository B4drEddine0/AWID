using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Gateway;

/// <summary>
/// Tests for M7 subscription management:
/// <c>POST /api/operator/subscriptions</c>, <c>DELETE /api/operator/subscriptions/{id}</c>,
/// and their effect on <c>GET /api/me/deploy</c>.
/// </summary>
public sealed class SubscriptionTests
{
    private static readonly string OperatorToken = "operator-subscription-test-secret";
    private static readonly string OperatorHash =
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OperatorToken))).ToLowerInvariant();

    private static Dictionary<string, string?> Settings() =>
        new() { ["Gateway:OperatorTokenSha256"] = OperatorHash };

    private HttpClient CreateOperatorClient(GatewayHost gateway)
    {
        var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", OperatorToken);
        http.DefaultRequestHeaders.Add("X-Awid-Csrf", "1");
        return http;
    }

    // ---- Grant subscription -------------------------------------------------------------

    [PostgresFact]
    public async Task Grant_subscription_returns_201_and_deploy_status_shows_limits()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var user = await host.CreateUserAsync("sub-grant@example.com");

        using var meResponse = await user.Http.GetAsync("/api/me");
        var me = JsonDocument.Parse(await meResponse.Content.ReadAsStringAsync()).RootElement;
        var userId = me.GetProperty("id").GetString()!;

        using var opHttp = CreateOperatorClient(host.Gateway);

        var grantBody = new
        {
            userId,
            product = "deploy",
            plan = "starter",
            startsAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            endsAt = DateTimeOffset.UtcNow.AddDays(30),
            externalRef = "test_ref_001",
        };
        using var grantResponse = await opHttp.PostAsJsonAsync("/api/operator/subscriptions", grantBody);
        Assert.Equal(HttpStatusCode.Created, grantResponse.StatusCode);

        var subBody = JsonDocument.Parse(await grantResponse.Content.ReadAsStringAsync()).RootElement;
        Assert.True(subBody.TryGetProperty("subscriptionId", out _));

        // Deploy status should now show access
        using var deployResponse = await user.Http.GetAsync("/api/me/deploy");
        var deploy = JsonDocument.Parse(await deployResponse.Content.ReadAsStringAsync()).RootElement;
        // betaAccess=false (subscription, not beta), but limits are set
        Assert.Equal(3, deploy.GetProperty("maxDeployments").GetInt32());   // the Starter plan (PlanCatalog)
        Assert.Equal(512, deploy.GetProperty("maxMemoryMb").GetInt32());
    }

    [PostgresFact]
    public async Task Grant_subscription_pro_plan_returns_higher_limits()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var user = await host.CreateUserAsync("sub-pro@example.com");

        using var meResponse = await user.Http.GetAsync("/api/me");
        var userId = JsonDocument.Parse(await meResponse.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;

        using var opHttp = CreateOperatorClient(host.Gateway);

        await opHttp.PostAsJsonAsync("/api/operator/subscriptions", new
        {
            userId,
            product = "deploy",
            plan = "pro",
            startsAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            endsAt = DateTimeOffset.UtcNow.AddDays(30),
        });

        using var deployResponse = await user.Http.GetAsync("/api/me/deploy");
        var deploy = JsonDocument.Parse(await deployResponse.Content.ReadAsStringAsync()).RootElement;
        // The Pro plan (PlanCatalog): 2 running, 5 saved, 512 MB, 0.25 CPU, 1 GB each.
        Assert.Equal(2, deploy.GetProperty("maxActiveDeployments").GetInt32());
        Assert.Equal(5, deploy.GetProperty("maxSavedProjects").GetInt32());
        Assert.Equal(5, deploy.GetProperty("maxDeployments").GetInt32());   // the older single count is the saved count
        Assert.Equal(512, deploy.GetProperty("maxMemoryMb").GetInt32());
        Assert.Equal(0.25, deploy.GetProperty("maxCpuCores").GetDouble());
        Assert.Equal(1024, deploy.GetProperty("maxDiskMb").GetInt32());
    }

    [PostgresFact]
    public async Task Grant_subscription_with_invalid_plan_returns_400()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var user = await host.CreateUserAsync("sub-badplan@example.com");

        using var meResponse = await user.Http.GetAsync("/api/me");
        var userId = JsonDocument.Parse(await meResponse.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;

        using var opHttp = CreateOperatorClient(host.Gateway);
        using var response = await opHttp.PostAsJsonAsync("/api/operator/subscriptions", new
        {
            userId,
            product = "deploy",
            plan = "enterprise", // Not a valid plan
            startsAt = DateTimeOffset.UtcNow,
            endsAt = DateTimeOffset.UtcNow.AddDays(30),
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [PostgresFact]
    public async Task Grant_subscription_without_endsAt_returns_400()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var user = await host.CreateUserAsync("sub-noend@example.com");

        using var meResponse = await user.Http.GetAsync("/api/me");
        var userId = JsonDocument.Parse(await meResponse.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;

        using var opHttp = CreateOperatorClient(host.Gateway);
        using var response = await opHttp.PostAsJsonAsync("/api/operator/subscriptions", new
        {
            userId,
            product = "deploy",
            plan = "starter",
            // No endsAt
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // ---- Cancel subscription ------------------------------------------------------------

    [PostgresFact]
    public async Task Cancel_subscription_removes_access()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var user = await host.CreateUserAsync("sub-cancel@example.com");

        using var meResponse = await user.Http.GetAsync("/api/me");
        var userId = JsonDocument.Parse(await meResponse.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;

        using var opHttp = CreateOperatorClient(host.Gateway);

        // Grant subscription
        using var grantResponse = await opHttp.PostAsJsonAsync("/api/operator/subscriptions", new
        {
            userId,
            product = "deploy",
            plan = "starter",
            startsAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            endsAt = DateTimeOffset.UtcNow.AddDays(30),
        });
        Assert.Equal(HttpStatusCode.Created, grantResponse.StatusCode);
        var subId = JsonDocument.Parse(await grantResponse.Content.ReadAsStringAsync()).RootElement
            .GetProperty("subscriptionId").GetString()!;

        // Cancel subscription
        using var cancelResponse = await opHttp.DeleteAsync($"/api/operator/subscriptions/{subId}");
        Assert.Equal(HttpStatusCode.NoContent, cancelResponse.StatusCode);

        // Access should now be removed
        using var deployResponse = await user.Http.GetAsync("/api/me/deploy");
        var deploy = JsonDocument.Parse(await deployResponse.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(0, deploy.GetProperty("maxDeployments").GetInt32());
    }

    [PostgresFact]
    public async Task Cancel_nonexistent_subscription_returns_404()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        using var opHttp = CreateOperatorClient(host.Gateway);

        using var response = await opHttp.DeleteAsync($"/api/operator/subscriptions/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---- Beta takes priority over subscription ------------------------------------------

    [PostgresFact]
    public async Task A_beta_entry_next_to_a_paid_subscription_changes_nothing_the_subscription_decides()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var user = await host.CreateUserAsync("sub-beta-priority@example.com");

        using var meResponse = await user.Http.GetAsync("/api/me");
        var userId = JsonDocument.Parse(await meResponse.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;

        using var opHttp = CreateOperatorClient(host.Gateway);

        // Grant a pro subscription
        await opHttp.PostAsJsonAsync("/api/operator/subscriptions", new
        {
            userId,
            product = "deploy",
            plan = "pro",
            startsAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            endsAt = DateTimeOffset.UtcNow.AddDays(30),
        });

        // A former beta allowlist entry next to it: the beta allowlist no longer grants anything, so the paid plan alone decides.
        await opHttp.PostAsJsonAsync("/api/operator/beta-entitlements", new { userId, product = "deploy" });

        using var deployResponse = await user.Http.GetAsync("/api/me/deploy");
        var deploy = JsonDocument.Parse(await deployResponse.Content.ReadAsStringAsync()).RootElement;
        Assert.False(deploy.GetProperty("betaAccess").GetBoolean());
        Assert.Equal("subscription", deploy.GetProperty("access").GetString());
        Assert.Equal(5, deploy.GetProperty("maxDeployments").GetInt32()); // Pro's limits (5 kept)
    }
}
