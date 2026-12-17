namespace Awid.Gateway;

public sealed class GatewayOptions
{
    public const string SectionName = "Gateway";

    /// <summary>Tunnels are served at <c>{subdomain}.{PublicDomain}</c>. "localhost" works for local development.</summary>
    public string PublicDomain { get; set; } = "localhost";

    /// <summary>Scheme visitors use; "https" in production where TLS terminates in front of or at the gateway.</summary>
    public string PublicScheme { get; set; } = "http";

    /// <summary>Port shown in public URLs; leave unset for the scheme's default port.</summary>
    public int? PublicPort { get; set; }

    public TimeSpan RegistrationTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a visitor waits for the CLI to return response headers.</summary>
    public TimeSpan ResponseHeadersTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public long MaxRequestBodyBytes { get; set; } = 10 * 1024 * 1024;

    public long MaxResponseBodyBytes { get; set; } = 100 * 1024 * 1024;

    public int MaxConcurrentRequestsPerTunnel { get; set; } = 64;

    public int MaxTunnelsPerUser { get; set; } = 5;

    /// <summary>New tunnel WebSocket connections allowed per client IP per minute.</summary>
    public int TunnelConnectionsPerMinutePerIp { get; set; } = 30;

    /// <summary>Login, registration and password-change attempts allowed per client IP per minute.</summary>
    public int AuthRequestsPerMinutePerIp { get; set; } = 10;

    /// <summary>Public requests allowed per tunnel per minute.</summary>
    public int RequestsPerMinutePerTunnel { get; set; } = 1200;

    /// <summary>Directory containing the built dashboard (index.html). Defaults to wwwroot.</summary>
    public string? DashboardPath { get; set; }

    /// <summary>
    /// Additional apex domains the gateway also answers to. Use this when a secondary hostname (for
    /// example a sslip.io IP-embedding name in staging) is proxied to the same backend as
    /// <see cref="PublicDomain"/>. Only the exact apex hostname is accepted; subdomains of AltDomains
    /// are not routed or validated.
    /// </summary>
    public string[] AltDomains { get; set; } = [];

    /// <summary>CIDR ranges of reverse proxies (e.g. the Docker network "172.18.0.0/16") whose forwarding headers are trusted.</summary>
    public string[] TrustedNetworks { get; set; } = [];

    /// <summary>IP addresses of reverse proxies whose X-Forwarded-For/Proto headers are trusted.</summary>
    public string[] TrustedProxies { get; set; } = [];

    public TimeSpan KeepAliveInterval { get; set; } = TimeSpan.FromSeconds(15);

    public TimeSpan KeepAliveTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Subdomains that can never be claimed by a tunnel and are served by the gateway itself.
    /// Covers: gateway infrastructure, authentication/account names, payment/billing names,
    /// email infrastructure, security/abuse reporting, and names that could impersonate AWID.
    /// All comparisons are case-insensitive; normalisation to lowercase happens before the check.
    /// </summary>
    public string[] ReservedSubdomains { get; set; } =
    [
        // Gateway infrastructure
        "www", "api", "app", "admin", "dashboard", "gateway", "tunnel", "status", "docs", "static",
        // Authentication and account management
        "auth", "login", "logout", "account", "accounts", "register", "signup", "verify", "confirm",
        // Identity and SSO
        "id", "identity", "sso", "oauth", "saml",
        // Security and abuse
        "security", "abuse", "cert", "pki", "ssl", "tls",
        // Email infrastructure
        "mail", "smtp", "imap", "pop", "mx", "email", "webmail", "noreply", "mailer", "bounce",
        // Support and documentation
        "help", "support",
        // Payments and billing
        "pay", "payment", "billing", "checkout", "invoice",
        // Infrastructure and monitoring
        "health", "monitor", "metrics", "cdn", "assets", "media", "files",
        // Operations
        "ops", "internal",
        // The managed registry (Registry:PublicHost)
        "registry",
    ];

    /// <summary>
    /// Development only: lets a CLI register without a token as a shared "anonymous" user that may also choose a
    /// subdomain. Rejected at startup outside Development. For public gateways use <see cref="AnonymousTunnels"/>.
    /// </summary>
    public bool AllowAnonymousTunnels { get; set; }

    /// <summary>Temporary tunnels for clients without an account ("awid http 5173" without logging in).</summary>
    public AnonymousTunnelOptions AnonymousTunnels { get; set; } = new();

    /// <summary>
    /// SHA-256 hex digest of the operator token that may stop any tunnel through
    /// <c>DELETE /api/operator/tunnels/{subdomain}</c>. Unset disables that endpoint.
    /// </summary>
    public string? OperatorTokenSha256 { get; set; }

    /// <summary>
    /// SHA-256 hex digest of the service token that the Deploy API presents when calling
    /// <c>/api/internal/*</c> (Deploy → Core direction). When unset, all internal endpoints return 404.
    /// Generate: openssl rand -hex 32, then sha256sum of that value.
    /// </summary>
    public string? DeployServiceTokenSha256 { get; set; }

    /// <summary>
    /// SHA-256 hex digest of the service token that the Gateway presents to the Deploy API
    /// when proxying dashboard requests to <c>/api/deploy/*</c> (Gateway → Deploy direction).
    /// Distinct from <see cref="DeployServiceTokenSha256"/>. Setting it ENABLES the Gateway → Deploy integration
    /// (which then also requires <see cref="GatewayDeployServiceSecret"/> and <see cref="DeployApiUrl"/>); when unset, the proxy returns 404.
    /// The Deploy API's own <c>Deploy:GatewayDeployServiceTokenSha256</c> must be the same digest. The Gateway never compares this value with anything.
    /// </summary>
    public string? GatewayDeployServiceTokenSha256 { get; set; }

    /// <summary>
    /// The RAW service token the Gateway presents to the Deploy API (<c>Authorization: Bearer</c>), the pre-image of
    /// <see cref="GatewayDeployServiceTokenSha256"/>. A secret: keep it in <c>deploy/.env</c> (mode 0600), never in a command line, log or Git.
    /// Required when <see cref="GatewayDeployServiceTokenSha256"/> is set.
    /// </summary>
    public string? GatewayDeployServiceSecret { get; set; }

    /// <summary>
    /// URL of the Deploy API (e.g. <c>https://deploy.awid.tech</c>). Required when
    /// <see cref="GatewayDeployServiceTokenSha256"/> is set; the Deploy proxy uses this as the upstream. Must be an absolute
    /// <c>https</c> URL (the token crosses the internet); plain <c>http</c> is accepted only for a loopback host (local tests).
    /// </summary>
    public string? DeployApiUrl { get; set; }

    /// <summary>
    /// How long the proxy waits for the Deploy API to answer an in-place UPDATE (<c>PUT /api/deploy/deployments/{id}</c>); every other deploy request keeps the 30-second limit (a create has <see cref="DeployCreateTimeout"/>).
    /// An update pulls an image and restarts the container, which takes longer. When it runs out the caller gets a 504 that says the OUTCOME IS UNKNOWN (never "failed"): the
    /// Deploy API finishes or rolls back the update whatever the Gateway does, so the caller must look at the deployment's status. The Gateway never repeats the request.
    /// Between 1 second and 10 minutes (the Deploy API's own bound for one Runtime Manager call is 5 minutes). Configure as <c>Gateway:DeployUpdateTimeout</c>, e.g. <c>00:01:30</c>
    /// (<c>DEPLOY_UPDATE_TIMEOUT</c> in <c>deploy/.env</c>). The default is 90 seconds: behind Cloudflare's proxy the origin may take 125 seconds at most (documented default), after which the
    /// caller gets Cloudflare's HTML 524 instead of this answer, so keep the value comfortably below that (100 seconds at most) whenever the Gateway is proxied.
    /// </summary>
    public TimeSpan DeployUpdateTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// How long the proxy waits for the Deploy API to answer a CREATE (<c>POST /api/deploy/deployments</c>). A create pulls the image on first use and then starts the container, so a
    /// large image does not fit the 30 seconds every other request gets. When it runs out the Gateway stops waiting; the Deploy API then sees the caller go away and removes what it started
    /// (the deployment does not survive a create whose caller was told it failed). Same bounds and the same Cloudflare ceiling as <see cref="DeployUpdateTimeout"/>. Configure as
    /// <c>Gateway:DeployCreateTimeout</c> (<c>DEPLOY_CREATE_TIMEOUT</c> in <c>deploy/.env</c>).
    /// </summary>
    public TimeSpan DeployCreateTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// OBSOLETE: the former AWID Deploy free preview (<c>Gateway:DeployFreePreview</c>). Still read, so that an existing <c>deploy/.env</c> keeps working, but it no longer grants
    /// anything: AWID Deploy requires an active Starter, Pro or Business subscription. The gateway logs a warning at startup when it is set to true.
    /// </summary>
    public DeployFreePreviewOptions DeployFreePreview { get; set; } = new();

    /// <summary>
    /// The user ids (GUIDs) of the platform's ADMINISTRATORS (<c>Gateway:Admin:UserIds</c>, from <c>ADMIN_USER_IDS</c> in <c>deploy/.env</c>, comma-separated). Empty by default: then
    /// nobody is an administrator and every <c>/api/admin</c> endpoint answers 404. Being listed is the ONLY way to become one: no endpoint grants the role, so it cannot be escalated
    /// from inside the application. See docs/admin-dashboard.md.
    /// </summary>
    public AdminOptions Admin { get; set; } = new();

    /// <summary>
    /// The registry credential issuer (<c>Gateway:Registry</c>), which mints short-lived Azure Container Registry push credentials for <c>awid deploy push</c>.
    /// OFF by default: the endpoints answer 404 until the operator enables it. Holds NO secret: the Gateway authenticates to Azure with its managed identity.
    /// </summary>
    public RegistryOptions Registry { get; set; } = new();

    /// <summary>
    /// Static credentials for development and tests, as SHA-256 hex digests of the token.
    /// Production deployments authenticate with database-backed access tokens instead.
    /// </summary>
    public List<StaticTokenOptions> StaticTokens { get; set; } = [];

    public string BuildPublicUrl(string subdomain) =>
        PublicPort is { } port
            ? $"{PublicScheme}://{subdomain}.{PublicDomain}:{port}"
            : $"{PublicScheme}://{subdomain}.{PublicDomain}";
}

/// <summary>
/// Limits for anonymous tunnels. "Source" is the client IP address as the gateway sees it after applying
/// <see cref="GatewayOptions.TrustedProxies"/>/<see cref="GatewayOptions.TrustedNetworks"/>; IPv6 clients are
/// grouped by /64 network, because one host usually controls a whole /64.
/// </summary>
public sealed class AnonymousTunnelOptions
{
    /// <summary>Off by default: an operator decides whether the gateway serves the public without accounts.</summary>
    public bool Enabled { get; set; }

    /// <summary>Concurrent anonymous tunnels per source.</summary>
    public int MaxTunnelsPerIp { get; set; } = 3;

    /// <summary>Concurrent anonymous tunnels on the whole gateway.</summary>
    public int MaxTunnels { get; set; } = 200;

    /// <summary>Anonymous tunnel registrations (including reconnects) per source per hour.</summary>
    public int CreationsPerHourPerIp { get; set; } = 30;

    /// <summary>An anonymous tunnel is closed this long after it was created; the client then stops.</summary>
    public TimeSpan MaxDuration { get; set; } = TimeSpan.FromHours(2);

    /// <summary>Public requests per anonymous tunnel per minute (authenticated tunnels use RequestsPerMinutePerTunnel).</summary>
    public int RequestsPerMinutePerTunnel { get; set; } = 300;

    /// <summary>Requests one anonymous tunnel handles at the same time.</summary>
    public int MaxConcurrentRequestsPerTunnel { get; set; } = 16;

    /// <summary>
    /// How long a subdomain that served an anonymous tunnel cannot be claimed explicitly by anyone else, so a URL
    /// that was shared publicly is not taken over right after the tunnel ends. Kept in memory only.
    /// </summary>
    public TimeSpan SubdomainQuarantine { get; set; } = TimeSpan.FromHours(24);

    /// <summary>CIDR ranges (e.g. "198.51.100.0/24") that may not open anonymous tunnels.</summary>
    public string[] BlockedNetworks { get; set; } = [];
}

/// <summary>
/// The free preview of AWID Deploy: when enabled, every account with a verified email address (and not disabled) gets the free-preview limits as the LAST
/// entitlement source, after an active beta entitlement and an active subscription. An account that has ANY beta entitlement row for Deploy, revoked ones
/// included, never gets it: revoking a beta entitlement stays a way to cut an account off.
/// </summary>
public sealed class AdminOptions
{
    /// <summary>Comma-separated user ids, or a configuration array. Anything that is not a GUID is ignored (and reported at startup).</summary>
    public string UserIds { get; set; } = "";

    /// <summary>The administrator ids that parse as GUIDs.</summary>
    public IReadOnlySet<Guid> ParsedUserIds() =>
        UserIds.Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => Guid.TryParse(v, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToHashSet();

    public bool IsAdmin(Guid userId) => userId != Guid.Empty && ParsedUserIds().Contains(userId);
}

public sealed class DeployFreePreviewOptions
{
    /// <summary>Obsolete and ignored (<c>Gateway:DeployFreePreview:Enabled</c>, from <c>DEPLOY_FREE_PREVIEW_ENABLED</c> in <c>deploy/.env</c>): it no longer opens Deploy to the Free plan.</summary>
    public bool Enabled { get; set; }
}

/// <summary>Settings of the registry credential issuer. See <c>docs/registry-operations.md</c>. Every value is non-secret.</summary>
public sealed class RegistryOptions
{
    /// <summary>Off unless set to true (<c>Gateway:Registry:Enabled</c>, from <c>REGISTRY_ENABLED</c> in <c>deploy/.env</c>). While off, <c>/api/registry/*</c> answers 404.</summary>
    public bool Enabled { get; set; }

    /// <summary>Azure subscription id (a GUID) that holds the registry.</summary>
    public string SubscriptionId { get; set; } = "";

    public string ResourceGroup { get; set; } = "";

    /// <summary>The registry's name (5-50 letters and digits), for example <c>awiddeploy</c>.</summary>
    public string RegistryName { get; set; } = "";

    /// <summary>The registry's login server, for example <c>awiddeploy.azurecr.io</c>. Must equal the Deploy API's <c>Deploy:AcrHostname</c>, or users would push where nothing pulls.</summary>
    public string LoginServer { get; set; } = "";

    /// <summary>
    /// The name users know the registry by, for example <c>registry.awid.dev</c> (a host under <c>Gateway:PublicDomain</c>): <see cref="RegistryProxyMiddleware"/> serves it and forwards to
    /// <see cref="LoginServer"/>, which then appears in no answer. Must equal the Deploy API's <c>Deploy:PublicRegistryHost</c>, which must be set FIRST. Empty: users are given the login server.
    /// </summary>
    public string PublicHost { get; set; } = "";

    /// <summary>The largest single layer the public registry host accepts.</summary>
    public long MaxLayerBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    /// <summary>The host name given to users.</summary>
    public string UserFacingHost => PublicHost.Length > 0 ? PublicHost : LoginServer;

    /// <summary>Client id (a GUID) of the user-assigned managed identity that holds the issuer role. Always sent explicitly, so a VM that ever gains a second identity cannot pick the wrong one.</summary>
    public string ManagedIdentityClientId { get; set; } = "";

    /// <summary>How long an issued password works: 5 to 120 minutes.</summary>
    public TimeSpan CredentialLifetime { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Issuance attempts one user may start per rolling hour: 1 to 60.</summary>
    public int IssuancesPerUserPerHour { get; set; } = 6;

    /// <summary>Credentials that may exist in Azure at once (every row not yet closed): 1 to 90. A Basic registry holds 100 tokens and 100 scope maps.</summary>
    public int MaxLiveCredentials { get; set; } = 60;

    /// <summary>How long an issuance may stay <c>pending</c> before the janitor treats the request as dead and removes what it created.</summary>
    public TimeSpan PendingTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Slack after expiry before the janitor deletes the Azure resources (the password itself stops working at expiry).</summary>
    public TimeSpan ExpiryGrace { get; set; } = TimeSpan.FromMinutes(2);

    public TimeSpan JanitorInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the janitor lists the registry's tokens and scope maps to find strays.</summary>
    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Delete our-named resources that have no database row. Off by default: they are logged at critical level and left for a person to look at.</summary>
    public bool RemoveUnknownResources { get; set; }

    /// <summary>The whole issuance (every Azure call) must finish within this, regardless of the client's connection.</summary>
    public TimeSpan IssueDeadline { get; set; } = TimeSpan.FromSeconds(45);
}

public sealed class StaticTokenOptions
{
    public string UserId { get; set; } = "";

    public string TokenSha256 { get; set; } = "";
}
