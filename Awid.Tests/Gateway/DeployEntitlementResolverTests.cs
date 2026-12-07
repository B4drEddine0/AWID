using Microsoft.Extensions.Configuration;
using Awid.Gateway;
using Awid.Gateway.ControlPlane;

namespace Awid.Tests.Gateway;

/// <summary>
/// The decision behind AWID Deploy access, with every fact passed in (no database). AWID Deploy requires an active subscription to a PAID plan (Starter, Pro or Business): first
/// match wins, in the order suspended, active paid subscription, past-due paid subscription (payment_due, grants nothing), nothing. The HTTP behaviour of both endpoints that
/// use it, with real subscriptions, is in <c>DeployEligibilityTests</c>.
/// </summary>
public sealed class DeployEntitlementResolverTests
{
    private static readonly DeployLimits Pro = DeployEntitlementResolver.LimitsForPlan("pro")!;
    private static readonly DeployLimits Starter = DeployEntitlementResolver.LimitsForPlan("starter")!;

    [Fact]
    public void Only_the_paid_plans_include_Deploy_and_the_Free_plan_has_no_Deploy_limits_at_all()
    {
        Assert.Equal(new[] { "starter", "pro", "business" }, PlanCatalog.All.Where(p => DeployEntitlementResolver.IncludesDeploy(p.Id)).Select(p => p.Id));
        Assert.False(DeployEntitlementResolver.IncludesDeploy("free"));
        Assert.False(DeployEntitlementResolver.IncludesDeploy("beta"));
        Assert.False(DeployEntitlementResolver.IncludesDeploy(null));
        Assert.False(DeployEntitlementResolver.IncludesDeploy("platinum"));   // a plan this build does not know
        Assert.Equal(new DeployLimits(0, 0, 0, 0, 0, 0), PlanCatalog.Find("free")!.Limits);
        Assert.All(PlanCatalog.All.Where(p => p.Paid), p => Assert.True(p.Limits.MaxActiveDeployments > 0 && p.Limits.MaxSavedProjects > 0 && p.Limits.MaxCpuCores > 0));
    }

    [Fact]
    public void An_active_paid_subscription_grants_its_own_limits()
    {
        var result = DeployEntitlementResolver.Decide(Starter, "Starter", paymentDue: false, suspended: false);
        Assert.Equal(("subscription", "starter"), (result.Access, result.Plan));
        Assert.Equal(Starter, result.Limits);
    }

    [Fact]
    public void Without_an_active_paid_subscription_nothing_is_granted()
    {
        var result = DeployEntitlementResolver.Decide(null, null, paymentDue: false, suspended: false);
        Assert.Equal(("none", null), (result.Access, result.Limits));
        Assert.Equal(DeployAccessSource.None, result.Source);
    }

    [Fact]
    public void A_failed_renewal_is_payment_due_and_grants_nothing()
    {
        var result = DeployEntitlementResolver.Decide(null, null, paymentDue: true, suspended: false);
        Assert.Equal("payment_due", result.Access);
        Assert.Null(result.Limits);
    }

    [Fact]
    public void An_active_paid_subscription_wins_over_another_one_that_is_past_due()
    {
        // A Pro subscription that is active (an administrator's grant, say) next to a past-due Starter: the account has an active paid plan.
        var result = DeployEntitlementResolver.Decide(Pro, "pro", paymentDue: true, suspended: false);
        Assert.Equal(("subscription", Pro), (result.Access, result.Limits));
    }

    [Fact]
    public void A_suspended_account_gets_nothing_whatever_it_pays_for()
    {
        Assert.Equal(("suspended", null), (DeployEntitlementResolver.Decide(Pro, "pro", false, suspended: true) is var r ? (r.Access, r.Limits) : default));
        Assert.Equal("suspended", DeployEntitlementResolver.Decide(null, null, true, suspended: true).Access);
    }

    [Theory]
    [InlineData(true, false, false, "subscription")]
    [InlineData(true, true, false, "subscription")]
    [InlineData(false, true, false, "payment_due")]
    [InlineData(false, false, false, "none")]
    [InlineData(true, false, true, "suspended")]
    [InlineData(false, true, true, "suspended")]
    public void Limits_exist_exactly_when_access_is_a_paid_subscription(bool active, bool paymentDue, bool suspended, string expected)
    {
        var result = DeployEntitlementResolver.Decide(active ? Starter : null, active ? "starter" : null, paymentDue, suspended);
        Assert.Equal(expected, result.Access);
        Assert.Equal(expected == "subscription", result.Limits is not null);
    }

    [Fact]
    public void The_old_beta_and_preview_sources_are_never_produced()
    {
        foreach (var active in new[] { true, false })
        foreach (var due in new[] { true, false })
        foreach (var suspended in new[] { true, false })
            Assert.DoesNotContain(DeployEntitlementResolver.Decide(active ? Pro : null, active ? "pro" : null, due, suspended).Access, new[] { "beta", "preview" });
    }

    // ---- configuration -----------------------------------------------------------------------------------------------------------------------

    // The former free preview's setting is still READ (so that an existing deploy/.env keeps working) but grants nothing: DeployEligibilityTests checks that an account gets no
    // Deploy access with it set to true.
    [Fact]
    public void The_preview_is_off_unless_configured()
    {
        Assert.False(new GatewayOptions().DeployFreePreview.Enabled);
        Assert.False(Bind().DeployFreePreview.Enabled);
        Assert.False(Bind(("Gateway:DeployFreePreview:Enabled", "false")).DeployFreePreview.Enabled);
    }

    [Theory]
    [InlineData("")]
    [InlineData("yes")]
    [InlineData("1")]
    public void A_value_that_is_not_true_or_false_stops_the_gateway_from_starting_instead_of_being_guessed(string value)
    {
        // Compose never passes an empty value (DEPLOY_FREE_PREVIEW_ENABLED:-false turns "unset or empty" into false), so this only catches a misspelling.
        Assert.Throws<InvalidOperationException>(() => Bind(("Gateway:DeployFreePreview:Enabled", value)));
    }

    [Fact]
    public void Setting_Gateway_DeployFreePreview_Enabled_to_true_is_still_read_but_grants_nothing()
    {
        // The same key the compose file sets as Gateway__DeployFreePreview__Enabled.
        Assert.True(Bind(("Gateway:DeployFreePreview:Enabled", "true")).DeployFreePreview.Enabled);
    }

    private static GatewayOptions Bind(params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value))
            .Build();
        return configuration.GetSection(GatewayOptions.SectionName).Get<GatewayOptions>() ?? new GatewayOptions();
    }
}
