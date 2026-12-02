namespace Awid.Gateway.ControlPlane;

/// <summary>A price in one currency, in the smallest unit (cents for USD), per month.</summary>
public sealed record PlanPrice(string Currency, long AmountMinor);

/// <summary>
/// One AWID Deploy plan: what it costs and what it allows. Every number in <see cref="Limits"/> is ENFORCED by the platform (the Deploy API refuses a deployment over the count and clamps
/// memory, CPU and disk; the Runtime Manager applies them to the container). The words in <see cref="Policies"/> describe what is NOT metered (yet), so that no plan promises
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
/// not a container larger than the platform can run.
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
    private const string NoCustomDomains = "Not available yet: every deployment gets https://<name>.awid.tech.";

    public static readonly IReadOnlyList<PlanDefinition> All =
    [
        new(Free, "Free", "Learning, experiments and small personal apps",
            [new PlanPrice(ChargeCurrency, 0)],
            new DeployLimits(MaxDeployments: 2, MaxMemoryMb: 256, MaxCpuCores: 0.5, MaxDiskMb: 512),
            new PlanPolicies("Documentation and community", LogsPolicy, "Fair use, not metered; abusive traffic is suspended.", BuildsPolicy, NoCustomDomains),
            Paid: false),
        new(Starter, "Starter", "Personal projects and small applications",
            [new PlanPrice(ChargeCurrency, 500)],
            new DeployLimits(MaxDeployments: 3, MaxMemoryMb: 512, MaxCpuCores: 0.5, MaxDiskMb: 1024),
            new PlanPolicies("Email support, best effort", LogsPolicy, "Fair use, not metered.", BuildsPolicy, NoCustomDomains),
            Paid: true),
        new(Pro, "Pro", "Serious projects and small businesses",
            [new PlanPrice(ChargeCurrency, 1500)],
            new DeployLimits(MaxDeployments: 6, MaxMemoryMb: 512, MaxCpuCores: 1.0, MaxDiskMb: 2048),
            new PlanPolicies("Email support, answer within 2 business days", LogsPolicy, "Fair use, not metered.", BuildsPolicy, NoCustomDomains),
            Paid: true),
        new(Business, "Business", "Growing applications and professional workloads",
            [new PlanPrice(ChargeCurrency, 2900)],
            new DeployLimits(MaxDeployments: 15, MaxMemoryMb: 512, MaxCpuCores: 1.0, MaxDiskMb: 2048),
            new PlanPolicies("Priority email support, answer within 1 business day", LogsPolicy, "Fair use, not metered.", BuildsPolicy, NoCustomDomains),
            Paid: true),
    ];

    public static PlanDefinition? Find(string? id) => id is null ? null : All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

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
