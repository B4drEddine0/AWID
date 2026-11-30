namespace Awid.Deploy.Data;

/// <summary>The rules of stop and start, in one place, so the database repository and the in-memory one used by the tests decide the same.</summary>
public static class Lifecycle
{
    public const string ByOwner = "owner";
    public const string ByAdmin = "admin";

    /// <summary>Null when a stop may begin; otherwise why not. A stop of a deployment whose stop was not confirmed ("stopping") may begin again.</summary>
    public static LifecycleBeginOutcome? StopRefusal(Deployment? row, Guid? ownerId)
    {
        if (row is null || (ownerId is { } owner && row.UserId != owner)) return LifecycleBeginOutcome.NotFound;
        if (row.StoppedAt is not null) return LifecycleBeginOutcome.NotActive;
        if (row.CreationCompletedAt is null) return LifecycleBeginOutcome.StillCreating;
        if (row.UpdateStartedAt is not null || row.StartRequestedAt is not null) return LifecycleBeginOutcome.Busy;
        if (row.StopRequestedAt is not null && row.Status != DeploymentRepository.StatusStopping) return LifecycleBeginOutcome.AlreadyStopped;
        return null;
    }

    /// <summary>Null when a start may begin; otherwise why not.</summary>
    public static LifecycleBeginOutcome? StartRefusal(Deployment? row, Guid? ownerId)
    {
        if (row is null || (ownerId is { } owner && row.UserId != owner)) return LifecycleBeginOutcome.NotFound;
        if (row.StoppedAt is not null) return LifecycleBeginOutcome.NotActive;
        if (row.UpdateStartedAt is not null || row.StartRequestedAt is not null) return LifecycleBeginOutcome.Busy;
        if (row.StopRequestedAt is null) return LifecycleBeginOutcome.NotStopped;
        if (row.Status == DeploymentRepository.StatusStopping) return LifecycleBeginOutcome.StillStopping;
        if (ownerId is not null && row.StoppedBy == ByAdmin) return LifecycleBeginOutcome.StoppedByAdmin;
        return null;
    }

    /// <summary>The state a person is shown: running, starting, stopping, stopped, failed, crashlooping, updating, deleting or deleted. <paramref name="live"/>: what the Runtime Manager reports now.</summary>
    public static string DisplayState(Deployment d, string? live = null)
    {
        if (d.StoppedAt is not null) return d.DeleteConfirmedAt is null ? DeploymentRepository.StatusDeleting : "deleted";
        if (d.UpdateStartedAt is not null) return DeploymentRepository.StatusUpdating;
        if (d.StopRequestedAt is not null) return d.Status;   // stopping, stopped, starting, or failed (a start that failed: it is still stopped)
        return live ?? d.Status;
    }

    /// <summary>The administrator's filters (except the text search, which the database and the in-memory store each do their own way).</summary>
    public static IQueryable<Deployment> Filter(IQueryable<Deployment> q, DeploymentSearch search)
    {
        if (search.UserId is { } user) q = q.Where(d => d.UserId == user);
        var state = search.State?.Trim().ToLowerInvariant();
        if (!search.IncludeDeleted && state is not ("deleted" or "deleting" or "all")) q = q.Where(d => d.StoppedAt == null);
        return state switch
        {
            null or "" or "all" or "active" => q,
            "deleted" => q.Where(d => d.StoppedAt != null && d.DeleteConfirmedAt != null),
            "deleting" => q.Where(d => d.StoppedAt != null && d.DeleteConfirmedAt == null),
            "stopped" => q.Where(d => d.StopRequestedAt != null && d.Status == DeploymentRepository.StatusStopped),
            "stopping" => q.Where(d => d.StopRequestedAt != null && d.Status == DeploymentRepository.StatusStopping),
            "updating" => q.Where(d => d.UpdateStartedAt != null),
            "failed" => q.Where(d => d.Status == DeploymentRepository.StatusFailed || d.Status == DeploymentRepository.StatusCrashLooping),
            _ => q.Where(d => d.StopRequestedAt == null && d.UpdateStartedAt == null && d.Status == state),
        };
    }
}
