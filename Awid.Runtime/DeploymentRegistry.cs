namespace Awid.Runtime;

/// <summary>
/// Thread-safe in-memory registry of the deployments this Runtime Manager manages. State is not persisted: after a restart the
/// reconciler recovers routes and attachments from Docker, the Deploy API's database holds the intent (see docs/deploy-architecture.md).
///
/// ATOMICITY. Every read and every write of both collections happens under ONE lock, so a "read the entry, change it, write it back" can
/// never interleave with <see cref="Remove"/> or <see cref="BeginStopping"/>. The earlier lock-free version could, in principle, write a
/// stale copy of an entry back after a delete had removed it, and so recreate a deleted deployment. Nothing here awaits while holding the lock.
///
/// STOPPING IS STICKY. <see cref="BeginStopping"/> records a tombstone (also for a deployment that is not registered, for instance one found
/// by the reconciler after a restart) and sets <see cref="DeploymentStatus.Stopping"/>. While the tombstone exists every state change other
/// than <see cref="Remove"/> is ignored, so a health check that finishes late can not turn a deployment that is being deleted back into a
/// running one, and nothing may start or re-route it. The tombstone is cleared only by <see cref="Remove"/>, i.e. when the teardown has completed.
///
/// PROVISIONING. While a start is in flight (image pull, create, attach, route) the deployment is registered as <see cref="DeploymentState.Provisioning"/>:
/// reported as Starting (so the Deploy API's reconciliation sees a start under way, not a missing deployment), never health-checked or
/// restarted, and removed again if the start fails.
/// </summary>
public sealed class DeploymentRegistry(TimeProvider? time = null)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, DeploymentState> _deployments = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stopping = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _deleted = new(StringComparer.Ordinal);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>How long the id of a deployment whose teardown completed is remembered (in memory): longer than any start request can legitimately be delayed.</summary>
    public static readonly TimeSpan RecentlyDeletedFor = TimeSpan.FromMinutes(30);

    /// <summary>States a health checker may act on. Stopping, Stopped and CrashLooping (operator intervention) are not.</summary>
    public static bool IsMonitored(DeploymentStatus status) => status is DeploymentStatus.Starting or DeploymentStatus.Running or DeploymentStatus.Failed;

    /// <summary>A deployment the health checker may act on: monitored status, and not one whose start is still in flight.</summary>
    public static bool IsMonitored(DeploymentState state) => !state.Provisioning && IsMonitored(state.Status);

    public DeploymentState? Get(string deploymentId)
    {
        lock (_sync) return _deployments.TryGetValue(deploymentId, out var state) ? state : null;
    }

    public IReadOnlyList<DeploymentState> GetAll()
    {
        lock (_sync) return [.. _deployments.Values];
    }

    public bool IsStopping(string deploymentId)
    {
        lock (_sync) return _stopping.Contains(deploymentId);
    }

    /// <summary>Deployment IDs whose teardown has begun and not completed (registered or not).</summary>
    public IReadOnlyList<string> StoppingIds()
    {
        lock (_sync) return [.. _stopping];
    }

    /// <summary>Marks the deployment as being deleted. Idempotent. Call before touching Docker or Caddy.</summary>
    public void BeginStopping(string deploymentId)
    {
        lock (_sync)
        {
            _stopping.Add(deploymentId);
            if (_deployments.TryGetValue(deploymentId, out var state))
                _deployments[deploymentId] = state with { Status = DeploymentStatus.Stopping };
        }
    }

    /// <summary>
    /// Records that the deployment is wanted, with this request, and has NO container: status Failed, no container ID and no address. The honest state after a replacement
    /// failed and its previous container could not be brought back: nothing points at a container that does not exist, and the health checker (which treats a deployment
    /// without a container as unhealthy) keeps trying to start this request, bounded by the restart limit. Ignored for a deployment that is being deleted.
    /// </summary>
    public void MarkFailedWithoutContainer(string deploymentId, StartRequest request, string reason, int restartCount)
    {
        lock (_sync)
        {
            if (_stopping.Contains(deploymentId)) return;
            _deployments[deploymentId] = NewState(request, "", "", provisioning: false) with
            {
                Status = DeploymentStatus.Failed, LastError = reason, StartedAt = null, RestartCount = restartCount,
            };
        }
    }

    public DeploymentState Register(StartRequest request, string containerId, string containerIp)
    {
        lock (_sync)
        {
            if (_stopping.Contains(request.DeploymentId))
                throw new InvalidOperationException($"Deployment {request.DeploymentId} is being deleted and cannot be registered.");

            var state = NewState(request, containerId, containerIp, provisioning: false);
            _deployments[request.DeploymentId] = state;
            return state;
        }
    }

    // ---- provisioning ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Registers the deployment as being provisioned (status Starting, no container yet) and returns what was registered before, to be
    /// handed back to <see cref="AbortProvisioning"/> if the start fails. Throws when a teardown has begun.
    /// </summary>
    public DeploymentState? BeginProvisioning(StartRequest request)
    {
        lock (_sync)
        {
            if (_stopping.Contains(request.DeploymentId))
                throw new InvalidOperationException($"Deployment {request.DeploymentId} is being deleted and cannot be started.");
            _deployments.TryGetValue(request.DeploymentId, out var prior);
            _deployments[request.DeploymentId] = NewState(request, "", "", provisioning: true);
            return prior;
        }
    }

    /// <summary>The start succeeded: the placeholder becomes a normal Starting entry. False when it is gone or a teardown has begun (the caller cleans up).</summary>
    public bool CompleteProvisioning(string deploymentId, string containerId, string containerIp)
    {
        lock (_sync)
        {
            if (_stopping.Contains(deploymentId)) return false;
            if (!_deployments.TryGetValue(deploymentId, out var state) || !state.Provisioning) return false;
            _deployments[deploymentId] = state with
            {
                ContainerId = containerId, ContainerIp = containerIp, Provisioning = false, Status = DeploymentStatus.Starting,
                StartedAt = DateTimeOffset.UtcNow, LastError = null,
            };
            return true;
        }
    }

    /// <summary>The start failed or was cancelled: the placeholder goes, and what was registered before comes back. Never touches a teardown's state.</summary>
    public void AbortProvisioning(string deploymentId, DeploymentState? prior)
    {
        lock (_sync)
        {
            if (!_deployments.TryGetValue(deploymentId, out var state) || !state.Provisioning) return;
            if (prior is not null && !_stopping.Contains(deploymentId)) _deployments[deploymentId] = prior;
            else _deployments.Remove(deploymentId);
        }
    }

    /// <summary>
    /// Remembers that the teardown of this deployment completed. Deployment IDs are never reused, so a start request for one that was just deleted can only
    /// be a LATE one (it was delayed in flight while the delete overtook it) and must not create anything. Called by the delete, not by <see cref="Remove"/>
    /// (which also serves as "forget everything" in tests of a restart).
    /// </summary>
    public void MarkDeleted(string deploymentId)
    {
        lock (_sync)
        {
            var now = _time.GetUtcNow();
            foreach (var expired in _deleted.Where(kv => now - kv.Value > RecentlyDeletedFor).Select(kv => kv.Key).ToList()) _deleted.Remove(expired);
            _deleted[deploymentId] = now;
        }
    }

    /// <summary>True when a teardown of this deployment completed within <see cref="RecentlyDeletedFor"/>.</summary>
    public bool WasRecentlyDeleted(string deploymentId)
    {
        lock (_sync) return _deleted.TryGetValue(deploymentId, out var at) && _time.GetUtcNow() - at <= RecentlyDeletedFor;
    }

    /// <summary>Removes the deployment and clears its stopping tombstone: the teardown is complete.</summary>
    public bool Remove(string deploymentId)
    {
        lock (_sync)
        {
            _stopping.Remove(deploymentId);
            return _deployments.Remove(deploymentId);
        }
    }

    // ---- state changes (all ignored for a deployment that is being deleted) ---------------------------------------------

    public void SetStatus(string deploymentId, DeploymentStatus status, string? lastError)
    {
        lock (_sync)
        {
            if (_stopping.Contains(deploymentId)) return;   // sticky: see the class comment
            if (_deployments.TryGetValue(deploymentId, out var state))
                _deployments[deploymentId] = state with { Status = status, LastError = lastError };
        }
    }

    /// <summary>
    /// A health probe succeeded. <paramref name="probedContainerId"/> is the container that was probed: when the deployment has been
    /// restarted onto another container since, the result is stale and is ignored.
    /// </summary>
    public void RecordSuccess(string deploymentId, string? probedContainerId = null)
    {
        lock (_sync)
        {
            if (_stopping.Contains(deploymentId)) return;
            if (!_deployments.TryGetValue(deploymentId, out var state) || !IsMonitored(state)) return;
            if (probedContainerId is not null && state.ContainerId != probedContainerId) return;
            _deployments[deploymentId] = state with { Status = DeploymentStatus.Running, ConsecutiveFailures = 0, LastError = null };
        }
    }

    public int RecordFailure(string deploymentId, string? probedContainerId = null)
    {
        lock (_sync)
        {
            if (_stopping.Contains(deploymentId)) return 0;
            if (!_deployments.TryGetValue(deploymentId, out var state) || state.Provisioning) return 0;
            if (probedContainerId is not null && state.ContainerId != probedContainerId) return 0;
            var newState = state with { ConsecutiveFailures = state.ConsecutiveFailures + 1 };
            _deployments[deploymentId] = newState;
            return newState.ConsecutiveFailures;
        }
    }

    public int IncrementRestarts(string deploymentId)
    {
        lock (_sync)
        {
            if (_stopping.Contains(deploymentId)) return 0;
            if (!_deployments.TryGetValue(deploymentId, out var state)) return 0;
            var newState = state with { RestartCount = state.RestartCount + 1, ConsecutiveFailures = 0 };
            _deployments[deploymentId] = newState;
            return newState.RestartCount;
        }
    }

    /// <summary>Takes back one restart attempt that did not really happen (the firewall gate closed in between).</summary>
    public void UndoRestartAttempt(string deploymentId, DeploymentState before)
    {
        lock (_sync)
        {
            if (_stopping.Contains(deploymentId)) return;
            if (_deployments.TryGetValue(deploymentId, out var state))
                _deployments[deploymentId] = state with { RestartCount = before.RestartCount, ConsecutiveFailures = before.ConsecutiveFailures, Status = before.Status, LastError = before.LastError };
        }
    }

    public void RecordRestart(string deploymentId, string newContainerId, string newContainerIp)
    {
        lock (_sync)
        {
            if (_stopping.Contains(deploymentId)) return;
            if (_deployments.TryGetValue(deploymentId, out var state))
                _deployments[deploymentId] = state with
                {
                    ContainerId = newContainerId,
                    ContainerIp = newContainerIp,
                    Status = DeploymentStatus.Starting,
                    StartedAt = DateTimeOffset.UtcNow,
                    ConsecutiveFailures = 0,
                    LastError = null,
                };
        }
    }

    private static DeploymentState NewState(StartRequest request, string containerId, string containerIp, bool provisioning) => new()
    {
        DeploymentId = request.DeploymentId,
        StartRequest = request,
        ContainerId = containerId,
        ContainerIp = containerIp,
        Port = request.Port,
        HealthCheckPath = request.HealthCheckPath,
        Status = DeploymentStatus.Starting,
        StartedAt = DateTimeOffset.UtcNow,
        RestartCount = 0,
        ConsecutiveFailures = 0,
        Provisioning = provisioning,
    };
}

/// <summary>
/// Snapshot of a deployment's current state.
/// </summary>
public sealed record DeploymentState
{
    public required string DeploymentId { get; init; }
    public required StartRequest StartRequest { get; init; }
    public required string ContainerId { get; init; }
    public required string ContainerIp { get; init; }
    public required int Port { get; init; }
    public required string HealthCheckPath { get; init; }
    public required DeploymentStatus Status { get; init; }
    public required DateTimeOffset? StartedAt { get; init; }
    public required int RestartCount { get; init; }
    public required int ConsecutiveFailures { get; init; }
    public string? LastError { get; init; }

    /// <summary>True while the start is still in flight: there is no container yet, and nothing may health-check, restart or re-route it.</summary>
    public bool Provisioning { get; init; }
}
