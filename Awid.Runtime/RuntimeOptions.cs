namespace Awid.Runtime;

public sealed class RuntimeOptions
{
    public const string SectionName = "Runtime";

    /// <summary>
    /// Hostname of the Azure Container Registry (e.g. <c>myregistry.azurecr.io</c>). REQUIRED: it is the only registry a tenant image may
    /// come from (<see cref="ImageReference"/>); the Runtime Manager refuses to start without a valid one.
    /// </summary>
    public string AcrHostname { get; set; } = "";

    /// <summary>
    /// Name of the systemd credential that holds the registry login (<c>LoadCredential=acr-credential:/etc/awid/acr-credential</c> in
    /// awid-runtime.service); read from <c>$CREDENTIALS_DIRECTORY/&lt;name&gt;</c>. The file has two lines: the user name, then the secret.
    /// The operator creates it on the VM; it is never in the repository, the configuration or a log.
    /// </summary>
    public string RegistryCredentialName { get; set; } = "acr-credential";

    /// <summary>Explicit absolute path of the credential file (overrides <see cref="RegistryCredentialName"/>; for tests and unusual setups).</summary>
    public string? RegistryCredentialFile { get; set; }

    /// <summary>
    /// Digest-pinned BusyBox image the disk-quota check runs (<c>docker.io/library/busybox@sha256:…</c>, the official image). The operator
    /// pre-pulls it; the Runtime Manager never pulls it and never uses a tag. Empty: the Runtime Manager refuses to start.
    /// </summary>
    public string QuotaTestImage { get; set; } = "";

    /// <summary>How long the quota test container may run before the check fails.</summary>
    public TimeSpan QuotaTestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A tenant image (from the configured registry) that no container uses is removed after it has been unused this long. Never touches other images (the infrastructure
    /// images, the quota test image), never an image a container uses (stopped ones included), and never runs while a start is in flight. In memory: a restart starts the clock over.
    /// </summary>
    public TimeSpan ImageRetention { get; set; } = TimeSpan.FromHours(24);

    /// <summary>How often unused tenant images are looked for.</summary>
    public TimeSpan ImageCollectionInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Whole start-up budget (firewall, quota and reconciliation checks). <c>TimeoutStartSec=</c> in awid-runtime.service must be larger.</summary>
    public TimeSpan StartupTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>Why the image policy configuration is unusable (a missing or invalid ACR hostname), or null.</summary>
    public string? ImagePolicyProblem() => ImageReference.HostnameProblem(AcrHostname);

    // ---- Capacity (global admission control) ---------------------------------------------------------------------------

    /// <summary>
    /// <see cref="CapacityMode.Enforced"/> (the default) refuses every new tenant unless ALL capacity limits are configured.
    /// <see cref="CapacityMode.TestingUnlimited"/> admits tenants with unset limits (and logs a warning); limits that ARE set are still enforced.
    /// </summary>
    public CapacityMode CapacityMode { get; set; } = CapacityMode.Enforced;

    /// <summary>Totals across all tenants (running or not): number of deployments and the sum of their memory, CPU and disk limits. Unset = not configured.</summary>
    public CapacityOptions Capacity { get; set; } = new();

    // ---- Image builds (a deployment whose owner saved its source: a change of a build variable builds a new image here; see ImageBuilder) ---------------

    /// <summary>The builder image, pinned by digest (<c>ghcr.io/osscontainertools/kaniko@sha256:…</c>). The operator pre-pulls it. Empty (the default): no builds on this host.</summary>
    public string BuilderImage { get; set; } = "";

    public int BuildMemoryMb { get; set; } = 2048;
    public double BuildCpuCores { get; set; } = 1.0;

    /// <summary>The builder container's disk limit. 0: none (only for a host whose storage has no project quotas, which is never production).</summary>
    public int BuildDiskMb { get; set; } = 8192;
    public int BuildPids { get; set; } = 1024;
    public TimeSpan BuildTimeout { get; set; } = TimeSpan.FromMinutes(20);

    /// <summary>Tests only: the registry is plain HTTP.</summary>
    public bool BuildAllowInsecureRegistry { get; set; }

    /// <summary>Why the builder configuration is unusable, or null (also when builds are off).</summary>
    public string? BuilderProblem() =>
        BuilderImage.Length == 0 ? null
        : !System.Text.RegularExpressions.Regex.IsMatch(BuilderImage, @"^[a-z0-9./_:-]+@sha256:[0-9a-f]{64}\z") ? "Runtime:BuilderImage must be pinned by digest (name@sha256:…)."
        : BuildMemoryMb < 256 || !double.IsFinite(BuildCpuCores) || BuildCpuCores <= 0 || BuildPids < 64 || BuildDiskMb < 0 || BuildTimeout <= TimeSpan.Zero ? "The limits of image builds (Runtime:Build…) must be positive."
        : null;

    /// <summary>Path to the Caddy admin Unix socket.</summary>
    public string CaddyAdminSocket { get; set; } = "/run/caddy/admin.sock";

    /// <summary>Name of the Caddy container on the Docker network (used to look up Caddy's container ID).</summary>
    public string CaddyContainerName { get; set; } = "awid-deploy-caddy-1";

    /// <summary>
    /// Path to the Runtime Manager's own Unix socket API. It lives in its own directory because the Runtime Manager runs
    /// as an unprivileged user and cannot create files directly in <c>/run</c>: <c>/run/awid-runtime</c> is created at boot
    /// by <c>deploy-vm/awid-deploy.tmpfiles.conf</c> (awid-runtime:awid-deploy, mode 2750).
    /// </summary>
    public string RuntimeSocketPath { get; set; } = "/run/awid-runtime/awid-runtime.sock";

    /// <summary>Name of the Caddy server (under <c>apps/http/servers</c>) that tenant routes are added to. Pinned in the Caddyfile.</summary>
    public string CaddyServerName { get; set; } = "deploy";

    /// <summary>
    /// Address pool tenant networks are allocated from (<c>deploy-vm/docker-daemon.json</c>). A Caddy route may only point
    /// at an address inside it, so a route can never target <c>awid-infra</c> or a host address.
    /// </summary>
    public string TenantAddressPool { get; set; } = "172.31.0.0/16";

    /// <summary>
    /// Defence in depth: set <c>net.ipv6.conf.{all,default}.disable_ipv6=1</c> in every tenant container. Off until it has
    /// been verified with real Docker 29 (Stage 2); Docker IPv6 stays disabled on the networks either way.
    /// </summary>
    public bool DisableContainerIpv6 { get; set; }

    // ---- Firewall verification (read-only; the Runtime Manager holds no CAP_NET_ADMIN) ---------------------------------

    /// <summary>
    /// Status file written atomically by the root-owned oneshot <c>awid-firewall-verify.service</c>
    /// (<c>deploy-vm/awid-firewall-verify.sh</c>). The Runtime Manager only reads it.
    /// </summary>
    public string FirewallStatusFile { get; set; } = "/run/awid-firewall/status.json";

    /// <summary>A status older than this is rejected. The verifier timer runs every 30 seconds (three runs fit into this age).</summary>
    public TimeSpan FirewallStatusMaxAge { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>How often the firewall monitor re-reads the status to log failures and recoveries.</summary>
    public TimeSpan FirewallMonitorInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How often the reconciler re-attaches Caddy, repairs routes and finishes interrupted teardowns.</summary>
    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Largest request body Caddy accepts on a tenant route (the same 64 MB as the Caddyfile's site block).</summary>
    public long MaxRequestBodyBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>Most custom host names one deployment's route may carry (a backstop: the plans allow far fewer).</summary>
    public int MaxCustomHostnamesPerDeployment { get; set; } = 25;

    /// <summary>
    /// How long a list of custom host names the Deploy API sent holds without being sent again (its monitor sends it every few minutes). When it ends, the names are
    /// no longer served: a custom domain is never served without the Deploy API's ongoing ownership checks (it was rolled back, switched off or is down).
    /// </summary>
    public TimeSpan CustomHostnameLease { get; set; } = TimeSpan.FromHours(3);

    /// <summary>After a restart of this process: how long the custom names still on Caddy's routes are kept before the Deploy API confirms them.</summary>
    public TimeSpan CustomHostnameAdoptionGrace { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Where Caddy's HTTPS listener is reached from this host, to check a custom host name's certificate (a TLS handshake with that name as SNI, validated against
    /// the system's trusted roots). Caddy publishes 443 on the host (deploy-vm/docker-compose.yml).
    /// </summary>
    public string CaddyHttpsEndpoint { get; set; } = "127.0.0.1:443";

    /// <summary>SHA-256 of the installed <c>docker-user.v4.rules</c> the status must be bound to. Empty means "not configured": the Runtime Manager then refuses to start.</summary>
    public string FirewallExpectedV4Sha256 { get; set; } = "";

    /// <summary>SHA-256 of the installed <c>docker-user.v6.rules</c> the status must be bound to.</summary>
    public string FirewallExpectedV6Sha256 { get; set; } = "";

    /// <summary>The kernel's per-boot identifier; a status written during an earlier boot is rejected.</summary>
    public string BootIdPath { get; set; } = "/proc/sys/kernel/random/boot_id";

    /// <summary>Public domain suffix for deployment hostnames (e.g. <c>awid.tech</c>).</summary>
    public string PublicDomain { get; set; } = "awid.tech";

    // ---- Resource limits ----------------------------------------------------------------

    /// <summary>Maximum memory per container in MB. Requests above this are clamped.</summary>
    public int MaxMemoryMb { get; set; } = 512;

    /// <summary>Maximum CPU cores per container. Requests above this are clamped.</summary>
    public double MaxCpuCores { get; set; } = 1.0;

    /// <summary>Maximum disk per container in MB. Requests above this are clamped.</summary>
    public int MaxDiskMb { get; set; } = 2048;

    /// <summary>Maximum PID count per container. Requests above this are clamped.</summary>
    public int MaxPids { get; set; } = 128;

    // Minimums: a request below one is REJECTED, never passed on. Docker reads 0 (and -1 for PIDs) as "unlimited", so a request for
    // zero or a negative value would otherwise disable the limit; NaN and infinity are rejected for the same reason.

    /// <summary>Smallest memory limit in MB a request may ask for.</summary>
    public int MinMemoryMb { get; set; } = 32;

    /// <summary>Smallest CPU limit in cores a request may ask for.</summary>
    public double MinCpuCores { get; set; } = 0.05;

    /// <summary>Smallest disk limit in MB a request may ask for.</summary>
    public int MinDiskMb { get; set; } = 64;

    /// <summary>Smallest PID limit a request may ask for.</summary>
    public int MinPids { get; set; } = 16;

    /// <summary>Why the configured limits are unusable (a minimum above its maximum, a non-positive or non-finite value), or null.</summary>
    public string? LimitsProblem() =>
        MinMemoryMb < 1 || MinDiskMb < 1 || MinPids < 1 || !double.IsFinite(MinCpuCores) || MinCpuCores <= 0
            ? "Runtime minimum limits must be positive and finite."
        : MaxMemoryMb < MinMemoryMb || MaxDiskMb < MinDiskMb || MaxPids < MinPids || !double.IsFinite(MaxCpuCores) || MaxCpuCores < MinCpuCores
            ? "Runtime maximum limits must not be below their minimums."
            : null;

    // ---- Health check defaults ----------------------------------------------------------

    /// <summary>Grace period after container start before health checks begin.</summary>
    public TimeSpan HealthCheckStartupGrace { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Interval between health checks.</summary>
    public TimeSpan HealthCheckInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Timeout per health check HTTP request.</summary>
    public TimeSpan HealthCheckTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Consecutive failures before restarting the container.</summary>
    public int HealthCheckFailuresBeforeRestart { get; set; } = 3;

    /// <summary>Consecutive restart failures before marking the deployment as CrashLooping.</summary>
    public int RestartFailuresBeforeCrashLoop { get; set; } = 5;

    /// <summary>How long the restoration of the previous container may take after a failed replacement (it includes an image pull). A delete of the deployment still cuts it short.</summary>
    public TimeSpan ReplaceRollbackTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a REPLACEMENT (an update of a running deployment) waits for the new container to answer its health path with a success status before the replacement is rolled
    /// back to the previous version. The probe is the one the health checker uses, sent right after the start (no grace period); the route is rewritten only after it passed (but
    /// the new container normally has the old one's address, so it may already receive traffic while it is checked). It must leave room, inside the Gateway's own limit for an update (90 seconds by default), for the rollback that follows a failure: hence 45 seconds.
    /// </summary>
    public TimeSpan ReplaceHealthTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>The pause between two probes while a replacement waits for the new container to become healthy.</summary>
    public TimeSpan ReplaceHealthPollInterval { get; set; } = TimeSpan.FromSeconds(1);
}

public enum CapacityMode
{
    /// <summary>Production: no tenant is admitted unless every capacity limit is configured and positive.</summary>
    Enforced,

    /// <summary>Isolated testing only: unset limits are not enforced (a warning is logged); configured limits still are.</summary>
    TestingUnlimited,
}

/// <summary>Global capacity of this VM. There are deliberately no defaults: the numbers depend on the VM size and are set by the operator.</summary>
public sealed class CapacityOptions
{
    public int? MaxTenants { get; set; }
    public long? MaxTotalMemoryMb { get; set; }
    public double? MaxTotalCpuCores { get; set; }
    public long? MaxTotalDiskMb { get; set; }

    /// <summary>Largest image (as the engine reports its size) a tenant may run. Pulled layers are outside every container quota: this bounds what ONE pull can put on the disk.</summary>
    public long? MaxImageSizeMb { get; set; }

    /// <summary>Total size of all tenant images (those from the configured registry) kept on the host. Bounds what ALL pulls together can put on the disk; unused images are removed first (see <c>ImageRetention</c>).</summary>
    public long? MaxTotalImageStorageMb { get; set; }

    /// <summary>The names of the limits that are not set to a positive, finite value.</summary>
    public IReadOnlyList<string> Missing()
    {
        var missing = new List<string>();
        if (MaxTenants is not > 0) missing.Add(nameof(MaxTenants));
        if (MaxTotalMemoryMb is not > 0) missing.Add(nameof(MaxTotalMemoryMb));
        if (MaxTotalCpuCores is not > 0 || !double.IsFinite(MaxTotalCpuCores.Value)) missing.Add(nameof(MaxTotalCpuCores));
        if (MaxTotalDiskMb is not > 0) missing.Add(nameof(MaxTotalDiskMb));
        if (MaxImageSizeMb is not > 0) missing.Add(nameof(MaxImageSizeMb));
        if (MaxTotalImageStorageMb is not > 0) missing.Add(nameof(MaxTotalImageStorageMb));
        return missing;
    }
}
