namespace Awid.Deploy;

public sealed class DeployOptions
{
    public const string SectionName = "Deploy";

    /// <summary>Name of the connection string entry for the Deploy API's own PostgreSQL database.</summary>
    public const string ConnectionStringName = "AwidDeploy";

    /// <summary>URL of the AWID Core API (Gateway), e.g. <c>https://api.awid.tech</c>.</summary>
    public string CoreUrl { get; set; } = "";

    /// <summary>
    /// Secret token this Deploy API presents to the Core private API in its
    /// <c>Authorization: Bearer</c> header.
    /// </summary>
    public string DeployCoreServiceSecret { get; set; } = "";

    /// <summary>
    /// SHA-256 hex digest of the token the Gateway must present to this Deploy API.
    /// Requests from the Gateway without this token are rejected with 401.
    /// </summary>
    public string GatewayDeployServiceTokenSha256 { get; set; } = "";

    /// <summary>Path to the Runtime Manager's Unix socket.</summary>
    public string RuntimeSocketPath { get; set; } = "/run/awid-runtime/awid-runtime.sock";

    /// <summary>
    /// Directory of the ASP.NET Core Data Protection KEY RING that protects the tenants' environment variables in the database. Mode 0700, owned by awid-deploy-api only; never
    /// accessible to containers or to the Runtime Manager. It is part of the data: a database backup cannot be read without it, and without it a restored database cannot start
    /// its tenants. Back it up with the database and never delete a key file (see docs/deploy-operations.md).
    /// </summary>
    public string KeyDirectory { get; set; } = "/var/lib/awid-deploy/keys";

    /// <summary>Public domain suffix (e.g. <c>awid.tech</c>).</summary>
    public string PublicDomain { get; set; } = "awid.tech";

    /// <summary>Custom domains (users' own host names for their deployments). Off by default.</summary>
    public CustomDomainOptions CustomDomains { get; set; } = new();

    /// <summary>Maximum deployments allowed per user (enforced after checking entitlements).</summary>
    public int DefaultMaxDeployments { get; set; } = 2;

    /// <summary>
    /// Hostname of the Azure Container Registry images must come from (e.g. <c>myregistry.azurecr.io</c>). REQUIRED, and it must be the same as the
    /// Runtime Manager's <c>Runtime:AcrHostname</c>: the Deploy API rejects other images with a 400 before any record exists, and the Runtime Manager
    /// enforces the same rule (<c>Awid.Runtime.ImageReference</c>) on every start.
    /// </summary>
    public string AcrHostname { get; set; } = "";

    /// <summary>
    /// The public name of the registry (e.g. <c>registry.awid.dev</c>; the Gateway's <c>Registry:PublicHost</c>), the only one a user ever sees: it is accepted in requests in place of
    /// <see cref="AcrHostname"/> and replaces it in every answer. Empty: none (the registry's own host name is then shown, as before there was one).
    /// </summary>
    public string PublicRegistryHost { get; set; } = "";

    /// <summary>How long a deployment's previous subdomain keeps serving it after a change.</summary>
    public TimeSpan AddressTransition { get; set; } = TimeSpan.FromHours(24);

    // ---- Automatic image builds (a change of a build variable rebuilds the image from the source the owner saved; needs Runtime:BuilderImage) -------------

    /// <summary>Where saved sources are kept, encrypted with the key ring of <see cref="KeyDirectory"/>. Owner-only.</summary>
    public string SourceDirectory { get; set; } = "/var/lib/awid-deploy/sources";

    /// <summary>The largest source archive (compressed) a user may save per deployment.</summary>
    public long MaxSourceBytes { get; set; } = 50L * 1024 * 1024;

    /// <summary>Automatic builds a user may start per hour.</summary>
    public int BuildsPerUserPerHour { get; set; } = 5;

    /// <summary>Why <see cref="PublicRegistryHost"/> is unusable (null when fine or empty).</summary>
    public string? PublicRegistryHostProblem() =>
        PublicRegistryHost.Length == 0 || Uri.CheckHostName(PublicRegistryHost) == UriHostNameType.Dns && PublicRegistryHost == PublicRegistryHost.ToLowerInvariant() ? null
        : "must be a lower-case host name (such as registry.example.com), without a scheme or a path";

    /// <summary>How long a start request to the Runtime Manager may take (it includes the image pull). The other Runtime Manager calls use <see cref="RuntimeRequestTimeout"/>.</summary>
    public TimeSpan RuntimeStartTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Timeout of every other Runtime Manager request.</summary>
    public TimeSpan RuntimeRequestTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// A deployment that is still "starting" and that the Runtime Manager does not know is left alone for this long (a start that has not reached the
    /// Runtime Manager yet, or is queued behind another operation). After it the start is treated as failed and cleaned up.
    /// </summary>
    public TimeSpan StartGrace { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// What happens to RUNNING deployments of an account that no longer has an active paid plan (<c>Deploy:Eligibility</c>; <see cref="EligibilityEnforcer"/>).
    /// </summary>
    public EligibilityOptions Eligibility { get; set; } = new();

    /// <summary>How often unconfirmed deletions are retried; a deployment whose delete keeps failing is retried with exponential back-off up to <see cref="DeletionRetryMaxBackoff"/>.</summary>
    public TimeSpan DeletionRetryInterval { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan DeletionRetryMaxBackoff { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// What the orphan sweep does with a deployment the Runtime Manager holds but the database has NO row for. Default false: it is only logged (critical). A row-less
    /// deployment is also what a restored or wiped database looks like, and a sweep that deleted it would take every live tenant with it. Deployments whose row says
    /// "no longer wanted" are always removed.
    /// </summary>
    public bool RemoveUnknownDeployments { get; set; }

    /// <summary>
    /// How many times the reconciliation (every 5 minutes) starts a deployment again that the database still wants but the Runtime Manager reports as stopped (after a VM
    /// or Docker restart tenants stay down: containers have no restart policy, the Runtime Manager owns restarts). The count restarts when it is seen running. After this
    /// many consecutive failures it is marked crashlooping and left for the user. 0 disables recovery.
    /// </summary>
    public int RecoveryMaxAttempts { get; set; } = 5;

    /// <summary>
    /// An update whose marker is older than the Deploy API process is interrupted for certain. One that is younger is only treated as interrupted once it is older than this
    /// (a process other than the one that began it, or a handler that vanished): it must be longer than an update at its slowest (an image pull, and a restore with another pull).
    /// </summary>
    public TimeSpan UpdateInterruptedAfter { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>How many reconciliation passes may fail to put an interrupted update's previous configuration back before the record is rolled back anyway (and marked failed).</summary>
    public int UpdateRecoveryMaxAttempts { get; set; } = 3;

    /// <summary>Why the Gateway token digest is unusable (null when fine): it is required and must be exactly 64 hexadecimal characters (a SHA-256), not a raw token or a typo.</summary>
    public string? GatewayDeployServiceTokenSha256Problem() =>
        string.IsNullOrEmpty(GatewayDeployServiceTokenSha256) ? "is required"
        : GatewayDeployServiceTokenSha256.Length != 64 || !GatewayDeployServiceTokenSha256.All(Uri.IsHexDigit) ? "must be a SHA-256 digest in hex (exactly 64 characters)"
        : null;

    /// <summary>Why the configuration is unusable (null when fine): the registry host must be a valid ACR hostname.</summary>
    public string? AcrHostnameProblem() => Awid.Runtime.ImageReference.HostnameProblem(AcrHostname);
}

/// <summary>
/// AWID Deploy requires an active Starter, Pro or Business subscription. When an account no longer has one (the Free plan, a canceled or expired subscription, or a renewal whose
/// payment failed), nothing can be created, started, restarted, updated or reconfigured at once, and its RUNNING deployments are stopped - never deleted - once the account has been
/// without a paid plan for <see cref="GracePeriod"/>. Their configuration, environment variables, address and history are kept; the owner starts them again once a paid plan is active.
/// </summary>
public sealed class EligibilityOptions
{
    /// <summary>On by default: the stop after the grace period is the platform's policy. Off: nothing is stopped for this reason (creations and starts are still refused).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long a running deployment keeps running after its account was first seen without a paid plan. Default 72 hours.</summary>
    public TimeSpan GracePeriod { get; set; } = TimeSpan.FromHours(72);

    /// <summary>How often accounts with running deployments are checked. Default 10 minutes.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(10);
}
