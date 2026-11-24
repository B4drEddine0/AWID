using Microsoft.Extensions.Options;

namespace Awid.Runtime;

/// <summary>A new tenant was refused because the VM's configured capacity would be exceeded, or is not configured (production mode).</summary>
public sealed class CapacityException(string message) : InvalidOperationException(message);

/// <summary>
/// Global admission control. No tenant is admitted unless the totals after admission stay within the configured limits:
/// number of deployments and the SUM of their memory, CPU and disk limits.
///
/// ATOMIC UNDER CONCURRENT STARTS. The check and the reservation are one critical section (the "capacity" lock). The reservation is held until
/// the start has finished (succeeded or failed): while it is held it counts, and afterwards Docker's own record of the container counts, so two starts
/// can never both see the same free capacity. What is already on the VM is read from Docker (the limits of every managed container, running or
/// not), so the totals survive a Runtime Manager restart; a container whose limits cannot be read is counted at the per-container maximum.
///
/// MODES. <see cref="CapacityMode.Enforced"/> (default, production): refuses every admission unless all four limits are configured and positive.
/// <see cref="CapacityMode.TestingUnlimited"/> (isolated testing): limits that are unset are not enforced and a warning is logged; limits that
/// are set are enforced. There are NO default numbers: they depend on the VM and are the operator's to set (docs/deploy-vm-setup.md).
/// Restarting a deployment is not an admission: it replaces its own container with the same limits.
/// </summary>
public sealed class CapacityManager(ContainerManager containers, KeyedLocks locks, IOptions<RuntimeOptions> options, ILogger<CapacityManager> logger)
{
    public const string LockKey = "capacity";

    private readonly object _sync = new();
    private readonly Dictionary<string, ManagedUsage> _reservations = new(StringComparer.Ordinal);
    private bool _warnedUnlimited;

    /// <summary>Null when the capacity configuration allows admissions; otherwise the reason it does not (logged at startup).</summary>
    public string? ConfigurationProblem()
    {
        var o = options.Value;
        var missing = o.Capacity.Missing();
        return o.CapacityMode == CapacityMode.Enforced && missing.Count > 0
            ? $"Capacity limits are not configured ({string.Join(", ", missing)}): in Enforced mode no tenant is admitted. Set Runtime:Capacity:* from the VM's measured size, or Runtime:CapacityMode=TestingUnlimited on an isolated test VM."
            : null;
    }

    /// <summary>
    /// Admits the deployment or throws <see cref="CapacityException"/>. The returned reservation must be disposed when the start has finished.
    /// Fails closed: when Docker cannot be read the deployment is refused.
    /// </summary>
    public async Task<IDisposable> AdmitAsync(StartRequest request, AppliedLimits limits, CancellationToken ct, AppliedLimits? alsoReserve = null)
    {
        var o = options.Value;
        if (ConfigurationProblem() is { } problem) throw new CapacityException(problem);

        using var held = await locks.LockAsync(LockKey, ct);

        // ORDER MATTERS: the reservations are snapshotted BEFORE Docker is read. A start that finishes while Docker is being read releases its reservation
        // at that moment, but its container may not be in what Docker answered (the answer was computed before the container existed). Had the
        // reservations been read after Docker, that start would be counted by neither. Read first, a start is in the snapshot (still reserved) or its
        // container already exists by the time Docker is read (a start releases only after its container exists).
        IReadOnlyList<ManagedUsage> reservedNow;
        lock (_sync) reservedNow = [.. _reservations.Values];

        IReadOnlyList<ManagedUsage> existing;
        try { existing = await containers.ListManagedUsageAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CapacityException($"Capacity cannot be determined (Docker could not be read: {ex.GetType().Name}); the deployment is not admitted.");
        }

        var byId = new Dictionary<string, ManagedUsage>(StringComparer.Ordinal);
        foreach (var u in existing) byId[u.DeploymentId] = u;
        foreach (var reserved in reservedNow) byId.TryAdd(reserved.DeploymentId, reserved);   // an in-flight start that has no container yet
        byId.Remove(request.DeploymentId);                                                      // a re-start of the same ID replaces its container

        var tenants = byId.Count + 1;
        var memory = byId.Values.Sum(u => u.MemoryMb) + limits.MemoryMb;
        var cpu = byId.Values.Sum(u => u.CpuCores) + limits.CpuCores;
        var disk = byId.Values.Sum(u => u.DiskMb) + limits.DiskMb;

        var exceeded = new List<string>();
        if (o.Capacity.MaxTenants is > 0 && tenants > o.Capacity.MaxTenants) exceeded.Add($"deployments {tenants} > {o.Capacity.MaxTenants}");
        if (o.Capacity.MaxTotalMemoryMb is > 0 && memory > o.Capacity.MaxTotalMemoryMb) exceeded.Add($"memory {memory} MB > {o.Capacity.MaxTotalMemoryMb} MB");
        if (o.Capacity.MaxTotalCpuCores is > 0 && cpu > o.Capacity.MaxTotalCpuCores + 1e-9) exceeded.Add($"CPU {cpu:0.###} > {o.Capacity.MaxTotalCpuCores:0.###} cores");
        if (o.Capacity.MaxTotalDiskMb is > 0 && disk > o.Capacity.MaxTotalDiskMb) exceeded.Add($"disk {disk} MB > {o.Capacity.MaxTotalDiskMb} MB");
        if (exceeded.Count > 0) throw new CapacityException("The VM is at capacity: " + string.Join("; ", exceeded) + ".");

        if (o.CapacityMode == CapacityMode.TestingUnlimited && o.Capacity.Missing().Count > 0 && !_warnedUnlimited)
        {
            _warnedUnlimited = true;
            logger.LogWarning("CapacityMode=TestingUnlimited: capacity limits {Missing} are not set and are NOT enforced. This is for isolated testing only.", string.Join(", ", o.Capacity.Missing()));
        }

        // A replacement (alsoReserve = the limits of what runs now) may have to put the previous container back, so until it has finished it reserves the larger of the two
        // per resource; admission itself was judged on the new limits only (the old container is the one being replaced).
        var toReserve = alsoReserve is null ? limits : new AppliedLimits(Math.Max(limits.MemoryMb, alsoReserve.MemoryMb), Math.Max(limits.CpuCores, alsoReserve.CpuCores), Math.Max(limits.DiskMb, alsoReserve.DiskMb), limits.PidsLimit);
        lock (_sync) _reservations[request.DeploymentId] = new ManagedUsage(request.DeploymentId, toReserve.MemoryMb, toReserve.CpuCores, toReserve.DiskMb);
        return new Reservation(this, request.DeploymentId);
    }

    /// <summary>
    /// Reserves a deployment's limits WITHOUT refusing (a restart replaces its own container with the same limits and is not an admission). While the old
    /// container is gone and the new one does not exist yet, Docker shows neither: without this reservation a concurrent admission would see that deployment as
    /// using nothing. Taken under the same lock as admissions, BEFORE the old container is removed, so the ordering argument in <see cref="AdmitAsync"/> holds.
    /// </summary>
    public async Task<IDisposable> HoldAsync(string deploymentId, AppliedLimits limits, CancellationToken ct)
    {
        using var held = await locks.LockAsync(LockKey, ct);
        lock (_sync) _reservations[deploymentId] = new ManagedUsage(deploymentId, limits.MemoryMb, limits.CpuCores, limits.DiskMb);
        return new Reservation(this, deploymentId);
    }

    private void Release(string deploymentId) { lock (_sync) _reservations.Remove(deploymentId); }

    private sealed class Reservation(CapacityManager owner, string id) : IDisposable
    {
        private int _released;
        public void Dispose() { if (Interlocked.Exchange(ref _released, 1) == 0) owner.Release(id); }
    }
}
