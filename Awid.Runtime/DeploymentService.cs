using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace Awid.Runtime;

public sealed class InvalidStartRequestException(IReadOnlyList<string> problems) : ArgumentException("Invalid start request: " + string.Join(" ", problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

public sealed class DeploymentExistsException(string deploymentId) : InvalidOperationException($"Deployment {deploymentId} already exists.");

/// <summary>A start request for a deployment that was deleted a moment ago: it was delayed in flight and the delete overtook it. Nothing is created.</summary>
public sealed class DeploymentDeletedException(string deploymentId)
    : InvalidOperationException($"Deployment {deploymentId} was deleted; it will not be started.");

public sealed class DeploymentStoppingException(string deploymentId)
    : InvalidOperationException($"Deployment {deploymentId} is being deleted; retry the delete, then start again.");

public enum RestartOutcome
{
    Restarted,
    /// <summary>Another lifecycle operation holds the deployment right now; try again next round.</summary>
    Busy,
    /// <summary>Not registered, being deleted, still provisioning, or in a state a health checker does not act on.</summary>
    Skipped,
    /// <summary>The firewall verdict is not good: nothing was attempted and nothing was counted.</summary>
    GateClosed,
    CrashLooping,
    Failed,
}

/// <summary>
/// The only place that starts, restarts and deletes deployments. Every operation holds the deployment's lock
/// (<see cref="KeyedLocks.DeploymentKey"/>), so a delete, a start, a health-check restart and a reconciliation of the same
/// deployment can never interleave.
///
/// DELETE. Marks the deployment <see cref="DeploymentStatus.Stopping"/> in the registry BEFORE it touches anything, then: stops the container
/// (an exited container is never re-exposed, so a restart of this process in the middle of a delete cannot publish the tenant again), removes the
/// route, removes the container and its anonymous volumes, detaches Caddy and removes the network. A failed delete leaves it Stopping: it is retried
/// (by the Deploy API until it gets 204/404, and by the reconciler), it is never restarted by the health checker, and it never loses its registry entry
/// half way. A delete cancels a start of the same deployment that is still in flight (a long image pull) instead of waiting behind it.
///
/// START. Admission (capacity) first, then the deployment is registered as provisioning (reported as Starting, never health-checked), then the
/// container is created and verified and the route published. A failure removes the placeholder and everything the start created.
/// </summary>
public sealed class DeploymentService(
    ContainerManager containers,
    CaddyClient caddy,
    DeploymentRegistry registry,
    KeyedLocks locks,
    IFirewallGate gate,
    CapacityManager capacity,
    IOptions<RuntimeOptions> options,
    ILogger<DeploymentService> logger)
{
    // The start that is in flight (or waiting for the lock) per deployment; a delete cancels it.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _starts = new(StringComparer.Ordinal);

    /// <summary>Validates, admits, then creates the network and container, attaches Caddy and registers the public route.</summary>
    public async Task<StartResponse> StartAsync(StartRequest request, CancellationToken ct)
    {
        var problems = RequestValidator.Validate(request, options.Value);
        if (problems.Count > 0) throw new InvalidStartRequestException(problems);

        var id = request.DeploymentId;

        // Registered BEFORE the lock is awaited, so a delete that arrives while this start waits, or is pulling, can cancel it.
        using var startCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _starts[id] = startCts;
        try
        {
            using var held = await locks.LockAsync(KeyedLocks.DeploymentKey(id), startCts.Token);
            return await StartLockedAsync(request, startCts.Token);
        }
        finally
        {
            _starts.TryRemove(new KeyValuePair<string, CancellationTokenSource>(id, startCts));
        }
    }

    private async Task<StartResponse> StartLockedAsync(StartRequest request, CancellationToken ct)
    {
        var id = request.DeploymentId;

        if (registry.IsStopping(id)) throw new DeploymentStoppingException(id);
        if (registry.WasRecentlyDeleted(id)) throw new DeploymentDeletedException(id);
        if (registry.Get(id) is { Status: DeploymentStatus.Running or DeploymentStatus.Starting }) throw new DeploymentExistsException(id);

        // Capacity: check and reservation are one critical section; the reservation is held until this start has finished.
        using var reservation = await capacity.AdmitAsync(request, ContainerManager.ClampLimits(request, options.Value), ct);

        var prior = registry.BeginProvisioning(request);

        StartedContainer started;
        try
        {
            started = await containers.StartAsync(request, ct);
        }
        catch
        {
            registry.AbortProvisioning(id, prior);   // ContainerManager has already removed what it created
            throw;
        }

        try
        {
            // Re-reads the firewall verdict right before the route is written (the pull and start before it can outlast a verdict).
            await caddy.UpsertRouteAsync(id, request.DeploymentName, started.ContainerIp, request.Port, ct);
            if (!registry.CompleteProvisioning(id, started.ContainerId, started.ContainerIp))
                throw new DeploymentStoppingException(id);
        }
        catch
        {
            // No route means no public traffic: do not leave a half-started deployment (container, attachment, network, route) behind. A failure
            // of this clean-up is logged; it must not replace the error the caller is about to see.
            registry.AbortProvisioning(id, prior);
            await TryCleanUpAsync(id);
            throw;
        }

        return new StartResponse
        {
            DeploymentId = id,
            ContainerId = started.ContainerId,
            PublicUrl = $"https://{request.DeploymentName}.{options.Value.PublicDomain}",
            AppliedMemoryMb = started.Applied.MemoryMb,
            AppliedCpuCores = started.Applied.CpuCores,
            AppliedDiskMb = started.Applied.DiskMb,
            AppliedPidsLimit = started.Applied.PidsLimit,
        };
    }

    /// <summary>Deletes a deployment: container stopped first (it can no longer be re-exposed), then the route, the container, Caddy's attachment and the network.</summary>
    public async Task StopAsync(string deploymentId, CancellationToken ct)
    {
        TenantNaming.RequireDeploymentId(deploymentId);

        // A start of this deployment that is still pulling is cancelled instead of being waited for; it cleans up after itself.
        if (_starts.TryGetValue(deploymentId, out var starting))
        {
            try { starting.Cancel(); }
            catch (ObjectDisposedException) { /* it finished meanwhile */ }
        }

        using var held = await locks.LockAsync(KeyedLocks.DeploymentKey(deploymentId), ct);
        await StopLockedAsync(deploymentId, ct);
    }

    /// <summary>The teardown itself; the caller holds the deployment's lock. Idempotent, so a retry continues where a failure stopped.</summary>
    internal async Task StopLockedAsync(string deploymentId, CancellationToken ct)
    {
        registry.BeginStopping(deploymentId);              // before anything is torn down: nothing may bring it back from here on
        await containers.StopContainerAsync(deploymentId, ct);   // exited from here on: a restart of this process cannot publish it again
        await caddy.RemoveRouteAsync(deploymentId, ct);
        await containers.StopAsync(deploymentId, ct);      // container + its anonymous volumes, Caddy attachment, network
        registry.Remove(deploymentId);                     // only now is it gone, and the Stopping tombstone with it
        registry.MarkDeleted(deploymentId);                // a start request that was delayed in flight and arrives after this must not create it
    }

    /// <summary>
    /// Restarts an unhealthy deployment from its stored request. Never blocks on a busy deployment, never touches one that is being
    /// deleted or still provisioning, and checks the firewall BEFORE counting an attempt: a closed gate is not a failed restart and can never lead to CrashLooping.
    /// </summary>
    public async Task<RestartOutcome> TryRestartAsync(string deploymentId, CancellationToken ct)
    {
        using var held = locks.TryLock(KeyedLocks.DeploymentKey(deploymentId));
        if (held is null) return RestartOutcome.Busy;

        var state = registry.Get(deploymentId);
        if (state is null || registry.IsStopping(deploymentId) || !DeploymentRegistry.IsMonitored(state)) return RestartOutcome.Skipped;

        var verdict = await gate.CheckAsync(ct);
        if (!verdict.Ok)
        {
            logger.LogWarning("Not restarting deployment {DeploymentId}: firewall not verified ({Reason}); the attempt is not counted", deploymentId, verdict.Reason);
            return RestartOutcome.GateClosed;
        }

        var restartCount = registry.IncrementRestarts(deploymentId);
        if (restartCount >= options.Value.RestartFailuresBeforeCrashLoop)
        {
            logger.LogError("Deployment {DeploymentId} has restarted {Count} times — marking as CrashLooping", deploymentId, restartCount);
            registry.SetStatus(deploymentId, DeploymentStatus.CrashLooping, $"Exceeded {restartCount} restart attempts");
            return RestartOutcome.CrashLooping;
        }

        logger.LogWarning("Restarting deployment {DeploymentId} (restart #{RestartCount})", deploymentId, restartCount);
        registry.SetStatus(deploymentId, DeploymentStatus.Starting, null);

        try
        {
            // Not an admission, but a reservation: the old container is removed before the new one exists, and in that window Docker shows neither.
            using var reservation = await capacity.HoldAsync(deploymentId, ContainerManager.ClampLimits(state.StartRequest, options.Value), ct);

            var (newContainerId, newContainerIp) = await containers.StartAsync(state.StartRequest, ct);
            await caddy.UpsertRouteAsync(deploymentId, state.StartRequest.DeploymentName, newContainerIp, state.StartRequest.Port, ct);
            registry.RecordRestart(deploymentId, newContainerId, newContainerIp);
            logger.LogInformation("Deployment {DeploymentId} restarted successfully", deploymentId);
            return RestartOutcome.Restarted;
        }
        catch (FirewallNotVerifiedException)
        {
            // The verdict closed between the check above and the exposure (container attach or route): take the attempt back, and do not
            // leave the new, unrouted container running.
            registry.UndoRestartAttempt(deploymentId, state);
            await TryCleanUpAsync(deploymentId);
            return RestartOutcome.GateClosed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to restart deployment {DeploymentId}", deploymentId);
            registry.SetStatus(deploymentId, DeploymentStatus.Failed, ex.Message);
            return RestartOutcome.Failed;
        }
    }

    private async Task TryCleanUpAsync(string deploymentId)
    {
        try { await caddy.RemoveRouteAsync(deploymentId, CancellationToken.None); }
        catch (Exception cleanup) { logger.LogError(cleanup, "Clean-up of the route of {DeploymentId} failed; the reconciler will retry", deploymentId); }
        try { await containers.StopAsync(deploymentId, CancellationToken.None); }
        catch (Exception cleanup)
        {
            logger.LogError(cleanup, "Clean-up after a failed start of {DeploymentId} also failed; the reconciler will retry", deploymentId);
        }
    }
}
