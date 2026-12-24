using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Awid.ControlPlane.Data;

namespace Awid.Gateway.ControlPlane;

/// <summary>
/// The limits an AWID Deploy entitlement grants a user. Two COUNTS, enforced independently by the Deploy API:
/// <list type="bullet">
/// <item><see cref="MaxActiveDeployments"/>: deployments that run (or are starting, updating or being stopped). A stopped deployment does not count: its container is removed
/// and it uses no CPU, memory or disk quota.</item>
/// <item><see cref="MaxSavedProjects"/>: every deployment the user keeps, running OR stopped (deleted ones do not count). Nothing is ever deleted to make room.</item>
/// </list>
/// And three CEILINGS per deployment (memory, CPU, disk): the Deploy API refuses a creation or an update above them (never silently reducing what was asked) and the Runtime Manager applies them to the container. They are
/// ceilings, not reservations: the platform's global capacity (the Runtime Manager's admission control) is separate from any plan.
/// <see cref="MaxCustomDomains"/>: how many custom domains (the user's own host names, any state) the account may hold, across its deployments.
/// </summary>
public sealed record DeployLimits(int MaxActiveDeployments, int MaxSavedProjects, int MaxMemoryMb, double MaxCpuCores, int MaxDiskMb, int MaxCustomDomains = 0)
{
    /// <summary>
    /// The count earlier clients and the Deploy API's original contract know as "maxDeployments": every deployment that is not deleted, i.e. <see cref="MaxSavedProjects"/>.
    /// Kept in every JSON answer so that an older Deploy API or dashboard keeps enforcing and showing a correct limit.
    /// </summary>
    public int MaxDeployments => MaxSavedProjects;
}

/// <summary>Where a user's Deploy access comes from. The lower-case names are the <c>access</c> value the API reports.</summary>
public enum DeployAccessSource
{
    /// <summary>No entitlement: no active subscription to a paid plan (the Free plan, a canceled, expired or unpaid checkout, or nothing at all).</summary>
    None,

    /// <summary>
    /// No longer granted. The beta allowlist used to grant Deploy without a plan; since AWID Deploy requires a paid plan it grants nothing (the rows are kept, unused).
    /// Kept so that the name stays reserved and older answers stay readable.
    /// </summary>
    Beta,

    /// <summary>An active subscription to a PAID plan (Starter, Pro or Business): a verified payment, or an administrator's grant of such a plan.</summary>
    Subscription,

    /// <summary>No longer granted: the Free plan used to include Deploy (the free preview). AWID Deploy requires a paid plan; the name stays reserved.</summary>
    Preview,

    /// <summary>The account is suspended by an administrator: whatever it would otherwise have, it may not deploy, update, restart or start.</summary>
    Suspended,

    /// <summary>
    /// The paid subscription's renewal payment failed (<c>past_due</c>) and nothing else grants a paid plan: treated as inactive. Nothing can be created, started, restarted,
    /// updated or reconfigured, and the Deploy API stops the running deployments after its grace period (never deletes them). Access comes back by itself once the payment
    /// provider confirms a payment (the subscription is active again).
    /// </summary>
    PaymentDue,
}

/// <summary>A user's Deploy entitlement: where it comes from, the plan, and what it allows (<see cref="Limits"/> is null exactly when there is no access).</summary>
public sealed record DeployEntitlementResult(DeployAccessSource Source, DeployLimits? Limits, string? Plan = null)
{
    /// <summary>"subscription", "payment_due", "suspended" or "none" ("beta" and "preview" are no longer produced).</summary>
    public string Access => Source switch
    {
        DeployAccessSource.Beta => "beta",
        DeployAccessSource.Subscription => "subscription",
        DeployAccessSource.Preview => "preview",
        DeployAccessSource.Suspended => "suspended",
        DeployAccessSource.PaymentDue => "payment_due",
        _ => "none",
    };
}

/// <summary>
/// The single decision about a user's AWID Deploy limits, used by BOTH <c>GET /api/me/deploy</c> (what the dashboard shows) and
/// <c>GET /api/internal/users/{id}/entitlements</c> (what the Deploy API enforces), so the two can never disagree.
///
/// <b>AWID Deploy requires an active subscription to a paid plan: Starter, Pro or Business.</b> Order, first match wins:
/// <list type="number">
/// <item>a suspended account gets nothing (<c>suspended</c>);</item>
/// <item>an ACTIVE subscription (status <c>active</c>, inside its period, not canceled) to a paid plan: a verified payment, or an administrator's grant of a paid plan
/// (grandfathered grants included). Several at once: each limit at its largest;</item>
/// <item>otherwise, a paid subscription whose renewal failed (<c>past_due</c>, inside its period): <c>payment_due</c>, which grants NOTHING;</item>
/// <item>otherwise nothing: the Free plan, an administrator's grant of the Free plan, a pending (unpaid) checkout, a canceled or expired subscription, and the old beta
/// allowlist and free preview (which no longer grant Deploy) all end here.</item>
/// </list>
/// </summary>
public sealed class DeployEntitlementResolver(AwidDbContext db, TimeProvider clock)
{
    private const string Product = "deploy";

    /// <summary>The limits of a subscription plan, or null for a plan this build does not know (such a subscription grants nothing).</summary>
    public static DeployLimits? LimitsForPlan(string? plan) => PlanCatalog.Find(plan)?.Limits;

    /// <summary>Whether a plan id is one of the paid plans that include AWID Deploy.</summary>
    public static bool IncludesDeploy(string? plan) => PlanCatalog.Find(plan) is { Paid: true };

    /// <summary>
    /// The pure decision, with every fact it depends on passed in. <paramref name="active"/> is the limits of the user's ACTIVE paid subscriptions (null when none),
    /// <paramref name="activePlan"/> the highest of them; <paramref name="paymentDue"/> is true when a paid subscription is past due.
    /// </summary>
    public static DeployEntitlementResult Decide(DeployLimits? active, string? activePlan, bool paymentDue, bool suspended)
    {
        if (suspended) return new DeployEntitlementResult(DeployAccessSource.Suspended, null);
        if (active is not null) return new DeployEntitlementResult(DeployAccessSource.Subscription, active, activePlan?.ToLowerInvariant());
        if (paymentDue) return new DeployEntitlementResult(DeployAccessSource.PaymentDue, null);
        return new DeployEntitlementResult(DeployAccessSource.None, null);
    }

    /// <summary>The user's entitlement, or null when the user does not exist.</summary>
    public async Task<DeployEntitlementResult?> ResolveAsync(Guid userId, CancellationToken cancellationToken)
    {
        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.SuspendedAt })
            .FirstOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return null;
        }

        var now = clock.GetUtcNow();
        var paid = (await GrantingSubscriptionsAsync(db, userId, now, cancellationToken)).Where(s => IncludesDeploy(s.Plan)).ToList();
        var active = paid.Where(s => s.Status == SubscriptionStatuses.Active).ToList();
        return Decide(
            Combine(active.Select(s => PlanCatalog.LimitsFor(s.Plan, s.LegacyEntitlement, s.Source))),
            Best(active)?.Plan,
            paymentDue: paid.Any(s => s.Status == SubscriptionStatuses.PastDue),
            suspended: user.SuspendedAt is not null);
    }

    /// <summary>
    /// The plan the user's subscriptions grant now, or null. When several grant at once (an administrator's grant and a paid plan), the HIGHEST plan wins (then the one that ends
    /// last): paying for Business while an administrator's Starter grant runs gives Business, and a long grant never hides a paid plan.
    /// </summary>
    public static async Task<string?> ActivePlanAsync(AwidDbContext db, Guid userId, DateTimeOffset now, CancellationToken ct) =>
        (await ActiveSubscriptionAsync(db, userId, now, ct))?.Plan;

    /// <summary>The subscription that decides the user's plan now (see <see cref="ActivePlanAsync"/>), with what <see cref="PlanCatalog.LimitsFor"/> needs; null when none grants.</summary>
    public static async Task<(string Plan, string Source, bool LegacyEntitlement)?> ActiveSubscriptionAsync(AwidDbContext db, Guid userId, DateTimeOffset now, CancellationToken ct) =>
        Best(await GrantingSubscriptionsAsync(db, userId, now, ct)) is { } best ? (best.Plan, best.Source, best.LegacyEntitlement) : null;

    /// <summary>A subscription that grants a plan now (active or past due, inside its period), with what deciding the plan and its limits needs.</summary>
    public sealed record GrantingSubscription(string Plan, DateTimeOffset EndsAt, string Source, bool LegacyEntitlement, string Status = SubscriptionStatuses.Active);

    /// <summary>The highest plan among those that grant (then the one that ends last), or null.</summary>
    private static GrantingSubscription? Best(IReadOnlyList<GrantingSubscription> granting) =>
        granting.OrderByDescending(s => PlanCatalog.Rank(s.Plan)).ThenByDescending(s => s.EndsAt).FirstOrDefault();

    /// <summary>
    /// The limits of several granting subscriptions together: each limit at its largest, so that nobody gets less than something they hold. With the current catalog every
    /// plan is at least the one below it in every limit, so this is exactly the highest plan's limits; it differs only when a LEGACY grant (which keeps the larger running count
    /// and CPU of the old plans) runs next to a newer subscription: buying a plan never takes away what the legacy grant gave.
    /// </summary>
    public static DeployLimits? Combine(IEnumerable<DeployLimits?> limits)
    {
        DeployLimits? result = null;
        foreach (var l in limits)
        {
            if (l is null) continue;
            result = result is null ? l : new DeployLimits(
                Math.Max(result.MaxActiveDeployments, l.MaxActiveDeployments), Math.Max(result.MaxSavedProjects, l.MaxSavedProjects),
                Math.Max(result.MaxMemoryMb, l.MaxMemoryMb), Math.Max(result.MaxCpuCores, l.MaxCpuCores), Math.Max(result.MaxDiskMb, l.MaxDiskMb),
                Math.Max(result.MaxCustomDomains, l.MaxCustomDomains));
        }
        return result;
    }

    private static async Task<IReadOnlyList<GrantingSubscription>> GrantingSubscriptionsAsync(AwidDbContext db, Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        var granting = await db.Subscriptions.AsNoTracking()
            .Where(s => s.UserId == userId
                && s.Product == Product
                && s.StartsAt <= now
                && s.EndsAt > now
                && s.CanceledAt == null
                && SubscriptionStatuses.Granting.Contains(s.Status))
            .Select(s => new GrantingSubscription(s.Plan, s.EndsAt, s.Source, s.LegacyEntitlement, s.Status))
            .ToListAsync(ct);
        return granting;
    }
}
