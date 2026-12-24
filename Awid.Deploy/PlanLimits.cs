using System.Globalization;
using Awid.Deploy.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Awid.Deploy;

/// <summary>One resource a request asks for above what the owner's plan allows: <see cref="Resource"/> is "memory", "cpu" or "disk".</summary>
public sealed record PlanLimitExcess(string Resource, string Label, double Requested, double Maximum, string Unit)
{
    /// <summary>"1024 MB", "1 CPU", "0.25 CPU".</summary>
    public static string Amount(double value, string unit) => $"{value.ToString("0.###", CultureInfo.InvariantCulture)} {unit}";
}

/// <summary>Who asks for a start or a restart: the owner, or an administrator acting on the owner's deployment (the owner's plan applies either way; only the wording differs).</summary>
public enum PlanCheckCaller { Owner, Admin }

/// <summary>
/// The per-deployment ceilings of the owner's plan (memory, CPU, disk): the ONE place they are compared, whichever client asked (the CLI, the dashboard, a script calling the API,
/// an administrator). Two moments:
/// <list type="bullet">
/// <item>a creation or an update asks for resources: above the plan it is refused (<see cref="Refusal"/>);</item>
/// <item>a start, a restart or an environment change runs the deployment again with the resources it was SAVED with, which may be above the plan the owner has NOW (a downgrade, an
/// expired grant): it is refused before anything is recorded or the container is touched (<see cref="SavedRefusal"/>), and the deployment keeps running, or stays stopped, as it is.</item>
/// </list>
/// Nothing is ever silently reduced and the saved configuration is never modified here: the record always holds what runs. The owner lowers a running deployment's resources with an update (a stopped one cannot be updated), or the plan
/// changes (an upgrade, or an administrator's grant: grandfathered grants raise the limits in the entitlement itself, so they apply here like any plan).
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

    /// <summary>The saved resources of <paramref name="deployment"/> above <paramref name="limits"/>; empty when they fit.</summary>
    public static IReadOnlyList<PlanLimitExcess> Excesses(Deployment deployment, DeployEntitlements limits) =>
        Excesses(deployment.MemoryMb, deployment.CpuCores, deployment.DiskMb, limits);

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
        return Problem(excesses, limits, "requested",
            $"Deployment configuration exceeds {PlanPhrase(limits)} limits. {string.Join(" ", lines)} Reduce the requested resources or upgrade your plan. {consequence}");
    }

    /// <summary>
    /// The refusal (422) to start, restart or recreate <paramref name="deployment"/> with the resources it was saved with when they exceed the owner's CURRENT plan, or null when they fit.
    /// <paramref name="operation"/> names what was refused ("restarted", "started", "restarted with the new environment"). Call it BEFORE anything is recorded and before the Runtime
    /// Manager is asked anything: a refusal changes nothing (the container, the record and the saved configuration stay as they are).
    /// </summary>
    public static IResult? SavedRefusal(Deployment deployment, DeployEntitlements limits, string operation, PlanCheckCaller caller = PlanCheckCaller.Owner)
    {
        var excesses = Excesses(deployment, limits);
        if (excesses.Count == 0) return null;
        var lines = string.Join(" ", excesses.Select(e => $"Saved {e.Label}: {PlanLimitExcess.Amount(e.Requested, e.Unit)} (maximum {PlanLimitExcess.Amount(e.Maximum, e.Unit)})."));
        var plan = limits.PlanName is { Length: > 0 } name ? $"{name} plan" : "plan";
        // What can be done about it. A running deployment can be updated with smaller resources; a STOPPED one cannot be updated (an update replaces a running container), so
        // the honest choices are a plan that allows what it was saved with, or a new deployment within the plan.
        var stopped = deployment.StopRequestedAt is not null;
        var remedy = (caller, stopped) switch
        {
            (PlanCheckCaller.Owner, false) => "Update the deployment with resources within your plan, or upgrade your plan. Your deployment was not changed.",
            (PlanCheckCaller.Owner, true) => "A stopped deployment cannot be updated: upgrade your plan to start it, or delete it and create it again within your plan. Your deployment was not changed.",
            (_, false) => "The owner must update the deployment with resources within the plan, or the owner's plan must allow them (a plan or grant set in Administration). Nothing was changed.",
            (_, true) => "It is stopped, so it cannot be updated: the owner's plan must allow these resources (a plan or grant set in Administration), or the owner creates it again within the plan. Nothing was changed.",
        };
        var detail = caller == PlanCheckCaller.Owner
            ? $"This deployment's saved configuration exceeds {PlanPhrase(limits)} limits, so it was not {operation}. {lines} {remedy}"
            : $"This deployment's saved configuration exceeds its owner's current {plan} limits, so it was not {operation}. {lines} {remedy}";
        return Problem(excesses, limits, "saved", detail);
    }

    private static IResult Problem(IReadOnlyList<PlanLimitExcess> excesses, DeployEntitlements limits, string configuration, string detail)
    {
        var problem = new ProblemDetails { Title = "Plan limit exceeded", Detail = detail, Status = StatusCodes.Status422UnprocessableEntity };
        problem.Extensions["code"] = ProblemCode;
        problem.Extensions["configuration"] = configuration;   // "requested": what a creation or update asked for; "saved": what the deployment was saved with
        problem.Extensions["plan"] = limits.Plan;
        problem.Extensions["planName"] = limits.PlanName;
        problem.Extensions["exceeded"] = excesses.Select(e => new { resource = e.Resource, label = e.Label, requested = e.Requested, maximum = e.Maximum, unit = e.Unit }).ToList();
        problem.Extensions["limits"] = new { maxMemoryMb = limits.MaxMemoryMb, maxCpuCores = limits.MaxCpuCores, maxDiskMb = limits.MaxDiskMb };
        return Results.Json(problem, statusCode: StatusCodes.Status422UnprocessableEntity, contentType: "application/problem+json");
    }
}
