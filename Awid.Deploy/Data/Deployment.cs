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

    /// <summary>Lifecycle status: starting | running | failed | crashlooping | stopping | deleting | stopped (deleting: a delete was requested and the Runtime Manager has not confirmed it yet)</summary>
    public required string Status { get; set; }

    public required DateTimeOffset CreatedAt { get; set; }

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

    public int RestartCount { get; set; }

    // ---- Stored start parameters (needed for reconciliation restarts) ---------------------
    public int Port { get; set; } = 8080;
    public int MemoryMb { get; set; } = 256;
    public double CpuCores { get; set; } = 0.25;
    public int DiskMb { get; set; } = 512;
    public string HealthCheckPath { get; set; } = "/health";

    /// <summary>Environment variables as a JSON object string. Stored as text; never returned to callers.</summary>
    public string EnvVarsJson { get; set; } = "{}";

    /// <summary>Last time usage was reported to the Core API. Used to avoid duplicate reporting.</summary>
    public DateTimeOffset? LastUsageReportedAt { get; set; }
}
