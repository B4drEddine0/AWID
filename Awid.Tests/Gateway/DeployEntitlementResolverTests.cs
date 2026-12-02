using Microsoft.Extensions.Configuration;
using Awid.Gateway;
using Awid.Gateway.ControlPlane;

namespace Awid.Tests.Gateway;

/// <summary>
/// The decision behind AWID Deploy access, with every fact passed in (no database): first match wins, in the order active beta, active subscription, free preview, nothing.
/// The HTTP behaviour of both endpoints that use it is in <c>DeployFreePreviewTests</c>.
/// </summary>
public sealed class DeployEntitlementResolverTests
{
    private static readonly DeployLimits Pro = DeployEntitlementResolver.LimitsForPlan("pro")!;
    private static readonly DeployLimits Starter = DeployEntitlementResolver.LimitsForPlan("starter")!;

    private static DeployEntitlementResult Decide(
        bool activeBeta = false, bool anyBetaRow = false, DeployLimits? subscription = null,
        bool preview = true, bool verified = true, bool disabled = false) =>
        DeployEntitlementResolver.Decide(activeBeta, anyBetaRow, subscription, preview, verified, disabled);

    // ---- the free preview ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_free_preview_is_the_Free_plan_1_running_2_saved_256_MB_a_tenth_of_a_CPU_and_512_MB_of_disk()
    {
        var result = Decide();

        Assert.Equal(DeployAccessSource.Preview, result.Source);
        Assert.Equal("preview", result.Access);
        Assert.Equal(new DeployLimits(MaxActiveDeployments: 1, MaxSavedProjects: 2, MaxMemoryMb: 256, MaxCpuCores: 0.1, MaxDiskMb: 512), result.Limits);
        Assert.Equal(2, result.Limits!.MaxDeployments);   // the older single count (what an older Deploy API enforces) is the saved-projects count
    }

    [Fact]
    public void Beta_users_keep_exactly_their_old_allowance_2_deployments_that_may_all_run()
    {
        var beta = Decide(activeBeta: true, anyBetaRow: true);

        Assert.Equal(DeployAccessSource.Beta, beta.Source);
        Assert.Equal(new DeployLimits(MaxActiveDeployments: 2, MaxSavedProjects: 2, MaxMemoryMb: 256, MaxCpuCores: 0.5, MaxDiskMb: 512), beta.Limits);
    }

    [Fact]
    public void With_the_preview_disabled_an_otherwise_qualified_account_gets_nothing()
    {
        var result = Decide(preview: false);

        Assert.Equal(DeployAccessSource.None, result.Source);
        Assert.Equal("none", result.Access);
        Assert.Null(result.Limits);
    }

    [Fact]
    public void An_unverified_account_gets_no_preview()
    {
        Assert.Equal(DeployAccessSource.None, Decide(verified: false).Source);
    }

    [Fact]
    public void A_disabled_account_gets_no_preview()
    {
        Assert.Equal(DeployAccessSource.None, Decide(disabled: true).Source);
    }

    [Fact]
    public void A_revoked_beta_entitlement_blocks_the_preview_because_any_beta_row_does()
    {
        // activeBeta is false (it was revoked) but the row exists.
        var result = Decide(activeBeta: false, anyBetaRow: true);

        Assert.Equal(DeployAccessSource.None, result.Source);
        Assert.Null(result.Limits);
    }

    // ---- precedence ------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void An_active_beta_entitlement_comes_first_even_with_a_pro_subscription_and_the_preview_on()
    {
        var result = Decide(activeBeta: true, anyBetaRow: true, subscription: Pro);

        Assert.Equal(DeployAccessSource.Beta, result.Source);
        Assert.Equal("beta", result.Access);
        Assert.Equal(DeployEntitlementResolver.BetaLimits, result.Limits);   // the beta limits, not the pro plan's
    }

    [Fact]
    public void An_active_beta_entitlement_needs_neither_a_verified_email_nor_the_preview()
    {
        // What the beta allowlist always did: it does not depend on the new rules.
        Assert.Equal(DeployAccessSource.Beta, Decide(activeBeta: true, anyBetaRow: true, preview: false, verified: false, disabled: true).Source);
    }

    [Fact]
    public void An_active_subscription_comes_before_the_preview_and_keeps_its_own_limits()
    {
        var pro = Decide(subscription: Pro);
        var starter = Decide(subscription: Starter);

        // The plans (PlanCatalog, 2026-12-01): Starter 1 running / 3 saved, 512 MB / 0.25 CPU / 1 GB; Pro 2 running / 5 saved, 512 MB / 0.25 CPU / 1 GB.
        Assert.Equal((DeployAccessSource.Subscription, new DeployLimits(2, 5, 512, 0.25, 1024, MaxCustomDomains: 3)), (pro.Source, pro.Limits));
        Assert.Equal((DeployAccessSource.Subscription, new DeployLimits(1, 3, 512, 0.25, 1024, MaxCustomDomains: 1)), (starter.Source, starter.Limits));
        Assert.Equal("subscription", pro.Access);
    }

    [Fact]
    public void A_subscription_does_not_need_the_preview_or_a_verified_email()
    {
        Assert.Equal(DeployAccessSource.Subscription, Decide(subscription: Pro, preview: false, verified: false).Source);
    }

    [Fact]
    public void A_subscriber_whose_beta_entitlement_was_revoked_keeps_the_subscription_and_nobody_gets_the_preview_through_a_revoked_row()
    {
        Assert.Equal(DeployAccessSource.Subscription, Decide(anyBetaRow: true, subscription: Pro).Source);
        Assert.Equal(DeployAccessSource.None, Decide(anyBetaRow: true).Source);
    }

    [Fact]
    public void Plans_the_build_does_not_know_grant_nothing_so_the_next_source_decides()
    {
        Assert.Null(DeployEntitlementResolver.LimitsForPlan("platinum"));
        Assert.Null(DeployEntitlementResolver.LimitsForPlan(null));
        Assert.Equal(Pro, DeployEntitlementResolver.LimitsForPlan("PRO"));   // plan names are not case sensitive

        Assert.Equal(DeployAccessSource.Preview, Decide(subscription: DeployEntitlementResolver.LimitsForPlan("platinum")).Source);
        Assert.Equal(DeployAccessSource.None, Decide(subscription: DeployEntitlementResolver.LimitsForPlan("platinum"), preview: false).Source);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, true, true, false)]
    public void Access_names_match_the_source_for_every_combination_of_beta_and_subscription(bool activeBeta, bool anyBetaRow, bool subscribed, bool preview)
    {
        var result = Decide(activeBeta, anyBetaRow, subscribed ? Pro : null, preview);
        var expected = activeBeta ? "beta" : subscribed ? "subscription" : "none";

        Assert.Equal(expected, result.Access);
        Assert.Equal(expected == "none", result.Limits is null);   // limits exist exactly when there is access
    }

    // ---- configuration -----------------------------------------------------------------------------------------------------------------------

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
    public void Setting_Gateway_DeployFreePreview_Enabled_to_true_turns_it_on()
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
