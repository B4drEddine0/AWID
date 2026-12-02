using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Awid.Deploy.Data;

/// <summary>A domain whose suspension an allowance change altered: before and after (null: not suspended).</summary>
public sealed record SuspensionChange(Guid Id, string DeploymentId, string Hostname, string? Before, string? After);

/// <summary>What an owner's resume did (<see cref="IDomainRepository.TryResumeAsync"/>).</summary>
public enum ResumeOutcome
{
    Resumed,
    /// <summary>It was not suspended: nothing to do.</summary>
    NotSuspended,
    /// <summary>As many domains as the plan allows are already in use (not suspended).</summary>
    LimitReached,
    NotFound,
}

/// <summary>Custom domain claims (see <see cref="CustomDomain"/>).</summary>
public interface IDomainRepository
{
    Task<CustomDomain?> GetAsync(Guid id, CancellationToken ct);

    /// <summary>The open (not removed) claims of one deployment, oldest first.</summary>
    Task<List<CustomDomain>> ListForDeploymentAsync(string deploymentId, CancellationToken ct);

    /// <summary>Every open claim (the monitor's work list).</summary>
    Task<List<CustomDomain>> ListOpenAsync(CancellationToken ct);

    /// <summary>The open claims of one host name, whoever made them (the operators' lookup).</summary>
    Task<List<CustomDomain>> ListOpenByHostnameAsync(string hostname, CancellationToken ct);

    /// <summary>The number of open claims of a user (what the plan's custom-domain allowance counts when a domain is added).</summary>
    Task<int> CountOpenForUserAsync(Guid userId, CancellationToken ct);

    /// <summary>
    /// Inserts a claim unless the user is at <paramref name="maxDomains"/>, already has an open claim of the name, or the name is verified by any open claim. Under
    /// the user's lock (the same one deployments use), so concurrent claims cannot overshoot the allowance.
    /// </summary>
    Task<DomainClaimOutcome> TryClaimAsync(CustomDomain claim, int maxDomains, CancellationToken ct);

    /// <summary>
    /// Marks a claim verified, unless another open claim of the name is already verified (false). A unique index makes this hold for concurrent verifications too.
    /// </summary>
    Task<bool> TryMarkVerifiedAsync(Guid id, DateTimeOffset at, CancellationToken ct);

    /// <summary>Saves the status, check, ownership-loss and certificate fields of a claim (never its name, owner, deployment, token or suspension). Texts are bounded.</summary>
    Task SaveStateAsync(CustomDomain domain, CancellationToken ct);

    /// <summary>Removes a claim (idempotent). True when this call removed it.</summary>
    Task<bool> RemoveAsync(Guid id, string reason, DateTimeOffset at, CancellationToken ct);

    /// <summary>Removes every open claim of a deployment (it is being deleted or taken down); returns the claims it removed.</summary>
    Task<List<CustomDomain>> RemoveForDeploymentAsync(string deploymentId, string reason, DateTimeOffset at, CancellationToken ct);

    /// <summary>The deployments that have an open claim, or one removed since <paramref name="removedSince"/> (whose route may still carry it until confirmed).</summary>
    Task<List<string>> ListDeploymentIdsWithDomainsAsync(DateTimeOffset removedSince, CancellationToken ct);

    /// <summary>
    /// Applies a plan's allowance to a user's claims, under the user's lock: at most <paramref name="max"/> claims stay unsuspended (the ones served, or able to be);
    /// the rest are suspended with <paramref name="reason"/>, and claims the plan had suspended are resumed while there is room (<see cref="CustomDomainRules.AllowanceChanges"/>).
    /// A claim its owner suspended is never touched. Returns what changed.
    /// </summary>
    Task<List<SuspensionChange>> ApplyAllowanceAsync(Guid userId, int max, string reason, DateTimeOffset at, CancellationToken ct);

    /// <summary>Suspends a claim at its owner's request (from any state, including a plan's suspension). False when it is not open.</summary>
    Task<bool> SuspendByOwnerAsync(Guid id, DateTimeOffset at, CancellationToken ct);

    /// <summary>Lifts a claim's suspension if fewer than <paramref name="max"/> of the user's claims are unsuspended. Under the user's lock.</summary>
    Task<ResumeOutcome> TryResumeAsync(Guid id, int max, CancellationToken ct);
}

public sealed class DomainRepository(DeployDbContext db) : IDomainRepository
{
    public Task<CustomDomain?> GetAsync(Guid id, CancellationToken ct) =>
        db.CustomDomains.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);

    public Task<List<CustomDomain>> ListForDeploymentAsync(string deploymentId, CancellationToken ct) =>
        db.CustomDomains.AsNoTracking().Where(d => d.DeploymentId == deploymentId && d.RemovedAt == null).OrderBy(d => d.CreatedAt).ToListAsync(ct);

    public Task<List<CustomDomain>> ListOpenAsync(CancellationToken ct) =>
        db.CustomDomains.AsNoTracking().Where(d => d.RemovedAt == null).OrderBy(d => d.CreatedAt).ToListAsync(ct);

    public Task<List<CustomDomain>> ListOpenByHostnameAsync(string hostname, CancellationToken ct) =>
        db.CustomDomains.AsNoTracking().Where(d => d.Hostname == hostname && d.RemovedAt == null).OrderBy(d => d.CreatedAt).ToListAsync(ct);

    public Task<int> CountOpenForUserAsync(Guid userId, CancellationToken ct) =>
        db.CustomDomains.CountAsync(d => d.UserId == userId && d.RemovedAt == null, ct);

    /// <summary>The same per-user advisory lock as deployment creations and starts (DeploymentRepository): a user's limits are counted one request at a time.</summary>
    private async Task LockUserAsync(Guid userId, CancellationToken ct)
    {
        var lockKey = BitConverter.ToInt64(userId.ToByteArray(), 0);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({lockKey})", ct);
    }

    public async Task<DomainClaimOutcome> TryClaimAsync(CustomDomain claim, int maxDomains, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await LockUserAsync(claim.UserId, ct);

        if (await db.CustomDomains.AnyAsync(d => d.Hostname == claim.Hostname && d.RemovedAt == null && d.VerifiedAt != null, ct))
            return DomainClaimOutcome.VerifiedElsewhere;
        if (await db.CustomDomains.AnyAsync(d => d.UserId == claim.UserId && d.Hostname == claim.Hostname && d.RemovedAt == null, ct))
            return DomainClaimOutcome.AlreadyClaimedByYou;
        if (await db.CustomDomains.CountAsync(d => d.UserId == claim.UserId && d.RemovedAt == null, ct) >= maxDomains)
            return DomainClaimOutcome.LimitReached;

        db.CustomDomains.Add(claim);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.Entry(claim).State = EntityState.Detached;
            return DomainClaimOutcome.AlreadyClaimedByYou;
        }
        await tx.CommitAsync(ct);
        db.Entry(claim).State = EntityState.Detached;
        return DomainClaimOutcome.Claimed;
    }

    public async Task<bool> TryMarkVerifiedAsync(Guid id, DateTimeOffset at, CancellationToken ct)
    {
        try
        {
            var changed = await db.CustomDomains
                .Where(d => d.Id == id && d.RemovedAt == null && d.VerifiedAt == null
                    && !db.CustomDomains.Any(o => o.Id != id && o.Hostname == d.Hostname && o.RemovedAt == null && o.VerifiedAt != null))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.VerifiedAt, at)
                    .SetProperty(d => d.OwnershipConfirmedAt, at)
                    .SetProperty(d => d.OwnershipLostSince, (DateTimeOffset?)null)
                    .SetProperty(d => d.Status, CustomDomainStatuses.Verified)
                    .SetProperty(d => d.LastError, (string?)null), ct);
            if (changed == 1) return true;
            // Already verified (by this claim) is fine; anything else is a refusal.
            return await db.CustomDomains.AnyAsync(d => d.Id == id && d.RemovedAt == null && d.VerifiedAt != null, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;   // a concurrent verification of the same name by another claim won
        }
    }

    public async Task SaveStateAsync(CustomDomain d, CancellationToken ct)
    {
        var lastError = CustomDomainRules.Bound(d.LastError, CustomDomainRules.MaxLastError);
        var detail = CustomDomainRules.Bound(d.CertificateDetail, CustomDomainRules.MaxCertificateDetail);
        await db.CustomDomains.Where(x => x.Id == d.Id && x.RemovedAt == null).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, d.Status)
            .SetProperty(x => x.ActivatedAt, d.ActivatedAt)
            .SetProperty(x => x.LastCheckedAt, d.LastCheckedAt)
            .SetProperty(x => x.LastError, lastError)
            .SetProperty(x => x.OwnershipConfirmedAt, d.OwnershipConfirmedAt)
            .SetProperty(x => x.OwnershipLostSince, d.OwnershipLostSince)
            .SetProperty(x => x.RoutingConfirmedAt, d.RoutingConfirmedAt)
            .SetProperty(x => x.CertificateStatus, d.CertificateStatus)
            .SetProperty(x => x.CertificateNotAfter, d.CertificateNotAfter)
            .SetProperty(x => x.CertificateCheckedAt, d.CertificateCheckedAt)
            .SetProperty(x => x.CertificateDetail, detail), ct);
    }

    public async Task<bool> RemoveAsync(Guid id, string reason, DateTimeOffset at, CancellationToken ct)
    {
        var bounded = CustomDomainRules.Bound(reason, CustomDomainRules.MaxRemovedReason);
        return await db.CustomDomains.Where(d => d.Id == id && d.RemovedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.RemovedAt, at).SetProperty(d => d.RemovedReason, bounded), ct) == 1;
    }

    public Task<List<string>> ListDeploymentIdsWithDomainsAsync(DateTimeOffset removedSince, CancellationToken ct) =>
        db.CustomDomains.AsNoTracking().Where(d => d.RemovedAt == null || d.RemovedAt >= removedSince).Select(d => d.DeploymentId).Distinct().ToListAsync(ct);

    public async Task<List<CustomDomain>> RemoveForDeploymentAsync(string deploymentId, string reason, DateTimeOffset at, CancellationToken ct)
    {
        var bounded = CustomDomainRules.Bound(reason, CustomDomainRules.MaxRemovedReason);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var open = await db.CustomDomains.FromSqlInterpolated($"SELECT * FROM custom_domains WHERE deployment_id = {deploymentId} AND removed_at IS NULL FOR UPDATE")
            .AsNoTracking().ToListAsync(ct);
        if (open.Count > 0)
            await db.CustomDomains.Where(d => d.DeploymentId == deploymentId && d.RemovedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.RemovedAt, at).SetProperty(d => d.RemovedReason, bounded), ct);
        await tx.CommitAsync(ct);
        return open;
    }

    public async Task<List<SuspensionChange>> ApplyAllowanceAsync(Guid userId, int max, string reason, DateTimeOffset at, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await LockUserAsync(userId, ct);
        var open = await db.CustomDomains.AsNoTracking().Where(d => d.UserId == userId && d.RemovedAt == null).ToListAsync(ct);
        var changes = CustomDomainRules.AllowanceChanges(open, max, reason);
        foreach (var c in changes)
        {
            var after = c.After;
            DateTimeOffset? since = after is null ? null : at;
            await db.CustomDomains.Where(d => d.Id == c.Id && d.RemovedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Suspension, after).SetProperty(d => d.SuspendedAt, since), ct);
        }
        await tx.CommitAsync(ct);
        return changes;
    }

    public async Task<bool> SuspendByOwnerAsync(Guid id, DateTimeOffset at, CancellationToken ct) =>
        await db.CustomDomains.Where(d => d.Id == id && d.RemovedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Suspension, CustomDomainSuspensions.Owner).SetProperty(d => d.SuspendedAt, at), ct) == 1;

    public async Task<ResumeOutcome> TryResumeAsync(Guid id, int max, CancellationToken ct)
    {
        var d = await GetAsync(id, ct);
        if (d is null || d.RemovedAt is not null) return ResumeOutcome.NotFound;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await LockUserAsync(d.UserId, ct);
        var current = await db.CustomDomains.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.RemovedAt == null, ct);
        if (current is null) return ResumeOutcome.NotFound;
        if (current.Suspension is null) return ResumeOutcome.NotSuspended;
        if (await db.CustomDomains.CountAsync(x => x.UserId == d.UserId && x.RemovedAt == null && x.Suspension == null, ct) >= max) return ResumeOutcome.LimitReached;
        await db.CustomDomains.Where(x => x.Id == id && x.RemovedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Suspension, (string?)null).SetProperty(x => x.SuspendedAt, (DateTimeOffset?)null), ct);
        await tx.CommitAsync(ct);
        return ResumeOutcome.Resumed;
    }
}
