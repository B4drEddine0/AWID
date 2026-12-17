using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>
/// Background service that reconciles the Deploy database against the Runtime Manager state.
/// Runs once at startup and then every 5 minutes.
///
/// Reconciliation rules (for rows that are still wanted, i.e. not stopped):
/// <list type="bullet">
///   <item>DB active, Runtime knows it → copy its status.</item>
///   <item>DB "starting", Runtime does not know it, and the row is younger than <see cref="DeployOptions.StartGrace"/> → leave it: a start that is queued or still
///         pulling an image is not a missing deployment. (The Runtime Manager itself reports an in-flight start as Starting.)</item>
///   <item>DB active, Runtime does not know it otherwise → the deployment is gone or its start never completed. The row is NOT simply marked stopped: it
///         becomes "deleting" (a start that never completed: "failed") through the same durable path as a user's delete, so anything a late start leaves behind is
///         removed and confirmed by <see cref="DeletionRetryService"/>.</item>
///   <item>An update in progress ("updating") → never deleted, restarted or re-labelled. One that nobody runs any more (the Deploy API died in the middle) is first rolled
///         back by <see cref="DeploymentUpdater.RecoverInterruptedAsync"/>: the previous configuration is put back on the Runtime Manager and on the row.</item>
///   <item>A STOPPED deployment (its owner or an administrator stopped it; <see cref="Deployment.StopRequestedAt"/>) → never recovered, never deleted for being absent: a stop that was
///         not confirmed is finished, a start that nobody runs any more is resolved, and anything the Runtime Manager still holds for it is stopped (<see cref="DeploymentLifecycle.ReconcileAsync"/>).</item>
///   <item>Runtime unreachable → leave unchanged (Runtime may be starting).</item>
/// </list>
/// </summary>
public sealed class ReconciliationService(
    IServiceScopeFactory scopeFactory,
    IOptions<DeployOptions> options,
    TimeProvider time,
    ILogger<ReconciliationService> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Short initial delay so the HTTP server starts accepting connections before we hammer the Runtime.
        await Task.Delay(InitialDelay, stoppingToken);

        await ReconcileAsync(stoppingToken);

        using var timer = new PeriodicTimer(ReconcileInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await ReconcileAsync(stoppingToken);
        }
    }

    /// <summary>
    /// The database is the authority for what is wanted. The Runtime Manager says what it HOLDS; anything held for a deployment whose row says it is no longer wanted
    /// and whose delete was confirmed is an ORPHAN (a start that outran its delete, a request handler that died, a Runtime Manager restart) and is removed through
    /// the same idempotent delete. Rows that are still wanted, and deletes that are still pending (the retry loop owns those), are left alone. IDs are never reused,
    /// so a deployment that is starting can never be mistaken for an orphan. A held deployment with no row at all is logged critically and removed only when
    /// <see cref="DeployOptions.RemoveUnknownDeployments"/> is set (see its comment). Returns the number of orphans a delete was requested for.
    /// </summary>
    internal async Task<int> SweepOrphansAsync(IDeploymentRepository repo, IRuntimeClient runtime, DeletionConfirmer confirmer, CancellationToken ct)
    {
        var held = await runtime.ListDeploymentIdsAsync(ct);   // throws when the Runtime Manager cannot say: nothing is swept on a guess
        if (held.Count == 0) return 0;

        var rows = (await repo.GetByIdsAsync(held, ct)).ToDictionary(r => r.DeploymentId, StringComparer.Ordinal);
        var removed = 0;
        foreach (var id in held)
        {
            ct.ThrowIfCancellationRequested();
            if (!rows.TryGetValue(id, out var row))
            {
                logger.LogCritical("ReconciliationService: the Runtime Manager holds deployment {Id} but the database has no record of it. {Action}", id,
                    options.Value.RemoveUnknownDeployments ? "Removing it (Deploy:RemoveUnknownDeployments is set)." : "NOT removing it (Deploy:RemoveUnknownDeployments is not set): is the database a restored or wrong one?");
                if (!options.Value.RemoveUnknownDeployments) continue;
            }
            else if (row.StoppedAt is null || row.DeleteConfirmedAt is null)
            {
                continue;   // still wanted, or its delete is pending (the retry loop's job)
            }
            else
            {
                logger.LogWarning("ReconciliationService: orphan: the Runtime Manager still holds deployment {Id} ({Name}) although its deletion was confirmed; removing it.", id, row.Name);
            }

            try { if (await confirmer.TryConfirmAsync(id, ct)) removed++; }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "ReconciliationService: removing orphan {Id} failed; it is retried at the next pass", id); }
        }
        return removed;
    }

    // Consecutive failed recoveries per deployment (in memory: it starts over with the process, which is the safe direction).
    private readonly Dictionary<string, int> _recoveryAttempts = new(StringComparer.Ordinal);

    /// <summary>
    /// Starts a deployment the database wants but the Runtime Manager reports as stopped, from the stored start parameters. Bounded:
    /// after <see cref="DeployOptions.RecoveryMaxAttempts"/> consecutive failures it is marked crashlooping and left alone. A refusal that says "not now"
    /// (503: the firewall verdict, capacity) is not the deployment's fault and is not counted. A delete that overtook the recovery is re-asserted afterwards,
    /// as for a new start. Returns true when a recovery was attempted (so the stale "stopped" status is not copied into the row).
    /// </summary>
    private async Task<bool> TryRecoverAsync(IDeploymentRepository repo, IRuntimeClient runtime, DeletionConfirmer confirmer, IEnvironmentProtector protector, Deployment row, CancellationToken ct)
    {
        _recoveryAttempts.TryGetValue(row.DeploymentId, out var attempts);
        if (attempts >= options.Value.RecoveryMaxAttempts)
        {
            if (row.Status != DeploymentRepository.StatusCrashLooping)
            {
                logger.LogError("ReconciliationService: deployment {Id} ({Name}) stopped again after {Attempts} recoveries; marking it crashlooping.", row.DeploymentId, row.Name, attempts);
                await repo.UpdateStatusAsync(row.DeploymentId, DeploymentRepository.StatusCrashLooping, $"It stopped again after {attempts} automatic restarts.", ct);
                await RecordSystemEventAsync(row, DeploymentEventTypes.CrashLooping, $"It stopped again after {attempts} automatic restarts and is no longer restarted automatically. Look at its logs, fix it and push a new version.");
            }
            return true;
        }

        // The stored environment is opened only here, to start the container; if it cannot be (a lost key ring, damaged text) the deployment is NOT started without it.
        Dictionary<string, string> env;
        try { env = protector.Unprotect(row.EnvVarsJson); }
        catch (EnvironmentProtectionException ex) { logger.LogError(ex, "ReconciliationService: the stored environment of {Id} cannot be read; not restarting it.", row.DeploymentId); return false; }

        var request = new Awid.Runtime.StartRequest
        {
            DeploymentId = row.DeploymentId, DeploymentName = row.Name, ImageRef = row.ImageRef, OwnerId = row.UserId.ToString("D"), Port = row.Port,
            MemoryMb = row.MemoryMb, CpuCores = row.CpuCores, DiskMb = row.DiskMb, PidsLimit = DeployEndpoints.RuntimePidsLimit, HealthCheckPath = row.HealthCheckPath, EnvVars = env,
            Subdomains = row.RoutedSubdomains(time.GetUtcNow()),
        };

        try
        {
            await runtime.StartAsync(request, ct);
        }
        catch (RuntimeException ex) when (ex.StatusCode is System.Net.HttpStatusCode.ServiceUnavailable or System.Net.HttpStatusCode.Conflict)
        {
            logger.LogWarning("ReconciliationService: not restarting {Id} now ({Reason}); it is tried again at the next pass.", row.DeploymentId, ex.Detail ?? ex.Message);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _recoveryAttempts[row.DeploymentId] = attempts + 1;
            logger.LogWarning(ex, "ReconciliationService: restarting stopped deployment {Id} failed (attempt {Attempt} of {Max}).", row.DeploymentId, attempts + 1, options.Value.RecoveryMaxAttempts);
            return true;
        }

        _recoveryAttempts[row.DeploymentId] = attempts + 1;   // counted now, cleared when it is seen running
        logger.LogWarning("ReconciliationService: deployment {Id} ({Name}) was stopped; started it again (attempt {Attempt}).", row.DeploymentId, row.Name, attempts + 1);

        // A delete may have overtaken the recovery: the intent is in the database, so look again and remove what the start created.
        var after = await repo.GetAsync(row.DeploymentId, CancellationToken.None);
        if (after is null || after.StoppedAt is not null)
        {
            using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await confirmer.TryConfirmAsync(row.DeploymentId, bounded.Token);
            return true;
        }

        await repo.UpdateStatusAsync(row.DeploymentId, DeploymentRepository.StatusStarting, null, ct);
        await RecordSystemEventAsync(row, DeploymentEventTypes.Recovered, "It had stopped unexpectedly and was started again automatically.");
        return true;
    }

    // The history writer is scoped (it uses the database): its own scope per write, disposed at once.
    private async Task RecordSystemEventAsync(Deployment row, string type, string message)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DeploymentHistory>().RecordAsync(row, type, DeploymentActors.System, message);
    }

    internal async Task ReconcileAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var repo = scope.ServiceProvider.GetRequiredService<IDeploymentRepository>();
            var runtime = scope.ServiceProvider.GetRequiredService<IRuntimeClient>();

            // If the Runtime Manager is unreachable, skip this cycle entirely.
            if (!await runtime.IsAvailableAsync(ct))
            {
                logger.LogWarning("ReconciliationService: Runtime Manager not reachable, skipping reconciliation.");
                return;
            }

            // First: what the Runtime Manager holds that the database says nobody wants.
            try
            {
                var confirmer = scope.ServiceProvider.GetRequiredService<DeletionConfirmer>();
                var orphans = await SweepOrphansAsync(repo, runtime, confirmer, ct);
                if (orphans > 0) logger.LogWarning("ReconciliationService: {Count} orphaned deployment(s) removed.", orphans);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "ReconciliationService: the orphan sweep could not run; the status reconciliation goes on.");
            }

            // Then the updates the Deploy API died in the middle of: the previous configuration is put back (on the Runtime Manager, then on the row) BEFORE the status rules
            // below look at the row, so a deployment whose update was interrupted is never mistaken for one that is gone.
            try
            {
                var resolved = await scope.ServiceProvider.GetRequiredService<DeploymentUpdater>().RecoverInterruptedAsync(ct);
                if (resolved > 0) logger.LogWarning("ReconciliationService: {Count} interrupted update(s) rolled back.", resolved);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "ReconciliationService: the recovery of interrupted updates could not run; the status reconciliation goes on.");
            }

            var active = await repo.GetAllActiveAsync(ct);
            if (active.Count == 0) return;

            logger.LogInformation("ReconciliationService: reconciling {Count} active deployments.", active.Count);

            int orphaned = 0, updated = 0, inFlight = 0, recovered = 0, updating = 0, stopped = 0;
            foreach (var deployment in active)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // An update owns the row (and the container it replaces) until it completes or rolls back: the Runtime Manager's momentary view of a deployment that is being
                    // replaced is not a reason to delete, restart or re-label it. An update that nobody runs any more was handled above (or is retried at the next pass).
                    if (deployment.UpdateStartedAt is not null)
                    {
                        updating++;
                        continue;
                    }

                    // Stopped on purpose: it exists but must not run. Never recovered, never deleted for being absent from the Runtime Manager.
                    if (deployment.StopRequestedAt is not null)
                    {
                        stopped++;
                        var did = await scope.ServiceProvider.GetRequiredService<DeploymentLifecycle>().ReconcileAsync(deployment, ct);
                        if (did is not null) logger.LogInformation("ReconciliationService: stopped deployment {Id}: {What}.", deployment.DeploymentId, did);
                        if (scope.ServiceProvider.GetService<AddressService>() is { } stoppedAddresses) await stoppedAddresses.SyncAsync(deployment, running: false, ct);
                        continue;
                    }

                    var status = await runtime.GetStatusAsync(deployment.DeploymentId, ct);
                    var now = time.GetUtcNow();

                    if (status is null)
                    {
                        // A start that has not reached (or is queued behind) the Runtime Manager is not a missing deployment.
                        if (deployment.Status == DeploymentRepository.StatusStarting && now - deployment.CreatedAt < options.Value.StartGrace)
                        {
                            inFlight++;
                            continue;
                        }

                        // Not known to the Runtime Manager: gone, or its start never completed. Through the durable delete path, never a bare "stopped".
                        var neverStarted = deployment.Status == DeploymentRepository.StatusStarting;
                        logger.LogWarning(
                            "ReconciliationService: deployment {Id} ({Name}) not found in Runtime Manager — {Outcome}.",
                            deployment.DeploymentId, deployment.Name, neverStarted ? "its start did not complete; cleaning up" : "marking it deleted");
                        await repo.RequestDeletionAsync(deployment.DeploymentId, now,
                            neverStarted ? DeploymentRepository.StatusFailed : DeploymentRepository.StatusDeleting,
                            neverStarted ? "The start did not complete." : "The Runtime Manager has no record of this deployment.", ct);
                        await scope.ServiceProvider.GetRequiredService<DeploymentHistory>().RecordAsync(deployment, DeploymentEventTypes.Failed, DeploymentActors.System,
                            neverStarted ? "Its first start did not complete; it was removed." : "The runtime no longer had this deployment; it was removed.");
                        orphaned++;
                    }
                    else
                    {
                        var runtimeStatus = status.Status.ToString().ToLowerInvariant();

                        // The Runtime Manager reports a start that is still in flight as Starting (and a delete as Stopping). Any other status means the first start is over -
                        // also when the create handler died before it could say so (a Deploy API restart), which would otherwise leave the deployment un-updatable.
                        if (deployment.CreationCompletedAt is null && status.Status is not (DeploymentStatus.Starting or DeploymentStatus.Stopping))
                            await repo.MarkCreationCompletedAsync(deployment.DeploymentId, now, ct);

                        if (status.Status == DeploymentStatus.Running) _recoveryAttempts.Remove(deployment.DeploymentId);   // seen healthy: the count starts over

                        // It is served where its row says (a change that was not confirmed, a Runtime Manager that restarted), and a previous address ends when its time is over.
                        if (deployment.Subdomain is not null && scope.ServiceProvider.GetService<AddressService>() is { } addresses)
                        {
                            try { await addresses.SyncAsync(deployment, running: status.Status is not (DeploymentStatus.Stopped or DeploymentStatus.Stopping), ct); }
                            catch (RuntimeException ex) { logger.LogWarning(ex, "ReconciliationService: the address of {Id} could not be applied; retried at the next pass.", deployment.DeploymentId); }
                        }

                        // The database still wants it and the Runtime Manager reports it STOPPED (its container exists but is not running: a VM or Docker restart, a crash).
                        // Containers have no restart policy, so nobody else will start it. The Deploy API owns "what is wanted" and has everything needed in its row.
                        if (status.Status == DeploymentStatus.Stopped && options.Value.RecoveryMaxAttempts > 0
                            && await TryRecoverAsync(repo, runtime, scope.ServiceProvider.GetRequiredService<DeletionConfirmer>(), scope.ServiceProvider.GetRequiredService<IEnvironmentProtector>(), deployment, ct))
                        {
                            recovered++;
                            continue;
                        }

                        if (deployment.Status != runtimeStatus)
                        {
                            await repo.UpdateStatusAsync(deployment.DeploymentId, runtimeStatus, status.LastError, ct);
                            updated++;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "ReconciliationService: error reconciling deployment {Id}", deployment.DeploymentId);
                }
            }

            logger.LogInformation(
                "ReconciliationService: complete. {Updated} status updates, {Orphaned} orphaned deployments queued for cleanup, {InFlight} starts in flight, {Recovered} stopped deployments started again, {Updating} updates in progress left alone, {Stopped} deliberately stopped.",
                updated, orphaned, inFlight, recovered, updating, stopped);
        }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (Exception ex)
        {
            logger.LogError(ex, "ReconciliationService: unhandled error during reconciliation.");
        }
    }
}
