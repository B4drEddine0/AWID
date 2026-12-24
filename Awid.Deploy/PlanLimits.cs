using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Awid.Deploy;

/// <summary>One resource a request asks for above what the owner's plan allows: <see cref="Resource"/> is "memory", "cpu" or "disk".</summary>
public sealed record PlanLimitExcess(string Resource, string Label, double Requested, double Maximum, string Unit)
{
    /// <summary>"1024 MB", "1 CPU", "0.25 CPU".</summary>
    public static string Amount(double value, string unit) => $"{value.ToString("0.###", CultureInfo.InvariantCulture)} {unit}";
}

/// <summary>
/// The per-deployment ceilings of the owner's plan (memory, CPU, disk), enforced on EVERY creation and update, whichever client sent it (the CLI, the dashboard, a script calling the
/// API): a request above them is REFUSED with what was asked and what the plan allows. Nothing is silently reduced: a deployment's record always holds what it was accepted with, and
/// that is what runs. (A deployment created under a larger plan keeps its record until it is started again after a downgrade; the start then runs it within the new plan and records
/// the limits Docker applied: see <see cref="DeploymentLifecycle"/>.)
/// </summary>
public static class PlanLimits
{
    /// <summary>The <c>code</c> of the 422 problem, for clients that want to recognise it.</summary>
    public const string ProblemCode = "PLAN_LIMIT_EXCEEDED";

    /// <summary>The resources <paramref name="memoryMb"/>, <paramref name="cpuCores"/> and <paramref name="diskMb"/> ask for above <paramref name="limits"/>; empty when all fit.</summary>
    public static IReadOnlyList<PlanLimitExcess> Excesses(int memoryMb, double cpuCores, int diskMb, DeployEntitlements limits)
    {
        var excesses = new List<PlanLimitExcess>();
        if (memoryMb > limits.MaxMemoryMb) excesses.Add(new("memory", "RAM", memoryMb, limits.MaxMemoryMb, "MB"));
        // CPU is a decimal number of cores: 0.25 asked against 0.25 allowed must fit, whatever the binary representation.
        if (cpuCores - limits.MaxCpuCores > 1e-9) excesses.Add(new("cpu", "CPU", cpuCores, limits.MaxCpuCores, "CPU"));
        if (diskMb > limits.MaxDiskMb) excesses.Add(new("disk", "Disk", diskMb, limits.MaxDiskMb, "MB"));
        return excesses;
    }

    /// <summary>"your Starter plan", or "your plan" when the Core did not name it.</summary>
    public static string PlanPhrase(DeployEntitlements limits) => limits.PlanName is { Length: > 0 } name ? $"your {name} plan" : "your plan";

    /// <summary>
    /// The refusal of a request above the plan (422), or null when it fits. <paramref name="consequence"/> says what did not happen ("Nothing was created.").
    /// The detail is plain text a CLI can print as it is; the extensions carry the same facts for a client that formats its own message.
    /// </summary>
    public static IResult? Refusal(int memoryMb, double cpuCores, int diskMb, DeployEntitlements limits, string consequence)
    {
        var excesses = Excesses(memoryMb, cpuCores, diskMb, limits);
        if (excesses.Count == 0) return null;

        var lines = excesses.Select(e => $"Requested {e.Label}: {PlanLimitExcess.Amount(e.Requested, e.Unit)} (maximum {PlanLimitExcess.Amount(e.Maximum, e.Unit)}).");
        var problem = new ProblemDetails
        {
            Title = "Plan limit exceeded",
            Detail = $"Deployment configuration exceeds {PlanPhrase(limits)} limits. {string.Join(" ", lines)} Reduce the requested resources or upgrade your plan. {consequence}",
            Status = StatusCodes.Status422UnprocessableEntity,
        };
        problem.Extensions["code"] = ProblemCode;
        problem.Extensions["plan"] = limits.Plan;
        problem.Extensions["planName"] = limits.PlanName;
        problem.Extensions["exceeded"] = excesses.Select(e => new { resource = e.Resource, label = e.Label, requested = e.Requested, maximum = e.Maximum, unit = e.Unit }).ToList();
        problem.Extensions["limits"] = new { maxMemoryMb = limits.MaxMemoryMb, maxCpuCores = limits.MaxCpuCores, maxDiskMb = limits.MaxDiskMb };
        return Results.Json(problem, statusCode: StatusCodes.Status422UnprocessableEntity, contentType: "application/problem+json");
    }
}
