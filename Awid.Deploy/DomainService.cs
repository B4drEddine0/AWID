using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>A custom domain as its owner sees it (API, dashboard, CLI). Includes the verification value: it is shown to the owner only.</summary>
public sealed record DomainView
{
    public required Guid Id { get; init; }
    public required string DeploymentId { get; init; }
    public required string Hostname { get; init; }
    /// <summary>pending_verification, verified, active or suspended.</summary>
    public required string Status { get; init; }
    /// <summary>
    /// Why the domain is not served although it could be: plan_limit, plan_lapsed, owner or ownership_lost (<see cref="CustomDomainSuspensions"/>); null when it is not
    /// suspended. A pending claim can be suspended too (it is then not served once verified).
    /// </summary>
    public string? Suspension { get; init; }
    /// <summary>What the suspension means and what to do; null when not suspended.</summary>
    public string? SuspensionDetail { get; init; }
    /// <summary>True: a zone apex (needs A records); false: a subdomain (a CNAME); null: DNS could not tell yet.</summary>
    public bool? Apex { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? VerifiedAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
    public DateTimeOffset? LastCheckedAt { get; init; }
    /// <summary>Since when the ownership TXT record has been missing (null: present).</summary>
    public DateTimeOffset? OwnershipLostSince { get; init; }
    /// <summary>What is wrong now and what to do; null when nothing is.</summary>
    public string? Problem { get; init; }
    public required string CertificateStatus { get; init; }
    public DateTimeOffset? CertificateNotAfter { get; init; }
    public DateTimeOffset? CertificateCheckedAt { get; init; }
    public string? CertificateDetail { get; init; }
    /// <summary>True only when the name is served AND a trusted, unexpired certificate is served: the only state in which <see cref="Url"/> is given.</summary>
    public required bool HttpsReady { get; init; }
    public string? Url { get; init; }
    public required IReadOnlyList<DnsInstruction> Records { get; init; }
}

/// <summary>Whether a user's plan could be applied to their custom domains (<see cref="DomainService.EnforcePlanAsync"/>).</summary>
public enum PlanCheck
{
    /// <summary>The plan was read and applied: domains beyond it are suspended, domains it allows again are resumed.</summary>
    Applied,
    /// <summary>The plan could not be read (the Core did not answer). Nothing was changed, and nothing may be newly activated.</summary>
    Unknown,
}

/// <summary>
/// One lock per deployment for everything that changes its custom domains or sends them to the Runtime Manager (checks, activation, removal, suspension, the plan,
/// an operator's release, the monitor). Each holder re-reads the claim inside the lock and computes the list it sends from the database inside the lock, so two
/// changes can never interleave and the Runtime Manager always ends with the database's current list. The Deploy API runs as one process (one host service).
/// </summary>
public sealed class DomainLocks
{
    private readonly KeyedLocks _locks = new();
    public Task<IDisposable> LockAsync(string deploymentId, CancellationToken ct) => _locks.LockAsync(KeyedLocks.DeploymentKey(deploymentId), ct);
}

/// <summary>
/// Custom domains: claim, verify (DNS ownership), activate (DNS routing; the name goes on the deployment's route and Caddy obtains its certificate), suspend (the
/// plan, its owner, or a missing ownership record), resume, and remove or release. Every decision is made here from server-side DNS lookups and the plan the Core
/// reports; nothing a client reports is trusted. The Runtime Manager always receives a deployment's WHOLE list of active names, so a removal or a suspension can
/// never leave a name behind on a route.
/// </summary>
public sealed class DomainService(
    IDomainRepository domains, IDeploymentRepository deployments, DomainChecks checks, IRuntimeClient runtime, DeploymentHistory history, CoreApiClient coreApi,
    DomainLocks locks, IOptions<DeployOptions> options, TimeProvider time, ILogger<DomainService> logger)
{
    private CustomDomainOptions O => options.Value.CustomDomains;

    /// <summary>The domains of AWID itself: nothing under them can be claimed.</summary>
    public IReadOnlyList<string> ReservedSuffixes => [options.Value.PublicDomain, .. O.ReservedSuffixes];

    public (string? Hostname, string? Problem) Normalize(string? input) => CustomHostname.Normalize(input, ReservedSuffixes);

    /// <summary>Claims a name for a deployment. The caller has checked the owner, the deployment and that the plan allows custom domains at all.</summary>
    public async Task<(DomainClaimOutcome Outcome, CustomDomain? Domain)> AddAsync(Deployment deployment, string hostname, int maxDomains, CancellationToken ct)
    {
        var claim = new CustomDomain
        {
            Id = Guid.CreateVersion7(), DeploymentId = deployment.DeploymentId, UserId = deployment.UserId, Hostname = hostname,
            VerificationToken = CustomDomainRules.NewToken(), Status = CustomDomainStatuses.Pending, CreatedAt = time.GetUtcNow(),
        };
        var outcome = await domains.TryClaimAsync(claim, maxDomains, ct);
        if (outcome != DomainClaimOutcome.Claimed) return (outcome, null);
        await history.RecordAsync(deployment, DeploymentEventTypes.DomainAdded, DeploymentActors.Owner, $"Custom domain {hostname} added; waiting for its DNS records.");
        return (outcome, claim);
    }

    /// <summary>True when the ownership record has been missing for long enough that the name must not be served (it stays reserved for a while).</summary>
    public bool OwnershipUnrouted(CustomDomain d, DateTimeOffset now) => d.OwnershipLostSince is { } since && now - since >= O.OwnershipUnrouteAfter;

    /// <summary>
    /// Checks a claim's DNS now and moves it on (see <see cref="CheckLockedAsync"/>). <paramref name="mayActivate"/> false: the plan could not be read, so a name that
    /// is not served yet is not activated now (one that is served stays served). Returns the claim as it is now (null: it is gone or was released).
    /// </summary>
    public async Task<CustomDomain?> CheckAsync(Guid id, Deployment deployment, string actor, bool mayActivate, CancellationToken ct)
    {
        using var held = await locks.LockAsync(deployment.DeploymentId, ct);
        var d = await domains.GetAsync(id, ct);
        if (d is null || d.RemovedAt is not null || d.DeploymentId != deployment.DeploymentId) return null;
        return await CheckLockedAsync(d, deployment, actor, mayActivate, ct);
    }

    /// <summary>
    /// The decisions, in order. OWNERSHIP: a pending claim is verified when the TXT record holds this claim's value (and nobody else verified the name); for a verified
    /// claim, a conclusively missing record starts <see cref="CustomDomain.OwnershipLostSince"/> (an inconclusive lookup changes nothing), and the claim is released
    /// after <see cref="CustomDomainOptions.OwnershipReleaseAfter"/>. ROUTING and SERVING: the name is served only while it is not suspended (plan, owner), its
    /// ownership record has not been missing for <see cref="CustomDomainOptions.OwnershipUnrouteAfter"/>, and it points only to AWID (a served name may keep failing
    /// that for <see cref="CustomDomainOptions.LostGrace"/>). The caller holds the deployment's lock.
    /// </summary>
    private async Task<CustomDomain?> CheckLockedAsync(CustomDomain d, Deployment deployment, string actor, bool mayActivate, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        d.LastCheckedAt = now;

        // 1. Ownership.
        var ownership = await checks.OwnershipAsync(d, ct);
        if (d.VerifiedAt is null)
        {
            if (!ownership.Ok)
            {
                d.LastError = ownership.Problem;
                await domains.SaveStateAsync(d, ct);
                return d;
            }
            if (!await domains.TryMarkVerifiedAsync(d.Id, now, ct))
            {
                d.LastError = "This domain is already connected to another AWID deployment. Remove it there first; if that is not your account, contact support.";
                await domains.SaveStateAsync(d, ct);
                return d;
            }
            d = (await domains.GetAsync(d.Id, ct))!;
            d.LastCheckedAt = now;
            await history.RecordAsync(deployment, DeploymentEventTypes.DomainVerified, actor, $"Ownership of {d.Hostname} verified.");
        }
        else if (ownership.Ok)
        {
            if (d.OwnershipLostSince is not null)
            {
                var wasUnrouted = OwnershipUnrouted(d, now);
                d.OwnershipLostSince = null;
                await history.RecordAsync(deployment, wasUnrouted ? DeploymentEventTypes.DomainResumed : DeploymentEventTypes.DomainVerified, actor,
                    $"The ownership TXT record of {d.Hostname} was found again{(wasUnrouted ? "; it can be served again" : "")}.");
            }
            d.OwnershipConfirmedAt = now;
        }
        else if (ownership.Conclusive)
        {
            d.OwnershipLostSince ??= now;
            if (now - d.OwnershipLostSince.Value >= O.OwnershipReleaseAfter)
            {
                // Gone for days: the name may have changed hands. Released, so its new owner can claim it (the route lost it a while ago already).
                await domains.RemoveAsync(d.Id, "ownership TXT record missing", now, ct);
                await PushLockedAsync(deployment.DeploymentId, ct);
                await history.RecordAsync(deployment, DeploymentEventTypes.DomainRemoved, DeploymentActors.System,
                    $"Custom domain {d.Hostname} released: its ownership TXT record has been missing since {d.OwnershipLostSince.Value:yyyy-MM-dd HH:mm} UTC.");
                return null;
            }
        }
        // An inconclusive lookup (a resolver failure): neither loss nor proof. OwnershipLostSince stays as it was.

        // 2. Routing.
        var routing = await checks.RoutingAsync(d.Hostname, deployment.CurrentSubdomain, ct);
        if (routing.Ok) d.RoutingConfirmedAt = now;

        // Taken off (or kept off) for its missing ownership record only on a CONCLUSIVE answer: with a resolver failure now, the name keeps the state it has.
        var unrouted = ownership.Conclusive
            ? OwnershipUnrouted(d, now)
            : d.Status == CustomDomainStatuses.Suspended && d.Suspension is null && d.OwnershipLostSince is not null;
        var routingLostTooLong = d.Status == CustomDomainStatuses.Active && !routing.Ok && routing.Conclusive
            && now - (d.RoutingConfirmedAt ?? d.ActivatedAt ?? now) > O.LostGrace;
        var target = d.Suspension is not null || unrouted ? CustomDomainStatuses.Suspended
            : d.Status == CustomDomainStatuses.Active ? (routingLostTooLong ? CustomDomainStatuses.Verified : CustomDomainStatuses.Active)
            : routing.Ok && mayActivate ? CustomDomainStatuses.Active : CustomDomainStatuses.Verified;

        d.LastError = d.OwnershipLostSince is { } since ? OwnershipLostText(d, since)
            : !routing.Ok ? routing.Problem
            : !ownership.Ok ? ownership.Problem
            : null;
        return await MoveLockedAsync(d, deployment, target, actor, ct);
    }

    private string OwnershipLostText(CustomDomain d, DateTimeOffset since)
    {
        var name = CustomDomainRules.TxtName(d.Hostname);
        var stop = since + O.OwnershipUnrouteAfter;
        var release = since + O.OwnershipReleaseAfter;
        return time.GetUtcNow() >= stop
            ? $"{d.Hostname} is no longer served: its ownership TXT record {name} has been missing since {since:yyyy-MM-dd HH:mm} UTC. Restore it before {release:yyyy-MM-dd HH:mm} UTC, or the domain is released."
            : $"The ownership TXT record {name} has been missing since {since:yyyy-MM-dd HH:mm} UTC. Restore it: otherwise {d.Hostname} stops being served at {stop:yyyy-MM-dd HH:mm} UTC and is released at {release:yyyy-MM-dd HH:mm} UTC.";
    }

    /// <summary>Moves a verified claim to <paramref name="target"/>: takes it off or puts it on the route (the whole list is sent) and records what happened.</summary>
    private async Task<CustomDomain> MoveLockedAsync(CustomDomain d, Deployment deployment, string target, string actor, CancellationToken ct)
    {
        var before = d.Status;
        if (target == before)
        {
            await domains.SaveStateAsync(d, ct);
            return d;
        }
        if (target == CustomDomainStatuses.Active) return await ActivateLockedAsync(d, deployment, actor, resumed: before == CustomDomainStatuses.Suspended, ct);

        var wasServed = before == CustomDomainStatuses.Active;
        d.Status = target;
        if (wasServed)
        {
            d.ActivatedAt = null;
            ResetCertificate(d);
        }
        await domains.SaveStateAsync(d, ct);
        if (wasServed) await PushLockedAsync(deployment.DeploymentId, ct);

        if (target == CustomDomainStatuses.Suspended)
        {
            var reason = d.Suspension ?? CustomDomainSuspensions.OwnershipLost;
            await history.RecordAsync(deployment, DeploymentEventTypes.DomainSuspended, ActorFor(reason, actor), $"Custom domain {d.Hostname} suspended: {SuspensionText(reason)}");
        }
        else if (before == CustomDomainStatuses.Suspended)
        {
            await history.RecordAsync(deployment, DeploymentEventTypes.DomainResumed, actor, $"Custom domain {d.Hostname} resumed; it is served again once it points to AWID.");
        }
        else if (wasServed)
        {
            await history.RecordAsync(deployment, DeploymentEventTypes.DomainDeactivated, DeploymentActors.System,
                $"Custom domain {d.Hostname} taken off the deployment: it has not pointed to AWID for more than {O.LostGrace.TotalDays:0} days.");
        }
        return d;
    }

    private static string ActorFor(string reason, string actor) => reason == CustomDomainSuspensions.Owner ? DeploymentActors.Owner : reason is CustomDomainSuspensions.OwnershipLost ? DeploymentActors.System : actor;

    private async Task<CustomDomain> ActivateLockedAsync(CustomDomain d, Deployment deployment, string actor, bool resumed, CancellationToken ct)
    {
        var before = d.Status;
        d.Status = CustomDomainStatuses.Active;
        d.ActivatedAt = time.GetUtcNow();
        d.CertificateStatus = CustomDomainCertificates.Pending;
        d.CertificateNotAfter = null;
        d.CertificateDetail = "The certificate is being obtained; this usually takes under a minute.";
        await domains.SaveStateAsync(d, ct);
        try
        {
            await runtime.SetHostnamesAsync(deployment.DeploymentId, await ActiveHostnamesAsync(deployment.DeploymentId, ct), ct);
        }
        catch (RuntimeException ex)
        {
            // Not routed: back to where it was, and say why (409: the name is still on another deployment's route, which the Runtime refuses).
            d.Status = before == CustomDomainStatuses.Suspended ? CustomDomainStatuses.Verified : before;
            d.ActivatedAt = null;
            ResetCertificate(d);
            d.LastError = ex.StatusCode == System.Net.HttpStatusCode.Conflict
                ? "This name is still being released from another deployment. Try again in a few minutes."
                : "The domain could not be connected right now; it is retried automatically.";
            await domains.SaveStateAsync(d, ct);
            logger.LogWarning(ex, "Activating custom domain {Hostname} of {DeploymentId} failed", d.Hostname, deployment.DeploymentId);
            return d;
        }
        await history.RecordAsync(deployment, DeploymentEventTypes.DomainActivated, actor,
            $"Custom domain {d.Hostname} {(resumed ? "served again" : "connected")}; its HTTPS certificate is being obtained.");
        return d;
    }

    /// <summary>Removes a claim and takes the name off the deployment's route at once (and again on every monitor run, until the Runtime Manager confirms).</summary>
    public async Task RemoveAsync(Guid id, Deployment deployment, string actor, CancellationToken ct)
    {
        using var held = await locks.LockAsync(deployment.DeploymentId, ct);
        var d = await domains.GetAsync(id, ct);
        if (d is null || !await domains.RemoveAsync(id, "removed by its owner", time.GetUtcNow(), ct)) return;
        await PushLockedAsync(deployment.DeploymentId, ct);
        await history.RecordAsync(deployment, DeploymentEventTypes.DomainRemoved, actor, $"Custom domain {d.Hostname} removed.");
    }

    /// <summary>
    /// An operator releases a claim (for example a domain whose new owner cannot claim it): the claim is removed whatever its state, the deployment's list is sent at
    /// once (and again by the monitor until the Runtime Manager confirms), and the owner's history records it. Returns the released claim (null: none open) and
    /// whether the Runtime Manager confirmed the new list now.
    /// </summary>
    public async Task<(CustomDomain? Released, bool RouteUpdated)> ReleaseAsync(Guid id, CancellationToken ct)
    {
        var d = await domains.GetAsync(id, ct);
        if (d is null || d.RemovedAt is not null) return (null, false);
        using var held = await locks.LockAsync(d.DeploymentId, ct);
        if (!await domains.RemoveAsync(id, "released by an administrator", time.GetUtcNow(), ct)) return (null, false);
        var pushed = await PushLockedAsync(d.DeploymentId, ct);
        var deployment = await deployments.GetAsync(d.DeploymentId, ct);
        if (deployment is not null)
            await history.RecordAsync(deployment, DeploymentEventTypes.DomainRemoved, DeploymentActors.Admin,
                $"Custom domain {d.Hostname} released by an administrator; it is no longer served by this deployment.");
        return (d, pushed);
    }

    /// <summary>The owner suspends a domain (it stops being served at once; everything about it is kept). Returns it as it is now (null: not found).</summary>
    public async Task<CustomDomain?> SuspendAsync(Guid id, Deployment deployment, CancellationToken ct)
    {
        using var held = await locks.LockAsync(deployment.DeploymentId, ct);
        if (!await domains.SuspendByOwnerAsync(id, time.GetUtcNow(), ct)) return null;
        var d = (await domains.GetAsync(id, ct))!;
        if (d.VerifiedAt is null || d.Status == CustomDomainStatuses.Suspended)
        {
            await history.RecordAsync(deployment, DeploymentEventTypes.DomainSuspended, DeploymentActors.Owner, $"Custom domain {d.Hostname} suspended: {SuspensionText(CustomDomainSuspensions.Owner)}");
            return d;
        }
        return await MoveLockedAsync(d, deployment, CustomDomainStatuses.Suspended, DeploymentActors.Owner, ct);
    }

    /// <summary>
    /// The owner resumes a suspended domain, if fewer than <paramref name="max"/> of their domains are in use (not suspended); it is then checked at once and served
    /// when its DNS is right.
    /// </summary>
    public async Task<(ResumeOutcome Outcome, CustomDomain? Domain)> ResumeAsync(Guid id, Deployment deployment, int max, CancellationToken ct)
    {
        using var held = await locks.LockAsync(deployment.DeploymentId, ct);
        var outcome = await domains.TryResumeAsync(id, max, ct);
        var d = await domains.GetAsync(id, ct);
        if (outcome != ResumeOutcome.Resumed || d is null) return (outcome, d);
        if (d.VerifiedAt is null)
        {
            await history.RecordAsync(deployment, DeploymentEventTypes.DomainResumed, DeploymentActors.Owner, $"Custom domain {d.Hostname} resumed.");
            return (outcome, d);
        }
        return (outcome, await CheckLockedAsync(d, deployment, DeploymentActors.Owner, mayActivate: true, ct));
    }

    /// <summary>
    /// Applies the user's CURRENT plan to their custom domains: beyond the allowance they are suspended (the newest first; the owner's own choices are respected),
    /// within it they are resumed and checked; with no plan at all (a lapsed subscription, a suspended account) every one is suspended. The deployments and their
    /// AWID addresses are never touched. When the plan cannot be read nothing changes (<see cref="PlanCheck.Unknown"/>).
    /// </summary>
    public async Task<PlanCheck> EnforcePlanAsync(Guid userId, CancellationToken ct)
    {
        DeployEntitlements? entitlements;
        try { (entitlements, _) = await coreApi.GetEntitlementsWithAccessAsync(userId, ct); }
        catch (Exception ex) when (ex is CoreApiException or HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning(ex, "The plan of user {UserId} could not be read; their custom domains are left as they are", userId);
            return PlanCheck.Unknown;
        }

        var (max, reason) = entitlements is { } e ? (e.CustomDomainLimit, CustomDomainSuspensions.PlanLimit) : (0, CustomDomainSuspensions.PlanLapsed);
        var changes = await domains.ApplyAllowanceAsync(userId, max, reason, time.GetUtcNow(), ct);
        foreach (var group in changes.GroupBy(c => c.DeploymentId))
        {
            var deployment = await deployments.GetAsync(group.Key, ct);
            if (deployment is null || deployment.StoppedAt is not null) continue;
            using var held = await locks.LockAsync(deployment.DeploymentId, ct);
            foreach (var change in group)
            {
                var d = await domains.GetAsync(change.Id, ct);
                if (d is null || d.RemovedAt is not null) continue;
                if (change.After is not null)
                {
                    if (d.VerifiedAt is not null && d.Status != CustomDomainStatuses.Suspended) await MoveLockedAsync(d, deployment, CustomDomainStatuses.Suspended, DeploymentActors.System, ct);
                    else if (change.Before is null)
                        await history.RecordAsync(deployment, DeploymentEventTypes.DomainSuspended, DeploymentActors.System, $"Custom domain {d.Hostname} suspended: {SuspensionText(change.After)}");
                }
                else if (d.VerifiedAt is null)
                {
                    await history.RecordAsync(deployment, DeploymentEventTypes.DomainResumed, DeploymentActors.System, $"Custom domain {d.Hostname} resumed: the plan allows it again.");
                }
                else
                {
                    await CheckLockedAsync(d, deployment, DeploymentActors.System, mayActivate: true, ct);
                }
            }
        }
        return PlanCheck.Applied;
    }

    /// <summary>What a suspension means, for the owner.</summary>
    public static string SuspensionText(string suspension) => suspension switch
    {
        CustomDomainSuspensions.PlanLimit => "your plan includes fewer custom domains than you have. It is kept with all its settings; suspend another domain and resume this one, or move to a larger plan.",
        CustomDomainSuspensions.PlanLapsed => "your account has no active Deploy plan. It is kept with all its settings and served again when your plan is renewed; your deployment keeps its AWID address.",
        CustomDomainSuspensions.Owner => "suspended by you. It is kept with all its settings; resume it to serve it again.",
        CustomDomainSuspensions.OwnershipLost => "its ownership TXT record is missing. It is served again as soon as the record is back, unless it is released first.",
        _ => "it is not served for now.",
    };

    private async Task<IReadOnlyList<string>> ActiveHostnamesAsync(string deploymentId, CancellationToken ct) =>
        (await domains.ListForDeploymentAsync(deploymentId, ct)).Where(x => x.Status == CustomDomainStatuses.Active).Select(x => x.Hostname).ToList();

    /// <summary>
    /// After a start: a restart of the Runtime Manager in the meantime would have forgotten the deployment's custom names, so its route could have come back with only
    /// &lt;name&gt;.awid.tech. Sends the active names again at once instead of waiting for the monitor's next pass. Nothing is sent when the feature is off or the deployment
    /// has no active name.
    /// </summary>
    public async Task RestoreAfterStartAsync(string deploymentId, CancellationToken ct)
    {
        if (!O.Available) return;
        if ((await ActiveHostnamesAsync(deploymentId, ct)).Count == 0) return;
        await PushAsync(deploymentId, ct);
    }

    /// <summary>Sends a deployment's current list of active names to the Runtime Manager (which also renews its lease on them). False when that failed (the monitor retries).</summary>
    public async Task<bool> PushAsync(string deploymentId, CancellationToken ct)
    {
        using var held = await locks.LockAsync(deploymentId, ct);
        return await PushLockedAsync(deploymentId, ct);
    }

    private async Task<bool> PushLockedAsync(string deploymentId, CancellationToken ct)
    {
        try
        {
            await runtime.SetHostnamesAsync(deploymentId, await ActiveHostnamesAsync(deploymentId, ct), ct);
            return true;
        }
        catch (Exception ex) when (ex is RuntimeException or HttpRequestException)
        {
            logger.LogWarning(ex, "The custom host names of {DeploymentId} could not be sent to the Runtime Manager; retried by the monitor", deploymentId);
            return false;
        }
    }

    /// <summary>Asks the Runtime Manager what Caddy serves for an active name (a real TLS handshake) and records it. Under the deployment's lock, on a fresh read.</summary>
    public async Task RefreshCertificateAsync(Guid id, string deploymentId, CancellationToken ct)
    {
        using var held = await locks.LockAsync(deploymentId, ct);
        var d = await domains.GetAsync(id, ct);
        if (d is null || d.RemovedAt is not null || d.Status != CustomDomainStatuses.Active) return;
        var now = time.GetUtcNow();
        d.CertificateCheckedAt = now;
        try
        {
            var result = await runtime.GetCertificateAsync(d.Hostname, ct);
            if (result is null)
            {
                d.CertificateStatus = CustomDomainCertificates.None;
                d.CertificateNotAfter = null;
                d.CertificateDetail = "The deployment is not running; the certificate is obtained once it runs.";
            }
            else
            {
                d.CertificateStatus = result.Status;
                d.CertificateNotAfter = result.NotAfter;
                d.CertificateDetail = result.Status == CustomDomainCertificates.Pending && d.ActivatedAt is { } at && now - at > TimeSpan.FromMinutes(30)
                    ? "No certificate after 30 minutes. Check that the name still points only to AWID and that no CAA record forbids Let's Encrypt; it keeps being retried "
                      + "(the certificate authority limits failed attempts, so retries slow down)."
                    : result.Detail;
            }
        }
        catch (Exception ex) when (ex is RuntimeException or HttpRequestException)
        {
            d.CertificateDetail = "The certificate status could not be read right now.";
        }
        await domains.SaveStateAsync(d, ct);
    }

    /// <summary>When the certificate of an active name should be probed again: soon while it is not ready or ends within a week, otherwise at the regular interval.</summary>
    public bool CertificateDue(CustomDomain d, DateTimeOffset now)
    {
        if (d.CertificateCheckedAt is not { } checkedAt) return true;
        var settled = CustomDomainCertificates.Ready(d.CertificateStatus, d.CertificateNotAfter, now) && d.CertificateNotAfter!.Value - now > TimeSpan.FromDays(7);
        return now - checkedAt >= (settled ? O.ActiveRecheckInterval : O.CertificateRecheckInterval);
    }

    private static void ResetCertificate(CustomDomain d)
    {
        d.CertificateStatus = CustomDomainCertificates.None;
        d.CertificateNotAfter = null;
        d.CertificateDetail = null;
    }

    public async Task<DomainView> ViewAsync(CustomDomain d, Deployment deployment, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var apex = await checks.IsApexAsync(d.Hostname, ct);
        var ready = d.Status == CustomDomainStatuses.Active && CustomDomainCertificates.Ready(d.CertificateStatus, d.CertificateNotAfter, now);
        var suspension = d.Suspension ?? (d.Status == CustomDomainStatuses.Suspended ? CustomDomainSuspensions.OwnershipLost : null);
        var expired = d.Status == CustomDomainStatuses.Active && d.CertificateNotAfter is { } end && end <= now;
        return new DomainView
        {
            Id = d.Id, DeploymentId = d.DeploymentId, Hostname = d.Hostname, Status = d.Status, Suspension = suspension,
            SuspensionDetail = suspension is null ? null : SuspensionText(suspension), Apex = apex, CreatedAt = d.CreatedAt, VerifiedAt = d.VerifiedAt,
            ActivatedAt = d.ActivatedAt, LastCheckedAt = d.LastCheckedAt, OwnershipLostSince = d.OwnershipLostSince, Problem = d.LastError,
            CertificateStatus = expired ? CustomDomainCertificates.Invalid : d.CertificateStatus,
            CertificateNotAfter = d.CertificateNotAfter, CertificateCheckedAt = d.CertificateCheckedAt,
            CertificateDetail = expired ? "The certificate has expired and was not renewed; a browser rejects it. Renewal is being retried." : d.CertificateDetail,
            HttpsReady = ready, Url = ready ? $"https://{d.Hostname}" : null,
            Records = checks.Instructions(d, deployment.CurrentSubdomain, apex),
        };
    }
}
