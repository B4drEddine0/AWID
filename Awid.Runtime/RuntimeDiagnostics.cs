using Microsoft.Extensions.Options;

namespace Awid.Runtime;

/// <summary>What an operator (or an alert) needs to know about the Runtime Manager at a glance. No deployment configuration, no environment, no credentials: names, counts and reasons only.</summary>
public sealed record RuntimeDiagnosticsResponse
{
    public required string Firewall { get; init; }
    public required bool FirewallOk { get; init; }
    public required string CapacityMode { get; init; }
    public string? CapacityProblem { get; init; }
    public required int Deployments { get; init; }
    public required Dictionary<string, int> DeploymentsByStatus { get; init; }
    public required IReadOnlyList<string> Stopping { get; init; }
    public required long ReservedMemoryMb { get; init; }
    public required double ReservedCpuCores { get; init; }
    public required long ReservedDiskMb { get; init; }
    public required long TenantImageBytes { get; init; }

    // The CONFIGURED tenant capacity (Runtime:Capacity:*; null when unset). Limits, not secrets: the administration dashboard compares the plans against them so that no plan is
    // offered that the host could not hold for even one account at that plan's limits.
    public int? CapacityMaxTenants { get; init; }
    public long? CapacityMaxTotalMemoryMb { get; init; }
    public double? CapacityMaxTotalCpuCores { get; init; }
    public long? CapacityMaxTotalDiskMb { get; init; }
    public DateTimeOffset? LastReconcileAt { get; init; }
    public string? LastReconcile { get; init; }
    public IReadOnlyList<string> LastReconcileProblems { get; init; } = [];
}

/// <summary>Builds <see cref="RuntimeDiagnosticsResponse"/>. Reads Docker for the reserved totals, so it fails (the endpoint answers 503) when Docker cannot be read.</summary>
public sealed class RuntimeDiagnostics(
    IFirewallGate gate, CapacityManager capacity, ContainerManager containers, ImageStorage images, DeploymentRegistry registry, RuntimeReconciler reconciler, IOptions<RuntimeOptions> options)
{
    public async Task<RuntimeDiagnosticsResponse> BuildAsync(CancellationToken ct)
    {
        var verdict = await gate.CheckAsync(ct);
        var usage = await containers.ListManagedUsageAsync(ct);
        var states = registry.GetAll();
        var last = reconciler.Last;

        return new RuntimeDiagnosticsResponse
        {
            Firewall = verdict.Reason,
            FirewallOk = verdict.Ok,
            CapacityMode = options.Value.CapacityMode.ToString(),
            CapacityProblem = capacity.ConfigurationProblem(),
            Deployments = usage.Count,
            DeploymentsByStatus = states.GroupBy(s => s.Provisioning ? "Provisioning" : s.Status.ToString()).ToDictionary(g => g.Key, g => g.Count()),
            Stopping = registry.StoppingIds().OrderBy(i => i, StringComparer.Ordinal).ToList(),
            ReservedMemoryMb = usage.Sum(u => u.MemoryMb),
            ReservedCpuCores = usage.Sum(u => u.CpuCores),
            ReservedDiskMb = usage.Sum(u => u.DiskMb),
            TenantImageBytes = await images.TotalBytesAsync(ct),
            CapacityMaxTenants = options.Value.Capacity.MaxTenants,
            CapacityMaxTotalMemoryMb = options.Value.Capacity.MaxTotalMemoryMb,
            CapacityMaxTotalCpuCores = options.Value.Capacity.MaxTotalCpuCores,
            CapacityMaxTotalDiskMb = options.Value.Capacity.MaxTotalDiskMb,
            LastReconcileAt = last?.At,
            LastReconcile = last?.Report.ToString(),
            LastReconcileProblems = last?.Report.Problems.Take(50).ToList() ?? [],
        };
    }
}
