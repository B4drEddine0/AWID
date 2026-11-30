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
            Assert.Equal(plan.Prices.Single(p => p.Currency == "MAD").AmountMinor, page.GetProperty("prices").GetProperty("MAD").GetInt64());
            var limits = page.GetProperty("limits");
            Assert.Equal(plan.Limits, new DeployLimits(limits.GetProperty("maxDeployments").GetInt32(), limits.GetProperty("maxMemoryMb").GetInt32(),
                limits.GetProperty("maxCpuCores").GetDouble(), limits.GetProperty("maxDiskMb").GetInt32()));
            Assert.Equal(plan.Policies.Support, page.GetProperty("support").GetString());
        }
        Assert.Equal(new[] { 0L, 4900, 14900, 39900 }, PlanCatalog.All.Select(p => p.Prices[0].AmountMinor));   // the approved launch prices: 0, 49, 149, 399 DH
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

    /// <summary>Stands in for a future provider: its "verification" simply trusts the test.</summary>
    private sealed class TestProvider : IPaymentProvider
    {
        public string Name => "testpay";
        public bool IsAvailable => true;
        public Task<CheckoutSession> CreateCheckoutAsync(CheckoutRequest request, CancellationToken ct) => Task.FromResult(new CheckoutSession("https://pay.example/checkout/1", "chk_1"));
        public Task<VerifiedPaymentEvent?> VerifyWebhookAsync(HttpRequest request, CancellationToken ct) => Task.FromResult<VerifiedPaymentEvent?>(null);
        public Task CancelAtPeriodEndAsync(string providerSubscriptionRef, CancellationToken ct) => Task.CompletedTask;
    }

    [PostgresFact]
    public async Task Only_a_verified_payment_of_the_full_price_activates_a_plan_and_events_are_idempotent()
    {
        await using var host = await ControlPlaneHost.StartAsync(configureServices: s => s.AddSingleton<IPaymentProvider, TestProvider>());
        await OfferAsync(host, "starter");
        var user = await host.CreateUserAsync("payer@example.com");

        var change = JsonDocument.Parse(await (await user.Http.PostAsJsonAsync("/api/billing/plan", new { plan = "starter" })).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(("checkout", "https://pay.example/checkout/1"), (change.GetProperty("kind").GetString(), change.GetProperty("redirectUrl").GetString()));
        Assert.Equal("none", JsonDocument.Parse(await user.Http.GetStringAsync("/api/me/deploy")).RootElement.GetProperty("access").GetString());   // pending grants nothing

        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        var billing = scope.ServiceProvider.GetRequiredService<BillingService>();
        var pending = await db.Subscriptions.AsNoTracking().SingleAsync();
        var invoice = await db.Invoices.AsNoTracking().SingleAsync();
        Assert.Equal((SubscriptionStatuses.Pending, 4900L, "open"), (pending.Status, pending.AmountMinor, invoice.Status));

        // Too little: recorded, but it activates nothing.
        Assert.True(await billing.ApplyAsync(new VerifiedPaymentEvent(PaymentEventKinds.PaymentSucceeded, "pay_short", pending.Id, invoice.Id, "sub_1", 100, "MAD", null, null), default));
        Assert.Equal(SubscriptionStatuses.Pending, (await db.Subscriptions.AsNoTracking().SingleAsync()).Status);

        var paid = new VerifiedPaymentEvent(PaymentEventKinds.PaymentSucceeded, "pay_1", pending.Id, invoice.Id, "sub_1", 4900, "MAD", null, null);
        Assert.True(await billing.ApplyAsync(paid, default));
        Assert.True(await billing.ApplyAsync(paid, default));   // delivered twice
        Assert.Equal(2, await db.Payments.CountAsync());
        var active = await db.Subscriptions.AsNoTracking().SingleAsync();
        Assert.Equal(SubscriptionStatuses.Active, active.Status);
        Assert.Equal("paid", (await db.Invoices.AsNoTracking().SingleAsync()).Status);
        var deploy = JsonDocument.Parse(await user.Http.GetStringAsync("/api/me/deploy")).RootElement;
        Assert.Equal(("subscription", "starter"), (deploy.GetProperty("access").GetString(), deploy.GetProperty("plan").GetString()));

        Assert.True(await billing.ApplyAsync(new VerifiedPaymentEvent(PaymentEventKinds.PaymentFailed, "pay_2", active.Id, null, "sub_1", 4900, "MAD", null, "card declined"), default));
        Assert.Equal(SubscriptionStatuses.PastDue, (await db.Subscriptions.AsNoTracking().SingleAsync()).Status);
        Assert.Equal("subscription", JsonDocument.Parse(await user.Http.GetStringAsync("/api/me/deploy")).RootElement.GetProperty("access").GetString());   // past due keeps access

        // A downgrade to Free is scheduled for the end of the paid period; nothing is cut off now.
        var downgrade = JsonDocument.Parse(await (await user.Http.PostAsJsonAsync("/api/billing/plan", new { plan = "free" })).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("scheduled", downgrade.GetProperty("kind").GetString());
        Assert.Equal("free", (await db.Subscriptions.AsNoTracking().SingleAsync()).ScheduledPlan);

        Assert.True(await billing.ApplyAsync(new VerifiedPaymentEvent(PaymentEventKinds.Refunded, "pay_3", active.Id, null, "sub_1", 4900, "MAD", null, null), default));
        Assert.Equal("none", JsonDocument.Parse(await user.Http.GetStringAsync("/api/me/deploy")).RootElement.GetProperty("access").GetString());
        Assert.False(await billing.ApplyAsync(new VerifiedPaymentEvent(PaymentEventKinds.PaymentSucceeded, "pay_x", Guid.NewGuid(), null, null, 4900, "MAD", null, null), default));
    }
}
