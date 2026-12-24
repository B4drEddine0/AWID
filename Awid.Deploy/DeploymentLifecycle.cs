using System.Net;
using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

public enum LifecycleKind
{
    /// <summary>Nothing was begun; <see cref="LifecycleResult.Refusal"/> says why.</summary>
    Refused,
    /// <summary>The deployment is stopped (the Runtime Manager confirmed it, or it already was).</summary>
    Stopped,
    /// <summary>The stop is recorded but the Runtime Manager did not confirm it; it is retried (the deployment stays "stopping" and receives no traffic once it is confirmed).</summary>
    StopPending,
    /// <summary>The deployment was started again and is meant to run.</summary>
    Started,
    /// <summary>The start failed; the deployment is still stopped (status "failed"). <see cref="LifecycleResult.Problem"/> says why, in words the owner can act on.</summary>
    StartFailed,
    /// <summary>The deployment was deleted while it was being started; the delete wins.</summary>
    Deleted,
}

public sealed record LifecycleResult(LifecycleKind Kind, LifecycleBeginOutcome? Refusal = null, Deployment? Deployment = null, string? Problem = null, HttpStatusCode? RuntimeStatus = null);

/// <summary>
/// Stops and starts deployments WITHOUT deleting them: the same rules for an owner (dashboard, CLI) and an administrator, and the recovery of a stop or a start that did not finish
/// (the Deploy API died in the middle, or the Runtime Manager did not answer). The non-destructive Runtime operation is <see cref="IRuntimeClient.SuspendAsync"/>; the destructive
/// delete (<see cref="IRuntimeClient.StopAsync"/>) is never used here.
///
/// CONCURRENCY. The row's lock decides (see <see cref="Lifecycle"/>): a stop, a start, an update, a restart, an environment change and a delete of one deployment take turns, and the
/// loser is refused with a reason. In this process <see cref="UpdateTracker"/> also keeps two of them from running side by side. Everything after the begin runs to its end even when the
/// caller goes away; only the shutdown of this process interrupts it, and then the reconciliation finishes it (<see cref="ReconcileAsync"/>).
/// </summary>
public sealed class DeploymentLifecycle(
    IDeploymentRepository repo,
    IRuntimeClient runtime,
    UpdateTracker tracker,
    IEnvironmentProtector protector,
    DeletionConfirmer confirmer,
    DeploymentHistory history,
    IOptions<DeployOptions> options,
    TimeProvider time,
    ILogger<DeploymentLifecycle> logger)
{
    /// <param name="stoppedBy">Who the stop is recorded as coming from (<see cref="Lifecycle"/>); default: the administrator for an administrator, the owner otherwise.</param>
    /// <param name="reason">Why, in words, for the timeline (the platform's stops say why).</param>
    public async Task<LifecycleResult> StopAsync(string deploymentId, Guid? ownerId, string actor, CancellationToken abandon, string? stoppedBy = null, string? reason = null)
    {
        if (!tracker.TryEnter(deploymentId)) return new LifecycleResult(LifecycleKind.Refused, LifecycleBeginOutcome.Busy);
        try
        {
            var by = stoppedBy ?? (actor == DeploymentActors.Admin ? Lifecycle.ByAdmin : Lifecycle.ByOwner);
            var begin = await repo.TryBeginStopAsync(deploymentId, ownerId, by, time.GetUtcNow(), CancellationToken.None);
            if (begin.Outcome == LifecycleBeginOutcome.AlreadyStopped) return new LifecycleResult(LifecycleKind.Stopped, Deployment: begin.Deployment);
            if (begin.Outcome != LifecycleBeginOutcome.Started) return new LifecycleResult(LifecycleKind.Refused, begin.Outcome, begin.Deployment);

            var row = begin.Deployment!;
            if (row.StopRequestedAt is null)
                await history.RecordAsync(row, DeploymentEventTypes.StopRequested, actor, reason ?? (actor == DeploymentActors.Admin ? "An administrator stopped the deployment." : null));

            return await SuspendAsync(row, actor, abandon);
        }
        finally
        {
            tracker.Leave(deploymentId);
        }
    }

    private async Task<LifecycleResult> SuspendAsync(Deployment row, string actor, CancellationToken abandon)
    {
        try
        {
            await runtime.SuspendAsync(row.DeploymentId, abandon);
        }
        catch (OperationCanceledException) when (abandon.IsCancellationRequested) { throw; }   // shutting down: "stopping" stays and the reconciliation finishes it
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The stop of deployment {DeploymentId} was not confirmed by the Runtime Manager; it is retried.", row.DeploymentId);
            await repo.MarkStopIncompleteAsync(row.DeploymentId, "The stop has not been confirmed yet; it is retried automatically.", CancellationToken.None);
            await history.RecordAsync(row, DeploymentEventTypes.StopFailed, actor, "The runtime did not confirm the stop yet; it is retried automatically.");
            return new LifecycleResult(LifecycleKind.StopPending, Deployment: row);
        }

        await repo.CompleteStopAsync(row.DeploymentId, CancellationToken.None);
        await history.RecordAsync(row, DeploymentEventTypes.Stopped, actor);
        logger.LogInformation("Deployment {DeploymentId} ({Name}) was stopped by {Actor}.", row.DeploymentId, row.Name, actor);
        return new LifecycleResult(LifecycleKind.Stopped, Deployment: row);
    }

    /// <param name="limits">The limits the owner's plan allows NOW: their running-deployments limit is checked atomically here (null: not counted, an administrator's start).
    /// The saved resources are NOT reduced to them: the caller has refused a start above the current plan before calling (<see cref="PlanLimits.SavedRefusal"/>), so what runs is
    /// exactly what the record says.</param>
    public async Task<LifecycleResult> StartAsync(string deploymentId, Guid? ownerId, string actor, DeployEntitlements? limits, CancellationToken abandon)
    {
        if (!tracker.TryEnter(deploymentId)) return new LifecycleResult(LifecycleKind.Refused, LifecycleBeginOutcome.Busy);
        try
        {
            // An owner's start counts against the plan's ACTIVE limit (checked atomically with the user's other creations and starts); an administrator's does not.
            var begin = await repo.TryBeginStartAsync(deploymentId, ownerId, time.GetUtcNow(), limits?.ActiveDeploymentLimit, CancellationToken.None);
            if (begin.Outcome != LifecycleBeginOutcome.Started) return new LifecycleResult(LifecycleKind.Refused, begin.Outcome, begin.Deployment);

            var row = begin.Deployment!;
            await history.RecordAsync(row, DeploymentEventTypes.StartRequested, actor);

            Dictionary<string, string> environment;
            try { environment = protector.Unprotect(row.EnvVarsJson); }
            catch (EnvironmentProtectionException ex)
            {
                logger.LogError(ex, "The environment of deployment {DeploymentId} cannot be opened; it is not started.", deploymentId);
                return await FailAsync(row, actor, "The environment variables could not be opened, so the deployment was not started. This is a problem of the platform: try again later.", null);
            }

            var request = new StartRequest
            {
                DeploymentId = row.DeploymentId, DeploymentName = row.Name, ImageRef = row.ImageRef, OwnerId = row.UserId.ToString("D"), Port = row.Port,
                MemoryMb = row.MemoryMb, CpuCores = row.CpuCores, DiskMb = row.DiskMb,   // the saved configuration, checked against the current plan by the caller
                PidsLimit = DeployEndpoints.RuntimePidsLimit, HealthCheckPath = row.HealthCheckPath, EnvVars = environment,
                Subdomains = row.RoutedSubdomains(time.GetUtcNow()),
            };

            StartResponse response;
            try
            {
                response = await runtime.StartAsync(request, abandon);
            }
            catch (OperationCanceledException) when (abandon.IsCancellationRequested) { throw; }   // the reconciliation resolves the start after the restart
            catch (Exception ex)
            {
                var status = (ex as RuntimeException)?.StatusCode;
                // A refusal (400, 409, 422, 502, 503) changed nothing on the Runtime Manager: its start cleans up after itself. Anything else (no answer) may still be finishing there:
                // stop it, so that a deployment recorded as stopped is never left running.
                if (status is not (HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable))
                {
                    try { await runtime.SuspendAsync(deploymentId, CancellationToken.None); }
                    catch (Exception cleanup) { logger.LogWarning(cleanup, "After a failed start of {DeploymentId} the Runtime Manager could not be asked to stop it; the reconciliation retries.", deploymentId); }
                }
                logger.LogWarning(ex, "Starting deployment {DeploymentId} failed.", deploymentId);
                return await FailAsync(row, actor, StartProblem(ex), status);
            }

            if (response.AppliedMemoryMb > 0 && response.AppliedDiskMb > 0 && response.AppliedCpuCores > 0)
                await repo.UpdateAppliedLimitsAsync(deploymentId, response.AppliedMemoryMb, response.AppliedCpuCores, response.AppliedDiskMb, CancellationToken.None);

            if (!await repo.CompleteStartAsync(deploymentId, time.GetUtcNow(), CancellationToken.None))
            {
                // Deleted while it was starting: the delete's intent is in the database; remove what the start created.
                using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await confirmer.TryConfirmAsync(deploymentId, bounded.Token);
                return new LifecycleResult(LifecycleKind.Deleted, Deployment: row);
            }

            await history.RecordAsync(row, DeploymentEventTypes.Started, actor);
            logger.LogInformation("Deployment {DeploymentId} ({Name}) was started again by {Actor}.", deploymentId, row.Name, actor);
            return new LifecycleResult(LifecycleKind.Started, Deployment: row);
        }
        finally
        {
            tracker.Leave(deploymentId);
        }
    }

    private async Task<LifecycleResult> FailAsync(Deployment row, string actor, string problem, HttpStatusCode? status)
    {
        await repo.FailStartAsync(row.DeploymentId, problem, CancellationToken.None);
        await history.RecordAsync(row, DeploymentEventTypes.StartFailed, actor, problem);
        return new LifecycleResult(LifecycleKind.StartFailed, Deployment: row, Problem: problem, RuntimeStatus: status);
    }

    /// <summary>What the owner is told about a failed start: what happened and what to do. Never an address, a container or a stack trace.</summary>
    internal static string StartProblem(Exception ex) => (ex as RuntimeException)?.StatusCode switch
    {
        HttpStatusCode.UnprocessableEntity => $"The image was refused: {(ex as RuntimeException)!.Detail ?? "it is not acceptable"}. Push a new version (awid deploy push), then start it.",
        HttpStatusCode.BadGateway => "The image could not be pulled from the registry. Check that it still exists, then start the deployment again.",
        HttpStatusCode.ServiceUnavailable => "The platform has no room for this deployment right now. Try again in a few minutes.",
        HttpStatusCode.Conflict => "The deployment is being changed by something else. Try again in a moment.",
        _ => "The deployment could not be started. Try again; if it keeps failing, look at its logs and its health check path.",
    };

    // ---- recovery --------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// For one STOPPED row (its <see cref="Deployment.StopRequestedAt"/> is set), called by the reconciliation: finishes a stop that was not confirmed, resolves a start that nobody runs
    /// any more (the Deploy API died in the middle), and makes sure the Runtime Manager holds nothing for a deployment that is meant to be stopped. Returns what it did, or null.
    /// </summary>
    public async Task<string?> ReconcileAsync(Deployment row, CancellationToken ct)
    {
        if (tracker.IsRunning(row.DeploymentId)) return null;   // a stop or a start is running in this process right now
        var now = time.GetUtcNow();

        if (row.StartRequestedAt is { } startAt)
        {
            if (now - startAt < options.Value.StartGrace) return null;   // may still be pulling the image
            var status = await runtime.GetStatusAsync(row.DeploymentId, ct);
            if (status is not null && status.Status is not (DeploymentStatus.Stopping or DeploymentStatus.Stopped))
            {
                if (await repo.CompleteStartAsync(row.DeploymentId, now, ct))
                    await history.RecordAsync(row, DeploymentEventTypes.Started, DeploymentActors.System, "The start finished after an interruption.");
                return "start completed";
            }
            try { await runtime.SuspendAsync(row.DeploymentId, ct); } catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogDebug(ex, "Clean-up stop of {Id} failed", row.DeploymentId); }
            await FailAsync(row, DeploymentActors.System, "The start did not complete. Start the deployment again.", null);
            return "start failed";
        }

        if (row.Status == DeploymentRepository.StatusStopping)
        {
            try { await runtime.SuspendAsync(row.DeploymentId, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The stop of {DeploymentId} is still not confirmed; it is retried at the next pass.", row.DeploymentId);
                return null;
            }
            if (await repo.CompleteStopAsync(row.DeploymentId, ct))
                await history.RecordAsync(row, DeploymentEventTypes.Stopped, DeploymentActors.System, "The stop was completed automatically.");
            return "stop completed";
        }

        // Meant to be stopped: if the Runtime Manager holds anything for it (a start that finished late), it is stopped again.
        if (await runtime.GetStatusAsync(row.DeploymentId, ct) is not null)
        {
            logger.LogWarning("Deployment {DeploymentId} is meant to be stopped but the Runtime Manager holds it; stopping it.", row.DeploymentId);
            await runtime.SuspendAsync(row.DeploymentId, ct);
            return "stopped again";
        }
        return null;
    }
}
