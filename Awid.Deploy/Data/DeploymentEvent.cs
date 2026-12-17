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
    /// <summary>The deployment was moved to another subdomain (the message names both).</summary>
    public const string AddressChanged = "address_changed";
    /// <summary>The owner changed the build variables (counts only, never a name or a value).</summary>
    public const string BuildVariablesChanged = "build_variables_changed";
    // An automatic rebuild of the image (see BuildWorker). The deployment of what it built is then an ordinary update.
    public const string BuildStarted = "build_started";
    public const string BuildFailed = "build_failed";
    public const string BuildSucceeded = "build_succeeded";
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

    /// <summary>
    /// The owner's account no longer has an active paid plan (Starter, Pro or Business): the message gives the time after which the platform stops the deployment (never
    /// deletes it). The open lapse of a deployment is its latest event of this type with no <see cref="AccessRestored"/> after it; it is what keeps the grace period across restarts.
    /// </summary>
    public const string AccessLapsed = "access_lapsed";
    /// <summary>A paid plan is active again before or after the stop: nothing more happens because of the lapse (a deployment stopped for it can be started by its owner).</summary>
    public const string AccessRestored = "access_restored";

    // Custom domains. The message names the host name, never a verification token.
    public const string DomainAdded = "domain_added";
    public const string DomainVerified = "domain_verified";
    public const string DomainActivated = "domain_activated";
    public const string DomainDeactivated = "domain_deactivated";
    public const string DomainRemoved = "domain_removed";
    /// <summary>A custom domain stopped being served without being removed: the plan's allowance, a lapsed plan, its owner, or its ownership record missing for a day.</summary>
    public const string DomainSuspended = "domain_suspended";
    /// <summary>A suspended custom domain may be served again (an upgrade, a renewal, its owner, or its ownership record found again).</summary>
    public const string DomainResumed = "domain_resumed";

    /// <summary>The kinds a user is NOTIFIED of in the dashboard (the rest only appear in the timeline): failures, successful updates, stops and recoveries, and a custom domain that starts or stops being served.</summary>
    public static readonly IReadOnlySet<string> Notable = new HashSet<string>(StringComparer.Ordinal)
    {
        CreateFailed, Updated, UpdateFailed, BuildFailed, RolledBack, RestartFailed, Stopped, StopFailed, Started, StartFailed, Recovered, CrashLooping, Failed, TakenDown,
        AccessLapsed, AccessRestored,
        DomainActivated, DomainDeactivated, DomainRemoved, DomainSuspended, DomainResumed,
    };

    /// <summary>The kinds that are failures (the dashboard shows them as errors).</summary>
    public static readonly IReadOnlySet<string> Failures = new HashSet<string>(StringComparer.Ordinal)
    {
        CreateFailed, UpdateFailed, RestartFailed, StopFailed, StartFailed, CrashLooping, Failed, BuildFailed,
    };
}

public static class DeploymentActors
{
    public const string Owner = "owner";
    public const string Admin = "admin";
    public const string System = "system";
}
