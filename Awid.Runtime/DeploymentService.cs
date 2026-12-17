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

/// <summary>A replacement of a deployment the Runtime Manager does not hold (never started here, or lost with a restart of this process): there is nothing to replace. Nothing was changed.</summary>
public sealed class DeploymentNotFoundException(string deploymentId)
    : InvalidOperationException($"Deployment {deploymentId} is not held by the Runtime Manager; there is nothing to replace.");

/// <summary>A replacement of a deployment that is in a state it cannot be replaced from (its start is still in flight). Nothing was changed.</summary>
public sealed class DeploymentNotReplaceableException(string deploymentId, string why)
    : InvalidOperationException($"Deployment {deploymentId} cannot be replaced: {why}.");

/// <summary>
/// A replacement started and failed (<see cref="Exception.InnerException"/> says why). <see cref="RolledBack"/>: the previous container runs again, registered, routed and
/// holding the previous configuration. Otherwise the deployment is recorded as Failed without a container and the health checker keeps trying to restart the PREVIOUS configuration
/// (<see cref="RestoreProblem"/> says why the first attempt did not work).
/// </summary>
public sealed class ReplaceFailedException(Exception cause, bool rolledBack, string? restoreProblem)
    : InvalidOperationException(cause.Message, cause)
{
    public bool RolledBack { get; } = rolledBack;
    public string? RestoreProblem { get; } = restoreProblem;
}

/// <summary>
/// The container of a replacement started but did not become healthy: it stopped running, or did not answer its health path with a success status within
/// <see cref="RuntimeOptions.ReplaceHealthTimeout"/>. Raised inside the replacement attempt, so the attempt is rolled back like any other failure after the old container went away.
/// The message is shown to the user ("The update failed (...); the previous version was restored."): it names the health path and the time, never an address or a container.
/// </summary>
public sealed class ReplacementUnhealthyException(string message) : InvalidOperationException(message);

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
    IHttpClientFactory httpClients,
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

        var priorSubdomains = caddy.SubdomainsOf(id);
        request = WithSubdomains(request);
        var prior = registry.BeginProvisioning(request);

        StartedContainer started;
        try
        {
            started = await containers.StartAsync(request, ct);
        }
        catch
        {
            registry.AbortProvisioning(id, prior);   // ContainerManager has already removed what it created
            caddy.RestoreSubdomains(id, priorSubdomains);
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
            PublicUrl = caddy.PublicUrlOf(id, request.DeploymentName),
            AppliedMemoryMb = started.Applied.MemoryMb,
            AppliedCpuCores = started.Applied.CpuCores,
            AppliedDiskMb = started.Applied.DiskMb,
            AppliedPidsLimit = started.Applied.PidsLimit,
        };
    }

    /// <summary>
    /// Replaces the container of a deployment the Runtime Manager holds with one built from <paramref name="request"/>, keeping everything that makes it the same deployment: its ID,
    /// hostname, Caddy route (same id, replaced in place) and tenant network. The brief downtime is the time between removing the old container and the new one passing its start.
    ///
    /// ORDER (what has not been touched when each step fails): admission (capacity, on the new limits) - nothing; firewall, network check, image pull and verification - the old container
    /// still runs; then the old container is removed, the new one created, verified and started, Caddy attached, and the route replaced. A failure from the removal on is ROLLED BACK:
    /// whatever the attempt left is removed, and the PREVIOUS request is started again and routed (<see cref="RollBackReplacementAsync"/>). The registry never holds a container that
    /// does not exist: while the attempt runs it holds a provisioning placeholder without one, and afterwards the new container, the restored one, or - when even that failed -
    /// a Failed entry without one (the health checker retries it).
    ///
    /// CANCELLATION: a delete of the deployment cancels the attempt and wins (nothing is restored; the delete removes whatever is there). The caller going away does not: the
    /// previous container is restored first, then the cancellation is passed on. Everything holds the deployment's lock, so a replacement, a delete, a health-check restart and a
    /// reconciliation of the same deployment never interleave, and two replacements run one after the other.
    /// </summary>
    /// <exception cref="ReplaceFailedException">The attempt failed after it changed something. Any other exception: nothing was changed.</exception>
    public async Task<StartResponse> ReplaceAsync(StartRequest request, CancellationToken ct)
    {
        var problems = RequestValidator.Validate(request, options.Value);
        if (problems.Count > 0) throw new InvalidStartRequestException(problems);

        var id = request.DeploymentId;

        // Cancelled only by a delete (not linked to the caller): the rollback must outlive a caller that went away, and must yield to a delete.
        using var deleteCts = new CancellationTokenSource();
        _starts[id] = deleteCts;
        try
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct, deleteCts.Token);
            using var held = await locks.LockAsync(KeyedLocks.DeploymentKey(id), attempt.Token);
            return await ReplaceLockedAsync(request, deleteCts, attempt.Token);
        }
        finally
        {
            _starts.TryRemove(new KeyValuePair<string, CancellationTokenSource>(id, deleteCts));
        }
    }

    private async Task<StartResponse> ReplaceLockedAsync(StartRequest request, CancellationTokenSource deleteCts, CancellationToken attempt)
    {
        var id = request.DeploymentId;
        var opts = options.Value;

        if (registry.IsStopping(id)) throw new DeploymentStoppingException(id);
        if (registry.WasRecentlyDeleted(id)) throw new DeploymentDeletedException(id);
        var prior = registry.Get(id) ?? throw new DeploymentNotFoundException(id);
        if (prior.Provisioning) throw new DeploymentNotReplaceableException(id, "its start is still in progress");
        // The hostname (and with it the route and the public URL) belongs to the name, the image namespace to the owner: a replacement changes neither.
        if (!string.Equals(prior.StartRequest.DeploymentName, request.DeploymentName, StringComparison.Ordinal)
            || !string.Equals(prior.StartRequest.OwnerId, request.OwnerId, StringComparison.Ordinal))
            throw new InvalidStartRequestException(["A replacement keeps the deployment's name and owner."]);

        // Judged on the NEW limits (the container being replaced is not counted twice); reserved at the larger of old and new until the end, because a rollback needs the old room.
        using var reservation = await capacity.AdmitAsync(request, ContainerManager.ClampLimits(request, opts), attempt, alsoReserve: ContainerManager.ClampLimits(prior.StartRequest, opts));

        request = WithSubdomains(request with { Subdomains = caddy.SubdomainsOf(id) });   // a replacement never changes the address: what is served now stays
        registry.BeginProvisioning(request);   // a placeholder without a container: never health-checked, never restarted, reported as Starting

        try
        {
            var started = await containers.StartAsync(request, attempt);
            // The old container is gone by now, so a new version that starts but never becomes healthy would replace a working one with a broken one. It must pass its health
            // check before the replacement is accepted; failing that it is rolled back below, like any failure after the old container was removed. NOTE (measured on the real
            // Runtime, 2026-11-26): the new container normally gets the old one's address on the tenant network, so the EXISTING route already reaches it while it is checked. The new
            // version may therefore receive traffic during the wait, and after a failure the previous version is back only once the rollback has finished.
            await WaitUntilHealthyAsync(id, request, started.ContainerIp, opts, attempt);
            await caddy.UpsertRouteAsync(id, request.DeploymentName, started.ContainerIp, request.Port, attempt);   // same route id: replaced in place
            if (!registry.CompleteProvisioning(id, started.ContainerId, started.ContainerIp))
                throw new DeploymentStoppingException(id);
            registry.RecordSuccess(id, started.ContainerId);   // it has just passed the health check: Running now, not after the health checker's grace period

            return new StartResponse
            {
                DeploymentId = id,
                ContainerId = started.ContainerId,
                PublicUrl = caddy.PublicUrlOf(id, request.DeploymentName),
                AppliedMemoryMb = started.Applied.MemoryMb,
                AppliedCpuCores = started.Applied.CpuCores,
                AppliedDiskMb = started.Applied.DiskMb,
                AppliedPidsLimit = started.Applied.PidsLimit,
            };
        }
        catch (Exception ex)
        {
            var byDelete = deleteCts.IsCancellationRequested;
            var (restored, problem) = await RollBackReplacementAsync(prior, mayRestart: !byDelete && !registry.IsStopping(id), deleteCts.Token);

            if (byDelete) throw ex is OperationCanceledException ? ex : new OperationCanceledException("The replacement was cancelled by a delete of the same deployment.", ex, deleteCts.Token);
            if (ex is OperationCanceledException) throw;   // the caller went away; the previous container is back (or recorded as Failed) before it learns
            throw new ReplaceFailedException(ex, restored, problem);
        }
    }

    /// <summary>
    /// Waits until the new container answers its health path with a success status (the probe the health checker uses), at most <see cref="RuntimeOptions.ReplaceHealthTimeout"/>.
    /// Gives up at once when the container is no longer running (there is nothing to wait for). Throws <see cref="ReplacementUnhealthyException"/>; the caller's token (a delete,
    /// or a caller that went away) ends the wait with an <see cref="OperationCanceledException"/>.
    /// </summary>
    private async Task WaitUntilHealthyAsync(string id, StartRequest request, string containerIp, RuntimeOptions opts, CancellationToken ct)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        var interval = opts.ReplaceHealthPollInterval > TimeSpan.Zero ? opts.ReplaceHealthPollInterval : TimeSpan.FromSeconds(1);
        var url = $"http://{containerIp}:{request.Port}{request.HealthCheckPath}";
        var client = httpClients.CreateClient("health-check");
        var lastAnswer = "no answer";

        while (true)
        {
            try
            {
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probe.CancelAfter(opts.HealthCheckTimeout);
                using var response = await client.GetAsync(url, probe.Token);
                if (response.IsSuccessStatusCode) return;
                lastAnswer = $"HTTP {(int)response.StatusCode}";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { lastAnswer = "no answer in time"; }
            catch (HttpRequestException) { lastAnswer = "no connection"; }

            var current = await containers.FindContainerAsync(id, ct);
            if (current is null || !current.Running)
                throw new ReplacementUnhealthyException("The new version stopped running before it became healthy.");

            if (waited.Elapsed + interval >= opts.ReplaceHealthTimeout)
                throw new ReplacementUnhealthyException(
                    $"The new version did not answer {request.HealthCheckPath} with a success status within {opts.ReplaceHealthTimeout.TotalSeconds:0} seconds (last answer: {lastAnswer}).");

            await Task.Delay(interval, ct);
        }
    }

    /// <summary>
    /// Puts back what a failed replacement attempt took away, under the deployment's lock. Returns whether the previous container runs again, and why not otherwise.
    /// 1. Whatever container the attempt left under the deployment's name (not the previous one) is removed; the network, Caddy's attachment and the route are left.
    /// 2. If the previous container is still there and running (the attempt failed before it removed it) it simply stays: the placeholder gives way to the previous entry.
    /// 3. Otherwise, unless a delete is under way, the previous request is started again and routed, and registered with the NEW container's ID.
    /// 4. If that fails too, the deployment is recorded as Failed with NO container and its route is removed (nothing may keep pointing at an address that is gone).
    /// </summary>
    private async Task<(bool Restored, string? Problem)> RollBackReplacementAsync(DeploymentState prior, bool mayRestart, CancellationToken deleteToken)
    {
        var id = prior.DeploymentId;

        using (var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            try
            {
                var current = await containers.FindContainerAsync(id, cleanup.Token);
                var isPrevious = current is not null && prior.ContainerId.Length > 0 && string.Equals(current.Id, prior.ContainerId, StringComparison.Ordinal);
                if (current is not null && !isPrevious)
                    await containers.RemoveContainerAsync(id, cleanup.Token);

                if (isPrevious && current!.Running)
                {
                    registry.AbortProvisioning(id, prior);   // never touched: the previous entry is true again
                    logger.LogWarning("Replacement of deployment {DeploymentId} failed before the previous container was touched; it keeps running.", id);
                    return (true, null);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Replacement of deployment {DeploymentId} failed and the clean-up of what it left could not be completed", id);
                registry.MarkFailedWithoutContainer(id, prior.StartRequest, "A replacement failed and the previous container could not be confirmed.", prior.RestartCount);
                return (false, $"clean-up failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (!mayRestart)
        {
            registry.MarkFailedWithoutContainer(id, prior.StartRequest, "The replacement was cancelled by a delete.", prior.RestartCount);
            return (false, "a delete of the deployment is in progress");
        }

        using var restoreCts = CancellationTokenSource.CreateLinkedTokenSource(deleteToken);
        restoreCts.CancelAfter(options.Value.ReplaceRollbackTimeout);
        var previous = prior.StartRequest;
        try
        {
            registry.BeginProvisioning(previous);   // the placeholder carries the previous request again
            var restored = await containers.StartAsync(previous, restoreCts.Token);
            try
            {
                await caddy.UpsertRouteAsync(id, previous.DeploymentName, restored.ContainerIp, previous.Port, restoreCts.Token);
                if (!registry.CompleteProvisioning(id, restored.ContainerId, restored.ContainerIp))
                    throw new DeploymentStoppingException(id);
            }
            catch
            {
                await TryRemoveContainerAsync(id);
                throw;
            }

            logger.LogWarning("Replacement of deployment {DeploymentId} failed; the previous configuration was started again.", id);
            return (true, null);
        }
        catch (Exception restoreFailure)
        {
            logger.LogError(restoreFailure, "Replacement of deployment {DeploymentId} failed and the previous container could not be restored; the health checker will keep trying.", id);
            registry.MarkFailedWithoutContainer(id, previous, "A replacement failed and the previous configuration could not be restored.", prior.RestartCount);
            try { await caddy.RemoveRouteAsync(id, CancellationToken.None); }
            catch (Exception routeFailure) { logger.LogError(routeFailure, "The route of {DeploymentId} could not be removed after a failed restoration; the reconciler will retry", id); }
            return (false, $"{restoreFailure.GetType().Name}: {restoreFailure.Message}");
        }
    }

    private async Task TryRemoveContainerAsync(string deploymentId)
    {
        try { await containers.RemoveContainerAsync(deploymentId, CancellationToken.None); }
        catch (Exception ex) { logger.LogError(ex, "Removing the container of {DeploymentId} after a failed replacement also failed; the reconciler will retry", deploymentId); }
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
        caddy.ForgetCustomHostnames(deploymentId);         // its custom host names die with it: a later deployment never inherits them
    }

    /// <summary>The public URL of a deployment this Runtime Manager holds.</summary>
    public string PublicUrlOf(DeploymentState state) => caddy.PublicUrlOf(state.DeploymentId, state.StartRequest.DeploymentName);

    /// <summary>Records the subdomains a start names, and gives the request the ones held otherwise (the container's label carries them).</summary>
    private StartRequest WithSubdomains(StartRequest request) =>
        request.Subdomains is { Count: > 0 } given ? request with { Subdomains = caddy.SetSubdomains(request.DeploymentId, given) }
        : request with { Subdomains = caddy.SubdomainsOf(request.DeploymentId) };

    /// <summary>
    /// Changes the subdomains a deployment is served at (the whole list, the current one first) by rewriting its route in place: the container is not touched, so nothing restarts
    /// and no data is lost. Under the deployment's lock. Returns true when the route was rewritten (or already says this), false when the deployment does not run here (the Deploy API
    /// names the subdomains again at its next start). When Caddy refuses (another deployment serves the host) the previous list is restored and the error is raised.
    /// </summary>
    public async Task<bool> SetSubdomainsAsync(string deploymentId, IReadOnlyList<string> subdomains, CancellationToken ct)
    {
        TenantNaming.RequireDeploymentId(deploymentId);
        using var held = await locks.LockAsync(KeyedLocks.DeploymentKey(deploymentId), ct);
        if (registry.IsStopping(deploymentId)) throw new DeploymentStoppingException(deploymentId);

        var state = registry.Get(deploymentId);
        if (state is { Provisioning: true }) throw new DeploymentNotReplaceableException(deploymentId, "its start is still in progress");

        var previous = caddy.SubdomainsOf(deploymentId);
        var names = caddy.SetSubdomains(deploymentId, subdomains);   // validates every name
        if (state is null || string.IsNullOrEmpty(state.ContainerIp)) return false;
        if (previous is not null && previous.SequenceEqual(names, StringComparer.Ordinal)) return true;   // Caddy is not reconfigured for nothing; the reconciler repairs a wrong route

        try
        {
            await caddy.UpsertRouteAsync(deploymentId, state.StartRequest.DeploymentName, state.ContainerIp, state.Port, ct);
            logger.LogInformation("Deployment {DeploymentId} is now served at {Subdomains}", deploymentId, string.Join(", ", names));
            return true;
        }
        catch
        {
            caddy.RestoreSubdomains(deploymentId, previous);
            throw;
        }
    }

    /// <summary>
    /// Sets the custom host names of a deployment (verified and activated by the Deploy API) and, when the deployment runs, rewrites its route at once so they are served
    /// (or no longer served). Under the deployment's lock, so it never interleaves with a start, update, restart, stop or delete of it; a deployment that is not running
    /// keeps the list for its next start. Idempotent. When Caddy refuses (a host is served by another deployment's route), the previous list is restored and the error
    /// is raised: nothing half-applied stays behind.
    /// </summary>
    /// <summary>Whether any deployment currently carries <paramref name="hostname"/> as a custom host name.</summary>
    public bool ServesCustomHostname(string hostname) => caddy.CarriesCustomHostname(hostname);

    /// <returns>True when the route was rewritten now; false when the deployment does not run here (the list applies at its next start).</returns>
    public async Task<bool> SetCustomHostnamesAsync(string deploymentId, IReadOnlyList<string> hostnames, CancellationToken ct)
    {
        TenantNaming.RequireDeploymentId(deploymentId);
        using var held = await locks.LockAsync(KeyedLocks.DeploymentKey(deploymentId), ct);
        if (registry.IsStopping(deploymentId)) throw new DeploymentStoppingException(deploymentId);

        var previous = caddy.LeaseOf(deploymentId);
        var served = caddy.CustomHostnamesOf(deploymentId);
        var names = caddy.SetCustomHostnames(deploymentId, hostnames);   // validates every name; renews the lease

        var state = registry.Get(deploymentId);
        if (state is null || state.Provisioning || string.IsNullOrEmpty(state.ContainerIp)) return false;   // a start in flight applies the list itself
        // The same names as already served: only the lease is renewed, Caddy is not reconfigured (the monitor sends every list every few minutes; each change of
        // Caddy's configuration is a reload). The reconciler repairs a route that does not carry what is recorded here.
        if (served is not null && previous is { Adopted: false } && served.SequenceEqual(names, StringComparer.Ordinal)) return true;
        try
        {
            await caddy.UpsertRouteAsync(deploymentId, state.StartRequest.DeploymentName, state.ContainerIp, state.Port, ct);
            return true;
        }
        catch
        {
            caddy.RestoreLease(deploymentId, previous);
            throw;
        }
    }

    /// <summary>
    /// STOPS a deployment WITHOUT deleting it (the user's "Stop"; the deployment itself, its configuration and its name live on in the Deploy API, which starts it again later with a
    /// normal <see cref="StartAsync"/>). Deliberately NOT the delete (<see cref="StopAsync"/>): no Stopping tombstone, no "recently deleted" mark, so a later start of the same ID is
    /// accepted at once. Under the deployment's lock: the container is stopped first (graceful, then killed; an exited container is never re-exposed by the reconciler or the health
    /// checker), then the route is removed, then the container and its network go, which frees the deployment's capacity. Idempotent: a deployment that holds nothing here is already
    /// stopped. A failure part-way leaves an exited container behind that nothing restarts; a retry finishes the job.
    /// </summary>
    /// <exception cref="DeploymentStoppingException">A delete of the deployment is under way.</exception>
    /// <exception cref="DeploymentNotReplaceableException">Its start is still in flight.</exception>
    public async Task SuspendAsync(string deploymentId, CancellationToken ct)
    {
        TenantNaming.RequireDeploymentId(deploymentId);

        using var held = await locks.LockAsync(KeyedLocks.DeploymentKey(deploymentId), ct);

        if (registry.IsStopping(deploymentId)) throw new DeploymentStoppingException(deploymentId);
        if (registry.Get(deploymentId) is { Provisioning: true }) throw new DeploymentNotReplaceableException(deploymentId, "its start is still in progress");

        // Out of the health checker's hands BEFORE anything is touched: a stopped deployment is never restarted by it.
        registry.SetStatus(deploymentId, DeploymentStatus.Stopped, "Stopped by its owner.");

        await containers.StopContainerAsync(deploymentId, ct);   // exited from here on: nothing re-exposes it
        await caddy.RemoveRouteAsync(deploymentId, ct);
        await containers.StopAsync(deploymentId, ct);             // container, Caddy's attachment and the network: its capacity is free again
        registry.Remove(deploymentId);                            // NOT MarkDeleted: the deployment still exists and may be started again
        logger.LogInformation("Deployment {DeploymentId} was stopped (not deleted)", deploymentId);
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
