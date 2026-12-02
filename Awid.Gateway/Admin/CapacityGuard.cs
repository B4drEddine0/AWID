using System.Globalization;
using System.Text.Json;
using Awid.Gateway.ControlPlane;

namespace Awid.Gateway.Admin;

/// <summary>The Runtime host's CONFIGURED tenant capacity (Runtime:Capacity:*) and what is reserved now, as its diagnostics report them.</summary>
public sealed record RuntimeCapacity(string Mode, int? MaxTenants, long? MaxMemoryMb, double? MaxCpuCores, long? MaxDiskMb, int Deployments, long ReservedMemoryMb, double ReservedCpuCores);

/// <summary>Whether ONE account at a plan's limits fits in the configured capacity, what it would need, and why not.</summary>
public sealed record PlanCapacityFit(string Plan, bool Fits, int Deployments, long MemoryMb, double CpuCores, long DiskMb, string Verdict);

/// <summary>
/// Keeps the platform from OFFERING a plan its Runtime host cannot hold. The Runtime Manager reserves every deployment's full memory, CPU and disk limits (nothing is
/// oversubscribed) and refuses a deployment once the configured totals are reached. A plan is therefore only offered (<c>plans.&lt;id&gt;.available</c>) when one account using
/// ALL of that plan's deployments at their maximum fits in the configured totals; when the capacity cannot be read, or the Runtime runs in its testing mode without limits, no plan
/// is turned on (fail closed). This bounds ONE account: how many such accounts the host can serve is shown to the administrators, who decide.
/// </summary>
public static class CapacityGuard
{
    public static async Task<RuntimeCapacity?> ReadAsync(DeployAdminClient deploy, AdminCaller admin, CancellationToken ct)
    {
        if (!deploy.Configured) return null;
        var answer = await deploy.GetAsync("/runtime", admin, ct);
        if (!answer.Ok || answer.Body is not { } body || !body.TryGetProperty("diagnostics", out var d) || d.ValueKind != JsonValueKind.Object) return null;
        static long? Long(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
        static double? Double(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
        return new RuntimeCapacity(
            d.TryGetProperty("capacityMode", out var mode) ? mode.GetString() ?? "" : "",
            (int?)Long(d, "capacityMaxTenants"), Long(d, "capacityMaxTotalMemoryMb"), Double(d, "capacityMaxTotalCpuCores"), Long(d, "capacityMaxTotalDiskMb"),
            (int)(Long(d, "deployments") ?? 0), Long(d, "reservedMemoryMb") ?? 0, Double(d, "reservedCpuCores") ?? 0);
    }

    public static PlanCapacityFit Evaluate(PlanDefinition plan, RuntimeCapacity? capacity)
    {
        // Only RUNNING deployments occupy the host: a stopped one has no container (no memory, CPU or disk quota), so an account at its plan's limits is its ACTIVE
        // deployments at the per-deployment ceilings. Saved (stopped) projects cost nothing here.
        var l = plan.Limits;
        var active = l.MaxActiveDeployments;
        long memory = (long)active * l.MaxMemoryMb, disk = (long)active * l.MaxDiskMb;
        var cpu = Math.Round(active * l.MaxCpuCores, 3);
        string Need() => $"one account at the {plan.Name} limit runs {active} deployment(s) at up to {memory} MB memory, {cpu.ToString(CultureInfo.InvariantCulture)} vCPU and {disk} MB disk in total";

        if (capacity is null)
            return new PlanCapacityFit(plan.Id, false, active, memory, cpu, disk, $"The Runtime's capacity could not be read, so it cannot be shown that {Need()}.");
        if (!string.Equals(capacity.Mode, "Enforced", StringComparison.Ordinal))
            return new PlanCapacityFit(plan.Id, false, active, memory, cpu, disk, $"The Runtime is not in Enforced capacity mode ({capacity.Mode}): no plan is offered from a host whose capacity is not enforced.");

        var short_ = new List<string>();
        if (capacity.MaxTenants is not { } tenants || active > tenants) short_.Add($"deployments {active} > {capacity.MaxTenants?.ToString(CultureInfo.InvariantCulture) ?? "unset"}");
        if (capacity.MaxMemoryMb is not { } mem || memory > mem) short_.Add($"memory {memory} MB > {capacity.MaxMemoryMb?.ToString(CultureInfo.InvariantCulture) ?? "unset"} MB");
        if (capacity.MaxCpuCores is not { } cores || cpu > cores + 1e-9) short_.Add($"CPU {cpu.ToString(CultureInfo.InvariantCulture)} > {capacity.MaxCpuCores?.ToString(CultureInfo.InvariantCulture) ?? "unset"} vCPU");
        if (capacity.MaxDiskMb is not { } dsk || disk > dsk) short_.Add($"disk {disk} MB > {capacity.MaxDiskMb?.ToString(CultureInfo.InvariantCulture) ?? "unset"} MB");

        return short_.Count == 0
            ? new PlanCapacityFit(plan.Id, true, active, memory, cpu, disk, $"Fits: {Need()}, within the configured tenant capacity.")
            : new PlanCapacityFit(plan.Id, false, active, memory, cpu, disk, $"Does not fit: {Need()}, but the configured tenant capacity is smaller ({string.Join("; ", short_)}).");
    }
}
