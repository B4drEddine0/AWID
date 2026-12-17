namespace Awid.Deploy.Data;

/// <summary>
/// Persisted record of a user deployment. This is the authoritative source of truth for
/// deployment metadata and lifecycle state across Deploy API restarts.
/// </summary>
public sealed class Deployment
{
    /// <summary>Globally unique deployment ID, e.g. <c>a1b2c3d4e5f6…</c> (32-char hex). Used as the Docker container name suffix.</summary>
    public required string DeploymentId { get; set; }

    public required Guid UserId { get; set; }

    /// <summary>Short user-visible name. Used as the Caddy subdomain.</summary>
    public required string Name { get; set; }

    public required string ImageRef { get; set; }

    public required string PublicUrl { get; set; }

    // ---- Address (see AddressStore) --------------------------------------------------------------
    // The name identifies the deployment ('awid deploy push' finds it by name) and never changes. The SUBDOMAIN is where it is served; it starts as the name and can be changed.

    /// <summary>The subdomain it is served at, once its owner changed it; null: its <see cref="Name"/>.</summary>
    public string? Subdomain { get; set; }

    /// <summary>The subdomain it was moved away from, still served (and still held: nobody else can take it) until <see cref="PreviousSubdomainUntil"/>.</summary>
    public string? PreviousSubdomain { get; set; }
    public DateTimeOffset? PreviousSubdomainUntil { get; set; }

    /// <summary>The subdomain it is served at now.</summary>
    public string CurrentSubdomain => Subdomain ?? Name;

    /// <summary>What the Runtime Manager is told: null for a deployment whose address was never changed, otherwise the current subdomain and, during the transition, the previous one.</summary>
    public IReadOnlyList<string>? RoutedSubdomains(DateTimeOffset now) =>
        Subdomain is null ? null : PreviousSubdomain is { } previous && PreviousSubdomainUntil > now ? [Subdomain, previous] : [Subdomain];

    // ---- Build variables managed in the dashboard (see BuildVariablesApi) ------------------------

    /// <summary>Build-time variables in the stored (protected) form of an environment; null: none. They reach image builds only, never the running app.</summary>
    public string? BuildEnvJson { get; set; }

    /// <summary>Which of them are plain (build arguments); every other one is a build secret. The same format as <see cref="EnvMetaJson"/>.</summary>
    public string? BuildEnvMetaJson { get; set; }

    /// <summary>The build variables changed and no image was built with them yet.</summary>
    public bool BuildEnvPending { get; set; }

    /// <summary>Lifecycle status: starting | running | failed | crashlooping | stopping | deleting | stopped (deleting: a delete was requested and the Runtime Manager has not confirmed it yet)</summary>
    public required string Status { get; set; }

    public required DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// Set when the FIRST start of this deployment is over (the create handler saw the Runtime Manager finish it, or the reconciliation saw the deployment past its start);
    /// null while it is still being created. An update is refused while it is null: the Runtime Manager would be asked to replace something that is not there yet.
    /// Rows that existed before this column was added were given their <see cref="CreatedAt"/>.
    /// </summary>
    public DateTimeOffset? CreationCompletedAt { get; set; }

    /// <summary>
    /// Set when the deployment is no longer WANTED: the user deleted it, its start failed, or the reconciler found nothing behind it. Null while active.
    /// This records intent only; the container, route and network are gone only when <see cref="DeleteConfirmedAt"/> is set.
    /// </summary>
    public DateTimeOffset? StoppedAt { get; set; }

    /// <summary>
    /// Set when the Runtime Manager has CONFIRMED the teardown (HTTP 204, or 404 because there was nothing left). A row with <see cref="StoppedAt"/> set and this
    /// null is "deleting": the delete is retried until the Runtime Manager answers, across restarts of the Deploy API and of the Runtime Manager.
    /// </summary>
    public DateTimeOffset? DeleteConfirmedAt { get; set; }

    public string? LastError { get; set; }

    // ---- Stop / start (NOT deletion) ------------------------------------------------------------
    // A STOPPED deployment still exists: its row, name, configuration, environment, URL and history are kept and it keeps its limit slot; only its container is gone.
    //   running --stop--> stopping --(Runtime confirmed)--> stopped --start--> starting --(Runtime started it)--> running
    //                         \--(Runtime did not confirm)--> stopping (retried by the reconciliation and by a repeated stop)
    //                                                         stopped/failed <--(the start failed: nothing is left running)-- starting
    // StoppedAt (deletion) is never written by these transitions, and an update, restart or environment change is refused while StopRequestedAt is set.

    /// <summary>Set while the deployment is MEANT to be stopped (its owner or an administrator stopped it); null while it is meant to run. Never set on a deleted row's behalf.</summary>
    public DateTimeOffset? StopRequestedAt { get; set; }

    /// <summary>Set while a start of a stopped deployment is in progress (<see cref="StopRequestedAt"/> is still set until the start succeeded).</summary>
    public DateTimeOffset? StartRequestedAt { get; set; }

    /// <summary>Who stopped it: <c>owner</c> or <c>admin</c>. An owner cannot start a deployment an administrator stopped.</summary>
    public string? StoppedBy { get; set; }

    public int RestartCount { get; set; }

    // ---- Stored start parameters (needed for reconciliation restarts) ---------------------
    public int Port { get; set; } = 8080;
    public int MemoryMb { get; set; } = 256;
    public double CpuCores { get; set; } = 0.25;
    public int DiskMb { get; set; } = 512;
    public string HealthCheckPath { get; set; } = "/health";

    /// <summary>Environment variables as a JSON object string. Stored as text; never returned to callers.</summary>
    public string EnvVarsJson { get; set; } = "{}";

    /// <summary>
    /// Which variables are PLAIN (their values may be shown to their owner), as JSON: <c>{"plain":["LOG_LEVEL","NEXT_PUBLIC_X"]}</c>. Null, unreadable, or a name that is not listed: SECRET (the
    /// default, and the fail-safe). It holds names only, never a value (the values stay in <see cref="EnvVarsJson"/>, protected). It is saved and restored with the environment by every update.
    /// </summary>
    public string? EnvMetaJson { get; set; }

    /// <summary>
    /// The NAMES (never values) of the build-time variables the CLI reported with the last push that created or updated this deployment, as JSON:
    /// <c>{"args":["NEXT_PUBLIC_API"],"secrets":["NPM_TOKEN"]}</c>. They exist only while the image is BUILT; they are not runtime variables. Null: the CLI that deployed it did not report any
    /// (an older CLI, or a deployment created with <c>awid deploy create</c>). Saved and restored by updates like the rest of the configuration.
    /// </summary>
    public string? BuildVarsJson { get; set; }

    /// <summary>Last time usage was reported to the Core API. Used to avoid duplicate reporting.</summary>
    public DateTimeOffset? LastUsageReportedAt { get; set; }

    // ---- Update state (see DeploymentRepository.TryBeginUpdateAsync) -------------------------
    // An update replaces the configuration of a wanted deployment IN PLACE: its ID, name, public URL and creation time never change, and it never
    // stops counting against the user's limit (StoppedAt is not touched by any update transition). The state machine is
    //   idle --begin--> updating --complete--> idle      (the new configuration stays)
    //                           \--rollback--> idle      (the previous configuration is restored)
    // "updating" is the marker UpdateStartedAt, NOT only Status, because reconciliation copies the runtime's status over Status.

    /// <summary>Counts the updates that were begun; the value a begun update was given is the token its complete or rollback must present (a stale handler cannot finish a newer update).</summary>
    public int Revision { get; set; }

    /// <summary>When the last update COMPLETED. Null until then (CreatedAt is the first start).</summary>
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>Set while an update is in progress, null otherwise. While it is set the row already holds the NEW configuration and <see cref="PreviousConfigJson"/> holds the one to roll back to.</summary>
    public DateTimeOffset? UpdateStartedAt { get; set; }

    /// <summary>The configuration to restore if the update fails (a <see cref="DeploymentConfig"/> as JSON, environment included, so as sensitive as <see cref="EnvVarsJson"/>: stored, never returned to callers). Null when no update is in progress.</summary>
    public string? PreviousConfigJson { get; set; }
}
