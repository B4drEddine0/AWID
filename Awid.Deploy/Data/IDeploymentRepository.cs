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

    Task<bool> TryCreateAsync(Deployment deployment, int maxDeployments, CancellationToken ct);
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
}
