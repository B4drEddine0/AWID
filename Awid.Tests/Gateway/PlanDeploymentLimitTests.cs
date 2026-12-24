using Awid.Gateway.Billing;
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
/// A plan's two deployment limits, enforced end to end: the subscription in the Gateway's database (activated by a SIGNED Paddle sandbox webhook, or set as such a webhook leaves
/// it) decides the entitlement (<see cref="DeployEntitlementResolver"/>); the Deploy API asks the real Gateway for it at every creation and start
/// (<c>GET /api/internal/users/{id}/entitlements</c>, the real <c>CoreApiClient</c>) and refuses
/// <list type="bullet">
/// <item>a creation when the user already KEEPS the plan's number of deployments, running or stopped (409 "Deployment limit reached"), and</item>
/// <item>a creation or a start when the user already RUNS the plan's number of deployments (409 "Running deployment limit reached").</item>
/// </list>
/// A stopped deployment keeps its saved slot and is never deleted to make room; reaching a limit never stops or deletes anything. Real Gateway, real PostgreSQL (an isolated
/// database per test), real Deploy API endpoints; only the Deploy API's database and Runtime Manager are the in-memory test doubles of <c>DeployApp</c> (no container is
/// started), and Paddle's API is the fake of <see cref="PaddleProviderTests"/>. Skipped without AWID_TEST_POSTGRES.
/// </summary>
public sealed class PlanDeploymentLimitTests
{
    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<JsonElement> EntitlementAsync(ApiClient user) =>
        JsonDocument.Parse(await user.Http.GetStringAsync("/api/me/deploy")).RootElement.Clone();

    private static async Task<(int Running, int Saved)> LimitsAsync(ApiClient user)
    {
        var e = await EntitlementAsync(user);
        Assert.Equal(e.GetProperty("maxSavedProjects").GetInt32(), e.GetProperty("maxDeployments").GetInt32());   // the older single count is the saved count
        return (e.GetProperty("maxActiveDeployments").GetInt32(), e.GetProperty("maxSavedProjects").GetInt32());
    }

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

    /// <summary>The state a downgrade or a cancellation that took effect leaves: the user's subscriptions have ended (canceled).</summary>
    private static async Task EndSubscriptionsAsync(GatewayDeployCompositionTests.Stack stack, Guid userId)
    {
        await using var scope = stack.Host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        foreach (var s in await db.Subscriptions.Where(s => s.UserId == userId).ToListAsync())
        {
            s.Status = SubscriptionStatuses.Cancelled;
            s.CanceledAt = DateTimeOffset.UtcNow;
            s.EndsAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        }
        await db.SaveChangesAsync();
    }

    private static async Task<string> CreatedIdAsync(HttpResponseMessage created, string what)
    {
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{what} answered {(int)created.StatusCode}: {await created.Content.ReadAsStringAsync()}");
        return (await JsonAsync(created)).GetProperty("deploymentId").GetString()!;
    }

    private static async Task<string> CreateAsync(GatewayDeployCompositionTests.Stack stack, Guid userId, string name, double cpuCores = 0.25)
    {
        using var created = await stack.DeployDirectCreateAsync(userId, GatewayDeployCompositionTests.CreateBody(name, userId, cpuCores: cpuCores));
        return await CreatedIdAsync(created, name);
    }

    private static async Task StopAsync(GatewayDeployCompositionTests.Stack stack, Guid userId, string id)
    {
        using var stopped = await stack.DeployDirectPostAsync(userId, $"/api/deploy/deployments/{id}/stop");
        Assert.True(stopped.IsSuccessStatusCode, $"stop of {id} answered {(int)stopped.StatusCode}: {await stopped.Content.ReadAsStringAsync()}");
    }

    private static async Task<HttpResponseMessage> StartAsync(GatewayDeployCompositionTests.Stack stack, Guid userId, string id) =>
        await stack.DeployDirectPostAsync(userId, $"/api/deploy/deployments/{id}/start");

    /// <summary>The saved-projects limit: a creation refused although nothing has to stop; the user is told to delete or upgrade.</summary>
    private static async Task AssertSavedLimitAsync(HttpResponseMessage response, int saved)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await JsonAsync(response);
        Assert.Equal(("Deployment limit reached", 409), (problem.GetProperty("title").GetString(), problem.GetProperty("status").GetInt32()));
        var detail = problem.GetProperty("detail").GetString()!;
        Assert.Contains($"keeps up to {(saved == 1 ? "1 deployment" : $"{saved} deployments")} (running or stopped)", detail);
        Assert.Contains("Nothing was created.", detail);
    }

    /// <summary>The active limit: a creation or a start refused; the user is told to stop one or upgrade.</summary>
    private static async Task AssertActiveLimitAsync(HttpResponseMessage response, int running, string outcome)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await JsonAsync(response);
        Assert.Equal(("Running deployment limit reached", 409), (problem.GetProperty("title").GetString(), problem.GetProperty("status").GetInt32()));
        var detail = problem.GetProperty("detail").GetString()!;
        Assert.Contains($"runs up to {(running == 1 ? "1 deployment" : $"{running} deployments")} at a time", detail);
        Assert.Contains(outcome, detail);
    }

    private static List<Awid.Deploy.Data.Deployment> Mine(GatewayDeployCompositionTests.Stack stack, Guid userId) =>
        stack.DeployApi.Repo.All.Where(d => d.UserId == userId).ToList();

    private static int Running(GatewayDeployCompositionTests.Stack stack, Guid userId) => Mine(stack, userId).Count(Awid.Deploy.Data.Lifecycle.IsActive);

    [PostgresFact]
    public async Task A_paddle_starter_subscription_runs_one_keeps_three_and_never_deletes_a_stopped_deployment_to_make_room()
    {
        var paddle = new PaddleProviderTests.FakePaddle();
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync(freePreview: true,
            gatewaySettings: PaddleProviderTests.Settings(), configureGatewayServices: PaddleProviderTests.UseFake(paddle));
        await OfferAsync(stack, "starter");
        var (starter, starterId) = await stack.CreateUserAsync("starter-limit@example.com", deployAccess: false);
        var (other, otherId) = await stack.CreateUserAsync("free-limit@example.com", deployAccess: false);
        using var _ = starter;
        using var __ = other;

        // Starter, bought through the Paddle sandbox flow: a checkout, then Paddle's SIGNED transaction.completed webhook (verified by the real endpoint).
        Assert.Equal((0, 0), await LimitsAsync(starter));   // Free before paying: no Deploy at all
        using (var change = await starter.Http.PostAsJsonAsync("/api/billing/plan", new { plan = "starter", acceptedPolicyVersion = BillingPolicy.Version }))
            Assert.Equal("checkout", (await JsonAsync(change)).GetProperty("kind").GetString());
        var (checkout, custom) = PaddleProviderTests.LastCheckout(paddle);

        // The same payment, signed with another secret (a forgery): refused before anything is recorded, and the user is still on Free.
        var forged = PaddleEventsTests.Transaction(checkout, PaddleEventsTests.Catalog.Prices["starter"], 500, subscription: Guid.Parse((string)custom["awid_subscription_id"]!),
            invoice: Guid.Parse((string)custom["awid_invoice_id"]!), user: Guid.Parse((string)custom["awid_user_id"]!), subscriptionRef: "sub_01limit0000000000000000000");
        Assert.Equal(HttpStatusCode.BadRequest, await PaddleProviderTests.WebhookAsync(stack.Host, "evt_limit_forged", "transaction.completed", forged, secret: "pdl_ntfset_not_the_destinations_secret"));
        Assert.Equal("none", (await EntitlementAsync(starter)).GetProperty("access").GetString());   // still on Free: no Deploy

        // Paddle's real delivery, signed with the destination's secret: verified, recorded once, applied.
        Assert.Equal(HttpStatusCode.OK, await PaddleProviderTests.PayAsync(stack.Host, paddle, checkout, "starter", "sub_01limit0000000000000000000", "evt_limit_paid"));
        await using (var scope = stack.Host.Gateway.Services.CreateAsyncScope())
        {
            var recorded = await scope.ServiceProvider.GetRequiredService<AwidDbContext>().PaymentProviderEvents.AsNoTracking().SingleAsync();
            Assert.Equal(("evt_limit_paid", "applied", "transaction.completed"), (recorded.EventId, recorded.Outcome, recorded.EventType));
        }
        Assert.Equal(("subscription", "starter"), ((await EntitlementAsync(starter)).GetProperty("access").GetString(), (await EntitlementAsync(starter)).GetProperty("plan").GetString()));
        Assert.Equal((1, 3), await LimitsAsync(starter));

        // The first deployment through the real Gateway proxy; the rest straight to the Deploy API (the proxy limits creations to 5 a minute per user).
        string first;
        using (var created = await starter.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("starter-app-1", starterId)))
            first = await CreatedIdAsync(created, "the first deployment");

        // One runs: a second creation is refused by the ACTIVE limit (1), although 2 more could be kept.
        using (var second = await stack.DeployDirectCreateAsync(starterId, GatewayDeployCompositionTests.CreateBody("starter-app-2", starterId)))
            await AssertActiveLimitAsync(second, 1, "Nothing was created.");
        Assert.Single(Mine(stack, starterId));

        // Stopped, the first keeps its saved slot but frees the running one: the second and then a third can be created (each stopped in turn).
        await StopAsync(stack, starterId, first);
        var appTwo = await CreateAsync(stack, starterId, "starter-app-2");
        await StopAsync(stack, starterId, appTwo);
        var appThree = await CreateAsync(stack, starterId, "starter-app-3");
        Assert.Equal((3, 1), (Mine(stack, starterId).Count, Running(stack, starterId)));

        // Three kept (two stopped, one running): a fourth is refused by the SAVED limit, and still refused once nothing runs at all. Nothing was deleted to make room.
        using (var fourth = await stack.DeployDirectCreateAsync(starterId, GatewayDeployCompositionTests.CreateBody("starter-app-4", starterId)))
            await AssertSavedLimitAsync(fourth, 3);
        await StopAsync(stack, starterId, appThree);
        Assert.Equal(0, Running(stack, starterId));
        using (var fourth = await stack.DeployDirectCreateAsync(starterId, GatewayDeployCompositionTests.CreateBody("starter-app-4", starterId)))
            await AssertSavedLimitAsync(fourth, 3);
        Assert.Equal(3, Mine(stack, starterId).Count);
        Assert.All(Mine(stack, starterId), d => Assert.Null(d.StoppedAt));                        // none deleted
        Assert.Empty(stack.DeployApi.Runtime.StopCalls);                                         // the Runtime was never asked to delete anything

        // Starting a stopped one is the ACTIVE limit's business: the first start is fine, the second is refused and that deployment stays stopped.
        using (var started = await StartAsync(stack, starterId, first)) Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());
        using (var refused = await StartAsync(stack, starterId, appTwo)) await AssertActiveLimitAsync(refused, 1, "Your deployment is still stopped.");
        Assert.Equal("stopped", Mine(stack, starterId).Single(d => d.DeploymentId == appTwo).Status);
        Assert.All(Mine(stack, starterId), d => Assert.Equal((512, 0.25, 1024), (d.MemoryMb, d.CpuCores, d.DiskMb)));   // exactly Starter's per-deployment limits, as requested

        // Another user on the Free plan gets nothing from the first one's plan: AWID Deploy needs a paid plan of their own.
        Assert.Equal((0, 0), await LimitsAsync(other));
        using (var refused = await stack.DeployDirectCreateAsync(otherId, GatewayDeployCompositionTests.CreateBody("free-app-1", otherId)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("Paid plan required", (await JsonAsync(refused)).GetProperty("title").GetString());
        }
        Assert.Empty(Mine(stack, otherId));
        Assert.Equal(3, Mine(stack, starterId).Count);   // and the first user's deployments are unchanged
    }

    [PostgresFact]
    public async Task An_unpaid_starter_checkout_grants_nothing_and_the_verified_payment_opens_the_starter_limit()
    {
        var paddle = new PaddleProviderTests.FakePaddle();
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync(gatewaySettings: PaddleProviderTests.Settings(), configureGatewayServices: PaddleProviderTests.UseFake(paddle));
        await OfferAsync(stack, "starter");
        var (user, userId) = await stack.CreateUserAsync("unpaid@example.com", deployAccess: false);
        using var _ = user;

        using (var change = await user.Http.PostAsJsonAsync("/api/billing/plan", new { plan = "starter", acceptedPolicyVersion = BillingPolicy.Version }))
            Assert.Equal("checkout", (await JsonAsync(change)).GetProperty("kind").GetString());
        using (var refused = await user.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("too-early", userId)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);   // a pending checkout is not a plan
            Assert.Equal("Paid plan required", (await JsonAsync(refused)).GetProperty("title").GetString());
        }
        Assert.Empty(stack.DeployApi.Repo.All);

        var (checkout, _) = PaddleProviderTests.LastCheckout(paddle);
        Assert.Equal(HttpStatusCode.OK, await PaddleProviderTests.PayAsync(stack.Host, paddle, checkout, "starter", "sub_01unpaid000000000000000000", "evt_unpaid_paid"));
        using (var created = await user.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("now-paid", userId)))
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    }

    /// <summary>
    /// Every plan's two limits, as the Deploy API enforces them with the real Gateway's answer: exactly <paramref name="running"/> may run and exactly <paramref name="saved"/> may
    /// be kept; a stopped deployment keeps its saved slot; starts are bound by the running limit. Creations go straight to the Deploy API (as the Gateway forwards them) because
    /// the Gateway proxy also limits creations to 5 a minute per user. Each request asks for exactly the plan's memory and CPU ceilings (and 1024 MB of disk), which is accepted and recorded.
    /// </summary>
    [PostgresTheory]
    [InlineData("starter", 1, 3, 512, 0.25, 1024)]
    [InlineData("pro", 2, 5, 512, 0.25, 1024)]
    [InlineData("business", 3, 10, 512, 0.5, 1024)]   // disk: the request asks for 1024 MB, below Business's 2048
    public async Task Each_plan_runs_exactly_its_active_limit_and_keeps_exactly_its_saved_limit(string plan, int running, int saved, int memoryMb, double cpuCores, int diskMb)
    {
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync();
        var (user, userId) = await stack.CreateUserAsync($"{plan}-plan@example.com", deployAccess: false);
        using var _ = user;
        await PaidSubscriptionAsync(stack, userId, plan);   // only the paid plans include AWID Deploy
        var limits = PlanCatalog.Find(plan)!.Limits;
        Assert.Equal((running, saved, memoryMb, cpuCores), (limits.MaxActiveDeployments, limits.MaxSavedProjects, limits.MaxMemoryMb, limits.MaxCpuCores));   // the catalog says the same
        Assert.Equal((running, saved), await LimitsAsync(user));                                                                                              // and so does the Gateway

        // Up to the running limit: created and running.
        var ids = new List<string>();
        for (var n = 1; n <= running; n++) ids.Add(await CreateAsync(stack, userId, $"{plan}-app-{n}", cpuCores));
        using (var over = await stack.DeployDirectCreateAsync(userId, GatewayDeployCompositionTests.CreateBody($"{plan}-app-over", userId)))
            await AssertActiveLimitAsync(over, running, "Nothing was created.");

        // Stop one, create one, until the saved limit: each stopped deployment keeps its slot.
        while (ids.Count < saved)
        {
            await StopAsync(stack, userId, ids.First(id => Awid.Deploy.Data.Lifecycle.IsActive(Mine(stack, userId).Single(d => d.DeploymentId == id))));
            ids.Add(await CreateAsync(stack, userId, $"{plan}-app-{ids.Count + 1}", cpuCores));
        }
        Assert.Equal((saved, running), (Mine(stack, userId).Count, Running(stack, userId)));
        using (var over = await stack.DeployDirectCreateAsync(userId, GatewayDeployCompositionTests.CreateBody($"{plan}-app-over", userId)))
            await AssertSavedLimitAsync(over, saved);

        // Everything stopped: still at the saved limit (stopped deployments are kept, never deleted to make room).
        foreach (var id in ids.Where(id => Awid.Deploy.Data.Lifecycle.IsActive(Mine(stack, userId).Single(d => d.DeploymentId == id))).ToList()) await StopAsync(stack, userId, id);
        Assert.Equal(0, Running(stack, userId));
        using (var over = await stack.DeployDirectCreateAsync(userId, GatewayDeployCompositionTests.CreateBody($"{plan}-app-over", userId)))
            await AssertSavedLimitAsync(over, saved);

        // Starting: exactly the running limit, then refused (the deployment stays stopped).
        for (var n = 0; n < running; n++)
            using (var started = await StartAsync(stack, userId, ids[n])) Assert.True(started.IsSuccessStatusCode, $"{plan}: start {n + 1} of {running}: {await started.Content.ReadAsStringAsync()}");
        using (var refused = await StartAsync(stack, userId, ids[running])) await AssertActiveLimitAsync(refused, running, "Your deployment is still stopped.");
        Assert.Equal(running, Running(stack, userId));

        var mine = Mine(stack, userId);
        Assert.Equal(saved, mine.Count);
        Assert.All(mine, d => Assert.Null(d.StoppedAt));
        Assert.Empty(stack.DeployApi.Runtime.StopCalls);
        Assert.All(mine, d => Assert.Equal((memoryMb, cpuCores, diskMb), (d.MemoryMb, d.CpuCores, d.DiskMb)));
    }

    /// <summary>
    /// A downgrade (Business to Starter) takes effect for NEW creations and starts only: the deployments that run keep running (the Runtime is not asked to stop or delete anything)
    /// with the resources they were started with, the stopped ones are kept although the new plan keeps fewer, and a later start counts against the new plan. An upgrade opens
    /// the higher limits again at once. When the paid plan ENDS (Free), nothing is stopped or deleted at that moment either, but nothing can be created or started any more (the
    /// running ones are stopped later, after the grace period, by the Deploy API's EligibilityEnforcer: EligibilityEnforcerTests).
    /// </summary>
    [PostgresFact]
    public async Task A_downgrade_stops_and_deletes_nothing_and_applies_the_new_limits_only_to_new_creations_and_starts()
    {
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync();
        var (user, userId) = await stack.CreateUserAsync("downgrade@example.com", deployAccess: false);
        using var _ = user;
        await PaidSubscriptionAsync(stack, userId, PlanCatalog.Business);

        // Business: 3 running, 2 more kept stopped (5 of 10).
        var ids = new List<string>();
        for (var n = 1; n <= 5; n++)
        {
            if (n > 3) await StopAsync(stack, userId, ids[n - 4]);   // stop one of the first three to make room for the next
            ids.Add(await CreateAsync(stack, userId, $"biz-app-{n}"));   // resources within every plan: this test is about the COUNTS (resources after a downgrade: PlanSavedConfigurationTests)
        }
        Assert.Equal((5, 3), (Mine(stack, userId).Count, Running(stack, userId)));
        var suspendsBefore = stack.DeployApi.Runtime.SuspendCalls.Count;
        var startsBefore = stack.DeployApi.Runtime.StartCalls.Count;

        // The user moves down to Starter (1 running, 3 saved) while running 3 and keeping 5.
        await EndSubscriptionsAsync(stack, userId);
        await PaidSubscriptionAsync(stack, userId, PlanCatalog.Starter);
        Assert.Equal((1, 3), await LimitsAsync(user));

        // Nothing was stopped or deleted by the change, and the running deployments keep the resources they were started with.
        Assert.Equal((5, 3), (Mine(stack, userId).Count, Running(stack, userId)));
        Assert.Equal(suspendsBefore, stack.DeployApi.Runtime.SuspendCalls.Count);
        Assert.Empty(stack.DeployApi.Runtime.StopCalls);
        Assert.All(Mine(stack, userId).Where(Awid.Deploy.Data.Lifecycle.IsActive), d => Assert.Equal(0.25, d.CpuCores));

        // New creations and starts follow the new plan: over both limits, refused, and nothing changes.
        using (var refused = await stack.DeployDirectCreateAsync(userId, GatewayDeployCompositionTests.CreateBody("biz-app-6", userId)))
            await AssertSavedLimitAsync(refused, 3);
        var stoppedOne = Mine(stack, userId).First(d => !Awid.Deploy.Data.Lifecycle.IsActive(d)).DeploymentId;
        using (var refused = await StartAsync(stack, userId, stoppedOne)) await AssertActiveLimitAsync(refused, 1, "Your deployment is still stopped.");
        Assert.Equal(startsBefore, stack.DeployApi.Runtime.StartCalls.Count);

        // The user stops what runs; one may start again, with exactly its saved resources, and a second start is refused.
        foreach (var d in Mine(stack, userId).Where(Awid.Deploy.Data.Lifecycle.IsActive).ToList()) await StopAsync(stack, userId, d.DeploymentId);
        using (var started = await StartAsync(stack, userId, stoppedOne)) Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());
        Assert.Equal((512, 0.25, 1024), Mine(stack, userId).Where(d => d.DeploymentId == stoppedOne).Select(d => (d.MemoryMb, d.CpuCores, d.DiskMb)).Single());
        var another = Mine(stack, userId).First(d => d.DeploymentId != stoppedOne).DeploymentId;
        using (var refused = await StartAsync(stack, userId, another)) await AssertActiveLimitAsync(refused, 1, "Your deployment is still stopped.");
        Assert.Equal(5, Mine(stack, userId).Count);   // all five still kept

        // An upgrade (Pro: 2 running, 5 saved) opens a second start at once.
        await PaidSubscriptionAsync(stack, userId, PlanCatalog.Pro);
        using (var started = await StartAsync(stack, userId, another)) Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());
        Assert.Equal(2, Running(stack, userId));

        // The paid plan ends altogether (Free): nothing is stopped or deleted at that moment, but nothing can be created or started.
        var suspendsAtEnd = stack.DeployApi.Runtime.SuspendCalls.Count;
        await EndSubscriptionsAsync(stack, userId);
        Assert.Equal((0, 0), await LimitsAsync(user));
        Assert.Equal((5, 2), (Mine(stack, userId).Count, Running(stack, userId)));
        Assert.Equal(suspendsAtEnd, stack.DeployApi.Runtime.SuspendCalls.Count);
        Assert.Empty(stack.DeployApi.Runtime.StopCalls);
        using (var refused = await stack.DeployDirectCreateAsync(userId, GatewayDeployCompositionTests.CreateBody("after-end", userId)))
            Assert.Equal("Paid plan required", (await JsonAsync(refused)).GetProperty("title").GetString());
        var stillStopped = Mine(stack, userId).First(d => !Awid.Deploy.Data.Lifecycle.IsActive(d)).DeploymentId;
        using (var refused = await StartAsync(stack, userId, stillStopped))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }
}
