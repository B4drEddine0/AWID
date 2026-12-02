namespace Awid.Deploy.Data;

/// <summary>
/// Abstraction over deployment persistence.
/// Enables unit-testing of services that depend on the repository without a live database.
/// </summary>
public interface IDeploymentRepository
{
    Task<Deployment?> GetAsync(string deploymentId, CancellationToken ct);
    Task<List<Deployment>> GetForUserAsync(Guid userId, CancellationToken ct);

    /// <summary>Deployments that are still wanted (not stopped): for reconciliation against the Runtime Manager.</summary>
    Task<List<Deployment>> GetAllActiveAsync(CancellationToken ct);

    /// <summary>Deployments that are no longer wanted but whose teardown the Runtime Manager has not confirmed yet ("deleting"), oldest first.</summary>
    Task<List<Deployment>> GetPendingDeletionsAsync(int limit, CancellationToken ct);

    /// <summary>The rows for these deployment IDs (those that exist).</summary>
    Task<List<Deployment>> GetByIdsAsync(IReadOnlyCollection<string> deploymentIds, CancellationToken ct);

    /// <summary>
    /// Inserts the deployment unless the user is at a limit: <paramref name="maxSavedProjects"/> counts every deployment that is not deleted (running or stopped),
    /// <paramref name="maxActiveDeployments"/> those that run (<see cref="Lifecycle.OccupiesRunSlot"/>); a new deployment counts against both. Both are read under one
    /// per-user lock (the same one a start takes), so concurrent creations and starts cannot overshoot. Throws <see cref="DeploymentNameInUseException"/> when the user already
    /// has an ACTIVE deployment of that name (a deleted one does not count): checked under the same lock, and enforced by a unique index for anything that gets past it.
    /// </summary>
    Task<CreateOutcome> TryCreateAsync(Deployment deployment, int maxSavedProjects, int maxActiveDeployments, CancellationToken ct);

    /// <summary>The original single limit (every deployment that is not deleted counts, and all may run): <c>maxSavedProjects = maxActiveDeployments = maxDeployments</c>.</summary>
    Task<bool> TryCreateAsync(Deployment deployment, int maxDeployments, CancellationToken ct);

    /// <summary>The ACTIVE deployments (of any user) with this name, for the operator: normally none or one, because the Runtime Manager refuses a second tenant on a name.</summary>
    Task<List<Deployment>> GetActiveByNameAsync(string name, CancellationToken ct);
    Task UpdateStatusAsync(string deploymentId, string status, string? lastError, CancellationToken ct);

    /// <summary>Records limits the Runtime Manager verifiably applied (they may be lower than requested); the record then says what is really running.</summary>
    Task UpdateAppliedLimitsAsync(string deploymentId, int memoryMb, double cpuCores, int diskMb, CancellationToken ct);

    /// <summary>
    /// Records that the deployment is no longer wanted: sets <c>StoppedAt</c> (once; it stops counting against the user's limit at once), the status
    /// and, when given, the error. Teardown is NOT confirmed by this: the row stays "deleting" until <see cref="MarkDeleteConfirmedAsync"/>.
    /// Idempotent: a second call changes nothing.
    /// </summary>
    Task RequestDeletionAsync(string deploymentId, DateTimeOffset at, string status, string? lastError, CancellationToken ct);

    /// <summary>The Runtime Manager confirmed the teardown (204 or 404). Idempotent. A failed start keeps its "failed" status; anything else becomes "stopped".</summary>
    Task MarkDeleteConfirmedAsync(string deploymentId, DateTimeOffset at, CancellationToken ct);

    Task UpdateLastUsageReportedAtAsync(string deploymentId, DateTimeOffset reportedAt, CancellationToken ct);

    /// <summary>Records that the first start of the deployment is over (see <see cref="Deployment.CreationCompletedAt"/>). Idempotent: the time is set once.</summary>
    Task MarkCreationCompletedAsync(string deploymentId, DateTimeOffset at, CancellationToken ct);

    // ---- In-place updates ---------------------------------------------------------------
    // An update never touches StoppedAt, so a failed update can neither delete the deployment nor free the user's limit slot.

    /// <summary>
    /// Records, atomically, that the deployment of <paramref name="userId"/> is being updated: saves its current configuration for a rollback, writes
    /// <paramref name="next"/> as the configuration (intent first, as for a delete: a restart or a recovery during the update starts what was asked for), sets
    /// the status to "updating" and returns the revision token. Refused (see <see cref="UpdateBeginOutcome"/>) for a deployment that does not exist or is
    /// not the user's, is no longer wanted, is still being created, or is already being updated. Of two concurrent calls exactly one starts.
    /// <para>
    /// <paramref name="keepEnvironment"/>: the configuration is replaced but the stored environment is NOT; <paramref name="next"/>'s <c>EnvVarsJson</c> is ignored and the row's own is kept,
    /// read under the row lock (so an environment changed by an update that finished a moment ago is never overwritten with an older copy). <paramref name="next"/> null: a RESTART,
    /// the whole current configuration is kept (the previous one saved for a rollback is then identical to the new one). <see cref="UpdateBeginResult.Next"/> says what the row holds now.
    /// </para>
    /// </summary>
    /// <para>
    /// <paramref name="environment"/> (with <paramref name="next"/> null): only the environment and its plain/secret flags change; everything else is kept from the row, read under the lock. Refused with
    /// <see cref="UpdateBeginOutcome.EnvironmentChanged"/> when the row's environment is no longer the one the change was computed from.
    /// </para>
    Task<UpdateBeginResult> TryBeginUpdateAsync(string deploymentId, Guid userId, DeploymentConfig? next, DateTimeOffset at, CancellationToken ct, bool keepEnvironment = false, EnvironmentChange? environment = null);

    /// <summary>
    /// The update succeeded: the new configuration stays, the saved one is dropped, the status becomes <paramref name="status"/>, the error is cleared and
    /// <c>UpdatedAt</c> is set. False (and nothing changes) when this is not the update <paramref name="revision"/> identifies: it was already finished,
    /// rolled back or superseded, or the deployment is no longer wanted.
    /// </summary>
    Task<bool> CompleteUpdateAsync(string deploymentId, int revision, DateTimeOffset at, string status, CancellationToken ct);

    /// <summary>
    /// The update failed: the saved configuration is restored, the marker is cleared, the status becomes <paramref name="status"/> and the error
    /// <paramref name="lastError"/> is recorded. False (and nothing changes) in the same cases as <see cref="CompleteUpdateAsync"/>. Throws when the saved
    /// configuration is unreadable (it is never guessed at; the marker stays so that the problem is seen).
    /// </summary>
    Task<bool> RollbackUpdateAsync(string deploymentId, int revision, string status, string? lastError, CancellationToken ct);

    /// <summary>Updates that began before <paramref name="startedBefore"/> and were neither completed nor rolled back (the Deploy API died in the middle), oldest first. Only wanted deployments.</summary>
    Task<List<Deployment>> GetInterruptedUpdatesAsync(DateTimeOffset startedBefore, int limit, CancellationToken ct);

    // ---- Stop / start (never deletion: StoppedAt is not written) -----------------------------------------------------------
    // Each begin reads the row WITH its lock, so a stop, a start, an update and a delete of one deployment take turns.

    /// <summary>Begins a stop. <paramref name="ownerId"/>: the row must be this user's (null: an administrator). <paramref name="by"/>: owner or admin.</summary>
    Task<LifecycleBeginResult> TryBeginStopAsync(string deploymentId, Guid? ownerId, string by, DateTimeOffset at, CancellationToken ct);

    /// <summary>The Runtime Manager confirmed the stop: "stopped". False when the row is no longer stopping (deleted, or started meanwhile).</summary>
    Task<bool> CompleteStopAsync(string deploymentId, CancellationToken ct);

    /// <summary>The Runtime Manager did not confirm the stop: the row stays "stopping" (it is still meant to be stopped) with the reason; the reconciliation retries.</summary>
    Task MarkStopIncompleteAsync(string deploymentId, string reason, CancellationToken ct);

    /// <summary>Begins a start of a STOPPED deployment. <paramref name="ownerId"/>: the row must be this user's and not stopped by an administrator (null: an administrator).</summary>
    Task<LifecycleBeginResult> TryBeginStartAsync(string deploymentId, Guid? ownerId, DateTimeOffset at, CancellationToken ct);

    /// <summary>
    /// As <see cref="TryBeginStartAsync(string, Guid?, DateTimeOffset, CancellationToken)"/>, and refuses with <see cref="LifecycleBeginOutcome.ActiveLimitReached"/> when the owner
    /// already runs <paramref name="maxActiveDeployments"/> other deployments (<see cref="Lifecycle.OccupiesRunSlot"/>). Counted under the same per-user lock as a creation.
    /// Null (or an administrator's start, <paramref name="ownerId"/> null): no plan limit; the platform's global capacity still applies in the Runtime Manager.
    /// </summary>
    Task<LifecycleBeginResult> TryBeginStartAsync(string deploymentId, Guid? ownerId, DateTimeOffset at, int? maxActiveDeployments, CancellationToken ct);

    /// <summary>The Runtime Manager started it: it is meant to run again ("starting"; the reconciliation copies its status from then on). Usage is counted from <paramref name="at"/>.</summary>
    Task<bool> CompleteStartAsync(string deploymentId, DateTimeOffset at, CancellationToken ct);

    /// <summary>The start failed: still stopped, status "failed" with the reason.</summary>
    Task<bool> FailStartAsync(string deploymentId, string reason, CancellationToken ct);

    // ---- Administration (reads only) -------------------------------------------------------------------------------------------

    Task<(List<Deployment> Items, int Total)> SearchAsync(DeploymentSearch search, CancellationToken ct);
}
