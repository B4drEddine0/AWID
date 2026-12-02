using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Awid.ControlPlane.Data;
using Awid.Gateway.ControlPlane;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Gateway;

/// <summary>
/// A plan's deployment limit, enforced end to end: the subscription in the Gateway's database (activated by a SIGNED Paddle sandbox webhook, or set as such a webhook leaves it)
/// decides the entitlement (<see cref="DeployEntitlementResolver"/>); the Deploy API asks the real Gateway for it at every creation
/// (<c>GET /api/internal/users/{id}/entitlements</c>, the real <c>CoreApiClient</c>) and refuses the deployment over the limit (<c>TryCreateAsync</c>: 409 "Deployment limit
/// reached"). Real Gateway, real PostgreSQL (an isolated database per test), real Deploy API endpoints; only the Deploy API's database and Runtime Manager are the in-memory test
/// doubles of <c>DeployApp</c> (no container is started), and Paddle's API is the fake of <see cref="PaddleProviderTests"/>. Skipped without AWID_TEST_POSTGRES.
/// </summary>
public sealed class PlanDeploymentLimitTests
{
    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<JsonElement> EntitlementAsync(ApiClient user) =>
        JsonDocument.Parse(await user.Http.GetStringAsync("/api/me/deploy")).RootElement.Clone();

    private static async Task OfferAsync(GatewayDeployCompositionTests.Stack stack, params string[] plans)
    {
        await using var scope = stack.Host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        foreach (var plan in plans) db.PlatformSettings.Add(new PlatformSetting { Key = $"plans.{plan}.available", Value = "true", UpdatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
    }

    /// <summary>The state a verified Paddle payment leaves: an active, paid subscription for this month.</summary>
    private static async Task PaidSubscriptionAsync(GatewayDeployCompositionTests.Stack stack, Guid userId, string plan)
    {
        await using var scope = stack.Host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        var now = DateTimeOffset.UtcNow;
        db.Subscriptions.Add(new Subscription
        {
            Id = Guid.CreateVersion7(), UserId = userId, Product = "deploy", Plan = plan, Status = SubscriptionStatuses.Active, Source = SubscriptionSources.Payment, Provider = "paddle",
            ProviderSubscriptionRef = $"sub_{Guid.NewGuid():N}", AmountMinor = PlanCatalog.ChargedAmount(PlanCatalog.Find(plan)!), Currency = PlanCatalog.ChargeCurrency,
            StartsAt = now.AddMinutes(-1), EndsAt = now.AddMonths(1), CreatedAt = now,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> UserIdAsync(ApiClient user) =>
        Guid.Parse(JsonDocument.Parse(await user.Http.GetStringAsync("/api/me")).RootElement.GetProperty("id").GetString()!);

    private static async Task AssertLimitReachedAsync(HttpResponseMessage response, int limit)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await JsonAsync(response);
        Assert.Equal(("Deployment limit reached", 409), (problem.GetProperty("title").GetString(), problem.GetProperty("status").GetInt32()));
        Assert.Equal($"You have reached your limit of {limit} deployment(s). Delete an existing deployment to create a new one.", problem.GetProperty("detail").GetString());
    }

    [PostgresFact]
    public async Task A_paddle_starter_subscription_allows_three_deployments_refuses_a_fourth_and_leaves_another_users_free_limit_alone()
    {
        var paddle = new PaddleProviderTests.FakePaddle();
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync(freePreview: true,
            gatewaySettings: PaddleProviderTests.Settings(), configureGatewayServices: PaddleProviderTests.UseFake(paddle));
        await OfferAsync(stack, "starter");
        var (starter, starterId) = await stack.CreateUserAsync("starter-limit@example.com", betaAccess: false);
        var (other, otherId) = await stack.CreateUserAsync("free-limit@example.com", betaAccess: false);
        using var _ = starter;
        using var __ = other;

        // Starter, bought through the Paddle sandbox flow: a checkout, then Paddle's SIGNED transaction.completed webhook (verified by the real endpoint).
        Assert.Equal(2, (await EntitlementAsync(starter)).GetProperty("maxDeployments").GetInt32());   // Free (the preview) before paying
        using (var change = await starter.Http.PostAsJsonAsync("/api/billing/plan", new { plan = "starter" }))
            Assert.Equal("checkout", (await JsonAsync(change)).GetProperty("kind").GetString());
        var (checkout, custom) = PaddleProviderTests.LastCheckout(paddle);

        // The same payment, signed with another secret (a forgery): refused before anything is recorded, and the user is still on Free.
        var forged = PaddleEventsTests.Transaction(checkout, PaddleEventsTests.Catalog.Prices["starter"], 500, subscription: Guid.Parse((string)custom["awid_subscription_id"]!),
            invoice: Guid.Parse((string)custom["awid_invoice_id"]!), user: Guid.Parse((string)custom["awid_user_id"]!), subscriptionRef: "sub_01limit0000000000000000000");
        Assert.Equal(HttpStatusCode.BadRequest, await PaddleProviderTests.WebhookAsync(stack.Host, "evt_limit_forged", "transaction.completed", forged, secret: "pdl_ntfset_not_the_destinations_secret"));
        Assert.Equal(("preview", 2), ((await EntitlementAsync(starter)).GetProperty("access").GetString(), (await EntitlementAsync(starter)).GetProperty("maxDeployments").GetInt32()));

        // Paddle's real delivery, signed with the destination's secret: verified, recorded once, applied.
        Assert.Equal(HttpStatusCode.OK, await PaddleProviderTests.PayAsync(stack.Host, paddle, checkout, "starter", "sub_01limit0000000000000000000", "evt_limit_paid"));
        await using (var scope = stack.Host.Gateway.Services.CreateAsyncScope())
        {
            var recorded = await scope.ServiceProvider.GetRequiredService<AwidDbContext>().PaymentProviderEvents.AsNoTracking().SingleAsync();
            Assert.Equal(("evt_limit_paid", "applied", "transaction.completed"), (recorded.EventId, recorded.Outcome, recorded.EventType));
        }
        var entitlement = await EntitlementAsync(starter);
        Assert.Equal(("subscription", "starter", 3), (entitlement.GetProperty("access").GetString(), entitlement.GetProperty("plan").GetString(), entitlement.GetProperty("maxDeployments").GetInt32()));

        // 0 -> 1 -> 2 -> 3: accepted, through the real Gateway proxy and the real Deploy API.
        for (var n = 1; n <= 3; n++)
        {
            using var created = await starter.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody($"starter-app-{n}", starterId));
            Assert.True(created.StatusCode == HttpStatusCode.Created, $"deployment {n} of 3 answered {(int)created.StatusCode}: {await created.Content.ReadAsStringAsync()}");
            Assert.Equal(n, stack.DeployApi.Repo.All.Count(d => d.UserId == starterId));
        }

        // 3 -> 4: refused (409), nothing stored, nothing started.
        using (var fourth = await starter.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("starter-app-4", starterId)))
            await AssertLimitReachedAsync(fourth, 3);
        Assert.Equal(3, stack.DeployApi.Repo.All.Count(d => d.UserId == starterId));
        Assert.Equal(3, stack.DeployApi.Runtime.StartCalls.Count);
        Assert.All(stack.DeployApi.Repo.All, d => Assert.Equal((512, 0.5, 1024), (d.MemoryMb, d.CpuCores, d.DiskMb)));   // Starter's per-deployment limits (the request asked for 1 vCPU)

        // Another user is not affected by the first one's limit: on Free, two deployments, then their own limit (2).
        Assert.Equal(("preview", 2), ((await EntitlementAsync(other)).GetProperty("access").GetString(), (await EntitlementAsync(other)).GetProperty("maxDeployments").GetInt32()));
        for (var n = 1; n <= 2; n++)
        {
            using var created = await other.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody($"free-app-{n}", otherId));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }
        using (var third = await other.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("free-app-3", otherId)))
            await AssertLimitReachedAsync(third, 2);
        Assert.All(stack.DeployApi.Repo.All.Where(d => d.UserId == otherId), d => Assert.Equal((256, 0.5, 512), (d.MemoryMb, d.CpuCores, d.DiskMb)));   // Free's limits
        Assert.Equal(3, stack.DeployApi.Repo.All.Count(d => d.UserId == starterId));   // and the first user's count is unchanged
    }

    [PostgresFact]
    public async Task An_unpaid_starter_checkout_grants_nothing_and_the_verified_payment_opens_the_starter_limit()
    {
        var paddle = new PaddleProviderTests.FakePaddle();
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync(gatewaySettings: PaddleProviderTests.Settings(), configureGatewayServices: PaddleProviderTests.UseFake(paddle));
        await OfferAsync(stack, "starter");
        var (user, userId) = await stack.CreateUserAsync("unpaid@example.com", betaAccess: false);
        using var _ = user;

        using (var change = await user.Http.PostAsJsonAsync("/api/billing/plan", new { plan = "starter" }))
            Assert.Equal("checkout", (await JsonAsync(change)).GetProperty("kind").GetString());
        using (var refused = await user.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("too-early", userId)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);   // a pending checkout is not a plan
            Assert.Equal("Beta access required", (await JsonAsync(refused)).GetProperty("title").GetString());
        }
        Assert.Empty(stack.DeployApi.Repo.All);

        var (checkout, _) = PaddleProviderTests.LastCheckout(paddle);
        Assert.Equal(HttpStatusCode.OK, await PaddleProviderTests.PayAsync(stack.Host, paddle, checkout, "starter", "sub_01unpaid000000000000000000", "evt_unpaid_paid"));
        using (var created = await user.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("now-paid", userId)))
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    }

    /// <summary>
    /// Every plan's limit, as the Deploy API enforces it with the real Gateway's answer. Creations go straight to the Deploy API (as the Gateway forwards them) because the Gateway
    /// proxy also limits creations to 5 a minute per user, which is below Pro's and Business's allowances.
    /// </summary>
    [PostgresTheory]
    [InlineData("free", 2, 256, 0.5, 512)]
    [InlineData("starter", 3, 512, 0.5, 1024)]
    [InlineData("pro", 6, 512, 1.0, 1024)]   // disk: the request asks for 1024 MB, below Pro's 2048
    [InlineData("business", 15, 512, 1.0, 1024)]
    public async Task Each_plan_allows_exactly_its_number_of_deployments_and_its_per_deployment_limits(string plan, int limit, int memoryMb, double cpuCores, int diskMb)
    {
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync(freePreview: plan == PlanCatalog.Free);
        var (user, userId) = await stack.CreateUserAsync($"{plan}-plan@example.com", betaAccess: false);
        using var _ = user;
        if (plan != PlanCatalog.Free) await PaidSubscriptionAsync(stack, userId, plan);
        Assert.Equal(PlanCatalog.Find(plan)!.Limits.MaxDeployments, limit);   // the catalog says the same

        for (var n = 1; n <= limit; n++)
        {
            using var created = await stack.DeployDirectCreateAsync(userId, GatewayDeployCompositionTests.CreateBody($"{plan}-app-{n}", userId));
            Assert.True(created.StatusCode == HttpStatusCode.Created, $"{plan}: deployment {n} of {limit} answered {(int)created.StatusCode}: {await created.Content.ReadAsStringAsync()}");
        }
        using (var over = await stack.DeployDirectCreateAsync(userId, GatewayDeployCompositionTests.CreateBody($"{plan}-app-over", userId)))
            await AssertLimitReachedAsync(over, limit);

        var mine = stack.DeployApi.Repo.All.Where(d => d.UserId == userId).ToList();
        Assert.Equal(limit, mine.Count);
        Assert.All(mine, d => Assert.Equal((memoryMb, cpuCores, diskMb), (d.MemoryMb, d.CpuCores, d.DiskMb)));
        Assert.Equal(limit, stack.DeployApi.Runtime.StartCalls.Count);
    }
}
