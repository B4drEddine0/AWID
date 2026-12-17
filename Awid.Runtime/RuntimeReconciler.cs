using Microsoft.Extensions.Options;

namespace Awid.Runtime;

public sealed class ReconcileReport
{
    public List<string> Reattached { get; } = [];
    public List<string> RoutesUpserted { get; } = [];
    public List<string> RoutesRemoved { get; } = [];
    public List<string> NetworksRemoved { get; } = [];
    public List<string> StopsFinished { get; } = [];
    /// <summary>Running tenants that a restarted Runtime Manager took back into its registry (health checks and restarts resume for them).</summary>
    public List<string> Adopted { get; } = [];
    /// <summary>Deployments whose lock was held by another operation; they are looked at again next round.</summary>
    public List<string> Skipped { get; } = [];
    public List<string> Problems { get; } = [];

    public bool Changed => Reattached.Count + RoutesUpserted.Count + RoutesRemoved.Count + NetworksRemoved.Count + StopsFinished.Count + Adopted.Count > 0;

    public override string ToString() =>
        $"re-attached {Reattached.Count}, routes repaired {RoutesUpserted.Count}, routes removed {RoutesRemoved.Count}, networks removed {NetworksRemoved.Count}, " +
        $"deletes finished {StopsFinished.Count}, adopted {Adopted.Count}, skipped (busy) {Skipped.Count}, problems {Problems.Count}";
}

/// <summary>
/// Brings Docker, Caddy and the registry back into line, at startup and then periodically. It repairs what a Caddy recreate or restart
/// loses (the tenant-network attachments and the dynamic routes, which Caddy does not persist), removes routes and networks of
/// deployments that no longer exist, and finishes deletes that were interrupted.
///
/// SAFETY RULES
///  - Every deployment is handled under its lock, taken WITHOUT waiting: a deployment that is being started, restarted, deleted or
///    checked is skipped this round and looked at in the next, so the reconciler never races a lifecycle operation.
///  - A deployment marked Stopping is never repaired or re-routed; its teardown is finished instead.
///  - Repairs that EXPOSE a tenant (attaching Caddy, adding a route) are skipped while the firewall is not verified; removals still run.
///  - A tenant network that is unsafe (options, subnet) or has an unexpected member is reported and left alone: it is never "fixed".
///  - A deployment that the health checker owns (registered and monitored) but has no running container is left to the health checker.
///  - Routes are only ever written from the container's labels and Docker's address, through the same validation as a normal start.
/// </summary>
public sealed class RuntimeReconciler(
    ContainerManager containers,
    NetworkManager networks,
    CaddyClient caddy,
    DeploymentService deployments,
    DeploymentRegistry registry,
    KeyedLocks locks,
    IFirewallGate gate,
    IOptions<RuntimeOptions> options,
    TimeProvider time,
    ILogger<RuntimeReconciler> logger)
{
    /// <summary>When the last reconciliation finished and what it found (for diagnostics); null before the first.</summary>
    public (DateTimeOffset At, ReconcileReport Report)? Last { get; private set; }

    public async Task<ReconcileReport> ReconcileAsync(CancellationToken ct)
    {
        var report = new ReconcileReport();

        IReadOnlyList<ManagedContainer> managed;
        IReadOnlyList<string> networkIds;
        try
        {
            managed = await containers.ListManagedContainersAsync(ct);
            networkIds = await networks.ListManagedDeploymentIdsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            report.Problems.Add($"Docker could not be read, nothing reconciled: {ex.GetType().Name}: {ex.Message}");
            logger.LogError(ex, "Reconciliation skipped: Docker could not be read");
            return report;
        }

        IReadOnlyList<CaddyClient.RouteInfo>? routes = null;
        try { routes = await caddy.ListManagedRoutesAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            report.Problems.Add($"Caddy could not be read, route repairs skipped: {ex.GetType().Name}: {ex.Message}");
            logger.LogWarning(ex, "Reconciliation: Caddy could not be read");
        }

        var verdict = await gate.CheckAsync(ct);
        if (!verdict.Ok) report.Problems.Add($"firewall not verified ({verdict.Reason}): repairs that expose a tenant are skipped");

        var ids = managed.Select(m => m.DeploymentId)
            .Concat(networkIds)
            .Concat(routes?.Select(r => r.DeploymentId) ?? [])
            .Concat(registry.StoppingIds())
            .Distinct().OrderBy(i => i, StringComparer.Ordinal).ToList();

        foreach (var id in ids)
        {
            if (ct.IsCancellationRequested) break;

            using var held = locks.TryLock(KeyedLocks.DeploymentKey(id));
            if (held is null) { report.Skipped.Add(id); continue; }

            try
            {
                await ReconcileOneAsync(id, managed.FirstOrDefault(m => m.DeploymentId == id),
                    managed.Where(m => m.DeploymentId != id && m.DeploymentName is not null).Select(m => $"{m.DeploymentName}.{options.Value.PublicDomain}").ToHashSet(StringComparer.OrdinalIgnoreCase),
                    routes?.FirstOrDefault(r => r.DeploymentId == id), routes is not null, verdict.Ok, report, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Reconciling {DeploymentId} failed", id);
                report.Problems.Add($"{id}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        Last = (time.GetUtcNow(), report);
        if (report.Changed || report.Problems.Count > 0) logger.LogInformation("Reconciliation: {Report}", report);
        foreach (var problem in report.Problems) logger.LogWarning("Reconciliation problem: {Problem}", problem);
        return report;
    }

    /// <summary>One deployment; its lock is held by the caller.</summary>
    private async Task ReconcileOneAsync(string id, ManagedContainer? container, IReadOnlySet<string> othersNames, CaddyClient.RouteInfo? route, bool caddyReadable, bool mayExpose, ReconcileReport report, CancellationToken ct)
    {
        // 1. A delete that was interrupted is finished, not repaired.
        if (registry.IsStopping(id))
        {
            await deployments.StopLockedAsync(id, ct);
            report.StopsFinished.Add(id);
            return;
        }

        if (container is { Running: true })
        {
            var network = await networks.FindAsync(id, ct);
            if (network is null) { report.Problems.Add($"{id}: running container without a tenant network"); return; }

            var audit = networks.AuditProblems(network, id);
            if (audit.Count > 0) { report.Problems.Add($"{id}: {string.Join("; ", audit)}"); return; }

            // A running tenant that this process does not know (the Runtime Manager restarted) is taken back: without a registry entry it is never
            // health-checked and never restarted. Only RUNNING containers: an exited one may be half-deleted (the delete stops the container first) and
            // must not be revived by anyone but the Deploy API, which owns what is wanted. Adoption exposes nothing, so it needs no firewall verdict.
            if (registry.Get(id) is null && !registry.IsStopping(id) && !registry.WasRecentlyDeleted(id))
            {
                var (rebuilt, problem) = await containers.RebuildStartRequestAsync(container, ct);
                if (rebuilt is not null && container.Ip is not null)
                {
                    registry.Register(rebuilt, container.ContainerId, container.Ip);
                    report.Adopted.Add(id);
                }
                else report.Problems.Add($"{id}: running but not adopted: {problem ?? "it has no address on its tenant network"}");
            }

            if (!mayExpose) return;   // reported once for the whole round

            var nameProblem = TenantNaming.DeploymentNameProblem(container.DeploymentName);
            if (nameProblem is not null || container.Port is not { } port || container.Ip is not { } ip)
            {
                report.Problems.Add($"{id}: container lacks the labels or address needed to rebuild its route ({nameProblem ?? "name, port or address missing"}); redeploy it");
                return;
            }

            if (!await networks.IsCaddyAttachedAsync(id, ct))
            {
                await networks.AttachCaddyAsync(id, ct);
                report.Reattached.Add(id);
            }

            if (!caddyReadable) return;

            // After a restart of this process the subdomains are unknown: the route Caddy still has says them (a change never touches the container, so its label may be older).
            // A host that is another deployment's name is not this one's, whatever the route says: a name belongs to its deployment for as long as that exists.
            caddy.AdoptSubdomains(id, [.. (route?.Hosts ?? []).Where(h => !othersNames.Contains(h))], container.Subdomain);

            // After a restart of this process the custom host names are unknown. Those Caddy's route still carries are kept for a short grace (under this
            // deployment's lock, so a list the Deploy API sends meanwhile always wins), so a route rebuilt now keeps them until the Deploy API confirms its list.
            if (route is { Hosts.Count: > 1 } && caddy.CustomHostnamesOf(id) is null && caddy.AdoptCustomHostnames(id, route.Hosts.Skip(1)))
                logger.LogInformation("{DeploymentId}: custom host names kept from its route until the Deploy API confirms them", id);
            if (caddy.LeaseEnded(id) && route is { Hosts.Count: > 1 })
                report.Problems.Add($"{id}: the Deploy API has not confirmed its custom host names for {options.Value.CustomHostnameLease.TotalHours:0} hours; they are taken off its route");

            var host = caddy.HostsFor(id, container.DeploymentName!)[0];
            var correct = route is not null
                && string.Equals(route.Host, host, StringComparison.OrdinalIgnoreCase)
                && route.Hosts.Select(h => h.ToLowerInvariant()).Order(StringComparer.Ordinal)
                    .SequenceEqual(caddy.HostsFor(id, container.DeploymentName!).Select(h => h.ToLowerInvariant()).Order(StringComparer.Ordinal))
                && route.Dial == $"{ip}:{port}"
                && route.MaxBodyBytes == options.Value.MaxRequestBodyBytes;
            if (!correct)
            {
                await caddy.UpsertRouteAsync(id, container.DeploymentName!, ip, port, ct);
                report.RoutesUpserted.Add(id);
            }
            return;
        }

        // 2. No running container. The health checker owns a registered deployment (its restart is in its hands).
        if (registry.Get(id) is { } state && DeploymentRegistry.IsMonitored(state)) return;

        // 3. Nothing owns it: an orphan route is removed, and so is its network - but only when no container object is left at all
        //    (a stopped container may be restarted by someone; its network is theirs to keep).
        if (route is not null && caddyReadable)
        {
            await caddy.RemoveRouteAsync(id, ct);
            report.RoutesRemoved.Add(id);
        }

        if (container is null && await networks.FindAsync(id, ct) is not null)
        {
            await networks.RemoveNetworkAsync(id, ct);   // detaches Caddy first; refuses (and reports) if anything else is attached
            report.NetworksRemoved.Add(id);
        }
    }
}

/// <summary>Runs <see cref="RuntimeReconciler"/> every <see cref="RuntimeOptions.ReconcileInterval"/>.</summary>
public sealed class ReconcileLoop(RuntimeReconciler reconciler, IOptions<RuntimeOptions> options, ILogger<ReconcileLoop> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(options.Value.ReconcileInterval, stoppingToken);
            try { await reconciler.ReconcileAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Reconciliation round failed"); }
        }
    }
}
