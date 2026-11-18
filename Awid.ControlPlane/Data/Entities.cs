namespace Awid.ControlPlane.Data;

public sealed class User
{
    public Guid Id { get; set; }

    /// <summary>Lower-cased, trimmed; unique.</summary>
    public required string Email { get; set; }

    public required string PasswordHash { get; set; }

    public string? DisplayName { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? EmailVerifiedAt { get; set; }

    public DateTimeOffset? DisabledAt { get; set; }
}

/// <summary>A signed-in dashboard session. The cookie holds only the id; revoking the row signs the browser out.</summary>
public sealed class UserSession
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public User User { get; set; } = null!;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset LastSeenAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    public string? UserAgent { get; set; }

    public string? IpAddress { get; set; }
}

/// <summary>Personal access token used by the CLI and automation. Only a SHA-256 verifier of the secret is stored.</summary>
public sealed class AccessToken
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public User User { get; set; } = null!;

    public required string Name { get; set; }

    /// <summary>Public, non-secret lookup key embedded in the token (e.g. "mt_ab12cd34_...").</summary>
    public required string Prefix { get; set; }

    public required byte[] SecretHash { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? LastUsedAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }
}

/// <summary>Browser-approved CLI login (modelled on RFC 8628 device authorization).</summary>
public sealed class DeviceAuthorization
{
    public Guid Id { get; set; }

    public required byte[] DeviceCodeHash { get; set; }

    /// <summary>Short code the user confirms in the browser, stored without the dash, e.g. "BCDFGHJK".</summary>
    public required string UserCode { get; set; }

    public string? ClientName { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public Guid? ApprovedByUserId { get; set; }

    public User? ApprovedByUser { get; set; }

    public DateTimeOffset? ApprovedAt { get; set; }

    public DateTimeOffset? DeniedAt { get; set; }

    /// <summary>Set when the CLI collected its token; the request can never be used again.</summary>
    public DateTimeOffset? ConsumedAt { get; set; }

    public DateTimeOffset? LastPolledAt { get; set; }
}

public sealed class Project
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public User User { get; set; } = null!;

    public required string Name { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public List<ReservedSubdomain> Subdomains { get; set; } = [];
}

/// <summary>A subdomain only its owner may register a tunnel on.</summary>
public sealed class ReservedSubdomain
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    public Project Project { get; set; } = null!;

    /// <summary>Denormalised owner for the hot-path ownership check at tunnel registration.</summary>
    public Guid UserId { get; set; }

    public required string Subdomain { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Per-user, per-subdomain, per-day request counters (aggregated in memory by the gateway, flushed periodically).</summary>
public sealed class UsageDaily
{
    public Guid UserId { get; set; }

    public DateOnly Day { get; set; }

    public required string Subdomain { get; set; }

    public long Requests { get; set; }

    public long Errors { get; set; }

    public long BytesIn { get; set; }

    public long BytesOut { get; set; }

    // ---- Deploy metrics (nullable: null for tunnel-only rows) ----------------------

    /// <summary>Compute minutes used by AWID Deploy containers on this day. Null for tunnel-only rows.</summary>
    public long? ComputeMinutes { get; set; }

    /// <summary>Bytes transferred by AWID Deploy deployments on this day. Null for tunnel-only rows.</summary>
    public long? DeployBandwidthBytes { get; set; }
}

/// <summary>
/// Private beta access grant for a specific product (e.g. "deploy").
/// Managed by the operator via <c>POST /api/operator/beta-entitlements</c>.
/// Until M7 (billing), Deploy access is gated entirely by this table.
/// </summary>
public sealed class BetaEntitlement
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public User User { get; set; } = null!;

    /// <summary>Product identifier. Currently only "deploy" is used.</summary>
    public required string Product { get; set; }

    public DateTimeOffset GrantedAt { get; set; }

    /// <summary>Operator note (e.g. "granted for private beta cohort 1"). Not displayed to users.</summary>
    public string? GrantedBy { get; set; }

    /// <summary>Set when the operator revokes access. Null = still active.</summary>
    public DateTimeOffset? RevokedAt { get; set; }
}

/// <summary>
/// Paid subscription granting product access on a specific plan.
/// Created by the operator (or future billing webhook) when a user subscribes.
/// A subscription is active when <see cref="StartsAt"/> ≤ now &lt; <see cref="EndsAt"/>
/// and <see cref="CanceledAt"/> is null.
/// </summary>
public sealed class Subscription
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public User User { get; set; } = null!;

    /// <summary>Product identifier. Currently only "deploy" is used.</summary>
    public required string Product { get; set; }

    /// <summary>Plan identifier (e.g. <c>starter</c>, <c>pro</c>). Determines resource limits.</summary>
    public required string Plan { get; set; }

    public DateTimeOffset StartsAt { get; set; }

    public DateTimeOffset EndsAt { get; set; }

    /// <summary>Set when the subscription is canceled mid-period. Access continues until <see cref="EndsAt"/>.</summary>
    public DateTimeOffset? CanceledAt { get; set; }

    /// <summary>Operator note (e.g. "stripe sub_xxx"). Not displayed to users.</summary>
    public string? ExternalRef { get; set; }
}

public sealed class AuditEvent
{
    public long Id { get; set; }

    /// <summary>Null when the account was deleted or the event was not tied to an account (e.g. failed login for an unknown email).</summary>
    public Guid? UserId { get; set; }

    public required string Type { get; set; }

    public string? IpAddress { get; set; }

    /// <summary>Small, non-sensitive context such as a token name or subdomain. Never secrets.</summary>
    public string? Detail { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// One-time token for the password-reset flow.
/// At most one unconsumed token (UsedAt IS NULL) exists per user at a time — enforced by a partial unique index.
/// </summary>
public sealed class PasswordResetToken
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public User User { get; set; } = null!;

    /// <summary>SHA-256 of the opaque token string sent to the user. Never store the plaintext.</summary>
    public required byte[] TokenHash { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Set when the token is consumed (either successfully or as part of invalidation). Null = still valid.</summary>
    public DateTimeOffset? UsedAt { get; set; }
}

/// <summary>
/// One-time token for the email-verification flow.
/// At most one unconsumed token (UsedAt IS NULL) exists per user at a time — enforced by a partial unique index.
/// Email verification is informational: a null <c>User.EmailVerifiedAt</c> never blocks login or API access.
/// </summary>
public sealed class EmailVerificationToken
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public User User { get; set; } = null!;

    /// <summary>SHA-256 of the opaque token string sent to the user. Never store the plaintext.</summary>
    public required byte[] TokenHash { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Set when the token is consumed. Null = still valid.</summary>
    public DateTimeOffset? UsedAt { get; set; }
}
