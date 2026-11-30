namespace Awid.Deploy.Data;

/// <summary>
/// One entry of a deployment's activity history (what the dashboard's timeline shows, what notifications are made from and what administrators search). Append-only: nothing
/// updates or deletes a row (a database trigger refuses it). Never holds a secret: no environment value, no credential, no request body - only what happened, in words.
/// </summary>
public sealed class DeploymentEvent
{
    public long Id { get; set; }

    public required string DeploymentId { get; set; }

    /// <summary>The OWNER of the deployment (also for events an administrator or the platform caused), so that an owner's history is complete.</summary>
    public required Guid UserId { get; set; }

    /// <summary>The deployment's name when it happened (names are reused after a delete; the id is not).</summary>
    public required string DeploymentName { get; set; }

    /// <summary>One of <see cref="DeploymentEventTypes"/>.</summary>
    public required string Type { get; set; }

    /// <summary><c>owner</c>, <c>admin</c> or <c>system</c> (the reconciliation, the Runtime Manager's health checks).</summary>
    public required string Actor { get; set; }

    /// <summary>Plain words, at most 1000 characters; never a secret.</summary>
    public string? Message { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public static class DeploymentEventTypes
{
    public const string Created = "created";
    public const string CreateFailed = "create_failed";
    public const string Updated = "updated";
    public const string UpdateFailed = "update_failed";
    public const string RolledBack = "rolled_back";
    public const string Restarted = "restarted";
    public const string RestartFailed = "restart_failed";
    public const string EnvironmentChanged = "environment_changed";
    public const string StopRequested = "stop_requested";
    public const string Stopped = "stopped";
    public const string StopFailed = "stop_failed";
    public const string StartRequested = "start_requested";
    public const string Started = "started";
    public const string StartFailed = "start_failed";
    public const string Recovered = "recovered";
    public const string CrashLooping = "crashlooping";
    public const string Failed = "failed";
    public const string DeleteRequested = "delete_requested";
    public const string Deleted = "deleted";
    public const string TakenDown = "taken_down";

    /// <summary>The kinds a user is NOTIFIED of in the dashboard (the rest only appear in the timeline): failures, successful updates, stops and recoveries.</summary>
    public static readonly IReadOnlySet<string> Notable = new HashSet<string>(StringComparer.Ordinal)
    {
        CreateFailed, Updated, UpdateFailed, RolledBack, RestartFailed, Stopped, StopFailed, Started, StartFailed, Recovered, CrashLooping, Failed, TakenDown,
    };

    /// <summary>The kinds that are failures (the dashboard shows them as errors).</summary>
    public static readonly IReadOnlySet<string> Failures = new HashSet<string>(StringComparer.Ordinal)
    {
        CreateFailed, UpdateFailed, RestartFailed, StopFailed, StartFailed, CrashLooping, Failed,
    };
}

public static class DeploymentActors
{
    public const string Owner = "owner";
    public const string Admin = "admin";
    public const string System = "system";
}
