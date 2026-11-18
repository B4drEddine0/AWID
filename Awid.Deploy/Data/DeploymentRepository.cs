using System.Data;
using Microsoft.EntityFrameworkCore;

namespace Awid.Deploy.Data;

/// <summary>
/// Persistent deployment store backed by PostgreSQL.
/// Replaces the in-memory <c>DeploymentStore</c> and survives Deploy API restarts.
/// Per-user quota is enforced atomically via a PostgreSQL transaction-level advisory
/// lock acquired inside <see cref="TryCreateAsync"/> before the quota count is read.
/// </summary>
public sealed class DeploymentRepository(DeployDbContext db) : IDeploymentRepository
{
    public const string StatusStarting = "starting";
    public const string StatusRunning = "running";
    public const string StatusFailed = "failed";
    public const string StatusStopped = "stopped";
    public const string StatusCrashLooping = "crashlooping";
    public const string StatusDeleting = "deleting";


    // ---- Reads --------------------------------------------------------------------------

    // All reads use AsNoTracking: returned entities are read-only snapshots of the persisted
    // row. Writes below use ExecuteUpdateAsync, which bypasses the EF change tracker, so a
    // tracked instance would silently go stale after any update made through this repository
    // within the same DbContext lifetime.

    public Task<Deployment?> GetAsync(string deploymentId, CancellationToken ct) =>
        db.Deployments.AsNoTracking().FirstOrDefaultAsync(d => d.DeploymentId == deploymentId, ct);

    public Task<List<Deployment>> GetForUserAsync(Guid userId, CancellationToken ct) =>
        db.Deployments
            .AsNoTracking()
            .Where(d => d.UserId == userId && d.StoppedAt == null)
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync(ct);

    /// <summary>Returns all deployments that have not been stopped, for startup reconciliation.</summary>
    public Task<List<Deployment>> GetAllActiveAsync(CancellationToken ct) =>
        db.Deployments
            .AsNoTracking()
            .Where(d => d.StoppedAt == null)
            .ToListAsync(ct);

    public Task<int> CountActiveForUserAsync(Guid userId, CancellationToken ct) =>
        db.Deployments.CountAsync(d => d.UserId == userId && d.StoppedAt == null, ct);

    // ---- Writes -------------------------------------------------------------------------

    /// <summary>
    /// Atomically checks the deployment limit and inserts a new deployment record.
    /// Returns false if the user is already at the limit (caller must return 409).
    ///
    /// Concurrency strategy: a transaction-level PostgreSQL advisory lock keyed on the
    /// user ID serialises concurrent creates for the same user.  The second concurrent
    /// request blocks at <c>pg_advisory_xact_lock</c> until the first transaction commits
    /// or rolls back, then re-reads the count with an up-to-date view.  Locks for
    /// different users are independent, so users never contend with each other.
    ///
    /// Isolation must be READ COMMITTED. Under REPEATABLE READ PostgreSQL takes the
    /// transaction snapshot at the first statement — which is the advisory-lock call itself,
    /// i.e. <i>before</i> the lock is granted — so a waiter would count against a snapshot
    /// that predates the holder's commit and both transactions would insert. Under READ
    /// COMMITTED every statement gets a fresh snapshot, so the count that runs after the
    /// lock is granted sees the previous holder's committed row.
    ///
    /// The lock is released automatically when the transaction ends (commit or rollback),
    /// including on exception or cancellation, so no explicit unlock is required.
    /// </summary>
    public async Task<bool> TryCreateAsync(Deployment deployment, int maxDeployments, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        // Acquire an exclusive advisory lock scoped to this user before counting.
        // The lock key is the first 8 bytes of the GUID reinterpreted as a signed 64-bit
        // integer — deterministic and stable for the same UserId across process restarts.
        var lockKey = BitConverter.ToInt64(deployment.UserId.ToByteArray(), 0);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock({lockKey})", ct);

        var currentCount = await db.Deployments
            .CountAsync(d => d.UserId == deployment.UserId && d.StoppedAt == null, ct);

        if (currentCount >= maxDeployments)
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        db.Deployments.Add(deployment);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        // The caller's instance is no longer needed in the tracker; later ExecuteUpdate calls
        // bypass tracking, so leaving it attached would only invite stale reads.
        db.Entry(deployment).State = EntityState.Detached;
        return true;
    }

    /// <summary>
    /// Updates the status and optional error after a runtime operation. Only for a deployment that is still WANTED: once it is no longer wanted
    /// (deleting, failed, stopped) its status belongs to the deletion flow, and a late write - the create handler finishing after a delete - must not
    /// bring it back as "starting" or "running".
    /// </summary>
    public async Task UpdateStatusAsync(string deploymentId, string status, string? lastError, CancellationToken ct)
    {
        await db.Deployments
            .Where(d => d.DeploymentId == deploymentId && d.StoppedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, status)
                .SetProperty(d => d.LastError, lastError), ct);
    }

    /// <summary>Records limits the Runtime Manager verifiably applied (they may be lower than requested).</summary>
    public async Task UpdateAppliedLimitsAsync(string deploymentId, int memoryMb, double cpuCores, int diskMb, CancellationToken ct)
    {
        await db.Deployments
            .Where(d => d.DeploymentId == deploymentId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.MemoryMb, memoryMb)
                .SetProperty(d => d.CpuCores, cpuCores)
                .SetProperty(d => d.DiskMb, diskMb), ct);
    }

    /// <summary>
    /// Records that the deployment is no longer wanted. Sets StoppedAt only if it has not already been set (so a second call, or a
    /// concurrent one, changes nothing). The row is "deleting" until the Runtime Manager confirms the teardown.
    /// </summary>
    public async Task RequestDeletionAsync(string deploymentId, DateTimeOffset at, string status, string? lastError, CancellationToken ct)
    {
        await db.Deployments
            .Where(d => d.DeploymentId == deploymentId && d.StoppedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, status)
                .SetProperty(d => d.StoppedAt, at)
                .SetProperty(d => d.LastError, d => lastError ?? d.LastError), ct);
    }

    /// <summary>The Runtime Manager confirmed the teardown. Idempotent: sets the time once.</summary>
    public async Task MarkDeleteConfirmedAsync(string deploymentId, DateTimeOffset at, CancellationToken ct)
    {
        await db.Deployments
            .Where(d => d.DeploymentId == deploymentId && d.StoppedAt != null && d.DeleteConfirmedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.DeleteConfirmedAt, at)
                .SetProperty(d => d.Status, d => d.Status == StatusFailed ? StatusFailed : StatusStopped), ct);
    }

    public Task<List<Deployment>> GetByIdsAsync(IReadOnlyCollection<string> deploymentIds, CancellationToken ct) =>
        db.Deployments.AsNoTracking().Where(d => deploymentIds.Contains(d.DeploymentId)).ToListAsync(ct);

    public Task<List<Deployment>> GetPendingDeletionsAsync(int limit, CancellationToken ct) =>
        db.Deployments
            .AsNoTracking()
            .Where(d => d.StoppedAt != null && d.DeleteConfirmedAt == null)
            .OrderBy(d => d.StoppedAt)
            .Take(limit)
            .ToListAsync(ct);


    /// <summary>Stamps the last usage-reported time (for deduplication in the usage reporter).</summary>
    public async Task UpdateLastUsageReportedAtAsync(string deploymentId, DateTimeOffset reportedAt, CancellationToken ct)
    {
        await db.Deployments
            .Where(d => d.DeploymentId == deploymentId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.LastUsageReportedAt, reportedAt), ct);
    }
}
