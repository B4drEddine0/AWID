namespace Awid.Deploy.Data;

/// <summary>
/// A user's claim of one of their own host names (a custom domain) for one of their deployments.
///
/// LIFE CYCLE. <see cref="CustomDomainStatuses.Pending"/> (claimed; the TXT record proves nothing yet) -> <see cref="CustomDomainStatuses.Verified"/> (the TXT record
/// with THIS claim's token was found: the user controls the name's DNS) -> <see cref="CustomDomainStatuses.Active"/> (the name also resolves only to AWID's addresses,
/// so it was put on the deployment's route and Caddy obtains its certificate). Removal, expiry or the deployment's deletion sets <see cref="RemovedAt"/>; a removed
/// row is history and frees the name.
///
/// SERVING. A verified name is served (<see cref="CustomDomainStatuses.Active"/>) only while it also points to AWID, its ownership record has not been missing for a
/// day (<see cref="OwnershipLostSince"/>) and it is not <see cref="Suspension">suspended</see> by the plan or by its owner. Otherwise it is
/// <see cref="CustomDomainStatuses.Suspended"/> (or still <see cref="CustomDomainStatuses.Verified"/> while its routing record is missing): kept, with all its
/// settings, and served again as soon as the reason goes away.
///
/// OWNERSHIP. At most one claim per name may be verified at a time (a unique index), whoever made it. Pending claims never block anyone: the first to prove
/// ownership wins, so nobody can squat a name by claiming it first. Each claim has its own token, so a TXT record left behind by an earlier owner never verifies a
/// later claim.
/// </summary>
public sealed class CustomDomain
{
    public Guid Id { get; set; }
    public required string DeploymentId { get; set; }
    public Guid UserId { get; set; }

    /// <summary>Normalised (<see cref="Awid.Runtime.CustomHostname"/>): ASCII, lower case, no trailing dot.</summary>
    public required string Hostname { get; set; }

    /// <summary>The value the TXT record must hold (<see cref="CustomDomainRules.TxtValue"/>). A random secret per claim; shown to its owner only.</summary>
    public required string VerificationToken { get; set; }

    public string Status { get; set; } = CustomDomainStatuses.Pending;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? VerifiedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? RemovedAt { get; set; }
    public string? RemovedReason { get; set; }

    /// <summary>When the DNS was last checked, and what the last check found wrong (a sentence for the user; null when nothing was wrong).</summary>
    public DateTimeOffset? LastCheckedAt { get; set; }
    public string? LastError { get; set; }

    /// <summary>When the TXT record (ownership) and the routing records were last seen correct; the monitor deactivates a name once these are too old.</summary>
    public DateTimeOffset? OwnershipConfirmedAt { get; set; }
    public DateTimeOffset? RoutingConfirmedAt { get; set; }

    /// <summary>
    /// When a check FIRST found, conclusively, that the ownership TXT record is gone (null: present, or never conclusively missing). An inconclusive lookup never sets or
    /// clears it. After <see cref="CustomDomainOptions.OwnershipUnrouteAfter"/> the name is taken off the route; after <see cref="CustomDomainOptions.OwnershipReleaseAfter"/>
    /// the claim is released. Cleared when the record is found again.
    /// </summary>
    public DateTimeOffset? OwnershipLostSince { get; set; }

    /// <summary>Why the name is not served although it could be (<see cref="CustomDomainSuspensions"/>); null: not suspended.</summary>
    public string? Suspension { get; set; }
    public DateTimeOffset? SuspendedAt { get; set; }

    /// <summary>What Caddy serves for the name: none, pending, issued, expiring, invalid or unreachable (<see cref="Awid.Runtime.CertificateProbe"/>).</summary>
    public string CertificateStatus { get; set; } = CustomDomainCertificates.None;
    public DateTimeOffset? CertificateNotAfter { get; set; }
    public DateTimeOffset? CertificateCheckedAt { get; set; }
    public string? CertificateDetail { get; set; }
}

public static class CustomDomainStatuses
{
    public const string Pending = "pending_verification";
    public const string Verified = "verified";
    public const string Active = "active";
    /// <summary>Verified, but not served: suspended by the plan or its owner, or its ownership record has been missing for too long.</summary>
    public const string Suspended = "suspended";
}

/// <summary>Why a domain is suspended (<see cref="CustomDomain.Suspension"/>), and the derived reason <see cref="OwnershipLost"/>.</summary>
public static class CustomDomainSuspensions
{
    /// <summary>The plan allows fewer custom domains than the account has: the newest ones beyond the allowance (or those the owner chose) are suspended.</summary>
    public const string PlanLimit = "plan_limit";
    /// <summary>The account has no Deploy plan any more (the subscription lapsed) or is suspended: every custom domain is suspended.</summary>
    public const string PlanLapsed = "plan_lapsed";
    /// <summary>The owner suspended it (for example to keep another one active after a downgrade). Never resumed automatically.</summary>
    public const string Owner = "owner";
    /// <summary>Not stored in <see cref="CustomDomain.Suspension"/>: the ownership TXT record has been missing for too long (<see cref="CustomDomain.OwnershipLostSince"/>).</summary>
    public const string OwnershipLost = "ownership_lost";

    /// <summary>A suspension the plan decided, which the plan lifts again (an upgrade or a renewal).</summary>
    public static bool ByPlan(string? suspension) => suspension is PlanLimit or PlanLapsed;
}

public static class CustomDomainCertificates
{
    public const string None = "none";
    public const string Pending = "pending";
    public const string Issued = "issued";
    public const string Expiring = "expiring";
    public const string Invalid = "invalid";
    public const string Unreachable = "unreachable";

    /// <summary>
    /// HTTPS works for visitors: the last probe found a trusted certificate (issued, or issued and due for renewal) AND that certificate has not ended since. A stored
    /// "issued" whose end date has passed (renewal failed and nothing was probed since) is never ready.
    /// </summary>
    public static bool Ready(string status, DateTimeOffset? notAfter, DateTimeOffset now) => status is Issued or Expiring && notAfter is { } end && end > now;
}

/// <summary>What a claim did (<see cref="IDomainRepository.TryClaimAsync"/>).</summary>
public enum DomainClaimOutcome
{
    Claimed,
    /// <summary>The user already has as many domains (any state, not removed) as the plan allows.</summary>
    LimitReached,
    /// <summary>The user already has an open claim of this name.</summary>
    AlreadyClaimedByYou,
    /// <summary>Another account (or another of this user's claims) has VERIFIED this name.</summary>
    VerifiedElsewhere,
}

/// <summary>The rules both repositories apply, so the database and the in-memory one used by the tests decide the same.</summary>
public static class CustomDomainRules
{
    /// <summary>The DNS name of the ownership TXT record.</summary>
    public static string TxtName(string hostname) => $"_awid-challenge.{hostname}";

    /// <summary>The ownership TXT record's value for a claim.</summary>
    public static string TxtValue(string token) => $"awid-domain-verification={token}";

    /// <summary>A new random token: 32 bytes (256 bits) from the operating system's CSPRNG, as 52 lower-case base32 characters (safe in any DNS TXT record).</summary>
    public static string NewToken()
    {
        const string Alphabet = "abcdefghijklmnopqrstuvwxyz234567";
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var chars = new System.Text.StringBuilder(52);
        int buffer = 0, bits = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b; bits += 8;
            while (bits >= 5) { chars.Append(Alphabet[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) chars.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return chars.ToString();
    }

    /// <summary>Not removed.</summary>
    public static bool IsOpen(CustomDomain d) => d.RemovedAt is null;

    /// <summary>
    /// What a plan's allowance changes among a user's open claims (both repositories apply exactly this). Claims its owner suspended are left alone and use no place.
    /// The others keep or get a place in this order: those not suspended now first (so a downgrade suspends the newest, and an upgrade never reshuffles), served ones
    /// before verified ones before unverified ones, then oldest first. The first <paramref name="max"/> are unsuspended; the rest are suspended with <paramref name="reason"/>
    /// (a plan's earlier reason is replaced by the current one).
    /// </summary>
    public static List<SuspensionChange> AllowanceChanges(IEnumerable<CustomDomain> open, int max, string reason)
    {
        var ranked = open.Where(d => d.RemovedAt is null && d.Suspension != CustomDomainSuspensions.Owner)
            .OrderBy(d => d.Suspension is null ? 0 : 1)
            .ThenBy(d => d.Status == CustomDomainStatuses.Active ? 0 : d.VerifiedAt is not null ? 1 : 2)
            .ThenBy(d => d.CreatedAt).ThenBy(d => d.Id)
            .ToList();
        var changes = new List<SuspensionChange>();
        for (var i = 0; i < ranked.Count; i++)
        {
            var d = ranked[i];
            var target = i < Math.Max(0, max) ? null : reason;
            if (d.Suspension != target) changes.Add(new SuspensionChange(d.Id, d.DeploymentId, d.Hostname, d.Suspension, target));
        }
        return changes;
    }

    /// <summary>The longest text each column holds (the migration's lengths).</summary>
    public const int MaxLastError = 1024, MaxCertificateDetail = 512, MaxRemovedReason = 256;

    /// <summary>A text cut to <paramref name="max"/> characters (ending in "..."), so a long DNS answer or error can never make a save fail.</summary>
    public static string? Bound(string? text, int max) => text is null || text.Length <= max ? text : string.Concat(text.AsSpan(0, max - 3), "...");
}
