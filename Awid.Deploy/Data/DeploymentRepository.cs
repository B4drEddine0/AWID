using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Awid.Deploy.Data;

/// <summary>The user already has an ACTIVE deployment with this name (the name is the deployment's address; a deleted deployment does not hold it).</summary>
public sealed class DeploymentNameInUseException(string name) : Exception($"The user already has an active deployment named '{name}'.");

/// <summary>The address <c>{name}.{domain}</c> is another deployment's (whoever owns it).</summary>
public sealed class AddressInUseException(string name) : Exception($"The address '{name}' is already in use.");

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

    /// <summary>An in-place update is in progress (see <see cref="Deployment.UpdateStartedAt"/>).</summary>
    public const string StatusUpdating = "updating";

    /// <summary>A stop was asked for and the Runtime Manager has not confirmed it yet (see <see cref="Deployment.StopRequestedAt"/>).</summary>
    public const string StatusStopping = "stopping";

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

    public Task<List<Deployment>> GetActiveByNameAsync(string name, CancellationToken ct) =>
        db.Deployments.AsNoTracking().Where(d => d.Name == name && d.StoppedAt == null).OrderBy(d => d.CreatedAt).ToListAsync(ct);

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
    public async Task<bool> TryCreateAsync(Deployment deployment, int maxDeployments, CancellationToken ct) =>
        await TryCreateAsync(deployment, maxDeployments, maxDeployments, ct) == CreateOutcome.Created;

    public async Task<CreateOutcome> TryCreateAsync(Deployment deployment, int maxSavedProjects, int maxActiveDeployments, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await LockUserAsync(deployment.UserId, ct);

        // Both counts after the lock: a concurrent creation or start of the same user has committed (or rolled back) by now.
        var saved = await db.Deployments.CountAsync(d => d.UserId == deployment.UserId && d.StoppedAt == null, ct);
        if (saved >= maxSavedProjects)
        {
            await tx.RollbackAsync(ct);
            return CreateOutcome.SavedProjectLimitReached;
        }

        var running = await db.Deployments.Where(d => d.UserId == deployment.UserId).CountAsync(Lifecycle.OccupiesRunSlot, ct);
        if (running >= maxActiveDeployments)
        {
            await tx.RollbackAsync(ct);
            return CreateOutcome.ActiveDeploymentLimitReached;
        }

        // The user's own creates are serialised by the lock above, so this check is exact for them; the unique index (user, name, active) is the guarantee for everything else.
        if (await db.Deployments.AnyAsync(d => d.UserId == deployment.UserId && d.Name == deployment.Name && d.StoppedAt == null, ct))
        {
            await tx.RollbackAsync(ct);
            throw new DeploymentNameInUseException(deployment.Name);
        }

        // The name is the new deployment's address: no other deployment, of anybody, may be served there (or have just moved away from it). Under the same lock as a change of address.
        await AddressStore.LockAsync(db, ct);
        if (await AddressStore.HolderAsync(db, deployment.Name, null, ct) is not null)
        {
            await tx.RollbackAsync(ct);
            throw new AddressInUseException(deployment.Name);
        }

        try
        {
            db.Deployments.Add(deployment);
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.Entry(deployment).State = EntityState.Detached;
            throw new DeploymentNameInUseException(deployment.Name);
        }

        await tx.CommitAsync(ct);

        // The caller's instance is no longer needed in the tracker; later ExecuteUpdate calls
        // bypass tracking, so leaving it attached would only invite stale reads.
        db.Entry(deployment).State = EntityState.Detached;
        return CreateOutcome.Created;
    }

    /// <summary>
    /// The per-user lock under which a user's limits are counted (creations and starts take it, so they are serialised for one user and independent across users).
    /// A transaction-level PostgreSQL advisory lock: released at commit or rollback, also on an exception. The key is the first 8 bytes of the user ID as a signed 64-bit
    /// integer, stable across restarts.
    /// </summary>
    private async Task LockUserAsync(Guid userId, CancellationToken ct)
    {
        var lockKey = BitConverter.ToInt64(userId.ToByteArray(), 0);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({lockKey})", ct);
    }

    /// <summary>
    /// Updates the status and optional error after a runtime operation. Only for a deployment that is still WANTED: once it is no longer wanted
    /// (deleting, failed, stopped) its status belongs to the deletion flow, and a late write - the create handler finishing after a delete - must not
    /// bring it back as "starting" or "running". The same holds while an update is in progress: its status belongs to the update (begin, complete, rollback), and a
    /// reconciliation that copies the runtime's momentary status onto the row must not overwrite "updating".
    /// </summary>
    public async Task UpdateStatusAsync(string deploymentId, string status, string? lastError, CancellationToken ct)
    {
        await db.Deployments
            .Where(d => d.DeploymentId == deploymentId && d.StoppedAt == null && d.UpdateStartedAt == null && d.StopRequestedAt == null)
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

    /// <summary>The first start is over. Set once; the write never changes anything else (in particular not StoppedAt).</summary>
    public async Task MarkCreationCompletedAsync(string deploymentId, DateTimeOffset at, CancellationToken ct)
    {
        await db.Deployments
            .Where(d => d.DeploymentId == deploymentId && d.CreationCompletedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.CreationCompletedAt, at), ct);
    }

    // ---- In-place updates -----------------------------------------------------------------

    /// <summary>
    /// The row is read WITH a row lock (<c>FOR UPDATE</c>) inside the transaction that then writes it, so two concurrent begins of the same deployment take turns
    /// (the second sees the marker the first set and is refused), and the configuration that is saved for a rollback is exactly the one that is replaced.
    /// StoppedAt and DeleteConfirmedAt are never written here.
    /// </summary>
    public async Task<UpdateBeginResult> TryBeginUpdateAsync(string deploymentId, Guid userId, DeploymentConfig? next, DateTimeOffset at, CancellationToken ct, bool keepEnvironment = false, EnvironmentChange? environment = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var row = await LockRowAsync(deploymentId, ct);
        if (row is null || row.UserId != userId) return new UpdateBeginResult(UpdateBeginOutcome.NotFound);
        if (row.StoppedAt is not null) return new UpdateBeginResult(UpdateBeginOutcome.NotActive);
        if (row.CreationCompletedAt is null) return new UpdateBeginResult(UpdateBeginOutcome.StillCreating);
        if (row.UpdateStartedAt is not null) return new UpdateBeginResult(UpdateBeginOutcome.AlreadyUpdating);
        if (row.StopRequestedAt is not null) return new UpdateBeginResult(UpdateBeginOutcome.Stopped);

        var previous = DeploymentConfig.From(row);
        if (environment is not null && (!string.Equals(environment.ExpectedEnvVarsJson, row.EnvVarsJson, StringComparison.Ordinal) || !string.Equals(environment.ExpectedEnvMetaJson, row.EnvMetaJson, StringComparison.Ordinal)))
            return new UpdateBeginResult(UpdateBeginOutcome.EnvironmentChanged);

        // What the row holds from now on. A restart (null), a kept environment and an environment-only change take their values from the row as read UNDER THE LOCK.
        // An environment that is REPLACED (a full update) loses its plain/secret flags: every variable is secret again until the owner says otherwise.
        var effective = environment is not null ? previous with { EnvVarsJson = environment.NewEnvVarsJson, EnvMetaJson = environment.NewEnvMetaJson }
            : next is null ? previous
            : keepEnvironment ? next with { EnvVarsJson = previous.EnvVarsJson, EnvMetaJson = previous.EnvMetaJson }
            : next with { EnvMetaJson = null };
        // Build-variable names describe the IMAGE: an update that reports none (an older CLI, the dashboard) keeps what is recorded; an environment change or a restart never touches them.
        effective = effective with { BuildVarsJson = environment is null && next is not null ? next.BuildVarsJson ?? previous.BuildVarsJson : previous.BuildVarsJson };
        var revision = row.Revision + 1;
        var previousJson = previous.ToJson();

        await db.Deployments
            .Where(d => d.DeploymentId == deploymentId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.ImageRef, effective.ImageRef)
                .SetProperty(d => d.Port, effective.Port)
                .SetProperty(d => d.MemoryMb, effective.MemoryMb)
                .SetProperty(d => d.CpuCores, effective.CpuCores)
                .SetProperty(d => d.DiskMb, effective.DiskMb)
                .SetProperty(d => d.HealthCheckPath, effective.HealthCheckPath)
                .SetProperty(d => d.EnvVarsJson, effective.EnvVarsJson)
                .SetProperty(d => d.EnvMetaJson, effective.EnvMetaJson)
                .SetProperty(d => d.BuildVarsJson, effective.BuildVarsJson)
                .SetProperty(d => d.Status, StatusUpdating)
                .SetProperty(d => d.LastError, (string?)null)
                .SetProperty(d => d.Revision, revision)
                .SetProperty(d => d.UpdateStartedAt, at)
                .SetProperty(d => d.PreviousConfigJson, previousJson), ct);

        await tx.CommitAsync(ct);
        return new UpdateBeginResult(UpdateBeginOutcome.Started, revision, previous, effective);
    }

    /// <summary>One statement, guarded by the revision token and the marker: only the update that began can finish it, and only once.</summary>
    public async Task<bool> CompleteUpdateAsync(string deploymentId, int revision, DateTimeOffset at, string status, CancellationToken ct)
    {
        var changed = await db.Deployments
            .Where(d => d.DeploymentId == deploymentId && d.Revision == revision && d.UpdateStartedAt != null && d.StoppedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, status)
                .SetProperty(d => d.LastError, (string?)null)
                .SetProperty(d => d.UpdatedAt, at)
                .SetProperty(d => d.UpdateStartedAt, (DateTimeOffset?)null)
                .SetProperty(d => d.PreviousConfigJson, (string?)null), ct);
        return changed == 1;
    }

    public async Task<bool> RollbackUpdateAsync(string deploymentId, int revision, string status, string? lastError, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var row = await LockRowAsync(deploymentId, ct);
        if (row is null || row.Revision != revision || row.UpdateStartedAt is null || row.StoppedAt is not null) return false;

        var previous = DeploymentConfig.TryParse(row.PreviousConfigJson)
            ?? throw new InvalidOperationException($"The saved configuration of deployment {deploymentId} is missing or unreadable; it is not rolled back (the update marker stays).");
        var error = lastError is { Length: > 2000 } ? lastError[..2000] : lastError;   // the column holds 2048; a rollback must not fail on a long message

        await db.Deployments
            .Where(d => d.DeploymentId == deploymentId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.ImageRef, previous.ImageRef)
                .SetProperty(d => d.Port, previous.Port)
                .SetProperty(d => d.MemoryMb, previous.MemoryMb)
                .SetProperty(d => d.CpuCores, previous.CpuCores)
                .SetProperty(d => d.DiskMb, previous.DiskMb)
                .SetProperty(d => d.HealthCheckPath, previous.HealthCheckPath)
                .SetProperty(d => d.EnvVarsJson, previous.EnvVarsJson)
                .SetProperty(d => d.EnvMetaJson, previous.EnvMetaJson)
                .SetProperty(d => d.BuildVarsJson, previous.BuildVarsJson)
                .SetProperty(d => d.Status, status)
                .SetProperty(d => d.LastError, error)
                .SetProperty(d => d.UpdateStartedAt, (DateTimeOffset?)null)
                .SetProperty(d => d.PreviousConfigJson, (string?)null), ct);

        await tx.CommitAsync(ct);
        return true;
    }

    public Task<List<Deployment>> GetInterruptedUpdatesAsync(DateTimeOffset startedBefore, int limit, CancellationToken ct) =>
        db.Deployments
            .AsNoTracking()
            .Where(d => d.StoppedAt == null && d.UpdateStartedAt != null && d.UpdateStartedAt < startedBefore)
            .OrderBy(d => d.UpdateStartedAt)
            .Take(limit)
            .ToListAsync(ct);

    // ---- Stop / start --------------------------------------------------------------------------------------------------------

    public async Task<LifecycleBeginResult> TryBeginStopAsync(string deploymentId, Guid? ownerId, string by, DateTimeOffset at, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var row = await LockRowAsync(deploymentId, ct);
        var refusal = Lifecycle.StopRefusal(row, ownerId);
        if (refusal is not null) return new LifecycleBeginResult(refusal.Value, row);

        // A stop that was not confirmed (still "stopping") is simply begun again: the Runtime Manager's stop is idempotent. Its time is kept; an administrator's stop stays one.
        var stoppedBy = row!.StopRequestedAt is not null && row.StoppedBy == Lifecycle.ByAdmin ? Lifecycle.ByAdmin : by;
        await db.Deployments
            .Where(d => d.DeploymentId == deploymentId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.StopRequestedAt, row.StopRequestedAt ?? at)
                .SetProperty(d => d.StoppedBy, stoppedBy)
                .SetProperty(d => d.Status, StatusStopping)
                .SetProperty(d => d.LastError, (string?)null), ct);
        await tx.CommitAsync(ct);
        return new LifecycleBeginResult(LifecycleBeginOutcome.Started, row);
    }

    public async Task<bool> CompleteStopAsync(string deploymentId, CancellationToken ct) =>
        await db.Deployments
            .Where(d => d.DeploymentId == deploymentId && d.StoppedAt == null && d.StopRequestedAt != null && d.StartRequestedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, StatusStopped)
                .SetProperty(d => d.LastError, (string?)null), ct) == 1;

    public async Task MarkStopIncompleteAsync(string deploymentId, string reason, CancellationToken ct) =>
        await db.Deployments
            .Where(d => d.DeploymentId == deploymentId && d.StoppedAt == null && d.StopRequestedAt != null && d.StartRequestedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, StatusStopping)
                .SetProperty(d => d.LastError, reason.Length > 2000 ? reason[..2000] : reason), ct);

    public Task<LifecycleBeginResult> TryBeginStartAsync(string deploymentId, Guid? ownerId, DateTimeOffset at, CancellationToken ct) =>
        TryBeginStartAsync(deploymentId, ownerId, at, maxActiveDeployments: null, ct);

    public async Task<LifecycleBeginResult> TryBeginStartAsync(string deploymentId, Guid? ownerId, DateTimeOffset at, int? maxActiveDeployments, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var limit = ownerId is { } owner && maxActiveDeployments is { } max ? (owner, max) : ((Guid, int)?)null;
        if (limit is { } l) await LockUserAsync(l.Item1, ct);   // the user lock FIRST, then the row: the same order as a creation, so the two never deadlock
        var row = await LockRowAsync(deploymentId, ct);
        var refusal = Lifecycle.StartRefusal(row, ownerId);
        if (refusal is not null) return new LifecycleBeginResult(refusal.Value, row);

        if (limit is { } lim)
        {
            var running = await db.Deployments.Where(d => d.UserId == lim.Item1 && d.DeploymentId != deploymentId).CountAsync(Lifecycle.OccupiesRunSlot, ct);
            if (running >= lim.Item2) return new LifecycleBeginResult(LifecycleBeginOutcome.ActiveLimitReached, row);
        }

        await db.Deployments
            .Where(d => d.DeploymentId == deploymentId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.StartRequestedAt, at)
                .SetProperty(d => d.Status, StatusStarting)
                .SetProperty(d => d.LastError, (string?)null), ct);
        await tx.CommitAsync(ct);
        return new LifecycleBeginResult(LifecycleBeginOutcome.Started, row);
    }

    public async Task<bool> CompleteStartAsync(string deploymentId, DateTimeOffset at, CancellationToken ct) =>
        await db.Deployments
            .Where(d => d.DeploymentId == deploymentId && d.StoppedAt == null && d.StartRequestedAt != null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.StopRequestedAt, (DateTimeOffset?)null)
                .SetProperty(d => d.StartRequestedAt, (DateTimeOffset?)null)
                .SetProperty(d => d.StoppedBy, (string?)null)
                .SetProperty(d => d.Status, StatusStarting)
                .SetProperty(d => d.LastError, (string?)null)
                .SetProperty(d => d.LastUsageReportedAt, at), ct) == 1;   // the time it was stopped is not usage

    public async Task<bool> FailStartAsync(string deploymentId, string reason, CancellationToken ct) =>
        await db.Deployments
            .Where(d => d.DeploymentId == deploymentId && d.StoppedAt == null && d.StartRequestedAt != null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.StartRequestedAt, (DateTimeOffset?)null)
                .SetProperty(d => d.Status, StatusFailed)
                .SetProperty(d => d.LastError, reason.Length > 2000 ? reason[..2000] : reason), ct) == 1;

    // ---- Administration -------------------------------------------------------------------------------------------------------

    public async Task<(List<Deployment> Items, int Total)> SearchAsync(DeploymentSearch search, CancellationToken ct)
    {
        var q = Lifecycle.Filter(db.Deployments.AsNoTracking(), search);
        if (!string.IsNullOrWhiteSpace(search.Text))
        {
            var pattern = "%" + DeploymentEventStore.EscapeLike(search.Text.Trim()) + "%";
            q = q.Where(d => EF.Functions.ILike(d.Name, pattern, "\\") || EF.Functions.ILike(d.DeploymentId, pattern, "\\"));
        }
        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(d => d.CreatedAt).Skip(Math.Max(0, search.Offset)).Take(Math.Clamp(search.Limit, 1, 200)).ToListAsync(ct);
        return (items, total);
    }

    /// <summary>Reads the row and holds a row lock on it until the surrounding transaction ends. Null when there is no such row.</summary>
    private async Task<Deployment?> LockRowAsync(string deploymentId, CancellationToken ct) =>
        (await db.Deployments
            .FromSqlInterpolated($"SELECT * FROM deployments WHERE deployment_id = {deploymentId} FOR UPDATE")
            .AsNoTracking()
            .ToListAsync(ct)).SingleOrDefault();
}
