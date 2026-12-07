using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Awid.ControlPlane.Data;
using Awid.Gateway;
using Awid.Gateway.Billing;
using Awid.Gateway.Billing.Paddle;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Gateway;

/// <summary>Paddle's webhook signature: HMAC-SHA256 of <c>{ts}:{raw body}</c> with the destination's secret, within a time tolerance.</summary>
public sealed class PaddleSignatureTests
{
    private const string Secret = "pdl_ntfset_FAKE_TEST_VALUE_NOT_A_SECRET_unit";
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("""{"event_id":"evt_1","event_type":"transaction.completed"}""");

    [Fact]
    public void A_signature_of_the_exact_body_with_the_secret_within_the_tolerance_is_valid()
    {
        Assert.Null(PaddleSignature.Problem(PaddleSignature.Sign(Body, Secret, Now), Body, Secret, Now, Tolerance));
        Assert.Null(PaddleSignature.Problem(PaddleSignature.Sign(Body, Secret, Now.AddMinutes(-4)), Body, Secret, Now, Tolerance));
        // Paddle's documented example shape: ts first, then h1.
        Assert.Matches("^ts=[0-9]+;h1=[0-9a-f]{64}$", PaddleSignature.Sign(Body, Secret, Now));
    }

    [Fact]
    public void A_tampered_body_another_secret_or_a_replay_outside_the_tolerance_is_refused()
    {
        var header = PaddleSignature.Sign(Body, Secret, Now);
        var tampered = Encoding.UTF8.GetBytes("""{"event_id":"evt_1","event_type":"transaction.completed" }""");   // one space: the raw bytes are what is signed
        Assert.Equal("a signature that does not match", PaddleSignature.Problem(header, tampered, Secret, Now, Tolerance));
        Assert.Equal("a signature that does not match", PaddleSignature.Problem(header, Body, Secret + "x", Now, Tolerance));
        Assert.Contains("outside the 300 second tolerance", PaddleSignature.Problem(PaddleSignature.Sign(Body, Secret, Now.AddMinutes(-6)), Body, Secret, Now, Tolerance));
        Assert.Contains("outside", PaddleSignature.Problem(PaddleSignature.Sign(Body, Secret, Now.AddMinutes(6)), Body, Secret, Now, Tolerance));   // from the future
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("h1=0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("ts=1795996800")]
    [InlineData("ts=abc;h1=0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("ts=1795996800;h1=zz")]
    [InlineData("ts=1795996800;ts=1795996800;h1=0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("garbage")]
    public void A_missing_or_malformed_header_is_refused(string? header) =>
        Assert.NotNull(PaddleSignature.Problem(header, Body, Secret, Now, Tolerance));

    [Fact]
    public void During_a_secret_rotation_any_of_the_signatures_may_match_and_unknown_keys_are_ignored()
    {
        var valid = PaddleSignature.Sign(Body, Secret, Now);
        var ts = valid.Split(';')[0];
        var h1 = valid.Split(';')[1];
        Assert.Null(PaddleSignature.Problem($"{ts};h1={new string('0', 64)};{h1}", Body, Secret, Now, Tolerance));
        Assert.Null(PaddleSignature.Problem($"{ts};v2=whatever;{h1}", Body, Secret, Now, Tolerance));
        Assert.NotNull(PaddleSignature.Problem($"{ts};h1={new string('0', 64)}", Body, Secret, Now, Tolerance));
    }
}

/// <summary>How Paddle's (verified) events are translated. Access decisions are BillingService's; here only the facts.</summary>
public sealed class PaddleEventsTests
{
    internal static readonly PaddleCatalogOptions Catalog = new()
    {
        Environment = "sandbox", ProductId = "pro_01m8p67dhw3e5wff8x5cw2ags0",
        Prices = new(StringComparer.OrdinalIgnoreCase)
        {
            ["starter"] = "pri_01m8p67dnn8yjjjf7v28m4k6zt", ["pro"] = "pri_01m8p67dtn6f2sk99zg6q352sr", ["business"] = "pri_01m8p67dz82bam60wqbjzar6g0",
        },
    };

    private static JsonElement Json(object o) => JsonSerializer.SerializeToElement(o);

    internal static object Transaction(string id, string price, long unitAmount, string currency = "USD", string origin = "web", string status = "completed", Guid? subscription = null,
        Guid? invoice = null, Guid? user = null, string? subscriptionRef = "sub_01test0000000000000000000a", string customer = "ctm_01test00000000000000000000", DateTimeOffset? periodEnd = null,
        long discount = 0, int quantity = 1) => new
    {
        id, status, origin, currency_code = currency, customer_id = customer, subscription_id = subscriptionRef,
        custom_data = new { awid_subscription_id = subscription?.ToString(), awid_invoice_id = invoice?.ToString(), awid_user_id = user?.ToString() },
        items = new[] { new { quantity, price = new { id = price, unit_price = new { amount = unitAmount.ToString(), currency_code = currency } } } },
        details = new { totals = new { subtotal = unitAmount.ToString(), discount = discount.ToString(), tax = "0", total = (unitAmount - discount).ToString(), currency_code = currency } },
        billing_period = new { starts_at = DateTimeOffset.UtcNow.ToString("O"), ends_at = (periodEnd ?? DateTimeOffset.UtcNow.AddMonths(1)).ToString("O") },
        billed_at = DateTimeOffset.UtcNow.ToString("O"),
    };

    internal static object Envelope(string eventId, string type, DateTimeOffset at, object data) =>
        new { event_id = eventId, event_type = type, occurred_at = at.ToString("O"), notification_id = $"ntf_{eventId}", data };

    [Fact]
    public void A_completed_first_payment_names_the_plan_its_price_and_whom_it_is_for()
    {
        var (sub, inv, user) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var end = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var at = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var hook = PaddleEvents.Parse(Json(Envelope("evt_1", "transaction.completed", at, Transaction("txn_1", Catalog.Prices["pro"], 1500, subscription: sub, invoice: inv, user: user, periodEnd: end))), Catalog)!;
        var e = Assert.Single(hook.Events);
        Assert.Equal(new VerifiedPaymentEvent(PaymentEventKinds.PaymentSucceeded, "txn_1", sub, inv, "sub_01test0000000000000000000a", 1500, "USD", end, null, "pro",
            "ctm_01test00000000000000000000", user, at, "txn_1"), e);
    }

    [Fact]
    public void What_is_not_one_of_our_prices_or_not_a_periods_payment_can_never_name_a_plan()
    {
        PaymentEventsFor(Transaction("txn_x", "pri_01someoneelse0000000000000", 500)).Plan.ShouldStartWith("price:");
        PaymentEventsFor(Transaction("txn_q", Catalog.Prices["starter"], 500, quantity: 2)).Plan.ShouldStartWith("price:");
        Assert.Equal(400, PaymentEventsFor(Transaction("txn_d", Catalog.Prices["starter"], 500, discount: 100)).AmountMinor);   // a discount is less than the price
        Assert.Equal("MAD", PaymentEventsFor(Transaction("txn_m", Catalog.Prices["starter"], 500, currency: "MAD")).Currency);   // reported as is; BillingService refuses it

        Assert.Null(PaddleEvents.Transaction(Json(Transaction("txn_u", Catalog.Prices["pro"], 1500, origin: "subscription_update")), Catalog, DateTimeOffset.UtcNow, out var note));
        Assert.Contains("subscription.updated", note);
        Assert.Null(PaddleEvents.Transaction(Json(Transaction("txn_p", Catalog.Prices["pro"], 1500, status: "paid")), Catalog, DateTimeOffset.UtcNow, out _));
    }

    private static VerifiedPaymentEvent PaymentEventsFor(object transaction) =>
        PaddleEvents.Transaction(Json(transaction), Catalog, DateTimeOffset.UtcNow, out _) ?? throw new Xunit.Sdk.XunitException("no event");

    [Fact]
    public void A_subscription_reports_its_plan_a_scheduled_cancellation_a_failed_renewal_and_its_end()
    {
        var at = DateTimeOffset.UtcNow;
        object Sub(string status, object? scheduled = null) => new
        {
            id = "sub_1", status, customer_id = "ctm_1", currency_code = "USD", canceled_at = status == "canceled" ? at.ToString("O") : null, scheduled_change = scheduled,
            items = new[] { new { quantity = 1, price = new { id = Catalog.Prices["pro"], unit_price = new { amount = "1500", currency_code = "USD" } } } },
            custom_data = new { awid_subscription_id = (string?)null },
        };
        var effective = at.AddDays(20);
        var active = PaddleEvents.Subscription(Json(Sub("active", new { action = "cancel", effective_at = effective.ToString("O") })), Catalog, "evt_s", at);
        Assert.Equal(new[] { (PaymentEventKinds.PlanChanged, "pro"), (PaymentEventKinds.SubscriptionCancelled, "pro") }, active.Select(e => (e.Kind, e.Plan!)));
        Assert.Equal(effective, active[1].PeriodEnd);
        Assert.Equal(new[] { "evt_s:plan_changed", "evt_s:subscription_cancelled" }, active.Select(e => e.ProviderPaymentRef));
        Assert.Equal(PaymentEventKinds.PaymentFailed, Assert.Single(PaddleEvents.Subscription(Json(Sub("past_due")), Catalog, "evt_p", at)).Kind);
        var canceled = Assert.Single(PaddleEvents.Subscription(Json(Sub("canceled")), Catalog, "evt_c", at));
        Assert.Equal((PaymentEventKinds.SubscriptionCancelled, at), (canceled.Kind, canceled.PeriodEnd!.Value));
    }

    [Fact]
    public void Only_an_approved_full_refund_or_a_chargeback_ends_access()
    {
        object Adjustment(string action, string type, string status) => new
        {
            id = "adj_1", action, type, status, transaction_id = "txn_1", subscription_id = "sub_1", customer_id = "ctm_1", currency_code = "USD", totals = new { total = "500" },
        };
        var at = DateTimeOffset.UtcNow;
        var refund = PaddleEvents.Adjustment(Json(Adjustment("refund", "full", "approved")), at, out _)!;
        Assert.Equal((PaymentEventKinds.Refunded, "txn_1", "sub_1", 500L), (refund.Kind, refund.ProviderTransactionRef!, refund.ProviderSubscriptionRef!, refund.AmountMinor));
        Assert.Null(PaddleEvents.Adjustment(Json(Adjustment("refund", "partial", "approved")), at, out var partial));
        Assert.Contains("access is unchanged", partial);
        Assert.Null(PaddleEvents.Adjustment(Json(Adjustment("refund", "full", "pending_approval")), at, out _));
        Assert.Null(PaddleEvents.Adjustment(Json(Adjustment("credit", "partial", "approved")), at, out _));
        Assert.Equal(PaymentEventKinds.Chargeback, PaddleEvents.Adjustment(Json(Adjustment("chargeback", "full", "approved")), at, out _)!.Kind);
    }

    [Fact]
    public void A_malformed_event_is_refused_and_an_unused_one_is_recorded_without_effect()
    {
        Assert.Null(PaddleEvents.Parse(Json(new { event_type = "transaction.completed", occurred_at = DateTimeOffset.UtcNow.ToString("O"), data = new { } }), Catalog));
        Assert.Null(PaddleEvents.Parse(Json(new { event_id = "evt_1", event_type = "transaction.completed", occurred_at = "not a date", data = new { } }), Catalog));
        Assert.Null(PaddleEvents.Parse(Json(new[] { 1, 2 }), Catalog));
        var unused = PaddleEvents.Parse(Json(Envelope("evt_2", "customer.updated", DateTimeOffset.UtcNow, new { id = "ctm_1" })), Catalog)!;
        Assert.Empty(unused.Events);
        Assert.Contains("not used by AWID", unused.Note);
    }
}

internal static class StringAssertions
{
    public static void ShouldStartWith(this string? value, string prefix) => Assert.StartsWith(prefix, value);
}

/// <summary>
/// The Paddle sandbox provider end to end, against a fake Paddle API and the real webhook endpoint (signed with the test secret): checkouts, verified webhooks, idempotency, refusals,
/// plan changes, renewals, cancellations, refunds, out-of-order events, late payments of replaced checkouts and the reconciliation. Skipped without AWID_TEST_POSTGRES.
/// </summary>
public sealed class PaddleProviderTests
{
    private const string Secret = "pdl_ntfset_FAKE_TEST_VALUE_NOT_A_SECRET_e2e";
    private const string ApiKey = "pdl_sdbx_apikey_FAKE_TEST_VALUE_NOT_A_KEY_e2e";
    private const string ClientToken = "test_FAKE_TEST_VALUE_NOT_A_TOKEN_e2e";
    private const string Customer = "ctm_01test00000000000000000000";
    private static readonly IReadOnlyDictionary<string, string> Prices = PaddleEventsTests.Catalog.Prices;

    /// <summary>The Paddle API, as far as AWID uses it.</summary>
    internal sealed class FakePaddle : HttpMessageHandler
    {
        private int _transactions;
        public List<(string Method, string Path, string? Body, string? Authorization, string Host)> Requests { get; } = [];
        public Dictionary<string, JsonObject> Transactions { get; } = [];
        public Dictionary<string, JsonObject> Subscriptions { get; } = [];
        public bool DeclineUpdates { get; set; }

        public IEnumerable<JsonObject> Bodies(string method, string pathPrefix)
        {
            lock (Requests) return Requests.Where(r => r.Method == method && r.Path.StartsWith(pathPrefix, StringComparison.Ordinal) && r.Body is not null).Select(r => JsonNode.Parse(r.Body!)!.AsObject()).ToList();
        }

        private static HttpResponseMessage Answer(object data, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(new { data }), Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var path = request.RequestUri!.AbsolutePath;
            lock (Requests) Requests.Add((request.Method.Method, path + request.RequestUri.Query, body, request.Headers.Authorization?.ToString(), request.RequestUri.Host));
            var segments = path.Trim('/').Split('/');
            lock (this)
            {
                switch (request.Method.Method, segments)
                {
                    case ("GET", ["customers"]): return Answer(Array.Empty<object>());
                    case ("POST", ["customers"]): return Answer(new { id = Customer });
                    case ("POST", ["transactions"]):
                    {
                        var id = $"txn_{++_transactions:D26}";
                        var created = JsonNode.Parse(body!)!.AsObject();
                        created["id"] = id;
                        created["status"] = "ready";
                        Transactions[id] = created;
                        return Answer(created);
                    }
                    case ("GET", ["transactions"]):
                        var subscription = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["subscription_id"];
                        return Answer(Transactions.Values.Where(t => (string?)t["subscription_id"] == subscription && (string?)t["status"] == "completed").ToList());
                    case ("GET", ["transactions", var id]): return Transactions.TryGetValue(id, out var t) ? Answer(t) : new HttpResponseMessage(HttpStatusCode.NotFound);
                    case ("PATCH", ["transactions", var id]):
                        Transactions[id]["status"] = JsonNode.Parse(body!)!["status"]!.GetValue<string>();
                        return Answer(Transactions[id]);
                    case ("GET", ["subscriptions", var id]): return Answer(Subscriptions[id]);
                    case ("PATCH", ["subscriptions", var id]):
                    {
                        var change = JsonNode.Parse(body!)!.AsObject();
                        if (change.ContainsKey("items") && DeclineUpdates)
                            return new HttpResponseMessage(HttpStatusCode.BadRequest)
                            {
                                Content = new StringContent("""{"error":{"type":"request_error","code":"subscription_update_transaction_balance_less_than_charge_limit","detail":"payment declined"}}""", Encoding.UTF8, "application/json"),
                            };
                        if (change.ContainsKey("scheduled_change")) Subscriptions[id]["scheduled_change"] = null;
                        if (change["items"] is JsonArray items) Subscriptions[id]["items"] = SubscriptionItems((string)items[0]!["price_id"]!);
                        return Answer(Subscriptions[id]);
                    }
                    case ("POST", ["subscriptions", var id, "cancel"]):
                        if ((string?)JsonNode.Parse(body!)!["effective_from"] == "immediately") Subscriptions[id]["status"] = "canceled";
                        else Subscriptions[id]["scheduled_change"] = new JsonObject { ["action"] = "cancel", ["effective_at"] = DateTimeOffset.UtcNow.AddDays(20).ToString("O") };
                        return Answer(Subscriptions[id]);
                    default: return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
            }
        }
    }

    private static JsonArray SubscriptionItems(string price) =>
        [new JsonObject { ["quantity"] = 1, ["price"] = new JsonObject { ["id"] = price, ["unit_price"] = new JsonObject { ["amount"] = "0", ["currency_code"] = "USD" } } }];

    internal static JsonObject SubscriptionJson(string id, string status, string price, JsonObject custom) => new()
    {
        ["id"] = id, ["status"] = status, ["customer_id"] = Customer, ["currency_code"] = "USD", ["items"] = SubscriptionItems(price), ["custom_data"] = custom.DeepClone(),
        ["updated_at"] = DateTimeOffset.UtcNow.ToString("O"), ["scheduled_change"] = null,
    };

    private static Task<ControlPlaneHost> StartAsync(FakePaddle paddle) => ControlPlaneHost.StartAsync(Settings(), configureServices: UseFake(paddle));

    /// <summary>The Gateway settings of a Paddle SANDBOX provider with test credentials (no real key, secret or token: the API is the fake's).</summary>
    internal static Dictionary<string, string?> Settings() =>
        new()
        {
            ["ControlPlane:DashboardUrl"] = "http://localhost:5173",
            ["Billing:Paddle:Environment"] = "sandbox",
            ["Billing:Paddle:ProductId"] = "pro_01m8p67dhw3e5wff8x5cw2ags0",
            ["Billing:Paddle:Prices:starter"] = Prices["starter"],
            ["Billing:Paddle:Prices:pro"] = Prices["pro"],
            ["Billing:Paddle:Prices:business"] = Prices["business"],
            ["Billing:Paddle:ApiKey"] = ApiKey,
            ["Billing:Paddle:WebhookSecret"] = Secret,
            ["Billing:Paddle:ClientToken"] = ClientToken,
            ["Billing:Paddle:ReconcileMinutes"] = "0",
        };

    /// <summary>Sends the Gateway's Paddle API calls to <paramref name="paddle"/> instead of the network.</summary>
    internal static Action<IServiceCollection> UseFake(FakePaddle paddle) =>
        s => s.AddHttpClient(PaddleApi.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => paddle);

    private static async Task OfferAsync(ControlPlaneHost host, params string[] plans)
    {
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        foreach (var plan in plans) db.PlatformSettings.Add(new PlatformSetting { Key = $"plans.{plan}.available", Value = "true", UpdatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
    }

    internal static async Task<HttpStatusCode> WebhookAsync(ControlPlaneHost host, string eventId, string type, object data, DateTimeOffset? at = null, DateTimeOffset? signedAt = null,
        string secret = Secret, Func<string, string>? tamper = null)
    {
        var json = JsonSerializer.Serialize(PaddleEventsTests.Envelope(eventId, type, at ?? DateTimeOffset.UtcNow, data));
        var bytes = Encoding.UTF8.GetBytes(json);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/billing/webhooks/paddle")
        {
            Content = new ByteArrayContent(tamper is null ? bytes : Encoding.UTF8.GetBytes(tamper(json))),
        };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add(PaddleSignature.HeaderName, PaddleSignature.Sign(bytes, secret, signedAt ?? DateTimeOffset.UtcNow));
        using var response = await host.CreateClient().Http.SendAsync(request);
        return response.StatusCode;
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

    private static async Task<T> DbAsync<T>(ControlPlaneHost host, Func<AwidDbContext, Task<T>> read)
    {
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<AwidDbContext>());
    }

    /// <summary>The checkout AWID created at the fake Paddle: its id and what AWID attached to it.</summary>
    internal static (string Id, JsonObject Custom) LastCheckout(FakePaddle paddle)
    {
        var created = paddle.Bodies("POST", "/transactions").Last();
        var id = paddle.Transactions.Single(t => ReferenceEquals(t.Value, paddle.Transactions[t.Key]) && JsonNode.DeepEquals(t.Value["custom_data"], created["custom_data"])).Key;
        return (id, created["custom_data"]!.AsObject());
    }

    /// <summary>Paddle completes the checkout <paramref name="checkout"/> as subscription <paramref name="subscriptionRef"/> (in the fake) and sends the signed webhook.</summary>
    internal static async Task<HttpStatusCode> PayAsync(ControlPlaneHost host, FakePaddle paddle, string checkout, string plan, string subscriptionRef, string eventId, object? transaction = null)
    {
        var custom = paddle.Transactions[checkout]["custom_data"]!.AsObject();
        paddle.Transactions[checkout]["status"] = "completed";
        paddle.Transactions[checkout]["subscription_id"] = subscriptionRef;
        paddle.Subscriptions[subscriptionRef] = SubscriptionJson(subscriptionRef, "active", Prices[plan], custom);
        var price = PlanCatalogPrice(plan);
        return await WebhookAsync(host, eventId, "transaction.completed", transaction ?? PaddleEventsTests.Transaction(checkout, Prices[plan], price,
            subscription: Guid.Parse((string)custom["awid_subscription_id"]!), invoice: Guid.Parse((string)custom["awid_invoice_id"]!), user: Guid.Parse((string)custom["awid_user_id"]!),
            subscriptionRef: subscriptionRef, customer: Customer));
    }

    private static long PlanCatalogPrice(string plan) => Awid.Gateway.ControlPlane.PlanCatalog.ChargedAmount(Awid.Gateway.ControlPlane.PlanCatalog.Find(plan)!);

    [PostgresFact]
    public async Task A_sandbox_checkout_uses_the_plans_price_and_only_a_verified_webhook_activates_it_once()
    {
        var paddle = new FakePaddle();
        await using var host = await StartAsync(paddle);
        await OfferAsync(host, "starter");
        var user = await host.CreateUserAsync("checkout@example.com");

        var change = await ChangePlanAsync(user, "starter");
        Assert.Equal("checkout", change.GetProperty("kind").GetString());
        var (checkout, custom) = LastCheckout(paddle);
        Assert.Equal($"http://localhost:5173/dashboard/checkout?transaction={checkout}", change.GetProperty("redirectUrl").GetString());
        var created = paddle.Bodies("POST", "/transactions").Single();
        Assert.Equal((Prices["starter"], 1, Customer, "USD", "automatic", "http://localhost:5173/dashboard/checkout"),
            ((string)created["items"]![0]!["price_id"]!, (int)created["items"]![0]!["quantity"]!, (string)created["customer_id"]!, (string)created["currency_code"]!,
             (string)created["collection_mode"]!, (string)created["checkout"]!["url"]!));
        Assert.All(paddle.Requests, r => Assert.Equal(("sandbox-api.paddle.com", $"Bearer {ApiKey}"), (r.Host, r.Authorization)));   // the sandbox, with the sandbox key, only

        var config = JsonDocument.Parse(await user.Http.GetStringAsync("/api/billing/checkout-config")).RootElement;
        Assert.Equal(("sandbox", ClientToken), (config.GetProperty("environment").GetString(), config.GetProperty("clientToken").GetString()));
        var pending = JsonDocument.Parse(await user.Http.GetStringAsync("/api/billing")).RootElement.GetProperty("pendingCheckout");
        Assert.Equal("starter", pending.GetProperty("plan").GetString());

        // Not verified: no signature, a tampered body, another secret, an old signature. Each is refused and changes nothing.
        var paid = PaddleEventsTests.Transaction(checkout, Prices["starter"], 500, subscription: Guid.Parse((string)custom["awid_subscription_id"]!),
            invoice: Guid.Parse((string)custom["awid_invoice_id"]!), user: Guid.Parse((string)custom["awid_user_id"]!), subscriptionRef: "sub_01first0000000000000000000", customer: Customer);
        using (var unsigned = await host.CreateClient().Http.PostAsync("/api/billing/webhooks/paddle", JsonContent.Create(PaddleEventsTests.Envelope("evt_u", "transaction.completed", DateTimeOffset.UtcNow, paid))))
            Assert.Equal(HttpStatusCode.BadRequest, unsigned.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, await WebhookAsync(host, "evt_t", "transaction.completed", paid, tamper: j => j.Replace("\"500\"", "\"50000\"")));
        Assert.Equal(HttpStatusCode.BadRequest, await WebhookAsync(host, "evt_s", "transaction.completed", paid, secret: "pdl_ntfset_another"));
        Assert.Equal(HttpStatusCode.BadRequest, await WebhookAsync(host, "evt_o", "transaction.completed", paid, signedAt: DateTimeOffset.UtcNow.AddMinutes(-10)));
        Assert.Null(await PlanAsync(user));
        Assert.Equal(0, await DbAsync(host, db => db.PaymentProviderEvents.CountAsync()));

        // Verified: the plan is active; delivered again (same event, or the same payment in another event), nothing changes.
        Assert.Equal(HttpStatusCode.OK, await PayAsync(host, paddle, checkout, "starter", "sub_01first0000000000000000000", "evt_paid"));
        Assert.Equal("starter", await PlanAsync(user));
        Assert.Equal(HttpStatusCode.OK, await PayAsync(host, paddle, checkout, "starter", "sub_01first0000000000000000000", "evt_paid"));
        Assert.Equal(HttpStatusCode.OK, await PayAsync(host, paddle, checkout, "starter", "sub_01first0000000000000000000", "evt_paid_again"));
        Assert.Equal(1, await DbAsync(host, db => db.Payments.CountAsync()));
        var events = await DbAsync(host, db => db.PaymentProviderEvents.AsNoTracking().OrderBy(e => e.Id).ToListAsync());
        Assert.Equal(new[] { ("evt_paid", "applied"), ("evt_paid_again", "ignored") }, events.Select(e => (e.EventId, e.Outcome)));
        var subscription = await DbAsync(host, db => db.Subscriptions.AsNoTracking().SingleAsync());
        Assert.Equal(("sub_01first0000000000000000000", Customer, "USD", 500L), (subscription.ProviderSubscriptionRef, subscription.ProviderCustomerRef, subscription.Currency, subscription.AmountMinor));
        Assert.Equal("paid", await DbAsync(host, db => db.Invoices.AsNoTracking().Select(i => i.Status).SingleAsync()));

        // The checkout page's policy allows Paddle's sandbox, and only there.
        using var checkoutPage = await host.CreateClient().Http.GetAsync("/dashboard/checkout");
        Assert.Equal(GatewayApplication.PaddleCheckoutCsp, checkoutPage.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("same-origin-allow-popups", checkoutPage.Headers.GetValues("Cross-Origin-Opener-Policy").Single());
        using var billingPage = await host.CreateClient().Http.GetAsync("/dashboard/billing");
        Assert.DoesNotContain("paddle", billingPage.Headers.GetValues("Content-Security-Policy").Single());
    }

    [PostgresFact]
    public async Task No_payment_that_differs_from_what_AWID_asked_for_activates_a_plan()
    {
        var paddle = new FakePaddle();
        await using var host = await StartAsync(paddle);
        await OfferAsync(host, "pro");
        var user = await host.CreateUserAsync("strict@example.com");
        await ChangePlanAsync(user, "pro");
        var (checkout, custom) = LastCheckout(paddle);
        var (sub, inv, uid) = (Guid.Parse((string)custom["awid_subscription_id"]!), Guid.Parse((string)custom["awid_invoice_id"]!), Guid.Parse((string)custom["awid_user_id"]!));
        object Paid(string id, string? price = null, long amount = 1500, string currency = "USD", long discount = 0, int quantity = 1, string customer = Customer, Guid? who = null) =>
            PaddleEventsTests.Transaction(id, price ?? Prices["pro"], amount, currency, subscription: sub, invoice: inv, user: who ?? uid, subscriptionRef: "sub_01strict000000000000000000", customer: customer,
                discount: discount, quantity: quantity);

        var attempts = new (string Event, object Data)[]
        {
            ("evt_mad", Paid("txn_mad", currency: "MAD")),                                  // dirhams: never charged, never accepted
            ("evt_cheap", Paid("txn_cheap", amount: 1200)),                                  // the price was changed at Paddle
            ("evt_starter", Paid("txn_starter", price: Prices["starter"], amount: 500)),     // a cheaper plan than the one asked for
            ("evt_foreign", Paid("txn_foreign", price: "pri_01foreign0000000000000000")),     // not one of our prices
            ("evt_discount", Paid("txn_discount", discount: 1500)),                           // a 100% discount
            ("evt_two", Paid("txn_two", quantity: 2)),
            ("evt_customer", Paid("txn_customer", customer: "ctm_01someoneelse0000000000000")),   // another customer's payment
            ("evt_user", Paid("txn_user", who: Guid.NewGuid())),                              // another user's
        };
        foreach (var (eventId, data) in attempts) Assert.Equal(HttpStatusCode.OK, await WebhookAsync(host, eventId, "transaction.completed", data));
        Assert.Null(await PlanAsync(user));
        var outcomes = await DbAsync(host, db => db.PaymentProviderEvents.AsNoTracking().OrderBy(e => e.Id).Select(e => e.Outcome).ToListAsync());
        Assert.Equal(Enumerable.Repeat("rejected", attempts.Length), outcomes);   // each needs an administrator; nothing activated

        Assert.Equal(HttpStatusCode.OK, await WebhookAsync(host, "evt_good", "transaction.completed", Paid(checkout)));
        Assert.Equal("pro", await PlanAsync(user));
    }

    [PostgresFact]
    public async Task Upgrades_downgrades_renewals_failed_renewals_cancellation_and_refund_follow_paddles_verified_events()
    {
        var paddle = new FakePaddle();
        await using var host = await StartAsync(paddle);
        await OfferAsync(host, "starter", "pro", "business");
        var user = await host.CreateUserAsync("lifecycle@example.com");
        const string sub = "sub_01lifecycle00000000000000000";
        await ChangePlanAsync(user, "starter");
        var (checkout, custom) = LastCheckout(paddle);
        await PayAsync(host, paddle, checkout, "starter", sub, "evt_1");
        Assert.Equal("starter", await PlanAsync(user));
        var t0 = DateTimeOffset.UtcNow;

        // Upgrade: the same subscription, charged now and only if the charge succeeds; applied when Paddle reports the new item.
        Assert.Equal("processing", (await ChangePlanAsync(user, "pro")).GetProperty("kind").GetString());
        var patch = paddle.Bodies("PATCH", $"/subscriptions/{sub}").Last();
        Assert.Equal((Prices["pro"], "prorated_immediately", "prevent_change"),
            ((string)patch["items"]![0]!["price_id"]!, (string)patch["proration_billing_mode"]!, (string)patch["on_payment_failure"]!));
        Assert.Single(paddle.Bodies("POST", "/transactions"));   // no second checkout
        Assert.Equal("starter", await PlanAsync(user));
        Assert.Equal(HttpStatusCode.OK, await WebhookAsync(host, "evt_up", "subscription.updated", paddle.Subscriptions[sub], t0.AddSeconds(10)));
        Assert.Equal("pro", await PlanAsync(user));

        // Declined upgrade: nothing changes.
        paddle.DeclineUpdates = true;
        Assert.Equal("declined", (await ChangePlanAsync(user, "business")).GetProperty("kind").GetString());
        paddle.DeclineUpdates = false;
        Assert.Equal("pro", await PlanAsync(user));

        // Downgrade: billed from the next renewal; Pro is kept until then; the renewal at Starter's price applies it.
        Assert.Equal("scheduled", (await ChangePlanAsync(user, "starter")).GetProperty("kind").GetString());
        Assert.Equal("full_next_billing_period", (string)paddle.Bodies("PATCH", $"/subscriptions/{sub}").Last()["proration_billing_mode"]!);
        Assert.Equal(HttpStatusCode.OK, await WebhookAsync(host, "evt_down", "subscription.updated", paddle.Subscriptions[sub], t0.AddSeconds(20)));
        Assert.Equal("pro", await PlanAsync(user));
        var renewal = PaddleEventsTests.Transaction("txn_01renewal0000000000000000000", Prices["starter"], 500, origin: "subscription_recurring",
            subscription: Guid.Parse((string)custom["awid_subscription_id"]!), user: Guid.Parse((string)custom["awid_user_id"]!), subscriptionRef: sub, customer: Customer, periodEnd: DateTimeOffset.UtcNow.AddMonths(2));
        Assert.Equal(HttpStatusCode.OK, await WebhookAsync(host, "evt_renew", "transaction.completed", renewal, t0.AddSeconds(30)));
        Assert.Equal("starter", await PlanAsync(user));
        Assert.Equal(2, await DbAsync(host, db => db.Invoices.CountAsync(i => i.Status == "paid")));

        // An older state, delivered late (the Pro item, from before the renewal), changes nothing.
        var stale = paddle.Subscriptions[sub].DeepClone().AsObject();
        stale["items"] = SubscriptionItems(Prices["pro"]);
        Assert.Equal(HttpStatusCode.OK, await WebhookAsync(host, "evt_stale", "subscription.updated", stale, t0.AddSeconds(15)));
        Assert.Equal("starter", await PlanAsync(user));
        Assert.Equal("ignored", await DbAsync(host, db => db.PaymentProviderEvents.Where(e => e.EventId == "evt_stale").Select(e => e.Outcome).SingleAsync()));

        // Failed renewal: past due. The billing record stays Starter (Paddle retries), but AWID Deploy treats it as inactive: no Deploy access until a payment succeeds.
        paddle.Subscriptions[sub]["status"] = "past_due";
        Assert.Equal(HttpStatusCode.OK, await WebhookAsync(host, "evt_pastdue", "subscription.past_due", paddle.Subscriptions[sub], t0.AddSeconds(40)));
        Assert.Equal(SubscriptionStatuses.PastDue, await DbAsync(host, db => db.Subscriptions.Select(s => s.Status).SingleAsync()));
        Assert.Null(await PlanAsync(user));

        // Cancel at the period end (Free): Paddle schedules it; still past due, so still no Deploy.
        Assert.Equal("scheduled", (await ChangePlanAsync(user, "free")).GetProperty("kind").GetString());
        Assert.Equal("next_billing_period", (string)paddle.Bodies("POST", $"/subscriptions/{sub}/cancel").Last()["effective_from"]!);
        Assert.Equal(HttpStatusCode.OK, await WebhookAsync(host, "evt_cancel", "subscription.updated", paddle.Subscriptions[sub], t0.AddSeconds(50)));
        Assert.Null(await PlanAsync(user));
        Assert.Equal("free", await DbAsync(host, db => db.Subscriptions.Select(s => s.ScheduledPlan).SingleAsync()));

        // A full refund of the renewal: access ends now and the Paddle subscription is cancelled immediately, so it never renews.
        var refund = new
        {
            id = "adj_01refund000000000000000000", action = "refund", type = "full", status = "approved", transaction_id = "txn_01renewal0000000000000000000",
            subscription_id = sub, customer_id = Customer, currency_code = "USD", totals = new { total = "500" },
        };
        Assert.Equal(HttpStatusCode.OK, await WebhookAsync(host, "evt_refund", "adjustment.updated", refund, t0.AddSeconds(60)));
        Assert.Null(await PlanAsync(user));
        Assert.Equal("immediately", (string)paddle.Bodies("POST", $"/subscriptions/{sub}/cancel").Last()["effective_from"]!);
        var ended = await DbAsync(host, db => db.Subscriptions.AsNoTracking().SingleAsync());
        Assert.Equal((SubscriptionStatuses.Cancelled, SubscriptionEndReasons.Refunded), (ended.Status, ended.StatusReason));
    }

    [PostgresFact]
    public async Task A_late_payment_of_a_replaced_checkout_never_runs_as_a_second_subscription()
    {
        var paddle = new FakePaddle();
        await using var host = await StartAsync(paddle);
        await OfferAsync(host, "starter", "business");
        var user = await host.CreateUserAsync("twice@example.com");

        await ChangePlanAsync(user, "starter");
        var (first, _) = LastCheckout(paddle);
        await ChangePlanAsync(user, "business");
        var (second, _) = LastCheckout(paddle);
        Assert.Equal("canceled", (string)paddle.Transactions[first]["status"]!);   // the first checkout was made unpayable at Paddle

        Assert.Equal(HttpStatusCode.OK, await PayAsync(host, paddle, second, "business", "sub_01business000000000000000", "evt_business"));
        Assert.Equal("business", await PlanAsync(user));

        // The first one was paid anyway (in the moment before it was cancelled): it must not run beside the other.
        Assert.Equal(HttpStatusCode.OK, await PayAsync(host, paddle, first, "starter", "sub_01starterlate000000000000", "evt_late"));
        Assert.Equal("business", await PlanAsync(user));
        Assert.Equal("immediately", (string)paddle.Bodies("POST", "/subscriptions/sub_01starterlate000000000000/cancel").Single()["effective_from"]!);
        var duplicate = await DbAsync(host, db => db.Subscriptions.AsNoTracking().SingleAsync(s => s.Plan == "starter"));
        Assert.Equal((SubscriptionStatuses.Cancelled, SubscriptionEndReasons.Duplicate), (duplicate.Status, duplicate.StatusReason));
        var problem = await DbAsync(host, db => db.PaymentProviderEvents.AsNoTracking().SingleAsync(e => e.EventId == "evt_late"));
        Assert.Equal(("problem", (DateTimeOffset?)null), (problem.Outcome, problem.ResolvedAt));   // left for an administrator: refund it
        Assert.Contains("DUPLICATE", problem.Detail);
        Assert.Contains("refund", problem.Detail);
    }

    [PostgresFact]
    public async Task The_reconciliation_applies_what_missed_webhooks_would_have_and_changes_nothing_twice()
    {
        var paddle = new FakePaddle();
        await using var host = await StartAsync(paddle);
        await OfferAsync(host, "pro");
        var user = await host.CreateUserAsync("missed@example.com");
        await ChangePlanAsync(user, "pro");
        var (checkout, custom) = LastCheckout(paddle);

        // Paid at Paddle, but the webhook never arrived.
        const string sub = "sub_01missed00000000000000000000";
        paddle.Transactions[checkout] = JsonSerializer.SerializeToNode(PaddleEventsTests.Transaction(checkout, Prices["pro"], 1500, subscription: Guid.Parse((string)custom["awid_subscription_id"]!),
            invoice: Guid.Parse((string)custom["awid_invoice_id"]!), user: Guid.Parse((string)custom["awid_user_id"]!), subscriptionRef: sub, customer: Customer))!.AsObject();
        paddle.Subscriptions[sub] = SubscriptionJson(sub, "active", Prices["pro"], custom);
        Assert.Null(await PlanAsync(user));

        async Task<int> ReconcileAsync()
        {
            await using var scope = host.Gateway.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<BillingService>().ReconcileAsync(50, default);
        }

        Assert.True(await ReconcileAsync() > 0);
        Assert.Equal("pro", await PlanAsync(user));
        Assert.Contains(await DbAsync(host, db => db.PaymentProviderEvents.Select(e => e.EventId).ToListAsync()), id => id == $"reconcile:{checkout}");
        Assert.Equal(0, await ReconcileAsync());   // nothing new: nothing changes

        // Cancelled at Paddle, webhook missed again: the next run ends access.
        paddle.Subscriptions[sub]["status"] = "canceled";
        paddle.Subscriptions[sub]["canceled_at"] = DateTimeOffset.UtcNow.ToString("O");
        paddle.Subscriptions[sub]["updated_at"] = DateTimeOffset.UtcNow.AddSeconds(5).ToString("O");
        Assert.True(await ReconcileAsync() > 0);
        Assert.Null(await PlanAsync(user));
    }
}
