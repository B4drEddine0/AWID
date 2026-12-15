using Awid.ControlPlane.Data;
using Awid.Gateway.ControlPlane;
using Microsoft.EntityFrameworkCore;

namespace Awid.Gateway.Billing;

/// <summary>The outcome of a plan change request.</summary>
/// <param name="Kind">
/// <c>coming_soon</c> (no payment provider: nothing was created), <c>checkout</c> (a first paid plan: go to <paramref name="RedirectUrl"/> to pay), <c>processing</c> (an upgrade of
/// the paid plan was accepted by the provider and applies as soon as its payment is confirmed), <c>declined</c> (the provider refused the change, for example a declined card:
/// nothing changed), <c>scheduled</c> (a downgrade takes effect at the end of the paid period, or a scheduled one was withdrawn), <c>unchanged</c>, <c>unavailable</c> (the plan is
/// not offered right now) or <c>invalid</c>.
/// </param>
public sealed record PlanChangeResult(string Kind, string Message, string? RedirectUrl = null);

/// <summary>
/// Subscriptions, plan changes and payments, for any provider. The rules:
/// <list type="bullet">
///   <item>Nothing here activates a paid plan without a VERIFIED provider event (<see cref="ApplyAsync"/>): a payment of at least the plan's price, in the charged currency (USD).
///     Without a provider, an upgrade is "coming soon" and creates nothing. Approximate dirham amounts (<see cref="ExchangeRateService"/>) are never used here.</item>
///   <item>A FIRST paid plan goes through a checkout: a PENDING subscription (which never grants anything) and an open invoice. Only one checkout at a time: a newer one replaces an
///     unpaid older one, which is made unpayable at the provider.</item>
///   <item>A user who already pays NEVER gets a second subscription: an upgrade changes the existing provider subscription (charged now, prorated, applied when the provider confirms
///     it), a downgrade is scheduled for the end of the paid period (the next renewal is at the new price), and Free stops the renewal.</item>
///   <item>When several subscriptions grant at once (an administrator's grant and a paid plan), the highest plan wins.</item>
///   <item>Administrators' grants are subscriptions with source <c>admin</c> and amount 0; they are separate from payments and audited (see the admin endpoints).</item>
/// </list>
/// </summary>
public sealed class BillingService(AwidDbContext db, IPaymentProvider provider, Admin.PlatformSettings settings, TimeProvider clock, ILogger<BillingService> logger)
{
    public const string Product = "deploy";

    /// <summary>An unpaid checkout older than this is abandoned: its pending subscription expires and its invoice is void (a later verified payment for it still counts).</summary>
    public static readonly TimeSpan CheckoutLifetime = TimeSpan.FromHours(24);

    private IQueryable<Subscription> Granting(DateTimeOffset now) => db.Subscriptions
        .Where(s => s.Product == Product && s.StartsAt <= now && s.EndsAt > now && s.CanceledAt == null && SubscriptionStatuses.Granting.Contains(s.Status));

    private static Subscription? Highest(IEnumerable<Subscription> subscriptions) =>
        subscriptions.OrderByDescending(s => PlanCatalog.Rank(s.Plan)).ThenByDescending(s => s.EndsAt).FirstOrDefault();

    /// <summary>The user's subscription that grants access now (the highest plan when several do), if any.</summary>
    public async Task<Subscription?> CurrentAsync(Guid userId, CancellationToken ct) =>
        Highest(await Granting(clock.GetUtcNow()).AsNoTracking().Where(s => s.UserId == userId).ToListAsync(ct));

    /// <summary>
    /// <paramref name="acceptedPolicyVersion"/> is what the customer accepted (the Terms and the Refund policy). A PURCHASE (a first paid plan, or a charged upgrade) is refused unless it is
    /// exactly <see cref="BillingPolicy.Version"/>: nothing is created, no checkout is opened and nothing is charged. The acceptance is recorded with the server's time.
    /// </summary>
    public async Task<PlanChangeResult> RequestPlanChangeAsync(Guid userId, string email, string? planId, string? acceptedPolicyVersion, string returnUrl, CancellationToken ct)
    {
        var plan = PlanCatalog.Find(planId);
        if (plan is null) return new PlanChangeResult("invalid", "Unknown plan.");
        // Whether the plan is offered (an administrators' switch, set by capacity) limits moving UP to it; moving down or stopping the renewal is always possible.
        var offered = await settings.GetBoolAsync(Admin.PlatformSettings.PlanAvailable(plan.Id), ct);
        var unavailable = new PlanChangeResult("unavailable", $"The {plan.Name} plan is not offered right now.");

        var now = clock.GetUtcNow();
        var granting = await Granting(now).Where(s => s.UserId == userId).ToListAsync(ct);   // tracked: a paid one may change below
        var paid = Highest(granting.Where(s => s.Source == SubscriptionSources.Payment));
        if (paid is not null) return await ChangePaidPlanAsync(paid, plan, offered ? null : unavailable, acceptedPolicyVersion, now, ct);

        // No paid plan: the current plan is an administrator's grant, or Free.
        var current = Highest(granting);
        var currentPlan = PlanCatalog.Find(current?.Plan);
        if (!offered) return unavailable;
        if (currentPlan?.Id == plan.Id) return new PlanChangeResult("unchanged", $"You already have the {plan.Name} plan.");
        var newPrice = PlanCatalog.ChargedAmount(plan);
        if (current is not null && newPrice < (currentPlan is null ? 0 : PlanCatalog.ChargedAmount(currentPlan)))
            return new PlanChangeResult("invalid", "Your plan was set by an administrator. Contact support to change it.");

        if (!plan.Paid)
            return new PlanChangeResult("unchanged", "The Free plan is not bought: it is given to every verified account while the platform offers it, and the AWID team can also give it to you.");

        // A first paid plan needs a VERIFIED payment. Without a provider nothing is created at all.
        if (!provider.IsAvailable)
            return new PlanChangeResult("coming_soon", $"Online payment is coming soon. The {plan.Name} plan cannot be bought yet; no payment was taken and nothing was changed.");

        // Before anything is created, replaced or sent to the provider: no acceptance, no checkout.
        if (AcceptanceRequired(acceptedPolicyVersion) is { } notAccepted) return notAccepted;

        await ReplaceUnpaidCheckoutsAsync(userId, now, ct);

        var subscription = new Subscription
        {
            Id = Guid.CreateVersion7(), UserId = userId, Product = Product, Plan = plan.Id, Status = SubscriptionStatuses.Pending, Source = SubscriptionSources.Payment,
            Provider = provider.Name, AmountMinor = newPrice, Currency = PlanCatalog.ChargeCurrency, StartsAt = now, EndsAt = now, CreatedAt = now,   // grants nothing until a verified payment sets its period
        };
        var invoice = new Invoice
        {
            Id = Guid.CreateVersion7(), UserId = userId, SubscriptionId = subscription.Id, Number = NewInvoiceNumber(now), Status = "open", Plan = plan.Id,
            AmountMinor = newPrice, Currency = PlanCatalog.ChargeCurrency, PeriodStart = now, PeriodEnd = now.AddMonths(1), CreatedAt = now, Provider = provider.Name,
        };
        db.Subscriptions.Add(subscription);
        db.Invoices.Add(invoice);
        db.PolicyAcceptances.Add(NewAcceptance(userId, BillingPolicy.CheckoutAction, plan.Id, subscription.Id, now));   // saved with the pending subscription: one cannot exist without the other
        await db.SaveChangesAsync(ct);

        var session = await provider.CreateCheckoutAsync(new CheckoutRequest(userId, email, plan.Id, newPrice, PlanCatalog.ChargeCurrency, subscription.Id, invoice.Id, returnUrl, returnUrl), ct);
        invoice.ProviderRef = session.ProviderRef;
        subscription.ProviderCustomerRef = session.ProviderCustomerRef;   // every event for this subscription must be for this customer
        await db.SaveChangesAsync(ct);
        return new PlanChangeResult("checkout", "Continue to the payment page.", session.RedirectUrl);
    }

    /// <summary>
    /// The user already pays (<paramref name="paid"/>): the plan changes on the SAME provider subscription. An upgrade is charged now (prorated) and applied when the provider
    /// confirms it; a downgrade, or Free, takes effect at the end of the period already paid for.
    /// </summary>
    private async Task<PlanChangeResult> ChangePaidPlanAsync(Subscription paid, PlanDefinition plan, PlanChangeResult? notOffered, string? acceptedPolicyVersion, DateTimeOffset now, CancellationToken ct)
    {
        var paidPlan = PlanCatalog.Find(paid.Plan);
        // A failed renewal: stopping the renewal (Free) is always possible, any other change waits until the payment method works again.
        if (paid.Status == SubscriptionStatuses.PastDue && plan.Paid)
            return new PlanChangeResult("invalid", "Your last payment did not go through. Update your payment method with the payment provider before changing plans; you can still move to Free.");
        if (paid.ProviderSubscriptionRef is not { } reference || !provider.IsAvailable || paid.Provider != provider.Name)
            return new PlanChangeResult("invalid", "Your paid plan cannot be changed online right now. Contact support; nothing was changed.");

        if (paidPlan?.Id == plan.Id)
        {
            if (paid.ScheduledPlan is null) return new PlanChangeResult("unchanged", $"You already have the {plan.Name} plan.");
            // Choosing the current plan again withdraws the scheduled downgrade (or cancellation): the renewal stays at this plan.
            var kept = await provider.ChangePlanAsync(new ProviderPlanChange(reference, plan.Id, PlanCatalog.ChargedAmount(plan), PlanCatalog.ChargeCurrency, PlanChangeTiming.NextPeriod), ct);
            if (!kept.Accepted) return Declined(kept);
            paid.ScheduledPlan = null;
            paid.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
            return new PlanChangeResult("scheduled", $"The scheduled change was withdrawn: you keep the {plan.Name} plan, renewed as before.");
        }

        var currentPrice = paidPlan is null ? 0 : PlanCatalog.ChargedAmount(paidPlan);
        var newPrice = PlanCatalog.ChargedAmount(plan);
        if (newPrice > currentPrice)
        {
            if (notOffered is not null) return notOffered;
            // The upgrade is charged now: it is a purchase and needs the acceptance, recorded BEFORE the provider is asked.
            if (AcceptanceRequired(acceptedPolicyVersion) is { } notAccepted) return notAccepted;
            db.PolicyAcceptances.Add(NewAcceptance(paid.UserId, BillingPolicy.UpgradeAction, plan.Id, paid.Id, now));
            await db.SaveChangesAsync(ct);
            var upgrade = await provider.ChangePlanAsync(new ProviderPlanChange(reference, plan.Id, newPrice, PlanCatalog.ChargeCurrency, PlanChangeTiming.Immediately), ct);
            if (!upgrade.Accepted) return Declined(upgrade);
            paid.ScheduledPlan = null;   // an upgrade replaces a scheduled downgrade
            paid.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
            return new PlanChangeResult("processing",
                $"Your upgrade to {plan.Name} was accepted. It applies as soon as the payment provider confirms the payment for the rest of this period, usually within a minute.");
        }

        if (plan.Paid)
        {
            var downgrade = await provider.ChangePlanAsync(new ProviderPlanChange(reference, plan.Id, newPrice, PlanCatalog.ChargeCurrency, PlanChangeTiming.NextPeriod), ct);
            if (!downgrade.Accepted) return Declined(downgrade);
        }
        else
        {
            await provider.CancelAtPeriodEndAsync(reference, ct);
        }
        paid.ScheduledPlan = plan.Id;
        paid.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return new PlanChangeResult("scheduled", $"Your plan changes to {plan.Name} on {paid.EndsAt:yyyy-MM-dd}, at the end of the period you paid for.");
    }

    /// <summary>Null when the customer accepted the CURRENT version of the Terms and the Refund policy; otherwise the refusal (exact, ordinal comparison: nothing is guessed or defaulted).</summary>
    private static PlanChangeResult? AcceptanceRequired(string? acceptedPolicyVersion) =>
        string.Equals(acceptedPolicyVersion, BillingPolicy.Version, StringComparison.Ordinal) ? null
            : new PlanChangeResult("acceptance_required", acceptedPolicyVersion is null
                ? "Accept the Terms and Conditions and the Refund and cancellation policy before you pay. Nothing was changed and nothing was charged."
                : "The Terms and Conditions or the Refund and cancellation policy changed. Reload the page, read them and accept the current version before you pay. Nothing was changed and nothing was charged.");

    private PolicyAcceptance NewAcceptance(Guid userId, string action, string plan, Guid subscriptionId, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(), UserId = userId, PolicyVersion = BillingPolicy.Version, Documents = BillingPolicy.Documents, Action = action, Plan = plan, SubscriptionId = subscriptionId, AcceptedAt = now,
    };

    private static PlanChangeResult Declined(ProviderPlanChangeResult result) =>
        new("declined", result.Message ?? "The payment provider refused the change. Nothing was changed and nothing was charged.");

    /// <summary>One checkout at a time: an unpaid checkout started earlier expires and is made unpayable at the provider, so two checkouts can never become two subscriptions.</summary>
    private async Task ReplaceUnpaidCheckoutsAsync(Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        var unpaid = await db.Subscriptions
            .Where(s => s.UserId == userId && s.Product == Product && s.Source == SubscriptionSources.Payment && s.Status == SubscriptionStatuses.Pending)
            .ToListAsync(ct);
        if (unpaid.Count == 0) return;
        var ids = unpaid.Select(s => s.Id).ToList();
        var invoices = await db.Invoices.Where(i => i.SubscriptionId != null && ids.Contains(i.SubscriptionId.Value) && i.Status == "open").ToListAsync(ct);
        foreach (var s in unpaid) { s.Status = SubscriptionStatuses.Expired; s.UpdatedAt = now; }
        foreach (var i in invoices) i.Status = "void";
        await db.SaveChangesAsync(ct);

        foreach (var reference in invoices.Select(i => i.ProviderRef).OfType<string>())
        {
            try
            {
                await provider.CancelCheckoutAsync(reference, ct);
            }
            catch (Exception e) when (e is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                logger.LogWarning("An earlier {Provider} checkout could not be cancelled ({Error}); it was replaced by a new one.", provider.Name, e.GetType().Name);
            }
        }
    }

    /// <summary>What applying one verified event did.</summary>
    /// <param name="Matched">The event concerns a subscription of ours.</param>
    /// <param name="Outcome">One of <see cref="PaymentEventOutcomes"/>.</param>
    /// <param name="CancelAtProviderNow">A provider subscription that must be cancelled now (a full refund, a chargeback, a duplicate), or null.</param>
    public sealed record ApplyOutcome(bool Matched, string Outcome, string Detail, Guid? SubscriptionId = null, Guid? UserId = null, string? CancelAtProviderNow = null);

    /// <summary>What processing one webhook did: <see cref="Duplicate"/> (already processed: nothing done), the provider subscriptions to cancel now.</summary>
    public sealed record WebhookProcessing(bool Duplicate, string Outcome, IReadOnlyList<string> CancelAtProviderNow, long? EventRowId);

    /// <summary>Applies a VERIFIED provider event. Returns false when it does not match a subscription of ours (it is then ignored).</summary>
    public async Task<bool> ApplyAsync(VerifiedPaymentEvent e, CancellationToken ct) => (await ApplyDetailedAsync(e, ct)).Matched;

    /// <summary>
    /// Applies a VERIFIED provider event and says what it did. Idempotent on the provider's reference (an event delivered twice changes nothing the second time). Checks that the
    /// event is for the subscription's user, customer and provider subscription; a state event older than the last applied one is not applied (events arrive out of order).
    /// </summary>
    public async Task<ApplyOutcome> ApplyDetailedAsync(VerifiedPaymentEvent e, CancellationToken ct)
    {
        if (await db.Payments.AnyAsync(p => p.Provider == provider.Name && p.ProviderRef == e.ProviderPaymentRef, ct))
            return new ApplyOutcome(true, PaymentEventOutcomes.Ignored, $"{e.ProviderPaymentRef}: already applied.");

        var subscription = e.SubscriptionId is { } id ? await db.Subscriptions.FirstOrDefaultAsync(s => s.Id == id && s.Source == SubscriptionSources.Payment, ct) : null;
        if (subscription is null && e.ProviderSubscriptionRef is { } reference)
            subscription = await db.Subscriptions.FirstOrDefaultAsync(s => s.Provider == provider.Name && s.ProviderSubscriptionRef == reference, ct);
        if (subscription is null)
            return new ApplyOutcome(false, PaymentEventOutcomes.Rejected, $"{e.Kind} {e.ProviderPaymentRef} matches no AWID subscription (provider subscription {e.ProviderSubscriptionRef ?? "none"}).", UserId: e.UserId);

        string Reject(string why) => $"{e.Kind} {e.ProviderPaymentRef} refused for subscription {subscription.Id}: {why}. Nothing changed.";
        if (e.UserId is { } user && user != subscription.UserId)
            return new ApplyOutcome(true, PaymentEventOutcomes.Rejected, Reject("it names another user"), subscription.Id, subscription.UserId);
        if (e.ProviderSubscriptionRef is { } eventRef && subscription.ProviderSubscriptionRef is { } ownRef && eventRef != ownRef)
            return new ApplyOutcome(true, PaymentEventOutcomes.Rejected, Reject($"it is for provider subscription {eventRef}, not {ownRef}"), subscription.Id, subscription.UserId);
        if (e.ProviderCustomerRef is { } eventCustomer && subscription.ProviderCustomerRef is { } ownCustomer && eventCustomer != ownCustomer)
            return new ApplyOutcome(true, PaymentEventOutcomes.Rejected, Reject($"it is for customer {eventCustomer}, not {ownCustomer}"), subscription.Id, subscription.UserId);
        if (subscription.ProviderSubscriptionRef is null && e.ProviderSubscriptionRef is { } newRef
            && await db.Subscriptions.AnyAsync(s => s.Provider == provider.Name && s.ProviderSubscriptionRef == newRef && s.Id != subscription.Id, ct))
            return new ApplyOutcome(true, PaymentEventOutcomes.Rejected, Reject($"provider subscription {newRef} already belongs to another AWID subscription"), subscription.Id, subscription.UserId);
        if (PaymentEventKinds.IsState(e.Kind) && e.OccurredAt is { } at && subscription.ProviderEventAt is { } last && at < last)
            return new ApplyOutcome(true, PaymentEventOutcomes.Ignored, $"{e.Kind} {e.ProviderPaymentRef} happened at {at:u}, before the last applied event ({last:u}): older news, not applied.", subscription.Id, subscription.UserId);

        subscription.ProviderSubscriptionRef ??= e.ProviderSubscriptionRef;
        subscription.ProviderCustomerRef ??= e.ProviderCustomerRef;

        var now = clock.GetUtcNow();
        var invoice = e.InvoiceId is { } invoiceId
            ? await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId && i.UserId == subscription.UserId, ct)
            : e.ProviderTransactionRef is { } transaction
                ? await db.Invoices.FirstOrDefaultAsync(i => i.Provider == provider.Name && i.ProviderRef == transaction && i.UserId == subscription.UserId, ct)
                : null;
        var record = new Payment
        {
            Id = Guid.CreateVersion7(), UserId = subscription.UserId, InvoiceId = invoice?.Id, Provider = provider.Name, ProviderRef = e.ProviderPaymentRef,
            Status = e.Kind switch
            {
                PaymentEventKinds.PaymentSucceeded => "succeeded", PaymentEventKinds.Refunded => "refunded", PaymentEventKinds.Chargeback => "chargeback",
                PaymentEventKinds.PaymentFailed => "failed", PaymentEventKinds.PlanChanged => "plan_changed", PaymentEventKinds.SubscriptionCancelled => "cancelled", _ => "pending",
            },
            AmountMinor = e.AmountMinor, Currency = e.Currency is { Length: 3 } c ? c : "", FailureReason = e.FailureReason is { Length: > 256 } r ? r[..256] : e.FailureReason, CreatedAt = now,
        };
        db.Payments.Add(record);

        var outcome = PaymentEventOutcomes.Applied;
        var detail = $"{e.Kind} {e.ProviderPaymentRef} applied to subscription {subscription.Id}";
        switch (e.Kind)
        {
            case PaymentEventKinds.PaymentSucceeded:
                (outcome, detail) = await PaidAsync(subscription, invoice, record, e, now, ct);
                break;
            case PaymentEventKinds.PlanChanged:
                bool changed;
                (changed, detail) = PlanChanged(subscription, e);
                if (!changed) outcome = PaymentEventOutcomes.Ignored;
                break;
            case PaymentEventKinds.PaymentFailed:
                if (subscription.Status == SubscriptionStatuses.Active) subscription.Status = SubscriptionStatuses.PastDue;
                detail = $"renewal of subscription {subscription.Id} failed ({e.FailureReason ?? "no reason given"}): {subscription.Status}";
                break;
            case PaymentEventKinds.SubscriptionCancelled:
                // No renewal. Access continues until the end of what was paid for; a cancellation that is effective now ends it now.
                var endsAt = e.PeriodEnd is { } end && end < subscription.EndsAt ? end : subscription.EndsAt;
                if (endsAt > now && SubscriptionStatuses.Granting.Contains(subscription.Status))
                {
                    subscription.EndsAt = endsAt;
                    subscription.ScheduledPlan = PlanCatalog.Free;
                    detail = $"subscription {subscription.Id} will not renew: access until {endsAt:u}";
                }
                else
                {
                    subscription.Status = SubscriptionStatuses.Cancelled;
                    if (subscription.EndsAt > now) subscription.EndsAt = now;
                    detail = $"subscription {subscription.Id} cancelled: access ended";
                }
                break;
            case PaymentEventKinds.Refunded:
            case PaymentEventKinds.Chargeback:
                subscription.Status = SubscriptionStatuses.Cancelled;
                subscription.StatusReason = e.Kind == PaymentEventKinds.Refunded ? SubscriptionEndReasons.Refunded : SubscriptionEndReasons.Chargeback;
                if (subscription.EndsAt > now) subscription.EndsAt = now;
                if (invoice is not null) invoice.Status = "void";
                detail = $"{(e.Kind == PaymentEventKinds.Refunded ? "full refund" : "chargeback")} of {e.ProviderTransactionRef ?? "a payment"}: subscription {subscription.Id} ended";
                break;
        }

        if (e.OccurredAt is { } occurred && (subscription.ProviderEventAt is null || occurred > subscription.ProviderEventAt)) subscription.ProviderEventAt = occurred;
        subscription.UpdatedAt = now;

        // A subscription AWID ended (refund, chargeback, duplicate) must never renew at the provider: cancel it there (again, if a webhook says it is still going).
        string? cancelNow = null;
        if (subscription.Status == SubscriptionStatuses.Cancelled && SubscriptionEndReasons.CancelAtProvider.Contains(subscription.StatusReason)
            && subscription.ProviderSubscriptionRef is { } ended && !(e.Kind == PaymentEventKinds.SubscriptionCancelled && e.PeriodEnd is { } effective && effective <= now))
            cancelNow = ended;

        await db.SaveChangesAsync(ct);
        return new ApplyOutcome(true, outcome, detail, subscription.Id, subscription.UserId, cancelNow);
    }

    /// <summary>
    /// A verified payment for a period: activates (or renews) the subscription on the plan paid for, only for at least that plan's price in the charged currency. A first payment while
    /// the user already has another paid subscription (a replaced checkout paid late) never activates: that subscription is ended, to be cancelled at the provider and refunded.
    /// </summary>
    private async Task<(string Outcome, string Detail)> PaidAsync(Subscription subscription, Invoice? invoice, Payment record, VerifiedPaymentEvent e, DateTimeOffset now, CancellationToken ct)
    {
        var plan = PlanCatalog.Find(e.Plan ?? subscription.Plan);
        var amount = $"{e.AmountMinor / 100m:0.00} {e.Currency}";
        var first = subscription.EndsAt <= subscription.StartsAt;   // never granted yet (a checkout, possibly abandoned and paid late)
        var current = PlanCatalog.Find(subscription.Plan);
        // The plan paid for must be the one AWID asked for: at checkout, exactly the plan chosen; at a renewal, the current plan, the scheduled downgrade, or a dearer plan paid in full.
        var expected = plan is not null && (first
            ? plan.Id == subscription.Plan
            : plan.Id == subscription.Plan || plan.Id == subscription.ScheduledPlan || (current is not null && PlanCatalog.ChargedAmount(plan) > PlanCatalog.ChargedAmount(current)));
        if (plan is not { Paid: true } || !expected || e.AmountMinor < PlanCatalog.ChargedAmount(plan) || !string.Equals(e.Currency, PlanCatalog.ChargeCurrency, StringComparison.OrdinalIgnoreCase))
        {
            // Recorded, but it activates nothing: an unknown plan, too little, or another currency (dirhams are only ever displayed).
            logger.LogWarning("A {Provider} payment {Ref} does not pay for a plan at its price in {Currency}; it activates nothing.", provider.Name, e.ProviderPaymentRef, PlanCatalog.ChargeCurrency);
            return (PaymentEventOutcomes.Rejected,
                $"payment {e.ProviderPaymentRef} of {amount} for plan {e.Plan ?? subscription.Plan} does not pay for the plan AWID asked for ({subscription.Plan}) at its price in {PlanCatalog.ChargeCurrency}: nothing activated. Check it in the provider's dashboard.");
        }

        if (subscription.StatusReason is { } ended && SubscriptionEndReasons.CancelAtProvider.Contains(ended))
            return (PaymentEventOutcomes.Problem,
                $"payment {e.ProviderPaymentRef} of {amount} for subscription {subscription.Id}, which AWID ended ({ended}): not reactivated. Refund this payment; the provider subscription is cancelled again.");

        if (first && await Granting(now).AnyAsync(s => s.UserId == subscription.UserId && s.Source == SubscriptionSources.Payment && s.Id != subscription.Id, ct))
        {
            // The user already pays for another subscription: this one must not run alongside it, silently or not.
            subscription.Status = SubscriptionStatuses.Cancelled;
            subscription.StatusReason = SubscriptionEndReasons.Duplicate;
            subscription.StartsAt = now;
            subscription.EndsAt = now;
            subscription.ProviderSubscriptionRef ??= e.ProviderSubscriptionRef;
            if (invoice is not null) { invoice.Status = "paid"; invoice.PaidAt = now; }
            logger.LogWarning("User {User} paid a replaced checkout late ({Ref}); the second subscription was not activated and is cancelled at the provider.", subscription.UserId, e.ProviderPaymentRef);
            return (PaymentEventOutcomes.Problem,
                $"DUPLICATE: payment {e.ProviderPaymentRef} of {amount} activated nothing because user {subscription.UserId} already pays for another subscription. Subscription {subscription.Id} is cancelled at the provider; refund this payment.");
        }

        if (first) subscription.StartsAt = now;
        var periodStart = first ? now : (subscription.EndsAt > now ? subscription.EndsAt : now);
        subscription.Status = SubscriptionStatuses.Active;
        subscription.StatusReason = null;
        subscription.Plan = plan.Id;
        subscription.AmountMinor = PlanCatalog.ChargedAmount(plan);
        subscription.Currency = PlanCatalog.ChargeCurrency;
        if (subscription.ScheduledPlan == plan.Id) subscription.ScheduledPlan = null;   // a scheduled downgrade took effect with this renewal
        if (!first && subscription.ScheduledPlan == PlanCatalog.Free) subscription.ScheduledPlan = null;   // it renewed: it was not cancelled after all
        subscription.EndsAt = e.PeriodEnd is { } end && end > now ? end : periodStart.AddMonths(1);

        if (invoice is not null)
        {
            invoice.Status = "paid";
            invoice.PaidAt = now;
            invoice.PeriodEnd = subscription.EndsAt;
        }
        else
        {
            // A renewal: its own (paid) invoice, so the history shows every period paid for.
            var renewal = new Invoice
            {
                Id = Guid.CreateVersion7(), UserId = subscription.UserId, SubscriptionId = subscription.Id, Number = NewInvoiceNumber(now), Status = "paid", Plan = plan.Id,
                AmountMinor = e.AmountMinor, Currency = PlanCatalog.ChargeCurrency, PeriodStart = periodStart, PeriodEnd = subscription.EndsAt, CreatedAt = now, PaidAt = now,
                Provider = provider.Name, ProviderRef = e.ProviderTransactionRef ?? e.ProviderPaymentRef,
            };
            db.Invoices.Add(renewal);
            record.InvoiceId = renewal.Id;
        }
        return (PaymentEventOutcomes.Applied, $"payment {e.ProviderPaymentRef} of {amount}: subscription {subscription.Id} {(first ? "activated" : "renewed")} on {plan.Id} until {subscription.EndsAt:u}");
    }

    /// <summary>
    /// The provider subscription now bills another plan (verified). An upgrade applies at once: the provider reports it only after its immediate charge succeeded. A downgrade applies
    /// from the next renewal, so the plan already paid for is kept until the period ends.
    /// </summary>
    private static (bool Changed, string Detail) PlanChanged(Subscription subscription, VerifiedPaymentEvent e)
    {
        var to = PlanCatalog.Find(e.Plan);
        if (to is not { Paid: true } || !SubscriptionStatuses.Granting.Contains(subscription.Status))
            return (false, $"subscription {subscription.Id} ({subscription.Status}) bills {e.Plan ?? "an unknown plan"} at the provider: nothing to change");
        var from = PlanCatalog.Find(subscription.Plan);
        var fromPrice = from is null ? 0 : PlanCatalog.ChargedAmount(from);
        var toPrice = PlanCatalog.ChargedAmount(to);
        if (toPrice > fromPrice)
        {
            subscription.Plan = to.Id;
            subscription.AmountMinor = toPrice;
            subscription.ScheduledPlan = null;
            return (true, $"subscription {subscription.Id} upgraded to {to.Id}");
        }
        if (toPrice < fromPrice)
        {
            if (subscription.ScheduledPlan == to.Id) return (false, $"subscription {subscription.Id} still moves to {to.Id} at its next renewal");
            subscription.ScheduledPlan = to.Id;
            return (true, $"subscription {subscription.Id} moves to {to.Id} at its next renewal");
        }
        if (subscription.ScheduledPlan is not null)
        {
            // Back on the current plan: a scheduled downgrade or cancellation was withdrawn (a cancellation still scheduled is reported right after this, and sets it again).
            subscription.ScheduledPlan = null;
            return (true, $"subscription {subscription.Id} keeps {to.Id}: the scheduled change was withdrawn");
        }
        return (false, $"subscription {subscription.Id} still bills {to.Id}");
    }

    /// <summary>
    /// Processes a VERIFIED webhook exactly once: its event id is recorded first (a delivery that arrives again, even concurrently, changes nothing), then its events are applied, all
    /// in one database transaction (an error leaves nothing half done, and the provider retries). Returns the provider subscriptions to cancel now, once committed.
    /// </summary>
    public async Task<WebhookProcessing> ProcessWebhookAsync(VerifiedWebhook hook, CancellationToken ct)
    {
        if (await db.PaymentProviderEvents.AnyAsync(x => x.Provider == provider.Name && x.EventId == hook.EventId, ct))
            return new WebhookProcessing(true, PaymentEventOutcomes.Ignored, [], null);

        var now = clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var row = new PaymentProviderEvent
        {
            Provider = provider.Name, EventId = Clip(hook.EventId, 128), EventType = Clip(hook.EventType, 64), OccurredAt = hook.OccurredAt, ReceivedAt = now,
            Outcome = PaymentEventOutcomes.Ignored, Detail = hook.Note is null ? null : Clip(hook.Note, 1024),
        };
        db.PaymentProviderEvents.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            return new WebhookProcessing(true, PaymentEventOutcomes.Ignored, [], null);   // the same event, delivered twice at once: the other delivery handles it
        }

        var outcomes = new List<ApplyOutcome>();
        foreach (var e in hook.Events) outcomes.Add(await ApplyDetailedAsync(e, ct));
        Describe(row, hook.Events, outcomes, hook.Note);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new WebhookProcessing(false, row.Outcome, outcomes.Select(o => o.CancelAtProviderNow).OfType<string>().Distinct().ToList(), row.Id);
    }

    private static void Describe(PaymentProviderEvent row, IReadOnlyList<VerifiedPaymentEvent> events, IReadOnlyList<ApplyOutcome> outcomes, string? note)
    {
        // The worst outcome names the event: a problem or a refusal needs an administrator; otherwise applied or ignored.
        string[] severity = [PaymentEventOutcomes.Problem, PaymentEventOutcomes.Rejected, PaymentEventOutcomes.Applied, PaymentEventOutcomes.Ignored];
        row.Outcome = outcomes.Count == 0 ? PaymentEventOutcomes.Ignored : severity.First(s => outcomes.Any(o => o.Outcome == s));
        var detail = string.Join(" | ", outcomes.Select(o => o.Detail).Prepend(note).OfType<string>());
        row.Detail = detail.Length == 0 ? null : Clip(detail, 1024);
        var first = events.FirstOrDefault();
        var subject = outcomes.FirstOrDefault(o => o.SubscriptionId is not null);
        row.SubscriptionId = subject?.SubscriptionId;
        row.UserId = subject?.UserId ?? first?.UserId;
        row.ProviderSubscriptionRef = first?.ProviderSubscriptionRef is { } s ? Clip(s, 128) : null;
        row.ProviderTransactionRef = first?.ProviderTransactionRef is { } t ? Clip(t, 128) : null;
        var paid = events.FirstOrDefault(e => e.AmountMinor != 0);
        row.AmountMinor = paid?.AmountMinor;
        row.Currency = paid?.Currency is { Length: 3 } c ? c : null;
    }

    /// <summary>
    /// Cancels at the provider, NOW, the provider subscriptions AWID ended (a full refund, a chargeback, a duplicate). A failure is recorded on the event for administrators; the
    /// reconciliation retries it.
    /// </summary>
    public async Task CancelAtProviderAsync(IReadOnlyList<string> providerSubscriptionRefs, long? eventRowId, CancellationToken ct)
    {
        foreach (var reference in providerSubscriptionRefs)
        {
            try
            {
                await provider.CancelImmediatelyAsync(reference, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                logger.LogWarning("Cancelling {Provider} subscription {Ref} failed ({Error}); the reconciliation retries.", provider.Name, reference, ex.GetType().Name);
                if (eventRowId is { } id && await db.PaymentProviderEvents.FirstOrDefaultAsync(x => x.Id == id, ct) is { } row)
                {
                    row.Outcome = PaymentEventOutcomes.Problem;
                    row.Detail = Clip($"{row.Detail} | cancelling provider subscription {reference} failed ({ex.GetType().Name}); the reconciliation retries", 1024);
                    await db.SaveChangesAsync(ct);
                }
            }
        }
    }

    /// <summary>
    /// Repairs what missed webhooks left behind, from the provider's API (verified by reading it back): unpaid or abandoned checkouts that were in fact paid, paid subscriptions whose
    /// renewal, plan change, failed renewal or cancellation was not received, and subscriptions AWID ended that still run at the provider. Every event is applied through the same
    /// checks as a webhook, and is idempotent with it. Returns the number of changes.
    /// </summary>
    public async Task<int> ReconcileAsync(int max, CancellationToken ct)
    {
        if (!provider.IsAvailable) return 0;
        var now = clock.GetUtcNow();
        var recent = now.AddDays(-35);
        var checkoutsSince = now.AddDays(-7);
        var candidates = await db.Subscriptions.AsNoTracking()
            .Where(s => s.Source == SubscriptionSources.Payment && s.Provider == provider.Name && (
                ((s.Status == SubscriptionStatuses.Active || s.Status == SubscriptionStatuses.PastDue) && s.ProviderSubscriptionRef != null)
                || (s.Status == SubscriptionStatuses.Expired && s.ProviderSubscriptionRef != null && s.EndsAt > now.AddDays(-3))
                || ((s.Status == SubscriptionStatuses.Pending || (s.Status == SubscriptionStatuses.Expired && s.StartsAt >= s.EndsAt)) && s.CreatedAt > checkoutsSince)))
            .OrderBy(s => s.UpdatedAt).Take(max)
            .Select(s => new { s.Id, s.ProviderSubscriptionRef, s.ProviderCustomerRef, s.EndsAt, s.CreatedAt })
            .ToListAsync(ct);

        var changes = 0;
        foreach (var c in candidates)
        {
            var checkout = c.ProviderSubscriptionRef is null
                ? await db.Invoices.AsNoTracking().Where(i => i.SubscriptionId == c.Id && i.ProviderRef != null).OrderBy(i => i.CreatedAt).Select(i => i.ProviderRef).FirstOrDefaultAsync(ct)
                : null;
            if (c.ProviderSubscriptionRef is null && checkout is null) continue;
            IReadOnlyList<VerifiedPaymentEvent> events;
            try
            {
                events = await provider.ReconcileAsync(new ReconcileRequest(c.Id, c.ProviderSubscriptionRef, checkout, c.ProviderCustomerRef, c.EndsAt < recent ? recent : c.EndsAt.AddDays(-35)), ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException or System.Text.Json.JsonException)
            {
                logger.LogWarning("Reconciling subscription {Subscription} with {Provider} failed ({Error}); it is retried next time.", c.Id, provider.Name, ex.GetType().Name);
                continue;
            }
            foreach (var e in events.OrderBy(e => e.OccurredAt ?? DateTimeOffset.MinValue))
                if (await ReconcileOneAsync(e, ct)) changes++;
        }

        // Subscriptions AWID ended (refund, chargeback, duplicate) must not run at the provider: cancel them there again (a no-op when they already are).
        var ended = await db.Subscriptions.AsNoTracking()
            .Where(s => s.Source == SubscriptionSources.Payment && s.Provider == provider.Name && s.Status == SubscriptionStatuses.Cancelled && s.ProviderSubscriptionRef != null
                && s.StatusReason != null && SubscriptionEndReasons.CancelAtProvider.Contains(s.StatusReason) && s.UpdatedAt > recent)
            .Select(s => s.ProviderSubscriptionRef!).Take(max).ToListAsync(ct);
        await CancelAtProviderAsync(ended, null, ct);
        return changes;
    }

    /// <summary>One read-back event: applied like a webhook's, and recorded (as <c>reconcile:…</c>) only when it changed something or needs an administrator.</summary>
    private async Task<bool> ReconcileOneAsync(VerifiedPaymentEvent e, CancellationToken ct)
    {
        var eventId = Clip($"reconcile:{e.ProviderPaymentRef}", 128);
        if (await db.PaymentProviderEvents.AnyAsync(x => x.Provider == provider.Name && x.EventId == eventId, ct)) return false;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var outcome = await ApplyDetailedAsync(e, ct);
        if (outcome.Outcome == PaymentEventOutcomes.Ignored) return false;   // rolled back on dispose: nothing changed
        var row = new PaymentProviderEvent
        {
            Provider = provider.Name, EventId = eventId, EventType = Clip($"reconcile.{e.Kind}", 64), OccurredAt = e.OccurredAt ?? clock.GetUtcNow(), ReceivedAt = clock.GetUtcNow(),
            Outcome = PaymentEventOutcomes.Ignored,
        };
        Describe(row, [e], [outcome], "found by the reconciliation (the webhook was missed)");
        db.PaymentProviderEvents.Add(row);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (outcome.CancelAtProviderNow is { } cancel) await CancelAtProviderAsync([cancel], row.Id, ct);
        if (outcome.Outcome != PaymentEventOutcomes.Applied) logger.LogWarning("Reconciliation: {Detail}", outcome.Detail);
        return true;
    }

    /// <summary>The user's checkout waiting for payment (the newest pending one), if any.</summary>
    public Task<Subscription?> PendingCheckoutAsync(Guid userId, CancellationToken ct) =>
        db.Subscriptions.AsNoTracking()
            .Where(s => s.UserId == userId && s.Product == Product && s.Source == SubscriptionSources.Payment && s.Status == SubscriptionStatuses.Pending)
            .OrderByDescending(s => s.CreatedAt).FirstOrDefaultAsync(ct);

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];

    /// <summary>
    /// Keeps statuses truthful for the dashboard and the administrators (granting already stops at <see cref="Subscription.EndsAt"/> whatever the status says): paid subscriptions
    /// and administrators' grants whose period is over become expired, and checkouts unpaid for <see cref="CheckoutLifetime"/> expire with their invoices void. A scheduled downgrade is not applied here: the
    /// renewal payment at the new price applies it, and a scheduled Free (no renewal) simply ends.
    /// </summary>
    public async Task<int> ExpireAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var ended = await db.Subscriptions
            .Where(s => s.EndsAt <= now && s.StartsAt < s.EndsAt && (s.Status == SubscriptionStatuses.Active || s.Status == SubscriptionStatuses.PastDue || s.Status == SubscriptionStatuses.Cancelled) && s.Source == SubscriptionSources.Payment)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SubscriptionStatuses.Expired).SetProperty(x => x.UpdatedAt, now), ct);
        // A grant that was canceled stays canceled; only one that ran its course expired.
        ended += await db.Subscriptions
            .Where(s => s.Source == SubscriptionSources.Admin && s.Status == SubscriptionStatuses.Active && s.CanceledAt == null && s.EndsAt <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SubscriptionStatuses.Expired).SetProperty(x => x.UpdatedAt, now), ct);

        var abandonedBefore = now - CheckoutLifetime;
        await db.Invoices
            .Where(i => i.Status == "open" && db.Subscriptions.Any(s => s.Id == i.SubscriptionId && s.Status == SubscriptionStatuses.Pending && s.CreatedAt < abandonedBefore))
            .ExecuteUpdateAsync(i => i.SetProperty(x => x.Status, "void"), ct);
        var abandoned = await db.Subscriptions
            .Where(s => s.Status == SubscriptionStatuses.Pending && s.Source == SubscriptionSources.Payment && s.CreatedAt < abandonedBefore)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SubscriptionStatuses.Expired).SetProperty(x => x.UpdatedAt, now), ct);
        return ended + abandoned;
    }

    private static string NewInvoiceNumber(DateTimeOffset now) => $"AWID-{now:yyyyMM}-{Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4))}";
}
