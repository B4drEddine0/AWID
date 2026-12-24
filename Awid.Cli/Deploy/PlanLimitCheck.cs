using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Awid.Cli.Deploy;

/// <summary>
/// What the account's plan allows per deployment, as the platform says it (<c>GET /api/deploy/limits</c>). The CLI checks a configuration against it BEFORE anything is built,
/// pushed or sent, with the same rule the platform enforces: above any ceiling is refused. Nothing is ever reduced silently; the platform refuses again if the CLI is skipped.
/// </summary>
public sealed record DeployLimitsDto
{
    /// <summary><c>subscription</c> with a paid plan; <c>none</c>, <c>payment_due</c> or <c>suspended</c> without Deploy access.</summary>
    [JsonPropertyName("access")] public string? Access { get; init; }
    [JsonPropertyName("plan")] public string? Plan { get; init; }
    [JsonPropertyName("planName")] public string? PlanName { get; init; }
    /// <summary>Null without Deploy access.</summary>
    [JsonPropertyName("limits")] public DeployPlanLimitsDto? Limits { get; init; }
    /// <summary>Without Deploy access: why, in the platform's words (what a creation would be refused with).</summary>
    [JsonPropertyName("title")] public string? Title { get; init; }
    [JsonPropertyName("detail")] public string? Detail { get; init; }
}

public sealed record DeployPlanLimitsDto
{
    [JsonPropertyName("maxMemoryMb")] public int MaxMemoryMb { get; init; }
    [JsonPropertyName("maxCpuCores")] public double MaxCpuCores { get; init; }
    [JsonPropertyName("maxDiskMb")] public int MaxDiskMb { get; init; }
    [JsonPropertyName("maxActiveDeployments")] public int MaxActiveDeployments { get; init; }
    [JsonPropertyName("maxSavedProjects")] public int MaxSavedProjects { get; init; }
    [JsonPropertyName("maxCustomDomains")] public int MaxCustomDomains { get; init; }
}

/// <summary>A configuration above the plan, found by the CLI or refused by the platform (422 <c>PLAN_LIMIT_EXCEEDED</c>). The message is the full explanation, ready to print.</summary>
public sealed class PlanLimitExceededException(string message) : DeployException(message);

/// <summary>No Deploy access (Free, a payment due, a suspension): the platform's own words, ready to print.</summary>
public sealed class DeployAccessException(string message) : DeployException(message);

public static class PlanLimitCheck
{
    /// <summary>One resource above the plan: the label ("RAM"), and what was asked and what is allowed, each with its unit ("1024 MB", "0.25 CPU").</summary>
    public sealed record Excess(string Label, string Requested, string Maximum);

    public static string Cpu(double cores) => cores.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>What exceeds the plan (empty when it fits). CPU is compared with a tolerance, as the platform does, so 0.25 is never "above" 0.25.</summary>
    public static IReadOnlyList<Excess> Excesses(int memoryMb, double cpuCores, int diskMb, DeployPlanLimitsDto limits)
    {
        var list = new List<Excess>();
        if (memoryMb > limits.MaxMemoryMb) list.Add(new("RAM", $"{memoryMb} MB", $"{limits.MaxMemoryMb} MB"));
        if (cpuCores > limits.MaxCpuCores + 1e-9) list.Add(new("CPU", $"{Cpu(cpuCores)} CPU", $"{Cpu(limits.MaxCpuCores)} CPU"));
        if (diskMb > limits.MaxDiskMb) list.Add(new("Disk", $"{diskMb} MB", $"{limits.MaxDiskMb} MB"));
        return list;
    }

    /// <summary>
    /// The explanation printed when a configuration exceeds the plan:
    /// <code>
    /// Deployment configuration exceeds your Starter plan limits.
    ///
    /// Requested RAM: 1024 MB
    /// Maximum RAM: 512 MB
    ///
    /// Please reduce the requested resources or upgrade your plan.
    /// </code>
    /// </summary>
    public static string Message(string? planName, IReadOnlyList<Excess> excesses)
    {
        var text = new StringBuilder();
        text.Append("Deployment configuration exceeds ").Append(planName is { Length: > 0 } ? $"your {planName} plan" : "your plan").Append(" limits.\n");
        foreach (var e in excesses)
            text.Append('\n').Append($"Requested {e.Label}: {e.Requested}\n").Append($"Maximum {e.Label}: {e.Maximum}\n");
        text.Append("\nPlease reduce the requested resources or upgrade your plan.");
        return text.ToString();
    }

    /// <summary>The explanation for this configuration, or null when it fits the plan (or the plan's limits are not known).</summary>
    public static string? Refusal(int memoryMb, double cpuCores, int diskMb, DeployLimitsDto? limits) =>
        limits?.Limits is { } l && Excesses(memoryMb, cpuCores, diskMb, l) is { Count: > 0 } excesses ? Message(limits.PlanName, excesses) : null;

    /// <summary>The same explanation from the platform's refusal (its <c>exceeded</c> list), or null when the answer is not a plan-limit refusal.</summary>
    public static string? FromProblem(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("code", out var code) || code.GetString() != "PLAN_LIMIT_EXCEEDED") return null;
            if (!root.TryGetProperty("exceeded", out var exceeded) || exceeded.ValueKind != JsonValueKind.Array) return root.TryGetProperty("detail", out var d) ? d.GetString() : null;

            var list = new List<Excess>();
            foreach (var e in exceeded.EnumerateArray())
            {
                var unit = e.TryGetProperty("unit", out var u) ? u.GetString() : "";
                string Amount(string property) => e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.Number ? $"{Cpu(v.GetDouble())} {unit}" : "?";
                list.Add(new(e.TryGetProperty("label", out var label) ? label.GetString() ?? "?" : "?", Amount("requested"), Amount("maximum")));
            }
            var planName = root.TryGetProperty("planName", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            return Message(planName, list);
        }
        catch (JsonException) { return null; }
    }
}
