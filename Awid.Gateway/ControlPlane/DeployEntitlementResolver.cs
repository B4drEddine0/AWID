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
/// And three CEILINGS per deployment (memory, CPU, disk): the Deploy API clamps each deployment to them and the Runtime Manager applies them to the container. They are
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
    /// <summary>No entitlement.</summary>
    None,

    /// <summary>An active beta entitlement (the operator's allowlist).</summary>
    Beta,

    /// <summary>An active subscription (an administrator's grant, or - once a payment provider is integrated - a verified payment).</summary>
    Subscription,

    /// <summary>The Free plan for verified accounts (configuration <c>Gateway:DeployFreePreview:Enabled</c> or the administrators' switch).</summary>
    Preview,

    /// <summary>The account is suspended by an administrator: whatever it would otherwise have, it may not deploy, update, restart or start.</summary>
    Suspended,
}

/// <summary>A user's Deploy entitlement: where it comes from, the plan, and what it allows (<see cref="Limits"/> is null exactly when there is no access).</summary>
public sealed record DeployEntitlementResult(DeployAccessSource Source, DeployLimits? Limits, string? Plan = null)
{
    /// <summary>"beta", "subscription", "preview", "suspended" or "none".</summary>
    public string Access => Source switch
    {
        DeployAccessSource.Beta => "beta",
        DeployAccessSource.Subscription => "subscription",
        DeployAccessSource.Preview => "preview",
        DeployAccessSource.Suspended => "suspended",
        _ => "none",
    };
}

/// <summary>
/// The single decision about a user's AWID Deploy limits, used by BOTH <c>GET /api/me/deploy</c> (what the dashboard shows) and
/// <c>GET /api/internal/users/{id}/entitlements</c> (what the Deploy API enforces), so the two can never disagree.
///
/// Order, first match wins: a suspended account gets nothing; an active beta entitlement; an active subscription (status active or past_due, inside its period - a PENDING one, whose
/// payment was not verified, never counts); the Free plan; nothing. The Free plan applies only when it is open (configuration or the administrators' switch), the email address is
/// verified, the account is not disabled and the user has NO beta entitlement row for Deploy at all (a revoked one is an explicit refusal and blocks the Free plan too).
/// </summary>
public sealed class DeployEntitlementResolver(AwidDbContext db, IOptions<GatewayOptions> options, TimeProvider clock)
{
    /// <summary>
    /// The limits of the operator's beta allowlist (no charge). Unchanged by the plans, so existing beta users keep exactly what they had: 2 deployments that may all run
    /// (before stop/start existed the single limit counted every deployment, so 2 saved and 2 running is precisely the old allowance), 256 MB, 0.5 CPU, 512 MB disk each.
    /// </summary>
    public static readonly DeployLimits BetaLimits = new(MaxActiveDeployments: 2, MaxSavedProjects: 2, MaxMemoryMb: 256, MaxCpuCores: 0.5, MaxDiskMb: 512, MaxCustomDomains: 0);

    /// <summary>The limits of the Free plan (what the free preview grants).</summary>
    public static DeployLimits FreePreviewLimits => PlanCatalog.Find(PlanCatalog.Free)!.Limits;

    private const string Product = "deploy";

    /// <summary>The limits of a subscription plan, or null for a plan this build does not know (such a subscription grants nothing).</summary>
    public static DeployLimits? LimitsForPlan(string? plan) => PlanCatalog.Find(plan)?.Limits;

    /// <summary>The pure decision, with every fact it depends on passed in. <paramref name="subscription"/> is the limits of the user's active subscription, or null.</summary>
    public static DeployEntitlementResult Decide(
        bool activeBeta,
        bool anyBetaRow,
        DeployLimits? subscription,
        bool freePreviewEnabled,
        bool emailVerified,
        bool disabled,
        bool suspended = false,
        string? subscriptionPlan = null)
    {
        if (suspended)
        {
            return new DeployEntitlementResult(DeployAccessSource.Suspended, null);
        }

        if (activeBeta)
        {
            return new DeployEntitlementResult(DeployAccessSource.Beta, BetaLimits, "beta");
        }

        if (subscription is not null)
        {
            return new DeployEntitlementResult(DeployAccessSource.Subscription, subscription, subscriptionPlan?.ToLowerInvariant());
        }

        if (freePreviewEnabled && emailVerified && !disabled && !anyBetaRow)
        {
            return new DeployEntitlementResult(DeployAccessSource.Preview, FreePreviewLimits, PlanCatalog.Free);
        }

        return new DeployEntitlementResult(DeployAccessSource.None, null);
    }

    /// <summary>The user's entitlement, or null when the user does not exist.</summary>
    public async Task<DeployEntitlementResult?> ResolveAsync(Guid userId, CancellationToken cancellationToken)
    {
        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.EmailVerifiedAt, u.DisabledAt, u.SuspendedAt })
            .FirstOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return null;
        }

        var betaRevocations = await db.BetaEntitlements.AsNoTracking()
            .Where(b => b.UserId == userId && b.Product == Product)
            .Select(b => b.RevokedAt)
            .ToListAsync(cancellationToken);
        var anyBetaRow = betaRevocations.Count > 0;
        var activeBeta = betaRevocations.Any(revokedAt => revokedAt is null);

        string? plan = null;
        DeployLimits? planLimits = null;
        if (!activeBeta)
        {
            var granting = await GrantingSubscriptionsAsync(db, userId, clock.GetUtcNow(), cancellationToken);
            plan = Best(granting)?.Plan;
            planLimits = Combine(granting.Select(s => PlanCatalog.LimitsFor(s.Plan, s.LegacyEntitlement, s.Source)));
        }

        var freeOpen = options.Value.DeployFreePreview.Enabled
            || await new Admin.PlatformSettings(db, clock).GetBoolAsync(Admin.PlatformSettings.FreePlanOpen, cancellationToken);

        return Decide(
            activeBeta,
            anyBetaRow,
            planLimits,
            freeOpen,
            emailVerified: user.EmailVerifiedAt is not null,
            disabled: user.DisabledAt is not null,
            suspended: user.SuspendedAt is not null,
            subscriptionPlan: plan);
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

    /// <summary>A subscription that grants access now, with what deciding the plan and its limits needs.</summary>
    public sealed record GrantingSubscription(string Plan, DateTimeOffset EndsAt, string Source, bool LegacyEntitlement);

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
            .Select(s => new GrantingSubscription(s.Plan, s.EndsAt, s.Source, s.LegacyEntitlement))
            .ToListAsync(ct);
        return granting;
    }
}
