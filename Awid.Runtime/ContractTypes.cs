namespace Awid.Runtime;

/// <summary>
/// Shared types for the Runtime Manager's Unix socket HTTP API.
/// These types are used by both the server (Awid.Runtime) and the client (Awid.Deploy).
/// </summary>

// ---- API Requests -------------------------------------------------------------------

/// <summary>Request to start a new container for a deployment.</summary>
public sealed record StartRequest
{
    /// <summary>Opaque deployment identifier (e.g. a UUID). Used as the Docker container name: <c>deploy-{DeploymentId}</c>.</summary>
    public required string DeploymentId { get; init; }

    /// <summary>User-visible deployment name (e.g. <c>my-app</c>). Used for Caddy routing hostname.</summary>
    public required string DeploymentName { get; init; }

    /// <summary>
    /// Fully qualified image reference with immutable digest, e.g.
    /// <c>myregistry.azurecr.io/user-id/my-app@sha256:abc123...</c>.
    /// </summary>
    public required string ImageRef { get; init; }

    /// <summary>
    /// The authenticated, server-side user ID of the owner (set by the Deploy API from the trusted gateway identity, never taken from
    /// the client). The image repository must live under <c>{OwnerId}/</c> in the registry (see <see cref="ImageReference"/>).
    /// </summary>
    public required string OwnerId { get; init; }

    /// <summary>
    /// The subdomains the deployment is served at, the current one first, then one it was recently moved away from. Null: what the Runtime Manager already holds for it, or
    /// (nothing held) its <see cref="DeploymentName"/>. An address is routing only: it is never a reason to replace a container.
    /// </summary>
    public IReadOnlyList<string>? Subdomains { get; init; }

    /// <summary>Port the container listens on.</summary>
    public int Port { get; init; } = 8080;

    /// <summary>Memory limit in MB. Clamped by the Runtime Manager to <see cref="RuntimeOptions.MaxMemoryMb"/>.</summary>
    public int MemoryMb { get; init; } = 256;

    /// <summary>CPU limit in cores. Clamped by the Runtime Manager to <see cref="RuntimeOptions.MaxCpuCores"/>.</summary>
    public double CpuCores { get; init; } = 0.25;

    /// <summary>Disk limit in MB. Clamped by the Runtime Manager to <see cref="RuntimeOptions.MaxDiskMb"/>.</summary>
    public int DiskMb { get; init; } = 512;

    /// <summary>PID limit. Clamped to <see cref="RuntimeOptions.MaxPids"/>.</summary>
    public int PidsLimit { get; init; } = 128;

    /// <summary>HTTP path for health checks.</summary>
    public string HealthCheckPath { get; init; } = "/health";

    /// <summary>Plaintext environment variables. Decrypted by the Deploy API before sending.</summary>
    public IReadOnlyDictionary<string, string> EnvVars { get; init; } = new Dictionary<string, string>();

    // NOTE: privileged, host mounts, capability additions — these fields intentionally do not exist.
}

/// <summary>The body of <c>PUT /deployments/{id}/subdomains</c>: the deployment's whole, current list, the current subdomain first.</summary>
public sealed record SubdomainsRequest
{
    public IReadOnlyList<string>? Subdomains { get; init; }
}

// ---- API Responses ------------------------------------------------------------------

public enum DeploymentStatus
{
    Starting,
    Running,
    Stopped,
    CrashLooping,
    Failed,
    Unknown,

    /// <summary>
    /// A delete is in progress or was interrupted. Entered BEFORE anything is torn down and left only when the teardown has
    /// finished, so nothing (health checker, reconciler, a new start) may bring the deployment back while it is set.
    /// </summary>
    Stopping,
}

public sealed record ContainerStatusResponse
{
    public required string DeploymentId { get; init; }
    public required string DeploymentName { get; init; }
    public required DeploymentStatus Status { get; init; }
    public required string? ContainerId { get; init; }
    public required string? PublicUrl { get; init; }
    public required DateTimeOffset? StartedAt { get; init; }
    public required int RestartCount { get; init; }
    public string? LastError { get; init; }
}

public sealed record StartResponse
{
    public required string DeploymentId { get; init; }
    public required string ContainerId { get; init; }
    public required string PublicUrl { get; init; }

    /// <summary>The limits Docker was actually given (after clamping, verified by inspecting the created container). 0 when unknown.</summary>
    public int AppliedMemoryMb { get; init; }
    public double AppliedCpuCores { get; init; }
    public int AppliedDiskMb { get; init; }
    public int AppliedPidsLimit { get; init; }
}

/// <summary>The IDs of every deployment this Runtime Manager holds anything for (see <see cref="DeploymentInventory"/>).</summary>
public sealed record DeploymentInventoryResponse
{
    public required IReadOnlyList<string> DeploymentIds { get; init; }
}

/// <summary><c>PUT /deployments/{id}/hostnames</c>: a deployment's verified custom host names (normalised; the whole current list).</summary>
public sealed record HostnamesRequest
{
    public IReadOnlyList<string>? Hostnames { get; init; }
}

/// <summary><c>GET /certificates/{hostname}</c>: see <see cref="CertificateProbe.Result"/>.</summary>
public sealed record CertificateStatusResponse
{
    public required string Status { get; init; }
    public DateTimeOffset? NotAfter { get; init; }
    public string? Issuer { get; init; }
    public string? Detail { get; init; }
}
