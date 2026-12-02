using System.Text.Json;

namespace Awid.Deploy.Data;

/// <summary>
/// The part of a <see cref="Deployment"/> an update may change: what runs and how. The name (and so the public URL) is NOT part of it, which is how names stay immutable.
/// Stored as JSON in <see cref="Deployment.PreviousConfigJson"/> while an update is in progress. <see cref="EnvVarsJson"/> is the STORED form of the environment
/// (see <c>IEnvironmentProtector</c>: protected, or the legacy clear form): it is carried around as it is and opened only where a container is started.
/// </summary>
public sealed record DeploymentConfig(
    string ImageRef,
    int Port,
    int MemoryMb,
    double CpuCores,
    int DiskMb,
    string HealthCheckPath,
    string EnvVarsJson,
    string? EnvMetaJson = null,
    string? BuildVarsJson = null)
{
    public static DeploymentConfig From(Deployment d) =>
        new(d.ImageRef, d.Port, d.MemoryMb, d.CpuCores, d.DiskMb, d.HealthCheckPath, d.EnvVarsJson, d.EnvMetaJson, d.BuildVarsJson);

    public string ToJson() => JsonSerializer.Serialize(this);

    /// <summary>Null when the text is missing, is not a configuration, or lacks a required value: a stored snapshot is never half-trusted.</summary>
    public static DeploymentConfig? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var config = JsonSerializer.Deserialize<DeploymentConfig>(json);
            return config is { ImageRef: not null, HealthCheckPath: not null, EnvVarsJson: not null } && config.ImageRef.Length > 0 ? config : null;
        }
        catch (JsonException) { return null; }
    }
}

public enum UpdateBeginOutcome
{
    /// <summary>The update was recorded: the row holds the new configuration, the old one is saved, and <see cref="UpdateBeginResult.Revision"/> is the token for complete or rollback.</summary>
    Started,
    /// <summary>No such deployment, or it belongs to another user (indistinguishable on purpose).</summary>
    NotFound,
    /// <summary>The deployment is no longer wanted (deleting, failed to start, stopped): it cannot be updated.</summary>
    NotActive,
    /// <summary>The first start of the deployment is still in progress (<see cref="Deployment.CreationCompletedAt"/> is null): there is nothing to replace yet.</summary>
    StillCreating,
    /// <summary>Another update of this deployment has not finished.</summary>
    AlreadyUpdating,
    /// <summary>The deployment is stopped (or being stopped or started): it must be started before it can be updated, restarted or given a new environment.</summary>
    Stopped,
    /// <summary>An environment change was computed from an environment that is no longer the deployment's (another change finished in between). Nothing was recorded; the caller reads again and retries.</summary>
    EnvironmentChanged,
}

/// <summary>
/// A change of the environment ONLY: the rest of the configuration is whatever the row holds when the update begins. It was computed from <paramref name="ExpectedEnvVarsJson"/> and
/// <paramref name="ExpectedEnvMetaJson"/> (what the caller read); the repository compares them with the row UNDER ITS LOCK and refuses when they differ, so two saves can never overwrite each other.
/// </summary>
public sealed record EnvironmentChange(string ExpectedEnvVarsJson, string? ExpectedEnvMetaJson, string NewEnvVarsJson, string? NewEnvMetaJson);

/// <param name="Outcome">What happened.</param>
/// <param name="Revision">The token of the begun update (only for <see cref="UpdateBeginOutcome.Started"/>).</param>
/// <param name="Previous">The configuration that was saved for a rollback (only for <see cref="UpdateBeginOutcome.Started"/>).</param>
/// <param name="Next">The configuration the row now holds and the Runtime Manager must run (only for <see cref="UpdateBeginOutcome.Started"/>). It can differ from what the caller asked for: a kept environment, or a
/// restart, takes its values from the row as it is under the lock, not from what the caller read earlier.</param>
public sealed record UpdateBeginResult(UpdateBeginOutcome Outcome, int Revision = 0, DeploymentConfig? Previous = null, DeploymentConfig? Next = null);

/// <summary>Why a stop or a start was, or was not, begun (see <see cref="IDeploymentRepository.TryBeginStopAsync"/> and <see cref="IDeploymentRepository.TryBeginStartAsync"/>).</summary>
public enum LifecycleBeginOutcome
{
    /// <summary>Recorded: the row says "stopping" (or "starting") and the caller now asks the Runtime Manager.</summary>
    Started,
    /// <summary>No such deployment, or another user's (indistinguishable on purpose).</summary>
    NotFound,
    /// <summary>The deployment is deleted or being deleted.</summary>
    NotActive,
    /// <summary>Its first start is still in progress.</summary>
    StillCreating,
    /// <summary>An update, restart, environment change or start of it is in progress.</summary>
    Busy,
    /// <summary>A stop of a deployment that is already stopped: nothing to do.</summary>
    AlreadyStopped,
    /// <summary>A start of a deployment that is not stopped (it runs, or is meant to).</summary>
    NotStopped,
    /// <summary>A start of a deployment whose stop has not been confirmed yet.</summary>
    StillStopping,
    /// <summary>An owner's start of a deployment an administrator stopped.</summary>
    StoppedByAdmin,
    /// <summary>An owner's start that would put the owner over the plan's limit of running deployments (the deployment stays stopped; nothing else changes).</summary>
    ActiveLimitReached,
}

/// <summary>What a creation did (see <see cref="IDeploymentRepository.TryCreateAsync(Deployment, int, int, CancellationToken)"/>).</summary>
public enum CreateOutcome
{
    /// <summary>The record was inserted.</summary>
    Created,
    /// <summary>The user already keeps as many deployments (running or stopped) as the plan allows. Nothing was inserted; nothing was deleted to make room.</summary>
    SavedProjectLimitReached,
    /// <summary>The user already runs as many deployments as the plan allows. Nothing was inserted.</summary>
    ActiveDeploymentLimitReached,
}

/// <param name="Deployment">The row as it was read under the lock, before this transition (for <see cref="LifecycleBeginOutcome.Started"/> and the refusals that found it).</param>
public sealed record LifecycleBeginResult(LifecycleBeginOutcome Outcome, Deployment? Deployment = null);

/// <summary>What an administrator searches deployments by. Every filter is optional.</summary>
public sealed record DeploymentSearch
{
    public Guid? UserId { get; init; }

    /// <summary>A lower-case state: running, stopped, stopping, starting, failed, crashlooping, updating, deleting, deleted - or "active" (not deleted).</summary>
    public string? State { get; init; }

    /// <summary>Part of the name or of the id.</summary>
    public string? Text { get; init; }

    public bool IncludeDeleted { get; init; }
    public int Offset { get; init; }
    public int Limit { get; init; } = 50;
}
