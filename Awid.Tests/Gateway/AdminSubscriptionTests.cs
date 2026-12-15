using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Awid.ControlPlane.Data;
using Awid.Gateway.Admin;
using Awid.Gateway.Billing;
using Awid.Tests.Deploy;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Gateway;

/// <summary>How a stored subscription is presented to administrators: one state per set of facts, whatever its source (no database needed).</summary>
public sealed class SubscriptionStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static Subscription Row(string status, int fromDays, int toDays, string source = SubscriptionSources.Admin, bool canceled = false, string plan = "pro") => new()
    {
        Id = Guid.NewGuid(), Product = "deploy", Plan = plan, Status = status, Source = source, Provider = source == SubscriptionSources.Payment ? "paddle" : null,
        StartsAt = Now.AddDays(fromDays), EndsAt = Now.AddDays(toDays), CanceledAt = canceled ? Now.AddDays(-1) : null, CreatedAt = Now.AddDays(fromDays),
    };

    [Theory]
    [InlineData("active", -5, 25, false, "active")]
    [InlineData("past_due", -35, 2, false, "past_due")]
    [InlineData("past_due", -35, -1, false, "expired")]     // the period is over: past due no longer says anything
    [InlineData("active", -35, -5, false, "expired")]       // ran out, the housekeeping has not marked it yet
    [InlineData("expired", -35, -5, false, "expired")]
    [InlineData("cancelled", -5, 25, true, "canceled")]
    [InlineData("active", -5, 25, true, "canceled")]        // canceled by an operator, which sets only the time
    [InlineData("pending", 0, 0, false, "pending")]
    [InlineData("active", 5, 25, false, "scheduled")]
    public void Every_source_gets_the_same_state_from_the_same_facts(string status, int from, int to, bool canceled, string expected)
    {
        foreach (var source in new[] { SubscriptionSources.Admin, SubscriptionSources.Payment })
            Assert.Equal(expected, SubscriptionStates.Of(Row(status, from, to, source, canceled), Now));
    }

    [Fact]
    public void The_summary_prefers_an_active_plan_over_a_higher_past_due_one_and_keeps_both_sources_apart()
    {
        var s = ManualSubscriptions.Summarize(
            [Row("past_due", -35, 2, SubscriptionSources.Payment, plan: "business"), Row("active", -5, 36500, plan: "starter"), Row("cancelled", -90, -60, canceled: true)], Now);
        Assert.Equal(("active", "starter", "manual"), (s.State, s.Plan, s.ManagedBy));
        Assert.Equal(("business", "past_due", "paddle"), (s.Provider!.Plan, s.Provider.State, s.Provider.ManagedBy));
        Assert.Null(s.Manual!.EndsAt);   // "no end" is not a date in the next century
    }

    [Fact]
    public void Without_a_running_one_the_latest_that_ended_is_shown_and_an_unpaid_checkout_is_not_a_subscription()
    {
        Assert.Equal("none", ManualSubscriptions.Summarize([Row("pending", 0, 0, SubscriptionSources.Payment), Row("expired", -3, -3, SubscriptionSources.Payment)], Now).State);
        var s = ManualSubscriptions.Summarize([Row("expired", -60, -30, SubscriptionSources.Payment, plan: "pro"), Row("cancelled", -20, 10, canceled: true, plan: "starter")], Now);
        Assert.Equal(("canceled", "starter", "manual"), (s.State, s.Plan, s.ManagedBy));
        Assert.Null(s.Manual);
    }
}

/// <summary>Activating and deactivating manual subscriptions (<c>/api/admin/users/{id}/subscription/*</c>).</summary>
public sealed partial class AdminApiTests
{
    /// <summary>A provider named paddle that records every call that would change something there. Reading back (the reconciliation) is allowed.</summary>
    public class RecordingProvider : DispatchProxy
    {
        public List<string> Calls { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_Name": return "paddle";
                case "get_IsAvailable": return true;
                case nameof(IPaymentProvider.ReconcileAsync): return Task.FromResult<IReadOnlyList<VerifiedPaymentEvent>>([]);
            }
            lock (Calls) Calls.Add(method.Name);
            throw new InvalidOperationException("An administrator's action must never reach the payment provider.");
        }
    }

    private static Task<HttpResponseMessage> ActivateAsync(ApiClient admin, Guid id, string plan, int? months = null, string reason = "partner") =>
        admin.Http.PostAsJsonAsync($"/api/admin/users/{id}/subscription/activate", new { plan, months, reason });

    private static Task<HttpResponseMessage> DeactivateAsync(ApiClient admin, Guid id, bool stopDeployments = false) =>
        admin.Http.PostAsJsonAsync($"/api/admin/users/{id}/subscription/deactivate", new { confirm = true, reason = "partnership ended", stopDeployments });

    private static async Task<JsonElement> SubscriptionOfAsync(ApiClient admin, Guid id) => (await JsonAsync(await admin.Http.GetAsync($"/api/admin/users/{id}"))).GetProperty("subscription");

    private static async Task<string?> AccessAsync(ControlPlaneHost host, Guid id) => (await JsonAsync(await InternalEntitlementsAsync(host, id))).GetProperty("access").GetString();

    [PostgresFact]
    public async Task Activating_and_deactivating_changes_the_entitlement_at_once_and_records_who_did_it()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var admin = await AdminAsync(host);
        var (user, id) = await UserAsync(host, "managed@example.com");
        Assert.Equal("none", (await SubscriptionOfAsync(admin, id)).GetProperty("state").GetString());

        foreach (var (plan, running, kept, domains) in new[] { ("starter", 1, 3, 1), ("pro", 2, 5, 3), ("business", 3, 10, 10) })
        {
            var answer = (await JsonAsync(await ActivateAsync(admin, id, plan))).GetProperty("subscription");
            Assert.Equal(("active", plan, "manual"), (answer.GetProperty("state").GetString(), answer.GetProperty("plan").GetString(), answer.GetProperty("managedBy").GetString()));
            Assert.Equal(JsonValueKind.Null, answer.GetProperty("current").GetProperty("endsAt").ValueKind);   // until deactivated, unless a duration is given

            // What the Deploy API enforces, and what the user sees, on the very next request.
            var enforced = (await JsonAsync(await InternalEntitlementsAsync(host, id))).GetProperty("deploy");
            Assert.Equal((running, kept, domains), (enforced.GetProperty("maxActiveDeployments").GetInt32(), enforced.GetProperty("maxSavedProjects").GetInt32(), enforced.GetProperty("maxCustomDomains").GetInt32()));
            Assert.Equal(plan, (await JsonAsync(await user.Http.GetAsync("/api/me/deploy"))).GetProperty("plan").GetString());
            Assert.Equal(plan, (await JsonAsync(await user.Http.GetAsync("/api/billing"))).GetProperty("plan").GetString());
        }
        Assert.Equal(HttpStatusCode.Conflict, (await ActivateAsync(admin, id, "business")).StatusCode);   // already exactly that

        var ended = (await JsonAsync(await DeactivateAsync(admin, id))).GetProperty("subscription");
        Assert.Equal(("canceled", "business"), (ended.GetProperty("state").GetString(), ended.GetProperty("plan").GetString()));
        var after = await JsonAsync(await InternalEntitlementsAsync(host, id));
        Assert.Equal(("none", JsonValueKind.Null), (after.GetProperty("access").GetString(), after.GetProperty("deploy").ValueKind));
        Assert.Equal(HttpStatusCode.Conflict, (await DeactivateAsync(admin, id)).StatusCode);   // nothing left to deactivate

        var row = (await JsonAsync(await admin.Http.GetAsync("/api/admin/users?q=managed@"))).GetProperty("items")[0].GetProperty("subscription");
        Assert.Equal("canceled", row.GetProperty("state").GetString());

        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        var trail = await db.AdminAuditEvents.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
        Assert.Equal(["subscription.activated", "subscription.activated", "subscription.activated", "subscription.deactivated"], trail.Select(a => a.Action));
        Assert.All(trail, a => Assert.Equal((AdminId, AdminEmail, id.ToString(), "succeeded"), (a.AdminUserId, a.AdminEmail, a.TargetId, a.Outcome)));
        Assert.All(trail, a => Assert.InRange(a.CreatedAt, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(1)));
        Assert.Equal(("manual subscription: starter -> pro (no end)", "partner"), (trail[1].Changes, trail[1].Reason));
        Assert.Equal(4, await db.AuditEvents.CountAsync(a => a.UserId == id && a.Type == "billing.plan_changed"));   // the user's own activity
        Assert.Equal(0, await db.Invoices.CountAsync() + await db.Payments.CountAsync());
    }

    [PostgresFact]
    public async Task Only_administrators_can_do_it_with_a_paid_plan_a_reason_and_a_confirmation()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var admin = await AdminAsync(host);
        var (user, id) = await UserAsync(host, "self-service@example.com");

        Assert.Equal(HttpStatusCode.NotFound, (await ActivateAsync(user, id, "business")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await DeactivateAsync(user, id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ActivateAsync(host.CreateClient(), id, "business")).StatusCode);
        foreach (var plan in new[] { "free", "none", "platinum", "" })
            Assert.Equal(HttpStatusCode.BadRequest, (await ActivateAsync(admin, id, plan)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ActivateAsync(admin, id, "pro", reason: " ")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ActivateAsync(admin, id, "pro", months: 37)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ActivateAsync(admin, Guid.NewGuid(), "pro")).StatusCode);
        Assert.Equal("none", await AccessAsync(host, id));

        await JsonAsync(await ActivateAsync(admin, id, "pro", months: 3));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Http.PostAsJsonAsync($"/api/admin/users/{id}/subscription/deactivate", new { reason = "x" })).StatusCode);   // not confirmed
        Assert.Equal("subscription", await AccessAsync(host, id));
    }

    [PostgresFact]
    public async Task A_paddle_subscription_is_never_created_changed_or_canceled_by_an_administrator()
    {
        var provider = DispatchProxy.Create<IPaymentProvider, RecordingProvider>();
        await using var host = await ControlPlaneHost.StartAsync(Settings(), configureServices: s => s.AddSingleton(provider));
        var admin = await AdminAsync(host);
        var (_, id) = await UserAsync(host, "paying@example.com");
        var paidId = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;

        async Task<string> PaddleRecordsAsync()
        {
            await using var scope = host.Gateway.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
            return JsonSerializer.Serialize(new
            {
                subscriptions = await db.Subscriptions.AsNoTracking().Where(s => s.Source == SubscriptionSources.Payment).ToListAsync(),
                invoices = await db.Invoices.AsNoTracking().ToListAsync(), payments = await db.Payments.AsNoTracking().ToListAsync(), events = await db.PaymentProviderEvents.AsNoTracking().ToListAsync(),
            });
        }
        async Task SetPaidAsync(string status)
        {
            await using var scope = host.Gateway.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AwidDbContext>().Subscriptions.Where(s => s.Id == paidId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status));
        }
        await using (var scope = host.Gateway.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
            db.Subscriptions.Add(new Subscription
            {
                Id = paidId, UserId = id, Product = "deploy", Plan = "pro", Status = SubscriptionStatuses.Active, Source = SubscriptionSources.Payment, Provider = "paddle",
                ProviderSubscriptionRef = "sub_test", ProviderCustomerRef = "ctm_test", AmountMinor = 1500, StartsAt = now.AddDays(-5), EndsAt = now.AddDays(25), CreatedAt = now.AddDays(-5),
            });
            db.Invoices.Add(new Invoice { Id = Guid.CreateVersion7(), UserId = id, SubscriptionId = paidId, Number = "AWID-TEST-1", Status = "paid", Plan = "pro", AmountMinor = 1500, CreatedAt = now, Provider = "paddle", ProviderRef = "txn_test" });
            db.Payments.Add(new Payment { Id = Guid.CreateVersion7(), UserId = id, Provider = "paddle", ProviderRef = "txn_test", Status = "succeeded", AmountMinor = 1500, CreatedAt = now });
            await db.SaveChangesAsync();
        }
        var before = await PaddleRecordsAsync();

        Assert.Equal("paddle", (await SubscriptionOfAsync(admin, id)).GetProperty("managedBy").GetString());
        var refused = await DeactivateAsync(admin, id);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("managed by paddle", await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await ActivateAsync(admin, id, "starter")).StatusCode);   // less than what is paid for: it would change nothing
        Assert.Equal(HttpStatusCode.Conflict, (await ActivateAsync(admin, id, "pro")).StatusCode);

        // A higher manual plan runs next to the paid one; ending it leaves the paid one as it was.
        var both = (await JsonAsync(await ActivateAsync(admin, id, "business"))).GetProperty("subscription");
        Assert.Equal(("business", "manual", "pro"), (both.GetProperty("plan").GetString(), both.GetProperty("managedBy").GetString(), both.GetProperty("provider").GetProperty("plan").GetString()));
        var left = (await JsonAsync(await DeactivateAsync(admin, id, stopDeployments: true))).GetProperty("subscription");
        Assert.Equal(("active", "pro", "paddle"), (left.GetProperty("state").GetString(), left.GetProperty("plan").GetString(), left.GetProperty("managedBy").GetString()));
        Assert.Equal("subscription", await AccessAsync(host, id));
        Assert.Equal(before, await PaddleRecordsAsync());

        // A failed renewal grants nothing; a manual plan covers the account meanwhile, and access falls back to payment due when it ends.
        await SetPaidAsync(SubscriptionStatuses.PastDue);
        Assert.Equal(("past_due", "payment_due"), ((await SubscriptionOfAsync(admin, id)).GetProperty("state").GetString(), await AccessAsync(host, id)));
        await JsonAsync(await ActivateAsync(admin, id, "starter", months: 1));
        Assert.Equal(("active", "subscription"), ((await SubscriptionOfAsync(admin, id)).GetProperty("state").GetString(), await AccessAsync(host, id)));
        await JsonAsync(await DeactivateAsync(admin, id));
        Assert.Equal("payment_due", await AccessAsync(host, id));
        await SetPaidAsync(SubscriptionStatuses.Active);

        Assert.Equal(before, await PaddleRecordsAsync());
        Assert.Empty(((RecordingProvider)(object)provider).Calls);
        var changes = (await JsonAsync(await admin.Http.GetAsync("/api/admin/logs?source=admin&type=subscription."))).EnumerateArray().Select(a => a.GetProperty("changes").GetString()).ToList();
        Assert.Equal(4, changes.Count);
        Assert.Contains("manual subscription: business -> none; paddle subscription (pro, active) not changed", changes);
    }

    [PostgresFact]
    public async Task Two_activations_at_once_leave_exactly_one_running_manual_subscription()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var admin = await AdminAsync(host);
        var (_, id) = await UserAsync(host, "raced@example.com");

        await Task.WhenAll(new[] { "starter", "pro", "business", "starter" }.Select(p => ActivateAsync(admin, id, p, months: 2)));

        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        Assert.Single(await db.Subscriptions.AsNoTracking().Where(s => s.UserId == id && s.CanceledAt == null).ToListAsync());
    }

    [PostgresFact]
    public async Task A_manual_subscription_that_ran_out_expires_and_a_canceled_one_stays_canceled()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var admin = await AdminAsync(host);
        var (_, id) = await UserAsync(host, "lapsed@example.com");
        await JsonAsync(await ActivateAsync(admin, id, "starter", months: 1));
        await JsonAsync(await ActivateAsync(admin, id, "pro", months: 1));

        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        var now = DateTimeOffset.UtcNow;
        await db.Subscriptions.ExecuteUpdateAsync(s => s.SetProperty(x => x.StartsAt, now.AddDays(-40)).SetProperty(x => x.EndsAt, now.AddDays(-1)));
        await db.Subscriptions.Where(s => s.CanceledAt != null).ExecuteUpdateAsync(s => s.SetProperty(x => x.CanceledAt, now.AddDays(-39)));

        Assert.Equal(("expired", "none"), ((await SubscriptionOfAsync(admin, id)).GetProperty("state").GetString(), await AccessAsync(host, id)));   // before any housekeeping
        await scope.ServiceProvider.GetRequiredService<BillingService>().ExpireAsync(default);
        Assert.Equal([("starter", "cancelled"), ("pro", "expired")], (await db.Subscriptions.AsNoTracking().OrderBy(s => s.CreatedAt).ToListAsync()).Select(s => (s.Plan, s.Status)));
    }

    [PostgresFact]
    public async Task A_deactivation_stops_running_deployments_only_when_asked_and_never_deletes_them()
    {
        await using var deployApp = DeployApp.Start();
        await using var host = await ControlPlaneHost.StartAsync(Settings(deployApiUrl: deployApp.Address));
        var admin = await AdminAsync(host);
        var (_, id) = await UserAsync(host, "running@example.com");
        deployApp.Repo.Seed(DeployTestData.Row("a9b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4", user: id));

        await JsonAsync(await ActivateAsync(admin, id, "pro"));
        Assert.Empty((await JsonAsync(await DeactivateAsync(admin, id))).GetProperty("stoppedDeployments").EnumerateArray());
        Assert.Empty(deployApp.Runtime.SuspendCalls);   // left to the Deploy API's grace period

        await JsonAsync(await ActivateAsync(admin, id, "pro"));
        Assert.Single((await JsonAsync(await DeactivateAsync(admin, id, stopDeployments: true))).GetProperty("stoppedDeployments").EnumerateArray());
        Assert.Single(deployApp.Runtime.SuspendCalls);
        Assert.Empty(deployApp.Runtime.StopCalls);
        Assert.Null(deployApp.Repo.All.Single().StoppedAt);
    }
}
