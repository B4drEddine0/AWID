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

    /// <summary>An active subscription.</summary>
    Subscription,

    /// <summary>The free preview for verified accounts.</summary>
    Preview,
}

/// <summary>A user's Deploy entitlement: where it comes from and what it allows (<see cref="Limits"/> is null exactly when <see cref="Source"/> is None).</summary>
public sealed record DeployEntitlementResult(DeployAccessSource Source, DeployLimits? Limits)
{
    /// <summary>"beta", "subscription", "preview" or "none".</summary>
    public string Access => Source switch
    {
        DeployAccessSource.Beta => "beta",
        DeployAccessSource.Subscription => "subscription",
        DeployAccessSource.Preview => "preview",
        _ => "none",
    };
}

/// <summary>
/// The single decision about a user's AWID Deploy limits, used by BOTH <c>GET /api/me/deploy</c> (what the dashboard shows) and
/// <c>GET /api/internal/users/{id}/entitlements</c> (what the Deploy API enforces), so the two can never disagree.
///
/// Order, first match wins: an active beta entitlement; an active subscription; the free preview; nothing.
/// The free preview applies only when it is enabled (<see cref="DeployFreePreviewOptions.Enabled"/>), the email address is verified, the account is not disabled
/// and the user has NO beta entitlement row for Deploy at all (a revoked one is an explicit refusal and blocks the preview too).
/// </summary>
public sealed class DeployEntitlementResolver(AwidDbContext db, IOptions<GatewayOptions> options, TimeProvider clock)
{
    /// <summary>The limits of the operator's beta allowlist (no charge).</summary>
    public static readonly DeployLimits BetaLimits = new(MaxDeployments: 2, MaxMemoryMb: 256, MaxCpuCores: 0.5, MaxDiskMb: 512);

    /// <summary>The limits of the free preview: the same as the beta allowlist and the starter plan.</summary>
    public static readonly DeployLimits FreePreviewLimits = new(MaxDeployments: 2, MaxMemoryMb: 256, MaxCpuCores: 0.5, MaxDiskMb: 512);

    private static readonly Dictionary<string, DeployLimits> PlanLimits = new(StringComparer.OrdinalIgnoreCase)
    {
        ["starter"] = new(MaxDeployments: 2, MaxMemoryMb: 256, MaxCpuCores: 0.5, MaxDiskMb: 512),
        ["pro"] = new(MaxDeployments: 5, MaxMemoryMb: 512, MaxCpuCores: 1.0, MaxDiskMb: 2048),
    };

    private const string Product = "deploy";

    /// <summary>The limits of a subscription plan, or null for a plan this build does not know (such a subscription grants nothing).</summary>
    public static DeployLimits? LimitsForPlan(string? plan) => plan is not null && PlanLimits.TryGetValue(plan, out var limits) ? limits : null;

    /// <summary>
    /// The pure decision, with every fact it depends on passed in. <paramref name="subscription"/> is the limits of the user's active subscription, or null.
    /// </summary>
    public static DeployEntitlementResult Decide(
        bool activeBeta,
        bool anyBetaRow,
        DeployLimits? subscription,
        bool freePreviewEnabled,
        bool emailVerified,
        bool disabled)
    {
        if (activeBeta)
        {
            return new DeployEntitlementResult(DeployAccessSource.Beta, BetaLimits);
        }

        if (subscription is not null)
        {
            return new DeployEntitlementResult(DeployAccessSource.Subscription, subscription);
        }

        if (freePreviewEnabled && emailVerified && !disabled && !anyBetaRow)
        {
            return new DeployEntitlementResult(DeployAccessSource.Preview, FreePreviewLimits);
        }

        return new DeployEntitlementResult(DeployAccessSource.None, null);
    }

    /// <summary>The user's entitlement, or null when the user does not exist.</summary>
    public async Task<DeployEntitlementResult?> ResolveAsync(Guid userId, CancellationToken cancellationToken)
    {
        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.EmailVerifiedAt, u.DisabledAt })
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

        DeployLimits? subscription = null;
        if (!activeBeta)
        {
            var now = clock.GetUtcNow();
            var plan = await db.Subscriptions.AsNoTracking()
                .Where(s => s.UserId == userId
                    && s.Product == Product
                    && s.StartsAt <= now
                    && s.EndsAt > now
                    && s.CanceledAt == null)
                .OrderByDescending(s => s.EndsAt) // the subscription that ends last wins
                .Select(s => s.Plan)
                .FirstOrDefaultAsync(cancellationToken);
            subscription = LimitsForPlan(plan);
        }

        return Decide(
            activeBeta,
            anyBetaRow,
            subscription,
            options.Value.DeployFreePreview.Enabled,
            emailVerified: user.EmailVerifiedAt is not null,
            disabled: user.DisabledAt is not null);
    }
}
