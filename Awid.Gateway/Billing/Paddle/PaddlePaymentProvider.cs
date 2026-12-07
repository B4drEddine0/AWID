using System.Text.Json;
using Awid.ControlPlane;
using Awid.Gateway.ControlPlane;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.Billing.Paddle;

/// <summary>What the dashboard's checkout page needs to open a provider checkout: public values only (a Paddle client-side token is meant for the browser).</summary>
public interface ICheckoutClient
{
    /// <summary>The environment (<c>sandbox</c> or <c>production</c>) and the client-side token.</summary>
    object ClientConfiguration { get; }
}

/// <summary>
/// The Paddle Billing provider (<see cref="PaddleCatalogOptions"/>): the sandbox for development, tests and staging, and live only in a validated Production configuration; it is not
/// registered at all without all three credentials and a valid section.
/// <list type="bullet">
///   <item><b>Checkout</b>: a transaction for the plan's Paddle price, for the user's Paddle customer, with AWID's ids in <c>custom_data</c> (set by the server, so the browser cannot
///     change the plan, the price or the owner); the user pays on Paddle's overlay, opened by AWID's own page <c>/dashboard/checkout</c>. The redirect is never proof of payment.</item>
///   <item><b>Plan changes</b> on the existing subscription: an upgrade is <c>prorated_immediately</c> with <c>prevent_change</c> (applied only if the charge succeeds), a downgrade
///     <c>full_next_billing_period</c>; both remove a scheduled cancellation first.</item>
///   <item><b>Webhooks</b>: the <c>Paddle-Signature</c> is verified on the raw body (<see cref="PaddleSignature"/>), then translated by <see cref="PaddleEvents"/>.</item>
/// </list>
/// </summary>
public sealed class PaddlePaymentProvider(
    PaddleApi api, IOptions<PaddleCatalogOptions> options, IOptions<ControlPlaneOptions> controlPlane, TimeProvider clock, ILogger<PaddlePaymentProvider> logger)
    : IPaymentProvider, ICheckoutClient
{
    public const string ProviderName = "paddle";
    /// <summary>The largest webhook body read (Paddle's are a few KB).</summary>
    public const int MaxWebhookBytes = 512 * 1024;

    public string Name => ProviderName;
    public bool IsAvailable => true;

    public object ClientConfiguration => new { provider = ProviderName, environment = options.Value.EnvironmentName, clientToken = options.Value.ClientToken };

    /// <summary>The dashboard page that opens Paddle's checkout for a transaction.</summary>
    private string CheckoutPage => $"{controlPlane.Value.DashboardUrl?.TrimEnd('/')}/dashboard/checkout";

    private string PriceFor(string plan, long amountMinor, string currency)
    {
        var definition = PlanCatalog.Find(plan) ?? throw new InvalidOperationException($"Unknown plan {plan}.");
        if (!options.Value.ActivePrices.TryGetValue(definition.Id, out var price)) throw new InvalidOperationException($"The {definition.Name} plan has no Paddle price.");
        if (amountMinor != PlanCatalog.ChargedAmount(definition) || currency != PlanCatalog.ChargeCurrency)
            throw new InvalidOperationException($"A checkout for {definition.Name} must be for its price in {PlanCatalog.ChargeCurrency}.");
        return price;
    }

    public async Task<CheckoutSession> CreateCheckoutAsync(CheckoutRequest request, CancellationToken ct)
    {
        var price = PriceFor(request.Plan, request.AmountMinor, request.Currency);
        var customer = await CustomerAsync(request.Email, ct);
        var transaction = await api.PostAsync("/transactions", new
        {
            items = new[] { new { price_id = price, quantity = 1 } },
            customer_id = customer,
            currency_code = PlanCatalog.ChargeCurrency,
            collection_mode = "automatic",
            custom_data = new
            {
                awid_subscription_id = request.SubscriptionId.ToString(), awid_invoice_id = request.InvoiceId.ToString(), awid_user_id = request.UserId.ToString(), awid_plan = request.Plan,
            },
            checkout = new { url = CheckoutPage },
        }, ct);
        var id = transaction.GetProperty("id").GetString() ?? throw new JsonException("A transaction without an id.");
        return new CheckoutSession($"{CheckoutPage}?transaction={Uri.EscapeDataString(id)}", id, customer);
    }

    /// <summary>The user's Paddle customer, found by email or created.</summary>
    private async Task<string> CustomerAsync(string email, CancellationToken ct)
    {
        var found = await api.GetAsync($"/customers?email={Uri.EscapeDataString(email)}&per_page=1", ct);
        if (found.ValueKind == JsonValueKind.Array && found.GetArrayLength() > 0 && found[0].GetProperty("id").GetString() is { } existing) return existing;
        var created = await api.PostAsync("/customers", new { email }, ct);
        return created.GetProperty("id").GetString() ?? throw new JsonException("A customer without an id.");
    }

    public async Task CancelCheckoutAsync(string providerCheckoutRef, CancellationToken ct)
    {
        var transaction = await api.GetAsync($"/transactions/{Uri.EscapeDataString(providerCheckoutRef)}", ct);
        // Only a checkout not paid yet can be cancelled; one that was paid in the meantime is handled as a late payment (it never runs as a second subscription).
        if (transaction.TryGetProperty("status", out var status) && status.GetString() is "draft" or "ready")
            await api.PatchAsync($"/transactions/{Uri.EscapeDataString(providerCheckoutRef)}", new { status = "canceled" }, ct);
    }

    public async Task<ProviderPlanChangeResult> ChangePlanAsync(ProviderPlanChange change, CancellationToken ct)
    {
        var price = PriceFor(change.Plan, change.AmountMinor, change.Currency);
        var path = $"/subscriptions/{Uri.EscapeDataString(change.ProviderSubscriptionRef)}";
        try
        {
            var subscription = await api.GetAsync(path, ct);
            if (subscription.GetProperty("status").GetString() is "canceled" or "paused")
                return new ProviderPlanChangeResult(false, "This subscription has ended at the payment provider and cannot be changed. Nothing was changed.");
            if (subscription.TryGetProperty("scheduled_change", out var scheduled) && scheduled.ValueKind == JsonValueKind.Object)
                await api.PatchAsync(path, new Dictionary<string, object?> { ["scheduled_change"] = null }, ct);   // a scheduled cancellation is withdrawn by any plan choice

            var current = subscription.GetProperty("items")[0].GetProperty("price").GetProperty("id").GetString();
            if (current == price && change.Timing == PlanChangeTiming.NextPeriod) return new ProviderPlanChangeResult(true);   // keeping the current plan: nothing else to change

            await api.PatchAsync(path, new
            {
                items = new[] { new { price_id = price, quantity = 1 } },
                proration_billing_mode = change.Timing == PlanChangeTiming.Immediately ? "prorated_immediately" : "full_next_billing_period",
                on_payment_failure = "prevent_change",   // an upgrade applies only if its charge succeeds
            }, ct);
            return new ProviderPlanChangeResult(true);
        }
        catch (PaddleApiException e) when (e.IsClientError)
        {
            logger.LogWarning("Paddle refused a plan change of {Subscription} to {Plan}: {Status} {Code}.", change.ProviderSubscriptionRef, change.Plan, e.Status, e.Code);
            return new ProviderPlanChangeResult(false, change.Timing == PlanChangeTiming.Immediately
                ? "The payment for the upgrade did not go through (the card was declined or needs attention). Nothing was changed and nothing was charged; update your payment method and try again."
                : "The payment provider refused the change. Nothing was changed.");
        }
    }

    public async Task CancelAtPeriodEndAsync(string providerSubscriptionRef, CancellationToken ct) =>
        await api.PostAsync($"/subscriptions/{Uri.EscapeDataString(providerSubscriptionRef)}/cancel", new { effective_from = "next_billing_period" }, ct);

    public async Task CancelImmediatelyAsync(string providerSubscriptionRef, CancellationToken ct)
    {
        var path = $"/subscriptions/{Uri.EscapeDataString(providerSubscriptionRef)}";
        var subscription = await api.GetAsync(path, ct);
        if (subscription.GetProperty("status").GetString() == "canceled") return;
        await api.PostAsync($"{path}/cancel", new { effective_from = "immediately" }, ct);
    }

    public async Task<VerifiedWebhook?> VerifyWebhookAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is > MaxWebhookBytes) return Refused("a body larger than allowed");
        var body = await ReadAsync(request.Body, ct);
        if (body is null) return Refused("a body larger than allowed");

        var problem = PaddleSignature.Problem(request.Headers[PaddleSignature.HeaderName], body, options.Value.WebhookSecret ?? "", clock.GetUtcNow(),
            TimeSpan.FromSeconds(options.Value.WebhookToleranceSeconds));
        if (problem is not null) return Refused(problem);
        try
        {
            using var json = JsonDocument.Parse(body);
            return PaddleEvents.Parse(json.RootElement, options.Value) ?? Refused("a signed body that is not a Paddle event");
        }
        catch (JsonException)
        {
            return Refused("a signed body that is not JSON");
        }
    }

    private VerifiedWebhook? Refused(string why)
    {
        logger.LogWarning("A Paddle webhook was refused: {Reason}.", why);   // never the body or the header
        return null;
    }

    private static async Task<byte[]?> ReadAsync(Stream body, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxWebhookBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    public async Task<IReadOnlyList<VerifiedPaymentEvent>> ReconcileAsync(ReconcileRequest request, CancellationToken ct)
    {
        var events = new List<VerifiedPaymentEvent>();
        if (request.ProviderSubscriptionRef is { } reference)
        {
            var subscription = await api.GetAsync($"/subscriptions/{Uri.EscapeDataString(reference)}", ct);
            var updatedAt = subscription.TryGetProperty("updated_at", out var u) && DateTimeOffset.TryParse(u.GetString(), out var at) ? at : clock.GetUtcNow();
            events.AddRange(PaddleEvents.Subscription(subscription, options.Value, $"reconcile:{reference}:{updatedAt.ToUnixTimeMilliseconds()}", updatedAt));

            var transactions = await api.GetAsync($"/transactions?subscription_id={Uri.EscapeDataString(reference)}&status=completed&per_page=30&order_by=created_at[DESC]", ct);
            foreach (var transaction in transactions.EnumerateArray())
            {
                var billedAt = transaction.TryGetProperty("billed_at", out var b) && DateTimeOffset.TryParse(b.GetString(), out var when) ? when : updatedAt;
                if (billedAt < request.Since) continue;
                if (PaddleEvents.Transaction(transaction, options.Value, billedAt, out _) is { } paid) events.Add(paid);
            }
        }
        else if (request.CheckoutRef is { } checkout)
        {
            var transaction = await api.GetAsync($"/transactions/{Uri.EscapeDataString(checkout)}", ct);
            var billedAt = transaction.TryGetProperty("billed_at", out var b) && DateTimeOffset.TryParse(b.GetString(), out var when) ? when : clock.GetUtcNow();
            if (PaddleEvents.Transaction(transaction, options.Value, billedAt, out _) is { } paid) events.Add(paid);
        }
        return events;
    }
}
