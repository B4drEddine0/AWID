using System.Net;
using System.Text.Json;
using Awid.ControlPlane.Data;
using Awid.Gateway.ControlPlane;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Gateway;

/// <summary>
/// The plan revision of 2026-12-01 takes nothing away from the customers who held a subscription BEFORE PLANS EXISTED: those rows, positively identified and marked once by the
/// migration <c>MarkLegacyPlanGrants</c> (<c>legacy_entitlement</c>; see <c>LegacyGrantMigrationPostgresTests</c>), keep what their plan granted before the revision until they
/// end or are replaced. An ordinary administrator's grant is NOT grandfathered, however early it was made, and neither is any paid subscription. Replacement through the
/// administration API is in <see cref="AdminApiTests"/>.
/// </summary>
public sealed class PlanGrandfatheringTests
{
    // ---- the rule ---------------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("starter", 3, 3, 0.5, 1024)]
    [InlineData("pro", 6, 6, 1.0, 2048)]
    [InlineData("business", 15, 15, 1.0, 2048)]
    public void A_marked_legacy_grant_keeps_what_its_plan_granted_before_the_revision(string plan, int running, int saved, double cpu, int disk)
    {
        var legacy = PlanCatalog.LimitsFor(plan, legacyEntitlement: true, SubscriptionSources.Admin)!;
        Assert.Equal((running, saved, cpu, disk), (legacy.MaxActiveDeployments, legacy.MaxSavedProjects, legacy.MaxCpuCores, legacy.MaxDiskMb));

        // Never less than a new customer of the same plan gets, in any limit.
        var current = PlanCatalog.Find(plan)!.Limits;
        Assert.Equal(legacy, DeployEntitlementResolver.Combine([legacy, current]));
    }

    [Fact]
    public void Only_the_marker_grandfathers_an_ordinary_grant_and_a_paid_subscription_get_the_revised_limits()
    {
        Assert.Equal(PlanCatalog.Find("pro")!.Limits, PlanCatalog.LimitsFor("pro", legacyEntitlement: false, SubscriptionSources.Admin));    // an ordinary grant, whenever made
        Assert.Equal(PlanCatalog.Find("pro")!.Limits, PlanCatalog.LimitsFor("pro", legacyEntitlement: true, SubscriptionSources.Payment));   // the flag on a payment means nothing
        Assert.Null(PlanCatalog.LimitsFor("platinum", legacyEntitlement: true, SubscriptionSources.Admin));
    }

    [Fact]
    public void Several_subscriptions_together_give_each_limit_at_its_largest_which_for_the_current_plans_is_the_highest_plan()
    {
        // The current plans grow in every limit, so combining them is "the highest plan wins".
        var plans = PlanCatalog.All.Select(p => p.Limits).ToList();
        for (var i = 0; i < plans.Count; i++)
            for (var j = i; j < plans.Count; j++)
                Assert.Equal(plans[j], DeployEntitlementResolver.Combine([plans[i], plans[j]]));

        // A legacy Pro grant next to a paid Business: buying Business never takes away the legacy grant's 6 running deployments or its 1 vCPU.
        var both = DeployEntitlementResolver.Combine([PlanCatalog.LegacyLimits["pro"], PlanCatalog.Find("business")!.Limits])!;
        Assert.Equal(new DeployLimits(MaxActiveDeployments: 6, MaxSavedProjects: 10, MaxMemoryMb: 512, MaxCpuCores: 1.0, MaxDiskMb: 2048, MaxCustomDomains: 10), both);
        Assert.Null(DeployEntitlementResolver.Combine([null, null]));
    }

    // ---- end to end: the Gateway decides, the Deploy API enforces ----------------------------------------------------------------------------

    private static async Task<Guid> SubscriptionAsync(GatewayDeployCompositionTests.Stack stack, Guid userId, string plan, string source, DateTimeOffset createdAt, bool legacy,
        DateTimeOffset? endsAt = null, string? externalRef = null)
    {
        await using var scope = stack.Host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        var id = Guid.CreateVersion7();
        db.Subscriptions.Add(new Subscription
        {
            Id = id, UserId = userId, Product = "deploy", Plan = plan, Status = SubscriptionStatuses.Active, Source = source, LegacyEntitlement = legacy, ExternalRef = externalRef,
            Provider = source == SubscriptionSources.Payment ? "paddle" : null, AmountMinor = source == SubscriptionSources.Payment ? PlanCatalog.ChargedAmount(PlanCatalog.Find(plan)!) : 0,
            Currency = PlanCatalog.ChargeCurrency, StartsAt = createdAt, EndsAt = endsAt ?? DateTimeOffset.UtcNow.AddMonths(1), CreatedAt = createdAt,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<JsonElement> DeployStatusAsync(ApiClient user) => JsonDocument.Parse(await user.Http.GetStringAsync("/api/me/deploy")).RootElement.Clone();

    private static async Task<(string? Access, int Running, int Saved, double Cpu)> LimitsAsync(ApiClient user)
    {
        var e = await DeployStatusAsync(user);
        return (e.GetProperty("access").GetString(), e.GetProperty("maxActiveDeployments").GetInt32(), e.GetProperty("maxSavedProjects").GetInt32(), e.GetProperty("maxCpuCores").GetDouble());
    }

    [PostgresFact]
    public async Task A_migrated_legacy_grant_keeps_its_old_limits_while_an_ordinary_grant_from_the_same_day_gets_the_revised_ones()
    {
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync();
        var (legacy, legacyId) = await stack.CreateUserAsync("legacy-grant@example.com", deployAccess: false);
        var (ordinary, ordinaryId) = await stack.CreateUserAsync("ordinary-grant@example.com", deployAccess: false);
        using var _ = legacy;
        using var __ = ordinary;
        var sameDay = new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);   // both made long before the revision
        await SubscriptionAsync(stack, legacyId, "pro", SubscriptionSources.Admin, sameDay, legacy: true, externalRef: "contract 42");
        await SubscriptionAsync(stack, ordinaryId, "pro", SubscriptionSources.Admin, sameDay, legacy: false, externalRef: "admin grant by admin@example.com");

        Assert.Equal(("subscription", 6, 6, 1.0), await LimitsAsync(legacy));      // what Pro granted before the revision
        Assert.Equal(("subscription", 2, 5, 0.25), await LimitsAsync(ordinary));   // the revised Pro: an early date alone grandfathers nothing

        // Enforced by the Deploy API with the real Gateway's answer: the legacy grant still runs three at once at 1 vCPU; the ordinary one stops at two, at 0.25.
        for (var n = 1; n <= 3; n++)
        {
            using var created = await stack.DeployDirectCreateAsync(legacyId, GatewayDeployCompositionTests.CreateBody($"legacy-app-{n}", legacyId, cpuCores: 1.0));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }
        Assert.All(stack.DeployApi.Repo.All.Where(d => d.UserId == legacyId), d => Assert.Equal(1.0, d.CpuCores));
        using (var refused = await stack.DeployDirectCreateAsync(ordinaryId, GatewayDeployCompositionTests.CreateBody("ordinary-app-1", ordinaryId, cpuCores: 1.0)))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);   // 1 vCPU is the legacy grant's exception, not the revised Pro's
        for (var n = 1; n <= 2; n++)
        {
            using var created = await stack.DeployDirectCreateAsync(ordinaryId, GatewayDeployCompositionTests.CreateBody($"ordinary-app-{n}", ordinaryId));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }
        using (var third = await stack.DeployDirectCreateAsync(ordinaryId, GatewayDeployCompositionTests.CreateBody("ordinary-app-3", ordinaryId)))
            Assert.Equal((HttpStatusCode.Conflict, "Running deployment limit reached"), (third.StatusCode, JsonDocument.Parse(await third.Content.ReadAsStringAsync()).RootElement.GetProperty("title").GetString()));
        Assert.All(stack.DeployApi.Repo.All.Where(d => d.UserId == ordinaryId), d => Assert.Equal(0.25, d.CpuCores));
    }

    [PostgresFact]
    public async Task A_legacy_grant_ends_when_it_expires_and_its_running_deployments_are_not_touched()
    {
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync();
        var (user, userId) = await stack.CreateUserAsync("expiring-legacy@example.com", deployAccess: false);
        using var _ = user;
        var subscription = await SubscriptionAsync(stack, userId, "business", SubscriptionSources.Admin, new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero), legacy: true);
        Assert.Equal(("subscription", 15, 15, 1.0), await LimitsAsync(user));
        for (var n = 1; n <= 4; n++)
        {
            using var created = await stack.DeployDirectCreateAsync(userId, GatewayDeployCompositionTests.CreateBody($"biz-{n}", userId));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        // The grant reaches its end: no plan any more (the Free plan is off here), so nothing new may be created; what runs keeps running.
        await using (var scope = stack.Host.Gateway.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
            var row = await db.Subscriptions.SingleAsync(s => s.Id == subscription);
            row.EndsAt = DateTimeOffset.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }
        Assert.Equal("none", (await DeployStatusAsync(user)).GetProperty("access").GetString());
        using (var refused = await stack.DeployDirectCreateAsync(userId, GatewayDeployCompositionTests.CreateBody("biz-5", userId)))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(4, stack.DeployApi.Repo.All.Count(d => d.UserId == userId && Awid.Deploy.Data.Lifecycle.IsActive(d)));
        Assert.Empty(stack.DeployApi.Runtime.StopCalls);
        Assert.Empty(stack.DeployApi.Runtime.SuspendCalls);

        // A new subscription after the legacy one ended is an ordinary one: the revised limits.
        await SubscriptionAsync(stack, userId, "business", SubscriptionSources.Payment, DateTimeOffset.UtcNow.AddMinutes(-1), legacy: false);
        Assert.Equal(("subscription", 3, 10, 0.5), await LimitsAsync(user));
    }

    [PostgresFact]
    public async Task Buying_a_plan_next_to_a_legacy_grant_never_gives_less_than_the_legacy_grant()
    {
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync();
        var (user, userId) = await stack.CreateUserAsync("legacy-buys@example.com", deployAccess: false);
        using var _ = user;
        await SubscriptionAsync(stack, userId, "pro", SubscriptionSources.Admin, new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), legacy: true);
        await SubscriptionAsync(stack, userId, "business", SubscriptionSources.Payment, DateTimeOffset.UtcNow.AddMinutes(-1), legacy: false);

        var status = await DeployStatusAsync(user);
        Assert.Equal("business", status.GetProperty("plan").GetString());                 // the highest plan names the account
        Assert.Equal(("subscription", 6, 10, 1.0), await LimitsAsync(user));              // and each limit is the larger of the two
    }
}
