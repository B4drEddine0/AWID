namespace Awid.Gateway.Billing;

/// <summary>What the billing service asks a provider to start: a hosted checkout for one plan and one period. The provider collects the payment details on ITS pages; AWID never sees them.</summary>
public sealed record CheckoutRequest(Guid UserId, string Email, string Plan, long AmountMinor, string Currency, Guid SubscriptionId, Guid InvoiceId, string ReturnUrl, string CancelUrl);

/// <summary>Where to send the user to pay, and the provider's reference of that checkout.</summary>
public sealed record CheckoutSession(string RedirectUrl, string ProviderRef);

/// <summary>A payment event the provider reported AND that was verified (signature or API read-back) by the provider implementation. Nothing else may change a subscription.</summary>
public sealed record VerifiedPaymentEvent(
    string Kind,
    string ProviderPaymentRef,
    Guid? SubscriptionId,
    Guid? InvoiceId,
    string? ProviderSubscriptionRef,
    long AmountMinor,
    string Currency,
    DateTimeOffset? PeriodEnd,
    string? FailureReason);

public static class PaymentEventKinds
{
    /// <summary>The payment for a period succeeded: the subscription becomes (or stays) active until the period end.</summary>
    public const string PaymentSucceeded = "payment_succeeded";
    /// <summary>A renewal failed: the subscription is past due (access continues until its current end while the provider retries).</summary>
    public const string PaymentFailed = "payment_failed";
    /// <summary>The customer or the provider cancelled the subscription: no renewal; access ends at the period end.</summary>
    public const string SubscriptionCancelled = "subscription_cancelled";
    public const string Refunded = "refunded";
}

/// <summary>
/// A payment provider (a Moroccan one, chosen later). Implementations must: never ask AWID to handle card numbers or other payment details (hosted checkout only), verify every
/// webhook before reporting it, and be idempotent on <see cref="VerifiedPaymentEvent.ProviderPaymentRef"/>. The entitlement system does not depend on the provider: it only reads
/// subscriptions, which <see cref="BillingService"/> updates from verified events.
/// </summary>
public interface IPaymentProvider
{
    /// <summary>The provider's short name (stored with subscriptions, invoices and payments).</summary>
    string Name { get; }

    /// <summary>False while no provider is integrated: checkouts are then "coming soon" and nothing is created.</summary>
    bool IsAvailable { get; }

    Task<CheckoutSession> CreateCheckoutAsync(CheckoutRequest request, CancellationToken ct);

    /// <summary>Verifies a webhook (signature, timestamp, read-back) and translates it. Null: not a valid event (it is refused and changes nothing).</summary>
    Task<VerifiedPaymentEvent?> VerifyWebhookAsync(HttpRequest request, CancellationToken ct);

    /// <summary>Asks the provider to stop renewing (the access already paid for continues until the period end).</summary>
    Task CancelAtPeriodEndAsync(string providerSubscriptionRef, CancellationToken ct);
}

/// <summary>
/// The provider in use until one is chosen: it is not available, creates nothing, accepts no webhook and never reports a payment. With it, no paid plan can be activated by a
/// payment (only an administrator's grant, which is recorded as such).
/// </summary>
public sealed class NoPaymentProvider : IPaymentProvider
{
    public string Name => "none";
    public bool IsAvailable => false;

    public Task<CheckoutSession> CreateCheckoutAsync(CheckoutRequest request, CancellationToken ct) =>
        throw new InvalidOperationException("No payment provider is integrated.");

    public Task<VerifiedPaymentEvent?> VerifyWebhookAsync(HttpRequest request, CancellationToken ct) => Task.FromResult<VerifiedPaymentEvent?>(null);

    public Task CancelAtPeriodEndAsync(string providerSubscriptionRef, CancellationToken ct) => Task.CompletedTask;
}
