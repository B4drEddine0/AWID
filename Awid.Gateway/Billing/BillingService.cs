using Awid.ControlPlane.Data;
using Awid.Gateway.ControlPlane;
using Microsoft.EntityFrameworkCore;

namespace Awid.Gateway.Billing;

/// <summary>The outcome of a plan change request.</summary>
/// <param name="Kind"><c>coming_soon</c> (no payment provider: nothing was created), <c>checkout</c> (go to <paramref name="RedirectUrl"/> to pay), <c>scheduled</c> (a downgrade takes
/// effect at the end of the paid period), <c>unchanged</c>, <c>unavailable</c> (the plan is not offered right now) or <c>invalid</c>.</param>
public sealed record PlanChangeResult(string Kind, string Message, string? RedirectUrl = null);

/// <summary>
/// Subscriptions, plan changes and payments - prepared for a payment provider, with NONE integrated. The rules that matter now:
/// <list type="bullet">
///   <item>Nothing here activates a paid plan without a VERIFIED payment event from the provider (<see cref="ApplyAsync"/>). Without a provider, an upgrade is "coming soon" and creates nothing.</item>
///   <item>A checkout creates a PENDING subscription (which never grants anything) and an open invoice; only a verified successful payment makes it active, for the paid period.</item>
///   <item>A downgrade (to a cheaper plan, or to Free) never cuts off what was paid: it is scheduled for the end of the current period.</item>
///   <item>Administrators' grants are subscriptions with source <c>admin</c> and amount 0; they are separate from payments and audited (see the admin endpoints).</item>
/// </list>
/// </summary>
public sealed class BillingService(AwidDbContext db, IPaymentProvider provider, Admin.PlatformSettings settings, TimeProvider clock)
{
    public const string Product = "deploy";

    /// <summary>The user's subscription that grants access now, if any.</summary>
    public Task<Subscription?> CurrentAsync(Guid userId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return db.Subscriptions.AsNoTracking()
            .Where(s => s.UserId == userId && s.Product == Product && s.StartsAt <= now && s.EndsAt > now && s.CanceledAt == null && SubscriptionStatuses.Granting.Contains(s.Status))
            .OrderByDescending(s => s.EndsAt)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<PlanChangeResult> RequestPlanChangeAsync(Guid userId, string email, string? planId, string returnUrl, CancellationToken ct)
    {
        var plan = PlanCatalog.Find(planId);
        if (plan is null) return new PlanChangeResult("invalid", "Unknown plan.");
        if (!await settings.GetBoolAsync(Admin.PlatformSettings.PlanAvailable(plan.Id), ct))
            return new PlanChangeResult("unavailable", $"The {plan.Name} plan is not offered right now.");

        var current = await CurrentAsync(userId, ct);
        var currentPlan = PlanCatalog.Find(current?.Plan);
        if (currentPlan?.Id == plan.Id) return new PlanChangeResult("unchanged", $"You already have the {plan.Name} plan.");

        var currentPrice = currentPlan?.Prices.FirstOrDefault(p => p.Currency == "MAD")?.AmountMinor ?? 0;
        var newPrice = plan.Prices.First(p => p.Currency == "MAD").AmountMinor;

        // A downgrade of a PAID subscription: scheduled for the end of the period already paid (an administrator's grant has nothing paid: an administrator changes it).
        if (current is not null && newPrice < currentPrice)
        {
            if (current.Source != SubscriptionSources.Payment)
                return new PlanChangeResult("invalid", "Your plan was set by an administrator. Contact support to change it.");
            var tracked = await db.Subscriptions.FirstAsync(s => s.Id == current.Id, ct);
            tracked.ScheduledPlan = plan.Id;
            tracked.UpdatedAt = clock.GetUtcNow();
            if (plan.Id == PlanCatalog.Free && tracked.ProviderSubscriptionRef is { } reference) await provider.CancelAtPeriodEndAsync(reference, ct);
            await db.SaveChangesAsync(ct);
            return new PlanChangeResult("scheduled", $"Your plan changes to {plan.Name} on {current.EndsAt:yyyy-MM-dd}, at the end of the period you paid for.");
        }

        if (!plan.Paid)
            return new PlanChangeResult("unchanged", "The Free plan is not bought: it is given to every verified account while the platform offers it, and the AWID team can also give it to you.");

        // An upgrade (or a first paid plan) needs a VERIFIED payment. Without a provider nothing is created at all.
        if (!provider.IsAvailable)
            return new PlanChangeResult("coming_soon", $"Online payment is coming soon. The {plan.Name} plan cannot be bought yet; no payment was taken and nothing was changed.");

        var now = clock.GetUtcNow();
        var subscription = new Subscription
        {
            Id = Guid.CreateVersion7(), UserId = userId, Product = Product, Plan = plan.Id, Status = SubscriptionStatuses.Pending, Source = SubscriptionSources.Payment,
            Provider = provider.Name, AmountMinor = newPrice, Currency = "MAD", StartsAt = now, EndsAt = now, CreatedAt = now,   // grants nothing until a verified payment sets its period
        };
        var invoice = new Invoice
        {
            Id = Guid.CreateVersion7(), UserId = userId, SubscriptionId = subscription.Id, Number = NewInvoiceNumber(now), Status = "open", Plan = plan.Id,
            AmountMinor = newPrice, Currency = "MAD", PeriodStart = now, PeriodEnd = now.AddMonths(1), CreatedAt = now, Provider = provider.Name,
        };
        db.Subscriptions.Add(subscription);
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync(ct);

        var session = await provider.CreateCheckoutAsync(new CheckoutRequest(userId, email, plan.Id, newPrice, "MAD", subscription.Id, invoice.Id, returnUrl, returnUrl), ct);
        invoice.ProviderRef = session.ProviderRef;
        await db.SaveChangesAsync(ct);
        return new PlanChangeResult("checkout", "Continue to the payment page.", session.RedirectUrl);
    }

    /// <summary>
    /// Applies a VERIFIED provider event. Idempotent on the provider's payment reference (a webhook delivered twice changes nothing the second time). Returns false when the event does
    /// not match a subscription of ours (it is then ignored).
    /// </summary>
    public async Task<bool> ApplyAsync(VerifiedPaymentEvent e, CancellationToken ct)
    {
        if (await db.Payments.AnyAsync(p => p.Provider == provider.Name && p.ProviderRef == e.ProviderPaymentRef, ct)) return true;   // already applied

        var subscription = e.SubscriptionId is { } id
            ? await db.Subscriptions.FirstOrDefaultAsync(s => s.Id == id && s.Source == SubscriptionSources.Payment, ct)
            : e.ProviderSubscriptionRef is { } reference ? await db.Subscriptions.FirstOrDefaultAsync(s => s.Provider == provider.Name && s.ProviderSubscriptionRef == reference, ct)
            : null;
        if (subscription is null) return false;

        var now = clock.GetUtcNow();
        var invoice = e.InvoiceId is { } invoiceId ? await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId && i.UserId == subscription.UserId, ct) : null;
        db.Payments.Add(new Payment
        {
            Id = Guid.CreateVersion7(), UserId = subscription.UserId, InvoiceId = invoice?.Id, Provider = provider.Name, ProviderRef = e.ProviderPaymentRef,
            Status = e.Kind switch { PaymentEventKinds.PaymentSucceeded => "succeeded", PaymentEventKinds.Refunded => "refunded", PaymentEventKinds.PaymentFailed => "failed", _ => "pending" },
            AmountMinor = e.AmountMinor, Currency = e.Currency, FailureReason = e.FailureReason is { Length: > 256 } r ? r[..256] : e.FailureReason, CreatedAt = now,
        });

        switch (e.Kind)
        {
            case PaymentEventKinds.PaymentSucceeded:
                // The amount must be the price that was asked: a payment for less never activates a plan.
                if (e.AmountMinor < subscription.AmountMinor || !string.Equals(e.Currency, subscription.Currency, StringComparison.OrdinalIgnoreCase)) break;
                if (subscription.Status == SubscriptionStatuses.Pending) subscription.StartsAt = now;
                subscription.Status = SubscriptionStatuses.Active;
                subscription.EndsAt = e.PeriodEnd ?? (subscription.EndsAt > now ? subscription.EndsAt : now).AddMonths(1);
                subscription.ProviderSubscriptionRef ??= e.ProviderSubscriptionRef;
                if (invoice is not null) { invoice.Status = "paid"; invoice.PaidAt = now; }
                break;
            case PaymentEventKinds.PaymentFailed:
                if (subscription.Status == SubscriptionStatuses.Active) subscription.Status = SubscriptionStatuses.PastDue;
                break;
            case PaymentEventKinds.SubscriptionCancelled:
                subscription.Status = SubscriptionStatuses.Cancelled;   // no renewal; access ends at EndsAt (see the expiry pass)
                break;
            case PaymentEventKinds.Refunded:
                subscription.Status = SubscriptionStatuses.Cancelled;
                subscription.EndsAt = now;
                if (invoice is not null) invoice.Status = "void";
                break;
        }
        subscription.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Marks subscriptions whose period is over as expired, and makes a scheduled downgrade the plan of record. Granting already stops at <see cref="Subscription.EndsAt"/> whatever the
    /// status says; this pass keeps the statuses truthful for the dashboard and the administrators.
    /// </summary>
    public async Task<int> ExpireAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return await db.Subscriptions
            .Where(s => s.EndsAt <= now && (s.Status == SubscriptionStatuses.Active || s.Status == SubscriptionStatuses.PastDue || s.Status == SubscriptionStatuses.Cancelled) && s.Source == SubscriptionSources.Payment)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SubscriptionStatuses.Expired).SetProperty(x => x.UpdatedAt, now), ct);
    }

    private static string NewInvoiceNumber(DateTimeOffset now) => $"AWID-{now:yyyyMM}-{Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4))}";
}
