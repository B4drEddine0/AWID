using Awid.ControlPlane.Data;
using Awid.Gateway.Billing;
using Awid.Gateway.ControlPlane;
using Microsoft.EntityFrameworkCore;

namespace Awid.Gateway.Admin;

/// <summary>
/// The state of a subscription as the administrators see it. One rule for every source: <c>active</c> and <c>past_due</c> only inside the period and only when not canceled, whatever
/// the stored status still says (a grant that ran out a minute ago is <c>expired</c> before the housekeeping marks it). The same facts decide the entitlement
/// (<see cref="DeployEntitlementResolver"/>): <c>active</c> grants the plan; <c>past_due</c>, <c>canceled</c>, <c>expired</c>, <c>pending</c> and <c>scheduled</c> grant nothing.
/// </summary>
public static class SubscriptionStates
{
    public const string None = "none";
    public const string Active = "active";
    public const string PastDue = "past_due";
    public const string Canceled = "canceled";
    public const string Expired = "expired";
    public const string Pending = "pending";
    public const string Scheduled = "scheduled";

    public static string Of(Subscription s, DateTimeOffset now) =>
        s.CanceledAt is not null || s.Status == SubscriptionStatuses.Cancelled ? Canceled
        : s.Status == SubscriptionStatuses.Pending ? Pending
        : s.Status == SubscriptionStatuses.Expired || s.EndsAt <= now ? Expired
        : s.StartsAt > now ? Scheduled
        : s.Status == SubscriptionStatuses.PastDue ? PastDue
        : s.Status == SubscriptionStatuses.Active ? Active
        : None;
}

/// <summary>One subscription, for the administrators. <paramref name="EndsAt"/> is null when it has no end date; <paramref name="EndedAt"/> is set once it no longer runs.</summary>
/// <param name="ManagedBy"><c>manual</c> (an administrator or operator set it; no payment) or the payment provider's name (<c>paddle</c>).</param>
/// <param name="Legacy">A grant from before the 2026-12-01 plans, which keeps the larger limits of that time until it is replaced.</param>
public sealed record AdminSubscriptionView(
    Guid Id, string Plan, string State, string ManagedBy, DateTimeOffset StartsAt, DateTimeOffset? EndsAt, DateTimeOffset? EndedAt, string? ScheduledPlan, bool Legacy);

/// <summary>
/// An account's subscription at a glance: the one that decides its plan (an active one first, the highest plan when several are), otherwise the latest that ended; and separately the
/// running manual one and the running one of the payment provider, since an account can hold both.
/// </summary>
public sealed record AdminSubscriptionSummary(string State, string? Plan, string? ManagedBy, AdminSubscriptionView? Current, AdminSubscriptionView? Manual, AdminSubscriptionView? Provider);

/// <summary>
/// Subscriptions managed by administrators (source <c>admin</c>, amount 0). This class has no access to the payment provider and never loads a paid subscription for a change: it can
/// neither create, change nor cancel anything at Paddle, nor touch an invoice or a payment.
/// </summary>
public sealed class ManualSubscriptions(AwidDbContext db, TimeProvider clock)
{
    private static readonly TimeSpan NoEnd = TimeSpan.FromDays(365 * 50);

    /// <summary>
    /// Serializes changes to one account's manual subscriptions (two administrators acting at once can never leave two running). Call inside a transaction; false: no such user.
    /// </summary>
    public async Task<bool> LockAsync(Guid userId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM users WHERE id = {userId} FOR NO KEY UPDATE", ct);
        return await db.Users.AnyAsync(u => u.Id == userId, ct);
    }

    /// <summary>
    /// Ends the account's running manual subscriptions and, with a <paramref name="plan"/>, starts a new one (<paramref name="months"/> 0: until it is deactivated). Staged in the
    /// current unit of work, so it commits together with its audit entry. Returns the plans that were replaced.
    /// </summary>
    public async Task<IReadOnlyList<string>> ReplaceAsync(Guid userId, string? plan, int months, AdminCaller admin, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var running = await db.Subscriptions
            .Where(s => s.UserId == userId && s.Product == BillingService.Product && s.Source == SubscriptionSources.Admin && s.CanceledAt == null && s.EndsAt > now)
            .ToListAsync(ct);
        foreach (var s in running) { s.CanceledAt = now; s.Status = SubscriptionStatuses.Cancelled; s.UpdatedAt = now; }

        if (plan is not null)
        {
            db.Subscriptions.Add(new Subscription
            {
                Id = Guid.CreateVersion7(), UserId = userId, Product = BillingService.Product, Plan = plan, Status = SubscriptionStatuses.Active, Source = SubscriptionSources.Admin,
                StartsAt = now, EndsAt = months == 0 ? now.AddYears(100) : now.AddMonths(months), AmountMinor = 0, Currency = PlanCatalog.ChargeCurrency, CreatedAt = now,
                ExternalRef = $"admin grant by {admin.Email}",
            });
        }
        return running.Select(s => s.Plan).ToList();
    }

    public async Task<AdminSubscriptionSummary> SummaryAsync(Guid userId, CancellationToken ct) => (await SummariesAsync([userId], ct))[userId];

    public async Task<IReadOnlyDictionary<Guid, AdminSubscriptionSummary>> SummariesAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        var rows = (await db.Subscriptions.AsNoTracking().Where(s => userIds.Contains(s.UserId) && s.Product == BillingService.Product).ToListAsync(ct)).ToLookup(s => s.UserId);
        var now = clock.GetUtcNow();
        return userIds.Distinct().ToDictionary(id => id, id => Summarize(rows[id], now));
    }

    public static AdminSubscriptionView View(Subscription s, DateTimeOffset now)
    {
        var state = SubscriptionStates.Of(s, now);
        var ended = state switch
        {
            SubscriptionStates.Canceled => s.CanceledAt ?? (s.EndsAt < now ? s.EndsAt : s.UpdatedAt ?? now),
            SubscriptionStates.Expired => s.EndsAt,
            _ => (DateTimeOffset?)null,
        };
        return new AdminSubscriptionView(s.Id, s.Plan, state, s.Source == SubscriptionSources.Payment ? s.Provider ?? "payment" : "manual", s.StartsAt,
            s.EndsAt - now > NoEnd ? null : s.EndsAt, ended, s.ScheduledPlan, s.LegacyEntitlement);
    }

    public static AdminSubscriptionSummary Summarize(IEnumerable<Subscription> subscriptions, DateTimeOffset now)
    {
        // A checkout that was never paid (its period is empty) is not a subscription the account had: the history lists it, the summary does not.
        var views = subscriptions.Where(s => s.EndsAt > s.StartsAt).Select(s => View(s, now)).ToList();
        static AdminSubscriptionView? Best(IEnumerable<AdminSubscriptionView> of) => of
            .OrderBy(v => v.State switch { SubscriptionStates.Active => 0, SubscriptionStates.PastDue => 1, _ => 2 })
            .ThenByDescending(v => PlanCatalog.Rank(v.Plan)).ThenByDescending(v => v.EndsAt ?? DateTimeOffset.MaxValue).FirstOrDefault();

        var running = views.Where(v => v.EndedAt is null && v.State != SubscriptionStates.Pending).ToList();
        var current = Best(running) ?? views.Where(v => v.EndedAt is not null).OrderByDescending(v => v.EndedAt).FirstOrDefault();
        return new AdminSubscriptionSummary(current?.State ?? SubscriptionStates.None, current?.Plan, current?.ManagedBy, current,
            Best(running.Where(v => v.ManagedBy == "manual")), Best(running.Where(v => v.ManagedBy != "manual")));
    }
}
