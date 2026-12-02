using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Awid.ControlPlane.Data;

namespace Awid.Gateway.ControlPlane;

/// <summary>The resource limits an AWID Deploy entitlement grants a user.</summary>
public sealed record DeployLimits(int MaxDeployments, int MaxMemoryMb, double MaxCpuCores, int MaxDiskMb);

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
    /// <summary>The limits of the operator's beta allowlist (no charge). Unchanged by the plans, so existing beta users keep exactly what they had.</summary>
    public static readonly DeployLimits BetaLimits = new(MaxDeployments: 2, MaxMemoryMb: 256, MaxCpuCores: 0.5, MaxDiskMb: 512);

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
        if (!activeBeta)
        {
            plan = await ActivePlanAsync(db, userId, clock.GetUtcNow(), cancellationToken);
        }

        var freeOpen = options.Value.DeployFreePreview.Enabled
            || await new Admin.PlatformSettings(db, clock).GetBoolAsync(Admin.PlatformSettings.FreePlanOpen, cancellationToken);

        return Decide(
            activeBeta,
            anyBetaRow,
            LimitsForPlan(plan),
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
    public static async Task<string?> ActivePlanAsync(AwidDbContext db, Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        var granting = await db.Subscriptions.AsNoTracking()
            .Where(s => s.UserId == userId
                && s.Product == Product
                && s.StartsAt <= now
                && s.EndsAt > now
                && s.CanceledAt == null
                && SubscriptionStatuses.Granting.Contains(s.Status))
            .Select(s => new { s.Plan, s.EndsAt })
            .ToListAsync(ct);
        return granting.OrderByDescending(s => PlanCatalog.Rank(s.Plan)).ThenByDescending(s => s.EndsAt).Select(s => s.Plan).FirstOrDefault();
    }
}
