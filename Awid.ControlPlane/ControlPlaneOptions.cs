namespace Awid.ControlPlane;

public sealed class ControlPlaneOptions
{
    public const string SectionName = "ControlPlane";

    /// <summary>
    /// Base URL of the dashboard. Used as the link prefix in password-reset and email-verification emails, and
    /// in the CLI device-code login flow. Required in non-Development environments when the control plane is
    /// enabled — startup fails without it. Set it to <c>https://&lt;your-domain&gt;</c> in production, or to
    /// the Vite dev server (<c>http://localhost:5173</c>) during frontend development.
    /// </summary>
    public string? DashboardUrl { get; set; }

    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromDays(14);

    public TimeSpan DeviceCodeLifetime { get; set; } = TimeSpan.FromMinutes(10);

    public TimeSpan DevicePollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Lifetime of tokens issued through browser login. Tokens created in the dashboard choose their own.</summary>
    public TimeSpan CliTokenLifetime { get; set; } = TimeSpan.FromDays(90);

    public int MaxActiveTokensPerUser { get; set; } = 50;

    public int MaxProjectsPerUser { get; set; } = 20;

    public int MaxReservedSubdomainsPerUser { get; set; } = 10;

    public int MinPasswordLength { get; set; } = 12;

    /// <summary>Subdomains that can never be reserved (kept in sync with the gateway's list).</summary>
    public string[] ReservedSubdomains { get; set; } = [];

    public int UsageRetentionDays { get; set; } = 400;

    public int AuditRetentionDays { get; set; } = 365;

    /// <summary>
    /// Maximum number of password-reset-request attempts accepted per email address per hour.
    /// Enforced by an in-process <see cref="Services.PasswordResetEmailLimiter"/>; resets on restart.
    /// </summary>
    public int PasswordResetEmailRequestsPerHour { get; set; } = 5;

    /// <summary>
    /// Cloudflare Turnstile secret key (<c>ControlPlane:TurnstileSecretKey</c>). Keep this secret.
    /// When both this and <see cref="TurnstileSiteKey"/> are set, the browser-facing registration and login
    /// endpoints require a valid <c>cf-turnstile-response</c> token. CLI and device-code flows are never challenged.
    /// Leave empty (the default) to disable CAPTCHA in dev and staging environments.
    /// </summary>
    public string? TurnstileSecretKey { get; set; }

    /// <summary>
    /// Cloudflare Turnstile site key (<c>ControlPlane:TurnstileSiteKey</c>). Public; safe to send to browsers.
    /// Exposed through the <c>GET /api/config</c> endpoint so the dashboard can render the widget at runtime.
    /// Must be set alongside <see cref="TurnstileSecretKey"/> for Turnstile to be active end-to-end.
    /// Leave empty (the default) to disable the CAPTCHA widget.
    /// </summary>
    public string? TurnstileSiteKey { get; set; }
}
