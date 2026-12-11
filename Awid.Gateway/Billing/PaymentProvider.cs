namespace Awid.Gateway.Billing;

/// <summary>What the billing service asks a provider to start: a hosted checkout for one plan and one period. The provider collects the payment details on ITS pages; AWID never sees them.</summary>
public sealed record CheckoutRequest(Guid UserId, string Email, string Plan, long AmountMinor, string Currency, Guid SubscriptionId, Guid InvoiceId, string ReturnUrl, string CancelUrl);

/// <summary>
/// Where to send the user to pay (a page of AWID's dashboard that opens the provider's checkout), the provider's reference of that checkout, and the provider's id of the customer it
/// is for (every later event must be for that customer).
/// </summary>
public sealed record CheckoutSession(string RedirectUrl, string ProviderRef, string? ProviderCustomerRef = null);

/// <summary>When a plan change of an existing provider subscription takes effect.</summary>
public enum PlanChangeTiming
{
    /// <summary>An upgrade: the provider charges the prorated difference NOW and applies the change only if that charge succeeds.</summary>
    Immediately,

    /// <summary>A downgrade: nothing is charged now; the next renewal is at the new plan's price. AWID keeps the current plan until then.</summary>
    NextPeriod,
}

/// <summary>
/// A change of plan of the user's EXISTING provider subscription: never a second subscription. <see cref="AmountMinor"/> and <see cref="Currency"/> are the new plan's monthly price
/// (always the charged currency, USD), so the provider can check it bills what AWID expects.
/// </summary>
public sealed record ProviderPlanChange(string ProviderSubscriptionRef, string Plan, long AmountMinor, string Currency, PlanChangeTiming Timing);

/// <summary><paramref name="Accepted"/>: the provider took the change (for an upgrade, its charge succeeded). Otherwise nothing changed and <paramref name="Message"/> says why.</summary>
public sealed record ProviderPlanChangeResult(bool Accepted, string? Message = null);

/// <summary>
/// A payment event the provider reported AND that was verified (webhook signature, or a read-back from the provider's API) by the provider implementation. Nothing else may change a
/// subscription.
/// </summary>
/// <param name="ProviderPaymentRef">The provider's unique id of the payment or event: an event delivered twice is recognised by it.</param>
/// <param name="AmountMinor">What was paid, in the smallest unit of <paramref name="Currency"/> (0 for events that are not payments).</param>
/// <param name="PeriodEnd">For a payment: the end of the period it pays for. For a cancellation: when access ends (null: at the end of the current period).</param>
/// <param name="Plan">
/// The AWID plan the provider subscription bills, mapped from the provider's price: for <see cref="PaymentEventKinds.PaymentSucceeded"/> the plan the payment is for, for
/// <see cref="PaymentEventKinds.PlanChanged"/> the plan it bills now. Null: the subscription's current plan.
/// </param>
/// <param name="ProviderCustomerRef">The provider's customer the event is for: it must be the subscription's (checked by <see cref="BillingService"/>).</param>
/// <param name="UserId">The AWID user the provider says the event is for (from the data AWID attached at checkout): it must be the subscription's.</param>
/// <param name="OccurredAt">When the provider says it happened: a state event older than the last applied one is not applied (events may arrive out of order).</param>
/// <param name="ProviderTransactionRef">The provider's payment (transaction) the event is about: the one paid, or the one refunded.</param>
public sealed record VerifiedPaymentEvent(
    string Kind,
    string ProviderPaymentRef,
    Guid? SubscriptionId,
    Guid? InvoiceId,
    string? ProviderSubscriptionRef,
    long AmountMinor,
    string Currency,
    DateTimeOffset? PeriodEnd,
    string? FailureReason,
    string? Plan = null,
    string? ProviderCustomerRef = null,
    Guid? UserId = null,
    DateTimeOffset? OccurredAt = null,
    string? ProviderTransactionRef = null);

public static class PaymentEventKinds
{
    /// <summary>The payment for a period succeeded (the first one or a renewal): the subscription becomes (or stays) active until the period end, on the plan paid for.</summary>
    public const string PaymentSucceeded = "payment_succeeded";
    /// <summary>A renewal failed: the subscription is past due (the plan keeps counting for AWID Tunnel until its current end while the provider retries; AWID Deploy grants nothing meanwhile: DeployEntitlementResolver).</summary>
    public const string PaymentFailed = "payment_failed";
    /// <summary>
    /// The provider subscription now bills another plan. Reported only once the change took effect at the provider, which for an upgrade means its immediate charge succeeded
    /// (<see cref="PlanChangeTiming.Immediately"/>): an upgrade applies at once, a downgrade from the next renewal.
    /// </summary>
    public const string PlanChanged = "plan_changed";
    /// <summary>The subscription will not renew (the customer or the provider cancelled it): access ends at <see cref="VerifiedPaymentEvent.PeriodEnd"/>, or at the period end.</summary>
    public const string SubscriptionCancelled = "subscription_cancelled";
    /// <summary>The payment was refunded IN FULL: access ends now, and the provider subscription is cancelled. (A partial refund or a credit is not reported as this.)</summary>
    public const string Refunded = "refunded";
    /// <summary>A chargeback: like a full refund, access ends now and the provider subscription is cancelled.</summary>
    public const string Chargeback = "chargeback";

    /// <summary>Kinds that describe the subscription's STATE: one that happened before the last applied event is older news and is not applied.</summary>
    public static bool IsState(string kind) => kind is PlanChanged or PaymentFailed or SubscriptionCancelled;
}

/// <summary>
/// A webhook the provider implementation VERIFIED (signature, timestamp, well-formed): the provider's unique event id and type, when it happened, and what it means for AWID
/// (<see cref="Events"/>: possibly nothing, for an event AWID does not act on; <see cref="Note"/> then says why). An unverified request is never turned into one.
/// </summary>
public sealed record VerifiedWebhook(string EventId, string EventType, DateTimeOffset OccurredAt, IReadOnlyList<VerifiedPaymentEvent> Events, string? Note = null);

/// <summary>What the reconciliation asks the provider to read back for one AWID subscription: its provider subscription, or the checkout it was created for.</summary>
public sealed record ReconcileRequest(Guid SubscriptionId, string? ProviderSubscriptionRef, string? CheckoutRef, string? ProviderCustomerRef, DateTimeOffset Since);

/// <summary>
/// A payment provider. Implementations must: never ask AWID to handle card numbers or other payment details (hosted checkout only), verify every webhook before reporting it, be
/// idempotent on <see cref="VerifiedPaymentEvent.ProviderPaymentRef"/>, and charge only in the currency and amounts AWID asks for. The entitlement system does not depend on the
/// provider: it only reads subscriptions, which <see cref="BillingService"/> updates from verified events.
/// </summary>
public interface IPaymentProvider
{
    /// <summary>The provider's short name (stored with subscriptions, invoices and payments, and the webhook path: <c>/api/billing/webhooks/{name}</c>).</summary>
    string Name { get; }

    /// <summary>False while no provider is integrated: checkouts are then "coming soon" and nothing is created.</summary>
    bool IsAvailable { get; }

    /// <summary>Starts a checkout for a FIRST paid subscription (a user who already pays changes plan with <see cref="ChangePlanAsync"/> instead).</summary>
    Task<CheckoutSession> CreateCheckoutAsync(CheckoutRequest request, CancellationToken ct);

    /// <summary>Makes an unpaid checkout unpayable: it was replaced by a newer one. Best effort (an error is logged, and the newer checkout still goes ahead).</summary>
    Task CancelCheckoutAsync(string providerCheckoutRef, CancellationToken ct);

    /// <summary>
    /// Changes the plan of an existing provider subscription (and removes a cancellation scheduled for the period end). The new plan is applied by AWID only when the provider then
    /// reports a verified <see cref="PaymentEventKinds.PlanChanged"/> or a renewal <see cref="PaymentEventKinds.PaymentSucceeded"/>.
    /// </summary>
    Task<ProviderPlanChangeResult> ChangePlanAsync(ProviderPlanChange change, CancellationToken ct);

    /// <summary>Verifies a webhook (signature, timestamp, well-formed) and translates it. Null: not verified (it is refused with 400 and changes nothing).</summary>
    Task<VerifiedWebhook?> VerifyWebhookAsync(HttpRequest request, CancellationToken ct);

    /// <summary>Asks the provider to stop renewing (the access already paid for continues until the period end).</summary>
    Task CancelAtPeriodEndAsync(string providerSubscriptionRef, CancellationToken ct);

    /// <summary>Cancels the provider subscription NOW (a full refund, a chargeback, a duplicate subscription): it must never renew. Already cancelled: nothing to do.</summary>
    Task CancelImmediatelyAsync(string providerSubscriptionRef, CancellationToken ct);

    /// <summary>
    /// Reads back from the provider's API what may have been missed (a webhook that never arrived): verified events for the subscription or checkout in <paramref name="request"/>,
    /// with the same references as the webhooks, so applying them again changes nothing.
    /// </summary>
    Task<IReadOnlyList<VerifiedPaymentEvent>> ReconcileAsync(ReconcileRequest request, CancellationToken ct);
}

/// <summary>
/// The provider in use until one is configured: it is not available, creates nothing, accepts no webhook and never reports a payment. With it, no paid plan can be activated by a
/// payment (only an administrator's grant, which is recorded as such).
/// </summary>
public sealed class NoPaymentProvider : IPaymentProvider
{
    public string Name => "none";
    public bool IsAvailable => false;

    public Task<CheckoutSession> CreateCheckoutAsync(CheckoutRequest request, CancellationToken ct) =>
        throw new InvalidOperationException("No payment provider is integrated.");

    public Task CancelCheckoutAsync(string providerCheckoutRef, CancellationToken ct) => Task.CompletedTask;

    public Task<ProviderPlanChangeResult> ChangePlanAsync(ProviderPlanChange change, CancellationToken ct) =>
        Task.FromResult(new ProviderPlanChangeResult(false, "Online payment is not available right now. Nothing was changed."));

    public Task<VerifiedWebhook?> VerifyWebhookAsync(HttpRequest request, CancellationToken ct) => Task.FromResult<VerifiedWebhook?>(null);

    public Task CancelAtPeriodEndAsync(string providerSubscriptionRef, CancellationToken ct) => Task.CompletedTask;

    public Task CancelImmediatelyAsync(string providerSubscriptionRef, CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyList<VerifiedPaymentEvent>> ReconcileAsync(ReconcileRequest request, CancellationToken ct) => Task.FromResult<IReadOnlyList<VerifiedPaymentEvent>>([]);
}
