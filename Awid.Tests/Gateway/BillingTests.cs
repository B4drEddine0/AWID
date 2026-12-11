using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Awid.ControlPlane.Data;
using Awid.Gateway.Billing;
using Awid.Gateway.ControlPlane;
using Awid.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Gateway;

/// <summary>
/// Payment readiness WITHOUT a provider: the public plan catalog, "coming soon" checkouts that create nothing, no webhook endpoint, and - with a test provider standing in for a future
/// one - the subscription state machine that only a VERIFIED payment of the right amount can activate. Skipped without AWID_TEST_POSTGRES (the catalog parity test always runs).
/// </summary>
public sealed class BillingTests
{
    [Fact]
    public void The_pricing_page_shows_exactly_the_plans_the_platform_enforces()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Awid.slnx"))) root = Path.GetDirectoryName(root)!;
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "dashboard", "src", "plans.json")));
        var plans = json.RootElement.GetProperty("plans").EnumerateArray().ToList();

        Assert.Equal(PlanCatalog.All.Select(p => p.Id), plans.Select(p => p.GetProperty("id").GetString()));
        foreach (var (plan, page) in PlanCatalog.All.Zip(plans))
        {
            Assert.Equal(plan.Name, page.GetProperty("name").GetString());
            Assert.Equal(PlanCatalog.ChargedAmount(plan), page.GetProperty("prices").GetProperty("USD").GetInt64());
            Assert.Single(page.GetProperty("prices").EnumerateObject());   // only the charged currency: MAD is never a price, only an approximate display
            var limits = page.GetProperty("limits");
            Assert.Equal(plan.Limits, new DeployLimits(limits.GetProperty("maxActiveDeployments").GetInt32(), limits.GetProperty("maxSavedProjects").GetInt32(),
                limits.GetProperty("maxMemoryMb").GetInt32(), limits.GetProperty("maxCpuCores").GetDouble(), limits.GetProperty("maxDiskMb").GetInt32(),
                limits.GetProperty("maxCustomDomains").GetInt32()));
            Assert.Equal(plan.Policies.Support, page.GetProperty("support").GetString());
        }
        Assert.Equal("USD", json.RootElement.GetProperty("currency").GetString());
        Assert.Equal(new[] { 0L, 500, 1500, 2900 }, PlanCatalog.All.Select(PlanCatalog.ChargedAmount));   // the approved prices: $0, $5, $15, $29 a month (the Paddle sandbox catalog's)
        Assert.All(PlanCatalog.All, p => Assert.Equal(new[] { PlanCatalog.ChargeCurrency }, p.Prices.Select(x => x.Currency)));
        Assert.All(PlanCatalog.All, p => Assert.True(p.Limits.MaxMemoryMb <= 512 && p.Limits.MaxCpuCores <= 1.0 && p.Limits.MaxDiskMb <= 2048));   // never above the Runtime's ceiling
    }

    /// <summary>What an administrator does once the capacity for a paid plan is in place (the switch is guarded; here it is set directly, as a test fixture).</summary>
    private static async Task OfferAsync(ControlPlaneHost host, string plan)
    {
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        db.PlatformSettings.Add(new PlatformSetting { Key = $"plans.{plan}.available", Value = "true", UpdatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
    }

    [PostgresFact]
    public async Task Paid_plans_are_not_offered_until_an_administrator_turns_them_on()
    {
        await using var host = await ControlPlaneHost.StartAsync();
        var user = await host.CreateUserAsync("early@example.com");

        var plans = JsonDocument.Parse(await host.CreateClient().Http.GetStringAsync("/api/plans")).RootElement.GetProperty("plans").EnumerateArray()
            .ToDictionary(p => p.GetProperty("id").GetString()!, p => p.GetProperty("available").GetBoolean());
        Assert.Equal(new Dictionary<string, bool> { ["free"] = true, ["starter"] = false, ["pro"] = false, ["business"] = false }, plans);
        Assert.Equal(HttpStatusCode.Conflict, (await user.Http.PostAsJsonAsync("/api/billing/plan", new { plan = "business" })).StatusCode);
    }

    [PostgresFact]
    public async Task Without_a_payment_provider_an_upgrade_is_coming_soon_and_creates_nothing()
    {
        await using var host = await ControlPlaneHost.StartAsync();
        await OfferAsync(host, "pro");
        var user = await host.CreateUserAsync("buyer@example.com");

        var plans = JsonDocument.Parse(await host.CreateClient().Http.GetStringAsync("/api/plans")).RootElement;   // public
        Assert.False(plans.GetProperty("paymentsAvailable").GetBoolean());
        Assert.Equal(4, plans.GetProperty("plans").GetArrayLength());
        Assert.Equal("USD", plans.GetProperty("currency").GetString());   // what is charged
        var display = plans.GetProperty("display");   // the dirham amount is an approximation, labelled with where its rate comes from (tests use the fixed one)
        Assert.Equal(("MAD", true, "fixed", false, 10.0m), (display.GetProperty("currency").GetString(), display.GetProperty("approximate").GetBoolean(),
            display.GetProperty("source").GetString(), display.GetProperty("live").GetBoolean(), display.GetProperty("perUsd").GetDecimal()));

        using var change = await user.Http.PostAsJsonAsync("/api/billing/plan", new { plan = "pro" });
        var body = JsonDocument.Parse(await change.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        Assert.Equal("coming_soon", body.GetProperty("kind").GetString());

        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        Assert.Equal(0, await db.Subscriptions.CountAsync());
        Assert.Equal(0, await db.Invoices.CountAsync());
        Assert.Equal("none", JsonDocument.Parse(await user.Http.GetStringAsync("/api/billing")).RootElement.GetProperty("access").GetString());

        using var webhook = await host.CreateClient().Http.PostAsync("/api/billing/webhooks/none", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.NotFound, webhook.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await user.Http.PostAsJsonAsync("/api/billing/plan", new { plan = "platinum" })).StatusCode);
    }

    // ---- Acceptance of the Terms and the Refund policy: no acceptance, no purchase ----

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostPlanAsync(ApiClient user, object body)
    {
        using var response = await user.Http.PostAsJsonAsync("/api/billing/plan", body);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static async Task<(int Subscriptions, int Invoices, int Acceptances)> CountsAsync(ControlPlaneHost host)
    {
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        return (await db.Subscriptions.CountAsync(), await db.Invoices.CountAsync(), await db.PolicyAcceptances.CountAsync());
    }

    [PostgresFact]
    public async Task A_first_paid_plan_cannot_be_started_without_the_acceptance_however_the_request_is_shaped()
    {
        var provider = new TestProvider();
        await using var host = await ControlPlaneHost.StartAsync(configureServices: s => s.AddSingleton<IPaymentProvider>(provider));
        await OfferAsync(host, "starter");
        var user = await host.CreateUserAsync("skipper@example.com");

        // Every attempt a client (or a script that never loads the dashboard) could make to get a checkout without a valid acceptance.
        var attempts = new Dictionary<string, object>
        {
            ["no field at all"] = new { plan = "starter" },
            ["null"] = new { plan = "starter", acceptedPolicyVersion = (string?)null },
            ["empty"] = new { plan = "starter", acceptedPolicyVersion = "" },
            ["blank"] = new { plan = "starter", acceptedPolicyVersion = "   " },
            ["an old version"] = new { plan = "starter", acceptedPolicyVersion = "2020-01-01" },
            ["a future version"] = new { plan = "starter", acceptedPolicyVersion = "2999-01-01" },
            ["the version with a space"] = new { plan = "starter", acceptedPolicyVersion = BillingPolicy.Version + " " },
            ["the version in another case"] = new { plan = "starter", acceptedPolicyVersion = BillingPolicy.Version.ToUpperInvariant() + "x" },
            ["a boolean instead of the version"] = new { plan = "starter", acceptedPolicyVersion = true },
            ["a flag under another name"] = new { plan = "starter", accepted = true, acceptTerms = true, acceptedTerms = true, policyVersion = BillingPolicy.Version },
            ["the version for another field"] = new { plan = "starter", version = BillingPolicy.Version },
        };
        foreach (var (name, body) in attempts)
        {
            var (status, answer) = await PostPlanAsync(user, body);
            Assert.True(status == HttpStatusCode.BadRequest, $"{name}: expected 400, got {(int)status}");
            if (name != "a boolean instead of the version") Assert.True(answer.GetProperty("errors").TryGetProperty("acceptedPolicyVersion", out _), name);
        }
        // A request without a JSON body, and one that is not JSON, are refused too.
        Assert.NotEqual(HttpStatusCode.OK, (await user.Http.PostAsync("/api/billing/plan", new StringContent("plan=starter", System.Text.Encoding.UTF8, "application/x-www-form-urlencoded"))).StatusCode);

        // Nothing was created, replaced or sent to the provider.
        Assert.Equal((0, 0, 0), await CountsAsync(host));
        Assert.Empty(provider.Checkouts);
        Assert.Empty(provider.CancelledCheckouts);
        Assert.Equal("none", JsonDocument.Parse(await user.Http.GetStringAsync("/api/me/deploy")).RootElement.GetProperty("access").GetString());
    }

    [PostgresFact]
    public async Task An_acceptance_is_recorded_with_the_version_the_documents_the_purchase_and_the_servers_own_time()
    {
        var provider = new TestProvider();
        await using var host = await ControlPlaneHost.StartAsync(configureServices: s => s.AddSingleton<IPaymentProvider>(provider));
        await OfferAsync(host, "starter");
        var user = await host.CreateUserAsync("acceptor@example.com");

        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        // A browser-supplied time and version fields are not trusted: the body below also carries an old accepted-at and another "policy version".
        var (status, answer) = await PostPlanAsync(user, new { plan = "starter", acceptedPolicyVersion = BillingPolicy.Version, acceptedAt = "2001-01-01T00:00:00Z", policyVersion = "1999-01-01" });
        var after = DateTimeOffset.UtcNow.AddSeconds(1);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("checkout", answer.GetProperty("kind").GetString());

        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        var userId = (await db.Users.AsNoTracking().SingleAsync(u => u.Email == "acceptor@example.com")).Id;
        var pending = await db.Subscriptions.AsNoTracking().SingleAsync();
        var row = await db.PolicyAcceptances.AsNoTracking().SingleAsync();
        Assert.Equal((userId, BillingPolicy.Version, "terms,refund-policy", "checkout", "starter", (Guid?)pending.Id),
            (row.UserId, row.PolicyVersion, row.Documents, row.Action, row.Plan, row.SubscriptionId));
        Assert.InRange(row.AcceptedAt, before, after);   // the server's clock, not 2001
        Assert.Equal("2026-12-11.2", BillingPolicy.Version);   // bump this assertion together with the version, when the Terms or the Refund policy change

        // Choosing the plan again ("Continue to payment") is a new purchase: it needs and records a new acceptance, and the first record stays.
        Assert.Equal("checkout", (await ChangePlanAsync(user, "starter")).GetProperty("kind").GetString());
        var rows = await db.PolicyAcceptances.AsNoTracking().OrderBy(a => a.AcceptedAt).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal(row.Id, rows[0].Id);
        Assert.NotEqual(rows[0].SubscriptionId, rows[1].SubscriptionId);
        Assert.All(rows, r => Assert.Equal(BillingPolicy.Version, r.PolicyVersion));
    }

    [PostgresFact]
    public async Task A_refused_attempt_leaves_an_unpaid_checkout_exactly_as_it_was()
    {
        var provider = new TestProvider();
        await using var host = await ControlPlaneHost.StartAsync(configureServices: s => s.AddSingleton<IPaymentProvider>(provider));
        await OfferAsync(host, "starter");
        await OfferAsync(host, "pro");
        var user = await host.CreateUserAsync("retrier@example.com");
        Assert.Equal("checkout", (await ChangePlanAsync(user, "starter")).GetProperty("kind").GetString());
        Assert.Equal((1, 1, 1), await CountsAsync(host));

        var (status, _) = await PostPlanAsync(user, new { plan = "pro" });   // no acceptance
        Assert.Equal(HttpStatusCode.BadRequest, status);

        // The earlier checkout was not expired, voided or cancelled at the provider, and no second one was created.
        Assert.Equal((1, 1, 1), await CountsAsync(host));
        Assert.Empty(provider.CancelledCheckouts);
        Assert.Single(provider.Checkouts);
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        Assert.Equal(SubscriptionStatuses.Pending, (await db.Subscriptions.AsNoTracking().SingleAsync()).Status);
        Assert.Equal("open", (await db.Invoices.AsNoTracking().SingleAsync()).Status);
    }

    [PostgresFact]
    public async Task A_charged_upgrade_needs_the_acceptance_but_a_downgrade_or_a_cancellation_does_not()
    {
        var provider = new TestProvider();
        await using var host = await ControlPlaneHost.StartAsync(configureServices: s => s.AddSingleton<IPaymentProvider>(provider));
        await OfferAsync(host, "starter");
        await OfferAsync(host, "pro");
        var user = await host.CreateUserAsync("upgrader2@example.com");
        await BuyAsync(host, user, "starter", "sub_accept");
        Assert.Equal((1, 1, 1), await CountsAsync(host));   // the first purchase was accepted and recorded

        // An upgrade is charged immediately: without the acceptance the provider is never asked and nothing is recorded.
        var (refused, answer) = await PostPlanAsync(user, new { plan = "pro" });
        Assert.Equal(HttpStatusCode.BadRequest, refused);
        Assert.True(answer.GetProperty("errors").TryGetProperty("acceptedPolicyVersion", out _));
        Assert.Empty(provider.Changes);
        Assert.Equal((1, 1, 1), await CountsAsync(host));

        var (accepted, processing) = await PostPlanAsync(user, new { plan = "pro", acceptedPolicyVersion = BillingPolicy.Version });
        Assert.Equal(HttpStatusCode.OK, accepted);
        Assert.Equal("processing", processing.GetProperty("kind").GetString());
        Assert.Single(provider.Changes);
        await using (var scope = host.Gateway.Services.CreateAsyncScope())
        {
            var upgrade = await scope.ServiceProvider.GetRequiredService<AwidDbContext>().PolicyAcceptances.AsNoTracking().SingleAsync(a => a.Action == "upgrade");
            Assert.Equal(("pro", BillingPolicy.Version), (upgrade.Plan, upgrade.PolicyVersion));
        }

        // Nothing is charged by a cancellation, so it never needs one (and records none).
        var (cancel, scheduled) = await PostPlanAsync(user, new { plan = "free" });
        Assert.Equal(HttpStatusCode.OK, cancel);
        Assert.Equal("scheduled", scheduled.GetProperty("kind").GetString());
        Assert.Equal((1, 1, 2), await CountsAsync(host));
    }

    [PostgresFact]
    public async Task The_billing_overview_tells_the_dashboard_which_version_to_show_for_acceptance()
    {
        await using var host = await ControlPlaneHost.StartAsync();
        var user = await host.CreateUserAsync("viewer@example.com");
        var policy = JsonDocument.Parse(await user.Http.GetStringAsync("/api/billing")).RootElement.GetProperty("policy");
        Assert.Equal(BillingPolicy.Version, policy.GetProperty("version").GetString());
        Assert.Equal(new[] { "terms", "refund-policy" }, policy.GetProperty("documents").EnumerateArray().Select(d => d.GetString()));
    }

    /// <summary>Stands in for a future provider: its "verification" simply trusts the test, and it records what it was asked to do.</summary>
    private sealed class TestProvider : IPaymentProvider
    {
        private int _checkouts;
        public List<CheckoutRequest> Checkouts { get; } = [];
        public List<ProviderPlanChange> Changes { get; } = [];
        public List<string> CancelledCheckouts { get; } = [];
        public List<string> CancelledAtPeriodEnd { get; } = [];
        /// <summary>When set, plan changes are refused with this message (a declined card).</summary>
        public string? Decline { get; set; }

        public string Name => "testpay";
        public bool IsAvailable => true;

        public Task<CheckoutSession> CreateCheckoutAsync(CheckoutRequest request, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref _checkouts);
            lock (Checkouts) Checkouts.Add(request);
            return Task.FromResult(new CheckoutSession($"https://pay.example/checkout/{n}", $"chk_{n}"));
        }

        public Task CancelCheckoutAsync(string providerCheckoutRef, CancellationToken ct)
        {
            lock (CancelledCheckouts) CancelledCheckouts.Add(providerCheckoutRef);
            return Task.CompletedTask;
        }

        public Task<ProviderPlanChangeResult> ChangePlanAsync(ProviderPlanChange change, CancellationToken ct)
        {
            if (Decline is { } message) return Task.FromResult(new ProviderPlanChangeResult(false, message));
            lock (Changes) Changes.Add(change);
            return Task.FromResult(new ProviderPlanChangeResult(true));
        }

        public Task<VerifiedWebhook?> VerifyWebhookAsync(HttpRequest request, CancellationToken ct) => Task.FromResult<VerifiedWebhook?>(null);

        public List<string> CancelledNow { get; } = [];

        public Task CancelImmediatelyAsync(string providerSubscriptionRef, CancellationToken ct)
        {
            lock (CancelledNow) CancelledNow.Add(providerSubscriptionRef);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<VerifiedPaymentEvent>> ReconcileAsync(ReconcileRequest request, CancellationToken ct) => Task.FromResult<IReadOnlyList<VerifiedPaymentEvent>>([]);

        public Task CancelAtPeriodEndAsync(string providerSubscriptionRef, CancellationToken ct)
        {
            lock (CancelledAtPeriodEnd) CancelledAtPeriodEnd.Add(providerSubscriptionRef);
            return Task.CompletedTask;
        }
    }

    /// <summary>A plan change as the dashboard sends it: with the acceptance of the Terms and the Refund policy (the current version) unless a test says otherwise.</summary>
    private static async Task<JsonElement> ChangePlanAsync(ApiClient user, string plan, string? accepted = BillingPolicy.Version)
    {
        using var response = await user.Http.PostAsJsonAsync("/api/billing/plan", new { plan, acceptedPolicyVersion = accepted });
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static async Task<string?> PlanAsync(ApiClient user)
    {
        var deploy = JsonDocument.Parse(await user.Http.GetStringAsync("/api/me/deploy")).RootElement;
        return deploy.GetProperty("access").GetString() == "none" ? null : deploy.GetProperty("plan").GetString();
    }

    /// <summary>A first paid plan, bought through a checkout and a verified payment (provider subscription <paramref name="providerRef"/>).</summary>
    private static async Task<Guid> BuyAsync(ControlPlaneHost host, ApiClient user, string plan, string providerRef)
    {
        Assert.Equal("checkout", (await ChangePlanAsync(user, plan)).GetProperty("kind").GetString());
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        var pending = await db.Subscriptions.AsNoTracking().SingleAsync(s => s.Status == SubscriptionStatuses.Pending);
        var invoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.SubscriptionId == pending.Id);
        var price = PlanCatalog.ChargedAmount(PlanCatalog.Find(plan)!);
        Assert.True(await scope.ServiceProvider.GetRequiredService<BillingService>().ApplyAsync(
            new VerifiedPaymentEvent(PaymentEventKinds.PaymentSucceeded, $"pay_{providerRef}_1", pending.Id, invoice.Id, providerRef, price, "USD", null, null, plan), default));
        Assert.Equal(plan, await PlanAsync(user));
        return pending.Id;
    }

    private static async Task ApplyAsync(ControlPlaneHost host, VerifiedPaymentEvent e)
    {
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<BillingService>().ApplyAsync(e, default));
    }

    private static async Task<Subscription> SubscriptionAsync(ControlPlaneHost host, Guid id)
    {
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AwidDbContext>().Subscriptions.AsNoTracking().SingleAsync(s => s.Id == id);
    }

    [PostgresFact]
    public async Task An_upgrade_of_a_paid_plan_changes_the_same_subscription_and_applies_only_when_the_provider_confirms_it()
    {
        var provider = new TestProvider();
        await using var host = await ControlPlaneHost.StartAsync(configureServices: s => s.AddSingleton<IPaymentProvider>(provider));
        await OfferAsync(host, "starter");
        await OfferAsync(host, "pro");
        var user = await host.CreateUserAsync("upgrader@example.com");
        var id = await BuyAsync(host, user, "starter", "sub_up");

        // Declined (a card that fails the prorated charge): nothing changes.
        provider.Decline = "Your card was declined. Nothing was changed.";
        var declined = await ChangePlanAsync(user, "pro");
        Assert.Equal(("declined", "Your card was declined. Nothing was changed."), (declined.GetProperty("kind").GetString(), declined.GetProperty("message").GetString()));
        provider.Decline = null;

        // Accepted: the SAME provider subscription is changed, charged now; no second checkout, no second subscription, and nothing granted before the provider confirms.
        Assert.Equal("processing", (await ChangePlanAsync(user, "pro")).GetProperty("kind").GetString());
        Assert.Equal(new ProviderPlanChange("sub_up", "pro", 1500, "USD", PlanChangeTiming.Immediately), Assert.Single(provider.Changes));
        Assert.Single(provider.Checkouts);
        await using (var scope = host.Gateway.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
            Assert.Equal(1, await db.Subscriptions.CountAsync());
            Assert.Equal(1, await db.Invoices.CountAsync());
        }
        Assert.Equal("starter", await PlanAsync(user));

        // The provider confirms the upgrade (its prorated charge succeeded): it applies now.
        await ApplyAsync(host, new VerifiedPaymentEvent(PaymentEventKinds.PlanChanged, "evt_up", null, null, "sub_up", 0, "USD", null, null, "pro"));
        Assert.Equal("pro", await PlanAsync(user));
        var upgraded = await SubscriptionAsync(host, id);
        Assert.Equal(("pro", 1500L, "USD", (string?)null), (upgraded.Plan, upgraded.AmountMinor, upgraded.Currency, upgraded.ScheduledPlan));
        Assert.Equal("unchanged", (await ChangePlanAsync(user, "pro")).GetProperty("kind").GetString());
    }

    [PostgresFact]
    public async Task A_downgrade_is_scheduled_and_applies_with_the_renewal_paid_at_the_new_price()
    {
        var provider = new TestProvider();
        await using var host = await ControlPlaneHost.StartAsync(configureServices: s => s.AddSingleton<IPaymentProvider>(provider));
        await OfferAsync(host, "starter");
        await OfferAsync(host, "pro");
        var user = await host.CreateUserAsync("downgrader@example.com");
        var id = await BuyAsync(host, user, "pro", "sub_down");
        var paidUntil = (await SubscriptionAsync(host, id)).EndsAt;

        var scheduled = await ChangePlanAsync(user, "starter");
        Assert.Equal("scheduled", scheduled.GetProperty("kind").GetString());
        Assert.Equal(new ProviderPlanChange("sub_down", "starter", 500, "USD", PlanChangeTiming.NextPeriod), Assert.Single(provider.Changes));
        await ApplyAsync(host, new VerifiedPaymentEvent(PaymentEventKinds.PlanChanged, "evt_down", null, null, "sub_down", 0, "USD", null, null, "starter"));
        var waiting = await SubscriptionAsync(host, id);
        Assert.Equal(("pro", "starter", paidUntil), (waiting.Plan, waiting.ScheduledPlan, waiting.EndsAt));   // what was paid for is kept until the period ends
        Assert.Equal("pro", await PlanAsync(user));

        // A renewal for less than the plan it claims activates nothing new; the renewal at the new price applies the downgrade and records its own paid invoice.
        await ApplyAsync(host, new VerifiedPaymentEvent(PaymentEventKinds.PaymentSucceeded, "pay_down_short", null, null, "sub_down", 500, "USD", null, null, "pro"));
        Assert.Equal(("pro", paidUntil), ((await SubscriptionAsync(host, id)).Plan, (await SubscriptionAsync(host, id)).EndsAt));
        var nextEnd = paidUntil.AddMonths(1);
        await ApplyAsync(host, new VerifiedPaymentEvent(PaymentEventKinds.PaymentSucceeded, "pay_down_2", null, null, "sub_down", 500, "USD", nextEnd, null, "starter"));
        var renewed = await SubscriptionAsync(host, id);
        Assert.Equal(("starter", (string?)null, 500L, nextEnd, SubscriptionStatuses.Active), (renewed.Plan, renewed.ScheduledPlan, renewed.AmountMinor, renewed.EndsAt, renewed.Status));
        Assert.Equal("starter", await PlanAsync(user));
        await using (var scope = host.Gateway.Services.CreateAsyncScope())
        {
            var invoices = await scope.ServiceProvider.GetRequiredService<AwidDbContext>().Invoices.AsNoTracking().OrderBy(i => i.CreatedAt).ToListAsync();
            Assert.Equal(new[] { ("pro", "paid", 1500L), ("starter", "paid", 500L) }, invoices.Select(i => (i.Plan, i.Status, i.AmountMinor)));
            Assert.Equal((paidUntil, nextEnd, "USD"), (invoices[1].PeriodStart, invoices[1].PeriodEnd, invoices[1].Currency));
        }

        // Scheduling Free (stop renewing), then choosing the current plan again, withdraws it.
        Assert.Equal("scheduled", (await ChangePlanAsync(user, "free")).GetProperty("kind").GetString());
        Assert.Equal("sub_down", Assert.Single(provider.CancelledAtPeriodEnd));
        Assert.Equal("free", (await SubscriptionAsync(host, id)).ScheduledPlan);
        Assert.Equal("scheduled", (await ChangePlanAsync(user, "starter")).GetProperty("kind").GetString());
        Assert.Null((await SubscriptionAsync(host, id)).ScheduledPlan);
        Assert.Equal(new ProviderPlanChange("sub_down", "starter", 500, "USD", PlanChangeTiming.NextPeriod), provider.Changes[^1]);
    }

    [PostgresFact]
    public async Task A_new_checkout_replaces_an_unpaid_one_so_two_checkouts_never_become_two_subscriptions()
    {
        var provider = new TestProvider();
        await using var host = await ControlPlaneHost.StartAsync(configureServices: s => s.AddSingleton<IPaymentProvider>(provider));
        await OfferAsync(host, "starter");
        await OfferAsync(host, "business");
        var user = await host.CreateUserAsync("twice@example.com");

        Assert.Equal("https://pay.example/checkout/1", (await ChangePlanAsync(user, "starter")).GetProperty("redirectUrl").GetString());
        Assert.Equal("https://pay.example/checkout/2", (await ChangePlanAsync(user, "business")).GetProperty("redirectUrl").GetString());
        Assert.Equal("chk_1", Assert.Single(provider.CancelledCheckouts));   // the first one is made unpayable at the provider

        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        var subscriptions = await db.Subscriptions.AsNoTracking().OrderBy(s => s.CreatedAt).ToListAsync();
        Assert.Equal(new[] { ("starter", SubscriptionStatuses.Expired), ("business", SubscriptionStatuses.Pending) }, subscriptions.Select(s => (s.Plan, s.Status)));
        var invoices = await db.Invoices.AsNoTracking().OrderBy(i => i.CreatedAt).ToListAsync();
        Assert.Equal(new[] { ("starter", "void"), ("business", "open") }, invoices.Select(i => (i.Plan, i.Status)));

        // An unpaid checkout is abandoned after a day: it expires with its invoice void.
        await db.Subscriptions.Where(s => s.Plan == "business").ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedAt, DateTimeOffset.UtcNow.AddHours(-25)));
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<BillingService>().ExpireAsync(default));
        Assert.Equal(SubscriptionStatuses.Expired, (await db.Subscriptions.AsNoTracking().SingleAsync(s => s.Plan == "business")).Status);
        Assert.Equal("void", (await db.Invoices.AsNoTracking().SingleAsync(i => i.Plan == "business")).Status);
        Assert.Null(await PlanAsync(user));
    }

    [PostgresFact]
    public async Task A_paid_plan_above_an_administrators_grant_wins_and_a_grant_above_it_is_kept()
    {
        var provider = new TestProvider();
        await using var host = await ControlPlaneHost.StartAsync(configureServices: s => s.AddSingleton<IPaymentProvider>(provider));
        await OfferAsync(host, "business");
        var user = await host.CreateUserAsync("granted@example.com");
        await using (var scope = host.Gateway.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
            var now = DateTimeOffset.UtcNow;
            var userId = (await db.Users.AsNoTracking().SingleAsync(u => u.Email == "granted@example.com")).Id;
            db.Subscriptions.Add(new Subscription
            {
                Id = Guid.CreateVersion7(), UserId = userId, Product = "deploy", Plan = "starter", Status = SubscriptionStatuses.Active, Source = SubscriptionSources.Admin,
                StartsAt = now.AddDays(-1), EndsAt = now.AddYears(100), AmountMinor = 0, Currency = "USD", CreatedAt = now,
            });
            await db.SaveChangesAsync();
        }
        Assert.Equal("starter", await PlanAsync(user));

        // Before: the grant ending last (in 100 years) hid the paid plan. Now the higher plan wins.
        await BuyAsync(host, user, "business", "sub_granted");
        Assert.Equal("business", await PlanAsync(user));
        var billing = JsonDocument.Parse(await user.Http.GetStringAsync("/api/billing")).RootElement;
        Assert.Equal(("business", "payment"), (billing.GetProperty("subscription").GetProperty("plan").GetString(), billing.GetProperty("subscription").GetProperty("source").GetString()));
    }

    [PostgresFact]
    public async Task A_cancellation_keeps_access_until_the_paid_period_ends_and_a_failed_renewal_allows_only_free()
    {
        var provider = new TestProvider();
        await using var host = await ControlPlaneHost.StartAsync(configureServices: s => s.AddSingleton<IPaymentProvider>(provider));
        await OfferAsync(host, "starter");
        await OfferAsync(host, "pro");
        var user = await host.CreateUserAsync("leaver@example.com");
        var id = await BuyAsync(host, user, "starter", "sub_leave");
        var paidUntil = (await SubscriptionAsync(host, id)).EndsAt;

        // Failed renewal: past due. AWID Deploy treats it as inactive (payment_due: nothing granted; running deployments are stopped after a grace period by the Deploy API);
        // an upgrade waits for a working payment method, Free is always possible.
        await ApplyAsync(host, new VerifiedPaymentEvent(PaymentEventKinds.PaymentFailed, "pay_leave_failed", null, null, "sub_leave", 500, "USD", null, "card declined"));
        Assert.Null(await PlanAsync(user));
        Assert.Equal("payment_due", JsonDocument.Parse(await user.Http.GetStringAsync("/api/me/deploy")).RootElement.GetProperty("access").GetString());
        using (var refused = await user.Http.PostAsJsonAsync("/api/billing/plan", new { plan = "pro", acceptedPolicyVersion = BillingPolicy.Version }))
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Empty(provider.Changes);

        // Even with the Free plan closed by the administrators (a capacity switch), stopping the renewal is always possible.
        await using (var scope = host.Gateway.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
            db.PlatformSettings.Add(new PlatformSetting { Key = "plans.free.available", Value = "false", UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        Assert.Equal("scheduled", (await ChangePlanAsync(user, "free")).GetProperty("kind").GetString());
        Assert.Equal("sub_leave", Assert.Single(provider.CancelledAtPeriodEnd));

        // The provider reports the cancellation when it is asked for, effective at the period end: access continues until then.
        await ApplyAsync(host, new VerifiedPaymentEvent(PaymentEventKinds.SubscriptionCancelled, "evt_leave_1", null, null, "sub_leave", 0, "USD", paidUntil, null));
        var cancelling = await SubscriptionAsync(host, id);
        Assert.Equal((SubscriptionStatuses.PastDue, paidUntil, "free"), (cancelling.Status, cancelling.EndsAt, cancelling.ScheduledPlan));
        Assert.Null(await PlanAsync(user));   // still past due: no Deploy

        // Effective now (the period is over, or the provider ended it): access ends.
        await ApplyAsync(host, new VerifiedPaymentEvent(PaymentEventKinds.SubscriptionCancelled, "evt_leave_2", null, null, "sub_leave", 0, "USD", DateTimeOffset.UtcNow.AddMinutes(-1), null));
        Assert.Equal(SubscriptionStatuses.Cancelled, (await SubscriptionAsync(host, id)).Status);
        Assert.Null(await PlanAsync(user));
    }

    [PostgresFact]
    public async Task Only_a_verified_payment_of_the_full_price_activates_a_plan_and_events_are_idempotent()
    {
        await using var host = await ControlPlaneHost.StartAsync(configureServices: s => s.AddSingleton<IPaymentProvider, TestProvider>());
        await OfferAsync(host, "starter");
        var user = await host.CreateUserAsync("payer@example.com");

        var change = JsonDocument.Parse(await (await user.Http.PostAsJsonAsync("/api/billing/plan", new { plan = "starter", acceptedPolicyVersion = BillingPolicy.Version })).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(("checkout", "https://pay.example/checkout/1"), (change.GetProperty("kind").GetString(), change.GetProperty("redirectUrl").GetString()));
        Assert.Equal("none", JsonDocument.Parse(await user.Http.GetStringAsync("/api/me/deploy")).RootElement.GetProperty("access").GetString());   // pending grants nothing

        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        var billing = scope.ServiceProvider.GetRequiredService<BillingService>();
        var pending = await db.Subscriptions.AsNoTracking().SingleAsync();
        var invoice = await db.Invoices.AsNoTracking().SingleAsync();
        Assert.Equal((SubscriptionStatuses.Pending, 500L, "USD", "open", "USD"), (pending.Status, pending.AmountMinor, pending.Currency, invoice.Status, invoice.Currency));

        // Too little: recorded, but it activates nothing.
        Assert.True(await billing.ApplyAsync(new VerifiedPaymentEvent(PaymentEventKinds.PaymentSucceeded, "pay_short", pending.Id, invoice.Id, "sub_1", 100, "USD", null, null), default));
        Assert.Equal(SubscriptionStatuses.Pending, (await db.Subscriptions.AsNoTracking().SingleAsync()).Status);
        // The right number in another currency (dirhams are only ever displayed): it activates nothing either.
        Assert.True(await billing.ApplyAsync(new VerifiedPaymentEvent(PaymentEventKinds.PaymentSucceeded, "pay_mad", pending.Id, invoice.Id, "sub_1", 500, "MAD", null, null), default));
        Assert.Equal(SubscriptionStatuses.Pending, (await db.Subscriptions.AsNoTracking().SingleAsync()).Status);

        var paid = new VerifiedPaymentEvent(PaymentEventKinds.PaymentSucceeded, "pay_1", pending.Id, invoice.Id, "sub_1", 500, "USD", null, null);
        Assert.True(await billing.ApplyAsync(paid, default));
        Assert.True(await billing.ApplyAsync(paid, default));   // delivered twice
        Assert.Equal(3, await db.Payments.CountAsync());   // the short one, the one in dirhams and this one (once)
        var active = await db.Subscriptions.AsNoTracking().SingleAsync();
        Assert.Equal(SubscriptionStatuses.Active, active.Status);
        Assert.Equal("paid", (await db.Invoices.AsNoTracking().SingleAsync()).Status);
        var deploy = JsonDocument.Parse(await user.Http.GetStringAsync("/api/me/deploy")).RootElement;
        Assert.Equal(("subscription", "starter"), (deploy.GetProperty("access").GetString(), deploy.GetProperty("plan").GetString()));

        Assert.True(await billing.ApplyAsync(new VerifiedPaymentEvent(PaymentEventKinds.PaymentFailed, "pay_2", active.Id, null, "sub_1", 500, "USD", null, "card declined"), default));
        Assert.Equal(SubscriptionStatuses.PastDue, (await db.Subscriptions.AsNoTracking().SingleAsync()).Status);
        Assert.Equal("payment_due", JsonDocument.Parse(await user.Http.GetStringAsync("/api/me/deploy")).RootElement.GetProperty("access").GetString());   // past due: Deploy is paused

        // A downgrade to Free is scheduled for the end of the paid period; nothing is cut off now.
        var downgrade = JsonDocument.Parse(await (await user.Http.PostAsJsonAsync("/api/billing/plan", new { plan = "free" })).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("scheduled", downgrade.GetProperty("kind").GetString());
        Assert.Equal("free", (await db.Subscriptions.AsNoTracking().SingleAsync()).ScheduledPlan);

        Assert.True(await billing.ApplyAsync(new VerifiedPaymentEvent(PaymentEventKinds.Refunded, "pay_3", active.Id, null, "sub_1", 500, "USD", null, null), default));
        Assert.Equal("none", JsonDocument.Parse(await user.Http.GetStringAsync("/api/me/deploy")).RootElement.GetProperty("access").GetString());
        Assert.False(await billing.ApplyAsync(new VerifiedPaymentEvent(PaymentEventKinds.PaymentSucceeded, "pay_x", Guid.NewGuid(), null, null, 500, "USD", null, null), default));
    }
}
