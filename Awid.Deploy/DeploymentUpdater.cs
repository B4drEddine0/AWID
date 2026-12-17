using System.Net;
using System.Text.Json;
using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>
/// The updates this Deploy API process is running right now, and when the process started. An update row is "interrupted" (the Deploy API died in the middle) when its marker
/// is older than this process or older than <see cref="DeployOptions.UpdateInterruptedAfter"/> and nobody in this process is running it. One instance per process.
/// </summary>
public sealed class UpdateTracker(TimeProvider time)
{
    private readonly object _sync = new();
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _recoveryFailures = new(StringComparer.Ordinal);

    public DateTimeOffset ProcessStartedAt { get; } = time.GetUtcNow();

    /// <summary>Claims the deployment for an update or a recovery in this process. False when another one in this process has it.</summary>
    public bool TryEnter(string deploymentId) { lock (_sync) return _running.Add(deploymentId); }

    public void Leave(string deploymentId) { lock (_sync) _running.Remove(deploymentId); }

    public bool IsRunning(string deploymentId) { lock (_sync) return _running.Contains(deploymentId); }

    public int RecoveryFailures(string deploymentId) { lock (_sync) return _recoveryFailures.GetValueOrDefault(deploymentId); }

    public void RecordRecoveryFailure(string deploymentId) { lock (_sync) _recoveryFailures[deploymentId] = _recoveryFailures.GetValueOrDefault(deploymentId) + 1; }

    public void ClearRecoveryFailures(string deploymentId) { lock (_sync) _recoveryFailures.Remove(deploymentId); }
}

public enum UpdateKind
{
    /// <summary>The update did not begin (see <see cref="UpdateOutcome.Begin"/>): nothing changed anywhere.</summary>
    Refused,
    /// <summary>The new configuration runs and is the one of record.</summary>
    Updated,
    /// <summary>The Runtime Manager refused before it changed anything. The row has its previous configuration back.</summary>
    NothingChanged,
    /// <summary>The replacement failed and the previous container runs again. The row has its previous configuration back.</summary>
    RolledBack,
    /// <summary>The replacement failed and the previous container could not be restored; the Runtime Manager keeps trying to start the previous configuration, which is also the one of record.</summary>
    NotRestored,
    /// <summary>What the Runtime Manager holds is not known. The row stays "updating" with the previous configuration saved; the reconciliation resolves it.</summary>
    Unresolved,
    /// <summary>The deployment was deleted while it was being updated. The delete wins; nothing was restored.</summary>
    Deleted,
}

/// <param name="Kind">What happened.</param>
/// <param name="Begin">Why the update did not begin (only for <see cref="UpdateKind.Refused"/>).</param>
/// <param name="Response">The Runtime Manager's answer (only for <see cref="UpdateKind.Updated"/>).</param>
/// <param name="Failure">What went wrong, for the kinds that are failures.</param>
public sealed record UpdateOutcome(UpdateKind Kind, UpdateBeginOutcome Begin = UpdateBeginOutcome.Started, StartResponse? Response = null, Exception? Failure = null);

/// <summary>
/// Updates a deployment in place: records the intent (new configuration saved as the row's, previous one saved for a rollback), asks the Runtime Manager to replace the container, and
/// then finishes the update (complete) or undoes it (rollback). Everything after the begin runs to its end whatever the caller does: a caller that goes away (a proxy timeout, a closed
/// terminal) must not leave an update half done. Only the process shutting down interrupts it, and then the "updating" marker and the saved configuration remain, which is what
/// <see cref="RecoverInterruptedAsync"/> works from.
///
/// Invariant: whenever an update ends other than <see cref="UpdateKind.Unresolved"/>, the row's configuration is the configuration the Runtime Manager holds or keeps trying to start.
/// An update never writes <c>StoppedAt</c>: it cannot delete the deployment or free its limit slot.
/// </summary>
public sealed class DeploymentUpdater(
    IDeploymentRepository repo,
    IRuntimeClient runtime,
    DeletionConfirmer confirmer,
    UpdateTracker tracker,
    IEnvironmentProtector protector,
    IOptions<DeployOptions> options,
    TimeProvider time,
    ILogger<DeploymentUpdater> logger)
{
    /// <summary>
    /// Replaces the container of a deployment with one built from <paramref name="next"/>, or, with <paramref name="next"/> null, from the configuration it already has (a RESTART).
    /// <paramref name="keepEnvironment"/>: <paramref name="next"/>'s environment is ignored and the deployment keeps the one it has. Both are decided by the repository under the row's lock
    /// (see <see cref="IDeploymentRepository.TryBeginUpdateAsync"/>), and what the Runtime Manager is sent is what the row holds after it.
    /// </summary>
    /// <param name="abandon">Cancelled only when the process shuts down. NOT the caller's token.</param>
    public async Task<UpdateOutcome> UpdateAsync(Guid userId, string deploymentId, string name, DeploymentConfig? next, CancellationToken abandon, bool keepEnvironment = false, EnvironmentChange? environment = null)
    {
        if (!tracker.TryEnter(deploymentId)) return new UpdateOutcome(UpdateKind.Refused, UpdateBeginOutcome.AlreadyUpdating);
        try
        {
            // No cancellation token: a begin that is "maybe committed" is the one ambiguity this class cannot resolve at once.
            var begin = await repo.TryBeginUpdateAsync(deploymentId, userId, next, time.GetUtcNow(), CancellationToken.None, keepEnvironment, environment);
            if (begin.Outcome != UpdateBeginOutcome.Started) return new UpdateOutcome(UpdateKind.Refused, begin.Outcome);

            var revision = begin.Revision;
            var ownerId = userId.ToString("D");

            StartResponse response;
            try
            {
                // The environment is opened HERE, after the update is recorded and before the Runtime Manager is touched: if it cannot be opened nothing was sent, which is a refusal
                // that changed nothing (see Classify) and rolls the row back.
                response = await runtime.ReplaceAsync(ToStartRequest(deploymentId, name, ownerId, begin.Next!, protector), abandon);
            }
            catch (OperationCanceledException) when (abandon.IsCancellationRequested)
            {
                logger.LogWarning("Update {Revision} of deployment {DeploymentId} was interrupted by the shutdown; the reconciliation resolves it after the restart.", revision, deploymentId);
                throw;
            }
            catch (Exception failure)
            {
                return await HandleFailureAsync(deploymentId, name, ownerId, revision, begin.Previous!, failure, abandon);
            }

            return await CompleteAsync(deploymentId, revision, response);
        }
        finally
        {
            tracker.Leave(deploymentId);
        }
    }

    // ---- the Runtime Manager said no ------------------------------------------------------------------------------------------------

    private async Task<UpdateOutcome> HandleFailureAsync(string deploymentId, string name, string ownerId, int revision, DeploymentConfig previous, Exception failure, CancellationToken abandon)
    {
        var kind = Classify(failure);
        var reason = failure is RuntimeException { Detail: { Length: > 0 } detail } ? detail
            : failure is EnvironmentProtectionException ? "the environment variables could not be opened"
            : "the Runtime Manager could not start the new version";

        if (kind == UpdateKind.Unresolved)
        {
            // No (usable) answer: the Runtime Manager may have changed nothing, replaced the container, or be in the middle of either. Whatever it holds, putting the PREVIOUS
            // configuration there makes the row (previous configuration restored) and the Runtime Manager agree. A request the Runtime Manager is still working on is queued behind.
            logger.LogError(failure, "Update {Revision} of deployment {DeploymentId}: the outcome at the Runtime Manager is not known; restoring the previous configuration there.", revision, deploymentId);
            if (!await TryRestorePreviousAsync(deploymentId, name, ownerId, previous, abandon))
                return new UpdateOutcome(UpdateKind.Unresolved, Failure: failure);
            kind = UpdateKind.RolledBack;
            reason = "the update did not finish";
            failure = new RuntimeException("The update did not finish.", failure);   // no status of its own: what the Runtime Manager (or a proxy) said is not something to repeat to the user
        }

        switch (kind)
        {
            case UpdateKind.NotRestored:
                logger.LogError(failure, "Update {Revision} of deployment {DeploymentId} failed and the previous version could not be restored; the Runtime Manager keeps trying.", revision, deploymentId);
                return await FinishRollbackAsync(kind, deploymentId, revision, DeploymentRepository.StatusFailed,
                    $"The update failed ({reason}) and the previous version could not be restored yet; it is being retried automatically.", failure);
            case UpdateKind.RolledBack:
                logger.LogWarning("Update {Revision} of deployment {DeploymentId} failed ({Reason}); the previous version runs again.", revision, deploymentId, reason);
                return await FinishRollbackAsync(kind, deploymentId, revision, await LiveStatusAsync(deploymentId, DeploymentRepository.StatusStarting),
                    $"The update failed ({reason}); the previous version was restored.", failure);
            default:
                logger.LogWarning("Update {Revision} of deployment {DeploymentId} was refused before anything changed ({Reason}).", revision, deploymentId, reason);
                return await FinishRollbackAsync(UpdateKind.NothingChanged, deploymentId, revision, await LiveStatusAsync(deploymentId, DeploymentRepository.StatusRunning),
                    $"The update was refused ({reason}); nothing was changed.", failure);
        }
    }

    private static UpdateKind Classify(Exception failure) => failure switch
    {
        // The environment could not be opened, so nothing at all was sent to the Runtime Manager.
        EnvironmentProtectionException => UpdateKind.NothingChanged,
        RuntimeException { RolledBack: true } => UpdateKind.RolledBack,
        RuntimeException { RolledBack: false } => UpdateKind.NotRestored,
        // An answer without the header is a refusal BEFORE anything changed (validation, unknown/being-deleted deployment, capacity), or a delete that won (the row says so).
        RuntimeException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Conflict or HttpStatusCode.ServiceUnavailable } => UpdateKind.NothingChanged,
        // Everything else says nothing about what happened: a timeout, a socket error, a 500 or 502 without the header, a bug.
        _ => UpdateKind.Unresolved,
    };

    /// <summary>Puts the previous configuration on the Runtime Manager. False when that did not succeed (the caller leaves the update for the reconciliation).</summary>
    private async Task<bool> TryRestorePreviousAsync(string deploymentId, string name, string ownerId, DeploymentConfig previous, CancellationToken abandon)
    {
        try
        {
            await runtime.ReplaceAsync(ToStartRequest(deploymentId, name, ownerId, previous, protector), abandon);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not restore the previous configuration of deployment {DeploymentId} at the Runtime Manager; the reconciliation retries.", deploymentId);
            return false;
        }
    }

    private async Task<UpdateOutcome> FinishRollbackAsync(UpdateKind kind, string deploymentId, int revision, string status, string lastError, Exception failure)
    {
        bool applied;
        try
        {
            applied = await repo.RollbackUpdateAsync(deploymentId, revision, status, lastError, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The row keeps its marker and the saved configuration: the reconciliation rolls it back later.
            logger.LogError(ex, "Could not record the rollback of update {Revision} of deployment {DeploymentId}; the reconciliation resolves it.", revision, deploymentId);
            return new UpdateOutcome(UpdateKind.Unresolved, Failure: failure);
        }
        return applied ? new UpdateOutcome(kind, Failure: failure) : await LostAsync(deploymentId, failure);
    }

    // ---- the Runtime Manager said yes -----------------------------------------------------------------------------------------------

    private async Task<UpdateOutcome> CompleteAsync(string deploymentId, int revision, StartResponse response)
    {
        try
        {
            // A delete may have overtaken the update (the delete is recorded first, and the Runtime Manager may have answered it before the replacement landed).
            var row = await repo.GetAsync(deploymentId, CancellationToken.None);
            if (row is null || row.StoppedAt is not null) return await DeletedAsync(deploymentId);

            // The record says what is really running: the limits Docker verifiably applied. Written BEFORE the update is completed, while the marker still keeps every other update out.
            if (response.AppliedMemoryMb > 0 && response.AppliedDiskMb > 0 && response.AppliedCpuCores > 0)
                await repo.UpdateAppliedLimitsAsync(deploymentId, response.AppliedMemoryMb, response.AppliedCpuCores, response.AppliedDiskMb, CancellationToken.None);

            if (!await repo.CompleteUpdateAsync(deploymentId, revision, time.GetUtcNow(), DeploymentRepository.StatusStarting, CancellationToken.None))
                return await LostAsync(deploymentId, null);

            return new UpdateOutcome(UpdateKind.Updated, Response: response);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Update {Revision} of deployment {DeploymentId} succeeded at the Runtime Manager but could not be recorded; the reconciliation resolves it.", revision, deploymentId);
            return new UpdateOutcome(UpdateKind.Unresolved, Failure: ex);
        }
    }

    /// <summary>A write that is guarded by the revision found nothing to do: the deployment was deleted, or somebody else already resolved this update.</summary>
    private async Task<UpdateOutcome> LostAsync(string deploymentId, Exception? failure)
    {
        var row = await repo.GetAsync(deploymentId, CancellationToken.None);
        if (row is null || row.StoppedAt is not null) return await DeletedAsync(deploymentId);
        logger.LogWarning("Update of deployment {DeploymentId} was resolved by someone else.", deploymentId);
        return new UpdateOutcome(UpdateKind.Unresolved, Failure: failure);
    }

    /// <summary>The delete is in the database, so ask again for the teardown now that the update has stopped: it removes whatever the replacement left.</summary>
    private async Task<UpdateOutcome> DeletedAsync(string deploymentId)
    {
        logger.LogWarning("Deployment {DeploymentId} was deleted while it was being updated; asking the Runtime Manager to remove what the update left.", deploymentId);
        try
        {
            using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await confirmer.TryConfirmAsync(deploymentId, bounded.Token);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The teardown of deleted deployment {DeploymentId} could not be requested; the deletion retry loop will.", deploymentId);
        }
        return new UpdateOutcome(UpdateKind.Deleted);
    }

    private async Task<string> LiveStatusAsync(string deploymentId, string fallback)
    {
        try
        {
            var status = await runtime.GetStatusAsync(deploymentId, CancellationToken.None);
            return status is null ? fallback : status.Status.ToString().ToLowerInvariant();
        }
        catch (Exception)
        {
            return fallback;   // the row said "updating" and is about to be given a status; the reconciliation corrects a stale one
        }
    }

    // ---- interrupted updates (the Deploy API died in the middle) ---------------------------------------------------------------------

    /// <summary>
    /// An update row nobody in this process is running whose marker is older than this process, or older than <see cref="DeployOptions.UpdateInterruptedAfter"/>.
    /// </summary>
    public bool IsInterrupted(Deployment row, DateTimeOffset now) =>
        row.UpdateStartedAt is { } started && !tracker.IsRunning(row.DeploymentId)
        && (started < tracker.ProcessStartedAt || now - started > options.Value.UpdateInterruptedAfter);

    /// <summary>
    /// Resolves every interrupted update by putting the PREVIOUS configuration back on the Runtime Manager (whatever it holds: the old container, the new one, or none) and then
    /// on the row. The deployment is never deleted and its saved configuration is never dropped before it is restored. Returns how many were resolved.
    /// </summary>
    public async Task<int> RecoverInterruptedAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var rows = await repo.GetInterruptedUpdatesAsync(now, 100, ct);
        var resolved = 0;
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsInterrupted(row, now)) continue;
            try { if (await RecoverOneAsync(row, ct)) resolved++; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Recovering the interrupted update of deployment {DeploymentId} failed; it is retried at the next pass.", row.DeploymentId);
            }
        }
        return resolved;
    }

    private async Task<bool> RecoverOneAsync(Deployment listed, CancellationToken ct)
    {
        var id = listed.DeploymentId;
        if (!tracker.TryEnter(id)) return false;
        try
        {
            // Look again, with the lock held: the snapshot may be stale (the update was resolved, or the deployment deleted, since it was read).
            var row = await repo.GetAsync(id, ct);
            if (row is null || row.StoppedAt is not null || row.UpdateStartedAt is null || row.Revision != listed.Revision) return false;

            var previous = DeploymentConfig.TryParse(row.PreviousConfigJson);
            if (previous is null)
            {
                logger.LogCritical("Deployment {DeploymentId} ({Name}): an update was interrupted and its saved configuration is missing or unreadable. NOT touching the deployment; it needs an operator.", id, row.Name);
                return false;
            }

            ContainerStatusResponse? held;
            try { held = await runtime.GetStatusAsync(id, ct); }
            catch (RuntimeException ex) { logger.LogWarning("Interrupted update of deployment {DeploymentId}: the Runtime Manager did not answer ({Reason}); retried at the next pass.", id, ex.Message); return false; }

            if (tracker.RecoveryFailures(id) >= options.Value.UpdateRecoveryMaxAttempts)
            {
                // Bounded: the record gets the previous configuration back and says so (and a new update can be pushed); from then on the ordinary rules apply to it, including
                // "the Runtime Manager does not hold it".
                logger.LogError("Interrupted update of deployment {DeploymentId}: the previous configuration could not be put back after {Attempts} attempts; giving up (the record keeps the previous configuration).", id, tracker.RecoveryFailures(id));
                tracker.ClearRecoveryFailures(id);
                return await RollbackRecordAsync(row, DeploymentRepository.StatusFailed, "The update was interrupted and the previous version could not be restored automatically.", ct);
            }

            try
            {
                var request = ToStartRequest(id, row.Name, row.UserId.ToString("D"), previous, protector);
                if (held is null)
                {
                    // The Runtime Manager does not hold the deployment (its container was removed by the interrupted replacement and nothing replaced it, or it restarted and lost it):
                    // there is nothing to replace, so the previous configuration is STARTED. Without this the ordinary rule for a deployment the Runtime Manager does not know would delete it.
                    logger.LogWarning("Interrupted update of deployment {DeploymentId}: the Runtime Manager does not hold it; starting the previous configuration.", id);
                    await runtime.StartAsync(request with { Subdomains = row.RoutedSubdomains(now: time.GetUtcNow()) }, ct);
                }
                else
                {
                    await runtime.ReplaceAsync(request, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                tracker.RecordRecoveryFailure(id);
                logger.LogWarning(ex, "Interrupted update of deployment {DeploymentId}: putting the previous configuration back failed (attempt {Attempt} of {Max}).", id, tracker.RecoveryFailures(id), options.Value.UpdateRecoveryMaxAttempts);
                return false;
            }

            tracker.ClearRecoveryFailures(id);
            logger.LogWarning("Interrupted update of deployment {DeploymentId}: the previous configuration runs again.", id);
            return await RollbackRecordAsync(row, DeploymentRepository.StatusStarting, "The update was interrupted; the previous version was restored.", ct);
        }
        finally
        {
            tracker.Leave(id);
        }
    }

    private async Task<bool> RollbackRecordAsync(Deployment row, string status, string lastError, CancellationToken ct)
    {
        if (await repo.RollbackUpdateAsync(row.DeploymentId, row.Revision, status, lastError, ct)) return true;

        // Not applied: the deployment was deleted meanwhile (the Runtime Manager may have been asked to restore it after the delete was answered), or somebody resolved the update.
        var after = await repo.GetAsync(row.DeploymentId, CancellationToken.None);
        if (after is null || after.StoppedAt is not null) await DeletedAsync(row.DeploymentId);
        return false;
    }

    // ---- shared ---------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The start request for a configuration of a deployment. The owner is the deployment's own user, never a client value. The environment is opened here, from its stored form
    /// (throws <see cref="EnvironmentProtectionException"/> when it cannot be).
    /// </summary>
    internal static StartRequest ToStartRequest(string deploymentId, string name, string ownerId, DeploymentConfig config, IEnvironmentProtector protector) => new()
    {
        DeploymentId = deploymentId,
        DeploymentName = name,
        ImageRef = config.ImageRef,
        OwnerId = ownerId,
        Port = config.Port,
        MemoryMb = config.MemoryMb,
        CpuCores = config.CpuCores,
        DiskMb = config.DiskMb,
        PidsLimit = DeployEndpoints.RuntimePidsLimit,
        HealthCheckPath = config.HealthCheckPath,
        EnvVars = protector.Unprotect(config.EnvVarsJson),
    };
}

public static class DeploymentUpdateServices
{
    public static IServiceCollection AddDeploymentUpdates(this IServiceCollection services)
    {
        services.AddSingleton<UpdateTracker>();
        services.AddScoped<DeploymentUpdater>();
        services.AddScoped<DeploymentLifecycle>();   // stop and start without deleting (same tracker, same row lock)
        services.AddScoped<DeploymentHistory>();     // the activity history; needs an IDeploymentEventStore
        return services;
    }
}
