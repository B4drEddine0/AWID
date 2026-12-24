namespace Awid.Gateway.ControlPlane;

/// <summary>A price in one currency, in the smallest unit (cents for USD), per month.</summary>
public sealed record PlanPrice(string Currency, long AmountMinor);

/// <summary>
/// One AWID Deploy plan: what it costs and what it allows. Every number in <see cref="Limits"/> is ENFORCED by the platform: the Deploy API refuses a creation or a start over the
/// ACTIVE count, a creation over the SAVED count (stopped deployments keep their slot; nothing is deleted to make room), and refuses (422) a creation or an update that asks for more memory, CPU or disk than the plan allows; the Runtime Manager applies
/// those to the container. The words in <see cref="Policies"/> describe what is NOT metered (yet), so that no plan promises
/// something the infrastructure cannot enforce.
/// </summary>
public sealed record PlanDefinition(
    string Id,
    string Name,
    string Audience,
    IReadOnlyList<PlanPrice> Prices,
    DeployLimits Limits,
    PlanPolicies Policies,
    bool Paid);

/// <param name="Support">The support the plan includes.</param>
/// <param name="Logs">How logs are kept (the same for every plan today: the current container's output).</param>
/// <param name="Traffic">The bandwidth / traffic policy.</param>
/// <param name="Builds">The build and deployment policy.</param>
/// <param name="CustomDomains">Whether custom domains are available.</param>
public sealed record PlanPolicies(string Support, string Logs, string Traffic, string Builds, string CustomDomains);

/// <summary>
/// The AWID Deploy plans. Prices are what is CHARGED, in US dollars (<see cref="ChargeCurrency"/>): the payment provider (Paddle) does not support the Moroccan dirham, so MAD is
/// never a transaction currency. The pricing page shows an APPROXIMATE dirham amount next to the dollar price (<see cref="Billing.ExchangeRateService"/>). A plan carries a list of
/// prices so that other currencies can be added without changing anything else. The SAME catalog is in <c>dashboard/src/plans.json</c> (the public pricing page); a test keeps the
/// two identical, and the Paddle catalog's prices (<c>Billing:Paddle</c>) must be these amounts.
///
/// Per-deployment ceilings never exceed what the Runtime Manager allows a container (512 MB, 1 vCPU, 2 GB disk by default): a higher plan buys MORE deployments and better support,
/// not a container larger than the platform can run. The limits are ceilings, not reservations: what the VM can host is decided separately, for everyone at once, by the Runtime
/// Manager's admission control (docs/deploy-operations.md, "Proposed capacity"), so a plan never promises reserved CPU or memory.
///
/// Sized for students and small budgets (2026-12-01): small CPU shares (0.1-0.5 vCPU) let one modest VM host many small apps, and "saved projects" let people keep stopped work
/// without paying for it to run.
/// </summary>
public static class PlanCatalog
{
    public const string Free = "free";
    public const string Starter = "starter";
    public const string Pro = "pro";
    public const string Business = "business";

    /// <summary>The currency every plan is charged in. MAD amounts are only ever shown as approximate conversions.</summary>
    public const string ChargeCurrency = "USD";

    private const string LogsPolicy = "Live logs of the running version (up to the last 5,000 lines); older output is not kept.";
    private const string BuildsPolicy = "Images are built on your machine with the AWID CLI; up to 5 creations and 5 updates, restarts or starts per minute.";
    private const string NoDeploy = "Not included: AWID Deploy needs a Starter, Pro or Business plan.";
    private const string NoDeployDomains = "Not included: custom domains are part of AWID Deploy, on paid plans.";
    private static string CustomDomains(int n) => $"{(n == 1 ? "1 custom domain" : $"Up to {n} custom domains")} (your own name, such as app.example.com or example.com) with automatic HTTPS, besides https://<name>.awid.tech.";

    public static readonly IReadOnlyList<PlanDefinition> All =
    [
        // The Free plan is the account, the dashboard and AWID Tunnel. It does NOT include AWID Deploy (2026-12-05): every Deploy limit is zero, and the entitlement resolver
        // never grants Deploy for it (DeployEntitlementResolver: Deploy requires an active Starter, Pro or Business subscription).
        new(Free, "Free", "Tunnels, the dashboard and trying AWID; AWID Deploy needs a paid plan",
            [new PlanPrice(ChargeCurrency, 0)],
            new DeployLimits(MaxActiveDeployments: 0, MaxSavedProjects: 0, MaxMemoryMb: 0, MaxCpuCores: 0, MaxDiskMb: 0, MaxCustomDomains: 0),
            new PlanPolicies("Documentation and community", NoDeploy, "Tunnels: fair use, not metered; abusive traffic is suspended.", NoDeploy, NoDeployDomains),
            Paid: false),
        new(Starter, "Starter", "Personal projects and small applications",
            [new PlanPrice(ChargeCurrency, 500)],
            new DeployLimits(MaxActiveDeployments: 1, MaxSavedProjects: 3, MaxMemoryMb: 512, MaxCpuCores: 0.25, MaxDiskMb: 1024, MaxCustomDomains: 1),
            new PlanPolicies("Email support, best effort", LogsPolicy, "Fair use, not metered.", BuildsPolicy, CustomDomains(1)),
            Paid: true),
        new(Pro, "Pro", "Serious projects and small businesses",
            [new PlanPrice(ChargeCurrency, 1500)],
            new DeployLimits(MaxActiveDeployments: 2, MaxSavedProjects: 5, MaxMemoryMb: 512, MaxCpuCores: 0.25, MaxDiskMb: 1024, MaxCustomDomains: 3),
            new PlanPolicies("Email support, answer within 2 business days", LogsPolicy, "Fair use, not metered.", BuildsPolicy, CustomDomains(3)),
            Paid: true),
        new(Business, "Business", "Growing applications and professional workloads",
            [new PlanPrice(ChargeCurrency, 2900)],
            new DeployLimits(MaxActiveDeployments: 3, MaxSavedProjects: 10, MaxMemoryMb: 512, MaxCpuCores: 0.5, MaxDiskMb: 2048, MaxCustomDomains: 10),
            new PlanPolicies("Priority email support, answer within 1 business day", LogsPolicy, "Fair use, not metered.", BuildsPolicy, CustomDomains(10)),
            Paid: true),
    ];

    public static PlanDefinition? Find(string? id) => id is null ? null : All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The limits each plan granted BEFORE the 2026-12-01 revision: one count that every deployment counted against and all could run, and the larger CPU and disk ceilings of
    /// the time. Only for LEGACY grants (<see cref="LimitsFor"/>); never offered, priced or shown on the pricing page.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, DeployLimits> LegacyLimits = new Dictionary<string, DeployLimits>(StringComparer.OrdinalIgnoreCase)
    {
        // Custom domains did not exist before the revision; a legacy grant gets what its plan includes now, so it is never behind a new customer.
        [Free] = new(MaxActiveDeployments: 2, MaxSavedProjects: 2, MaxMemoryMb: 256, MaxCpuCores: 0.5, MaxDiskMb: 512, MaxCustomDomains: 0),
        [Starter] = new(MaxActiveDeployments: 3, MaxSavedProjects: 3, MaxMemoryMb: 512, MaxCpuCores: 0.5, MaxDiskMb: 1024, MaxCustomDomains: 1),
        [Pro] = new(MaxActiveDeployments: 6, MaxSavedProjects: 6, MaxMemoryMb: 512, MaxCpuCores: 1.0, MaxDiskMb: 2048, MaxCustomDomains: 3),
        [Business] = new(MaxActiveDeployments: 15, MaxSavedProjects: 15, MaxMemoryMb: 512, MaxCpuCores: 1.0, MaxDiskMb: 2048, MaxCustomDomains: 10),
    };

    /// <summary>
    /// The limits a subscription to <paramref name="plan"/> grants: the catalog's, except for a LEGACY grant, which keeps what its plan granted before the revision
    /// (<see cref="LegacyLimits"/>) until it ends or is replaced. A legacy grant is one positively identified as a subscription from before plans existed: marked once by the
    /// migration <c>MarkLegacyPlanGrants</c> (<c>legacy_entitlement</c>) and still an administrator's grant. Any other grant, whenever it was made, and every PAID subscription
    /// get the catalog's limits. Null for a plan this build does not know.
    /// </summary>
    public static DeployLimits? LimitsFor(string? plan, bool legacyEntitlement, string? source)
    {
        var current = Find(plan)?.Limits;
        if (current is null) return null;
        return legacyEntitlement && string.Equals(source, "admin", StringComparison.Ordinal) && LegacyLimits.TryGetValue(plan!, out var legacy) ? legacy : current;
    }

    public static bool IsKnown(string? id) => Find(id) is not null;

    /// <summary>
    /// The plan's place in the catalog (Free 0 ... Business 3), or -1 for a plan this build does not know. When several subscriptions grant access at once (an administrator's grant
    /// and a paid plan), the HIGHEST plan wins: nobody gets less than something they hold.
    /// </summary>
    public static int Rank(string? id)
    {
        for (var i = 0; i < All.Count; i++)
        {
            if (string.Equals(All[i].Id, id, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return -1;
    }

    /// <summary>The plan's price in <see cref="ChargeCurrency"/>, in the smallest unit (0 for Free).</summary>
    public static long ChargedAmount(PlanDefinition plan) => plan.Prices.First(p => p.Currency == ChargeCurrency).AmountMinor;
}
