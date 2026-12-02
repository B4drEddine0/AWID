using System.Globalization;
using System.Text.Json;
using Awid.Gateway.ControlPlane;

namespace Awid.Gateway.Billing.Paddle;

/// <summary>
/// Translates Paddle's (already verified) webhooks and API entities into <see cref="VerifiedPaymentEvent"/>s. It decides nothing about access: <see cref="BillingService"/> checks the
/// amount, the currency, the plan, the user, the customer and the order of events. Here:
/// <list type="bullet">
///   <item><c>transaction.completed</c>: a first payment (origin <c>web</c>/<c>api</c>) or a renewal (<c>subscription_recurring</c>) becomes <c>payment_succeeded</c> for the plan of its
///     ONE item, at that item's catalog price less any discount (taxes are not part of a plan's price). A proration of a plan change (<c>subscription_update</c>) is not a period's
///     payment: the change itself arrives as <c>subscription.updated</c>.</item>
///   <item><c>subscription.*</c>: the state of the subscription: <c>active</c>/<c>trialing</c> is <c>plan_changed</c> (the plan it bills now) plus, with a scheduled cancellation,
///     <c>subscription_cancelled</c> at that date; <c>past_due</c> is <c>payment_failed</c>; <c>canceled</c> and <c>paused</c> end access now.</item>
///   <item><c>adjustment.*</c>: an APPROVED FULL refund is <c>refunded</c>, a chargeback is <c>chargeback</c>; a partial refund or a credit changes no access.</item>
/// </list>
/// A price that is not one of AWID's sandbox prices is reported as plan <c>price:{id}</c>, which matches no plan, so it can never activate anything.
/// </summary>
public static class PaddleEvents
{
    /// <summary>The webhook, or null when it is not a well-formed Paddle event (it is then refused).</summary>
    public static VerifiedWebhook? Parse(JsonElement root, PaddleCatalogOptions catalog)
    {
        if (root.ValueKind != JsonValueKind.Object
            || Text(root, "event_id") is not { Length: > 0 and <= 128 } eventId
            || Text(root, "event_type") is not { Length: > 0 and <= 64 } eventType
            || Time(root, "occurred_at") is not { } occurredAt
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;

        switch (eventType)
        {
            case "transaction.completed":
            {
                var e = Transaction(data, catalog, occurredAt, out var note);
                return new VerifiedWebhook(eventId, eventType, occurredAt, e is null ? [] : [e], note);
            }
            case "subscription.created" or "subscription.updated" or "subscription.activated" or "subscription.trialing" or "subscription.past_due"
                or "subscription.canceled" or "subscription.paused" or "subscription.resumed":
                return new VerifiedWebhook(eventId, eventType, occurredAt, Subscription(data, catalog, eventId, occurredAt));
            case "adjustment.created" or "adjustment.updated":
            {
                var e = Adjustment(data, occurredAt, out var note);
                return new VerifiedWebhook(eventId, eventType, occurredAt, e is null ? [] : [e], note);
            }
            case "transaction.payment_failed":
                return new VerifiedWebhook(eventId, eventType, occurredAt, [],
                    $"payment attempt for {Text(data, "id")} failed: a checkout stays pending (the customer can retry); a failed renewal arrives as subscription.past_due");
            default:
                return new VerifiedWebhook(eventId, eventType, occurredAt, [], $"{eventType} is not used by AWID");
        }
    }

    /// <summary>A completed transaction as a period's payment, or null (with the reason) when it is not one.</summary>
    public static VerifiedPaymentEvent? Transaction(JsonElement txn, PaddleCatalogOptions catalog, DateTimeOffset occurredAt, out string? note)
    {
        var id = Text(txn, "id");
        var origin = Text(txn, "origin");
        if (id is null) { note = "a transaction without an id"; return null; }
        if (Text(txn, "status") != "completed") { note = $"transaction {id} is {Text(txn, "status") ?? "in an unknown state"}, not completed"; return null; }
        if (origin is not ("web" or "api" or "subscription_recurring"))
        {
            note = origin == "subscription_update"
                ? $"transaction {id} is the prorated charge of a plan change: the change is applied from subscription.updated"
                : $"transaction {id} ({origin ?? "no origin"}) is not a subscription period's payment";
            return null;
        }

        var (plan, unitAmount) = Item(txn, catalog);
        var discount = Minor(txn, "details", "totals", "discount") ?? 0;
        var custom = txn.TryGetProperty("custom_data", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
        note = null;
        return new VerifiedPaymentEvent(
            PaymentEventKinds.PaymentSucceeded,
            ProviderPaymentRef: id,
            SubscriptionId: Guid(custom, "awid_subscription_id"),
            InvoiceId: Guid(custom, "awid_invoice_id"),
            ProviderSubscriptionRef: Text(txn, "subscription_id"),
            AmountMinor: Math.Max(0, unitAmount - discount),
            Currency: Text(txn, "currency_code") ?? "",
            PeriodEnd: txn.TryGetProperty("billing_period", out var period) && period.ValueKind == JsonValueKind.Object ? Time(period, "ends_at") : null,
            FailureReason: null,
            Plan: plan,
            ProviderCustomerRef: Text(txn, "customer_id"),
            UserId: Guid(custom, "awid_user_id"),
            OccurredAt: occurredAt,
            ProviderTransactionRef: id);
    }

    /// <summary>The subscription's state as events (see the class summary). <paramref name="reference"/> makes each event's reference unique and stable.</summary>
    public static IReadOnlyList<VerifiedPaymentEvent> Subscription(JsonElement sub, PaddleCatalogOptions catalog, string reference, DateTimeOffset occurredAt)
    {
        var id = Text(sub, "id");
        if (id is null) return [];
        var custom = sub.TryGetProperty("custom_data", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
        var (plan, _) = Item(sub, catalog);
        var customer = Text(sub, "customer_id");
        var currency = Text(sub, "currency_code") ?? "";
        VerifiedPaymentEvent Event(string kind, DateTimeOffset? periodEnd = null, string? failure = null) => new(
            kind, $"{reference}:{kind}", Guid(custom, "awid_subscription_id"), null, id, 0, currency, periodEnd, failure, plan, customer, Guid(custom, "awid_user_id"), occurredAt);

        switch (Text(sub, "status"))
        {
            case "active" or "trialing":
                var events = new List<VerifiedPaymentEvent> { Event(PaymentEventKinds.PlanChanged) };
                if (sub.TryGetProperty("scheduled_change", out var scheduled) && scheduled.ValueKind == JsonValueKind.Object && Text(scheduled, "action") is "cancel" or "pause")
                    events.Add(Event(PaymentEventKinds.SubscriptionCancelled, Time(scheduled, "effective_at")));
                return events;
            case "past_due":
                return [Event(PaymentEventKinds.PaymentFailed, failure: "the renewal payment failed; Paddle is retrying")];
            case "canceled":
                return [Event(PaymentEventKinds.SubscriptionCancelled, Time(sub, "canceled_at") ?? occurredAt)];
            case "paused":
                return [Event(PaymentEventKinds.SubscriptionCancelled, Time(sub, "paused_at") ?? occurredAt)];
            default:
                return [];
        }
    }

    /// <summary>An approved full refund or a chargeback, or null (with the reason) for an adjustment that changes no access.</summary>
    public static VerifiedPaymentEvent? Adjustment(JsonElement adjustment, DateTimeOffset occurredAt, out string? note)
    {
        var id = Text(adjustment, "id");
        var action = Text(adjustment, "action");
        var status = Text(adjustment, "status");
        var transaction = Text(adjustment, "transaction_id");
        var kind = action switch
        {
            "refund" when status == "approved" && Text(adjustment, "type") == "full" => PaymentEventKinds.Refunded,
            "chargeback" => PaymentEventKinds.Chargeback,
            _ => null,
        };
        if (id is null || kind is null)
        {
            note = action == "refund"
                ? $"refund {id} of {transaction} is {Text(adjustment, "type") ?? "?"}/{status ?? "?"}: access is unchanged (only an approved full refund ends it)"
                : $"adjustment {id} ({action ?? "?"}) changes no access";
            return null;
        }
        note = null;
        return new VerifiedPaymentEvent(
            kind, $"{id}:{action}:{status}", null, null, Text(adjustment, "subscription_id"), Minor(adjustment, "totals", "total") ?? 0, Text(adjustment, "currency_code") ?? "",
            null, $"{action} {status}", null, Text(adjustment, "customer_id"), null, occurredAt, transaction);
    }

    /// <summary>The plan of the entity's ONE item (quantity 1) and that price's unit amount. Anything else is reported as a plan that matches none.</summary>
    private static (string Plan, long UnitAmount) Item(JsonElement entity, PaddleCatalogOptions catalog)
    {
        if (!entity.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() != 1) return ("items:not-one", 0);
        var item = items[0];
        var quantity = item.TryGetProperty("quantity", out var q) && q.ValueKind == JsonValueKind.Number ? q.GetInt32() : 0;
        if (!item.TryGetProperty("price", out var price) || price.ValueKind != JsonValueKind.Object || Text(price, "id") is not { } priceId) return ("price:none", 0);
        if (quantity != 1) return ($"price:{priceId}:quantity-{quantity}", 0);
        var amount = Minor(price, "unit_price", "amount") ?? 0;
        return (catalog.PlanForPrice(priceId) ?? $"price:{priceId}", amount);
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset? Time(JsonElement e, string name) =>
        Text(e, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;

    private static Guid? Guid(JsonElement e, string name) => Text(e, name) is { } s && System.Guid.TryParse(s, out var g) ? g : null;

    /// <summary>An amount in the smallest unit (Paddle sends them as strings).</summary>
    private static long? Minor(JsonElement e, params string[] path)
    {
        foreach (var name in path)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out e)) return null;
        }
        return e.ValueKind switch
        {
            JsonValueKind.String when long.TryParse(e.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) => n,
            JsonValueKind.Number when e.TryGetInt64(out var n) => n,
            _ => null,
        };
    }
}
