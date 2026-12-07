using Awid.Gateway.ControlPlane;

namespace Awid.Tests.Gateway;

/// <summary>The custom-domain allowance in the one plan catalog, what beta and legacy grants get, and the proxy's per-user budget for domain changes.</summary>
public sealed class CustomDomainPlanTests
{
    [Fact]
    public void Each_plan_includes_its_custom_domain_allowance_and_prices_and_resources_are_unchanged()
    {
        Assert.Equal(new[] { ("free", 0), ("starter", 1), ("pro", 3), ("business", 10) }, PlanCatalog.All.Select(p => (p.Id, p.Limits.MaxCustomDomains)));
        Assert.Equal(new[] { 0L, 500, 1500, 2900 }, PlanCatalog.All.Select(PlanCatalog.ChargedAmount));
        Assert.Equal(new[] { (0, 0), (1, 3), (2, 5), (3, 10) }, PlanCatalog.All.Select(p => (p.Limits.MaxActiveDeployments, p.Limits.MaxSavedProjects)));   // Free: no Deploy
        Assert.Contains("Not included", PlanCatalog.Find("free")!.Policies.CustomDomains);
        Assert.Contains("Up to 3 custom domains", PlanCatalog.Find("pro")!.Policies.CustomDomains);
    }

    [Fact]
    public void A_legacy_grant_gets_its_plans_current_allowance_and_the_Free_plan_has_none()
    {
        Assert.Equal(0, PlanCatalog.Find("free")!.Limits.MaxCustomDomains);   // Free includes no Deploy at all, so no custom domains
        foreach (var plan in PlanCatalog.All)
            Assert.Equal(plan.Limits.MaxCustomDomains, PlanCatalog.LegacyLimits[plan.Id].MaxCustomDomains);
        // Combining a legacy grant with a paid plan keeps the larger allowance.
        Assert.Equal(10, DeployEntitlementResolver.Combine([PlanCatalog.LegacyLimits["pro"], PlanCatalog.Find("business")!.Limits])!.MaxCustomDomains);
    }

    [Theory]
    [InlineData("POST", "/api/deploy/deployments/abc/domains", true)]
    [InlineData("POST", "/API/DEPLOY/DEPLOYMENTS/abc/DOMAINS", true)]                                                     // the Deploy API's router ignores case: so must this
    [InlineData("POST", "/api/deploy/deployments/abc/Domains/", true)]
    [InlineData("POST", "/api/deploy/deployments/abc/domains/9b1c7f1e-0000-0000-0000-000000000000/verify", true)]
    [InlineData("POST", "/api/deploy/deployments/abc/DoMaInS/9b1c7f1e-0000-0000-0000-000000000000/VeRiFy", true)]
    [InlineData("POST", "/api/deploy/deployments/abc/domains/9b1c7f1e-0000-0000-0000-000000000000/suspend", true)]
    [InlineData("POST", "/api/deploy/deployments/abc/domains/9b1c7f1e-0000-0000-0000-000000000000/RESUME", true)]
    [InlineData("DELETE", "/api/deploy/deployments/abc/domains/9b1c7f1e-0000-0000-0000-000000000000", true)]
    [InlineData("DELETE", "/api/deploy/deployments/abc/DOMAINS/9b1c7f1e-0000-0000-0000-000000000000", true)]
    [InlineData("GET", "/api/deploy/deployments/abc/domains", false)]                                                   // reading is never throttled
    [InlineData("GET", "/api/deploy/deployments/abc/domains/9b1c7f1e-0000-0000-0000-000000000000", false)]
    [InlineData("POST", "/api/deploy/deployments/abc/domains/9b1c7f1e-0000-0000-0000-000000000000/other", false)]
    [InlineData("DELETE", "/api/deploy/deployments/abc", false)]                                                        // a deployment's deletion: its own rules
    [InlineData("POST", "/api/deploy/deployments/abc", false)]
    [InlineData("POST", "/api/deploy/deployments//domains", false)]
    public void Domain_changes_and_dns_checks_have_their_own_per_user_budget_whatever_the_letter_case(string method, string path, bool limited)
    {
        Assert.Equal(limited, DeployProxy.IsDomainChangeRequest(method, new Microsoft.AspNetCore.Http.PathString(path)));
        using var limiter = new DeployRateLimiter();
        var user = Guid.NewGuid();
        for (var i = 0; i < DeployRateLimiter.DomainPermitsPerMinute; i++) using (var lease = limiter.TryAcquireForDomain(user)) Assert.True(lease.IsAcquired);
        using (var over = limiter.TryAcquireForDomain(user)) Assert.False(over.IsAcquired);
        using (var update = limiter.TryAcquireForUpdate(user)) Assert.True(update.IsAcquired);   // a separate budget
    }
}
