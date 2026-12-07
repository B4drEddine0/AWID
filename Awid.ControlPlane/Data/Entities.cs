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

    /// <summary>Set when the account is DEACTIVATED (by an administrator, or as part of a ban): it cannot sign in and its sessions and tokens stop working.</summary>
    public DateTimeOffset? DisabledAt { get; set; }

    /// <summary>
    /// Set while the account is SUSPENDED by an administrator: it can still sign in and see its data, but it cannot create, update, restart or start deployments (its Deploy access is
    /// "suspended"). Null otherwise.
    /// </summary>
    public DateTimeOffset? SuspendedAt { get; set; }

    /// <summary>Why it was suspended (shown to the user). Never a secret.</summary>
    public string? SuspensionReason { get; set; }

    /// <summary>Set while the account is BANNED: deactivated (<see cref="DisabledAt"/>) for abuse; only an administrator's unban lifts it.</summary>
    public DateTimeOffset? BannedAt { get; set; }

    /// <summary>Why it was banned (for administrators).</summary>
    public string? BanReason { get; set; }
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

    // ---- Billing readiness (no payment provider is integrated yet: see Awid.Gateway.Billing) -------------------------------------------

    /// <summary>
    /// One of <see cref="SubscriptionStatuses"/>. Only <c>active</c> and <c>past_due</c> grant access (and only between <see cref="StartsAt"/> and <see cref="EndsAt"/>). A
    /// <c>pending</c> subscription is one whose payment has NOT been verified: it never grants anything. Rows that existed before this column are <c>active</c>.
    /// </summary>
    public string Status { get; set; } = SubscriptionStatuses.Active;

    /// <summary>Where it comes from: <c>admin</c> (granted by an administrator, no payment) or <c>payment</c> (a verified payment through a provider).</summary>
    public string Source { get; set; } = SubscriptionSources.Admin;

    /// <summary>
    /// True ONLY for a subscription that existed before plans did and that the migration <c>AddAdministrationAndBilling</c> turned into an administrator's grant; marked once,
    /// by the migration <c>MarkLegacyPlanGrants</c>, and never set by application code. Such a grant keeps the limits its plan had before the 2026-12-01 revision
    /// (<c>PlanCatalog.LegacyLimits</c>) until it ends or is replaced. Every other grant, and every paid subscription, gets the current catalog's limits.
    /// </summary>
    public bool LegacyEntitlement { get; set; }

    /// <summary>The payment provider's name (e.g. a Moroccan provider chosen later); null for an administrator's grant.</summary>
    public string? Provider { get; set; }

    /// <summary>The provider's own id of this subscription (never a card number or any payment detail).</summary>
    public string? ProviderSubscriptionRef { get; set; }

    /// <summary>The price per period in the smallest unit of <see cref="Currency"/> (cents for USD). 0 for a grant.</summary>
    public long AmountMinor { get; set; }

    /// <summary>ISO 4217 code of the charged currency: USD (the payment provider does not support MAD). Rows created before the switch say MAD (the column's default), all with amount 0.</summary>
    public string Currency { get; set; } = "USD";

    /// <summary>A plan the subscription moves to at <see cref="EndsAt"/> (a downgrade takes effect at the end of the paid period). Null: none scheduled.</summary>
    public string? ScheduledPlan { get; set; }

    /// <summary>The provider's id of the customer who pays (set at checkout): every verified event for this subscription must be for this customer.</summary>
    public string? ProviderCustomerRef { get; set; }

    /// <summary>
    /// When the latest provider event applied to this subscription happened (the provider's time). A state event (plan change, failed renewal, cancellation) that happened
    /// earlier is older news delivered late, and is not applied.
    /// </summary>
    public DateTimeOffset? ProviderEventAt { get; set; }

    /// <summary>Why a paid subscription was ended by AWID (one of <see cref="SubscriptionEndReasons"/>), or null.</summary>
    public string? StatusReason { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>Why AWID ended a paid subscription. For these, the provider subscription must be cancelled too (the reconciliation makes sure it is).</summary>
public static class SubscriptionEndReasons
{
    /// <summary>Refunded in full: access ended, and it must not renew.</summary>
    public const string Refunded = "refunded";
    /// <summary>A chargeback: access ended, and it must not renew.</summary>
    public const string Chargeback = "chargeback";
    /// <summary>A second paid subscription (a replaced checkout paid late): never activated, cancelled at the provider, and its payment is to be refunded by an administrator.</summary>
    public const string Duplicate = "duplicate";

    public static readonly string[] CancelAtProvider = [Refunded, Chargeback, Duplicate];
}

/// <summary>
/// One webhook (or reconciliation read-back) from the payment provider, as it was handled: the provider's unique event id (a webhook delivered again is recognised and changes
/// nothing), what it was about, and the outcome. Problems (a mismatch, a duplicate subscription, a refund to make) stay visible to administrators until one marks them resolved.
/// Holds identifiers and amounts only: never a payment detail, an address or a secret.
/// </summary>
public sealed class PaymentProviderEvent
{
    public long Id { get; set; }
    public required string Provider { get; set; }
    /// <summary>The provider's unique id of the event (Paddle: <c>evt_…</c>; reconciliation: <c>reconcile:…</c>).</summary>
    public required string EventId { get; set; }
    public required string EventType { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    /// <summary>One of <see cref="PaymentEventOutcomes"/>.</summary>
    public required string Outcome { get; set; }
    /// <summary>What happened, in words (no secrets, no payment details).</summary>
    public string? Detail { get; set; }
    public Guid? UserId { get; set; }
    public Guid? SubscriptionId { get; set; }
    public string? ProviderSubscriptionRef { get; set; }
    public string? ProviderTransactionRef { get; set; }
    public long? AmountMinor { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public string? ResolvedBy { get; set; }
}

public static class PaymentEventOutcomes
{
    /// <summary>Changed a subscription.</summary>
    public const string Applied = "applied";
    /// <summary>Verified, nothing to change (an event AWID does not act on, older news, or already applied).</summary>
    public const string Ignored = "ignored";
    /// <summary>Verified but refused: it does not match what AWID asked for (price, amount, currency, customer, subscription). Nothing changed. Needs an administrator.</summary>
    public const string Rejected = "rejected";
    /// <summary>Applied, but something needs an administrator (a duplicate subscription to refund, a provider cancellation that failed).</summary>
    public const string Problem = "problem";

    public static readonly string[] NeedsAttention = [Rejected, Problem];
}

public static class SubscriptionStatuses
{
    /// <summary>Created for a checkout whose payment has not been verified. Grants nothing.</summary>
    public const string Pending = "pending";
    public const string Active = "active";
    /// <summary>A renewal payment failed; access continues until <see cref="Subscription.EndsAt"/> while the provider retries.</summary>
    public const string PastDue = "past_due";
    public const string Cancelled = "cancelled";
    public const string Expired = "expired";

    public static readonly string[] All = [Pending, Active, PastDue, Cancelled, Expired];

    /// <summary>The statuses that grant access (inside the subscription's period).</summary>
    public static readonly string[] Granting = [Active, PastDue];
}

public static class SubscriptionSources
{
    public const string Admin = "admin";
    public const string Payment = "payment";
}

/// <summary>An invoice for a subscription period. Amounts in the smallest currency unit. Created by the billing service when a provider is integrated; none exist before that.</summary>
public sealed class Invoice
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public Guid? SubscriptionId { get; set; }

    /// <summary>Human-readable, unique number (e.g. AWID-2026-000123).</summary>
    public required string Number { get; set; }

    /// <summary><c>draft</c>, <c>open</c>, <c>paid</c>, <c>void</c> or <c>uncollectible</c>.</summary>
    public required string Status { get; set; }

    public required string Plan { get; set; }
    public long AmountMinor { get; set; }
    public string Currency { get; set; } = "USD";
    public DateTimeOffset PeriodStart { get; set; }
    public DateTimeOffset PeriodEnd { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    public string? Provider { get; set; }
    public string? ProviderRef { get; set; }
}

/// <summary>
/// Evidence that an account accepted the Terms and Conditions and the Refund and cancellation policy, in the version it was shown, before a purchase. Append-only: rows are never
/// updated or deleted by the application, and are kept for as long as the account exists (they are not covered by the usage or audit retention). <see cref="AcceptedAt"/> is the
/// SERVER's clock, never a value from the browser. Holds no payment detail.
/// </summary>
public sealed class PolicyAcceptance
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;

    /// <summary>The policy version the account accepted (the version the server required at that moment: a request for any other version is refused, not recorded).</summary>
    public required string PolicyVersion { get; set; }

    /// <summary>What was accepted, comma-separated document ids (<c>terms,refund-policy</c>).</summary>
    public required string Documents { get; set; }

    /// <summary>The purchase the acceptance was for: <c>checkout</c> (a first paid plan) or <c>upgrade</c> (a charged move to a higher paid plan).</summary>
    public required string Action { get; set; }

    public required string Plan { get; set; }

    /// <summary>The subscription the purchase created or changed, when there is one (null if it is gone).</summary>
    public Guid? SubscriptionId { get; set; }

    public DateTimeOffset AcceptedAt { get; set; }
}

/// <summary>One payment attempt as the provider reported it (verified server-side). Never holds card numbers or other payment details: only the provider's reference.</summary>
public sealed class Payment
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public Guid? InvoiceId { get; set; }
    public required string Provider { get; set; }

    /// <summary>The provider's unique id of the payment: a webhook delivered twice is recognised by it.</summary>
    public required string ProviderRef { get; set; }

    /// <summary><c>pending</c>, <c>succeeded</c>, <c>failed</c> or <c>refunded</c>.</summary>
    public required string Status { get; set; }

    public long AmountMinor { get; set; }
    public string Currency { get; set; } = "USD";
    public string? FailureReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// One administrative action: who did what, to what, when, and what changed. Append-only (a database trigger refuses UPDATE and DELETE), and written in the same unit of work as the
/// change it describes. Never holds a secret, a password or an environment value.
/// </summary>
public sealed class AdminAuditEvent
{
    public long Id { get; set; }

    /// <summary>The administrator (kept even if the account is deleted later: no foreign key).</summary>
    public Guid AdminUserId { get; set; }

    public required string AdminEmail { get; set; }

    /// <summary>e.g. <c>user.suspended</c>, <c>deployment.stopped</c>, <c>plan.changed</c>, <c>setting.changed</c>.</summary>
    public required string Action { get; set; }

    /// <summary><c>user</c>, <c>deployment</c>, <c>setting</c> or <c>platform</c>.</summary>
    public required string TargetType { get; set; }

    public required string TargetId { get; set; }

    /// <summary>What changed, in words or as "field: before -> after".</summary>
    public string? Changes { get; set; }

    /// <summary>The administrator's reason, as entered.</summary>
    public string? Reason { get; set; }

    /// <summary><c>succeeded</c>, <c>failed</c> or <c>pending</c> (an action whose effect is not confirmed yet).</summary>
    public required string Outcome { get; set; }

    public string? IpAddress { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A platform switch an administrator can change at runtime (see Awid.Gateway.Admin.PlatformSettings for the known keys and their defaults).</summary>
public sealed class PlatformSetting
{
    public required string Key { get; set; }
    public required string Value { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid? UpdatedBy { get; set; }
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

/// <summary>
/// One registry credential issuance: a short-lived Azure Container Registry token (and the scope map that confines it to the user's namespace) created for
/// <c>awid deploy push</c>. The PASSWORD IS NEVER STORED; only the names of the two Azure resources, so they can be deleted whatever happens to the process.
/// Lifecycle: <c>pending</c> (rows exist, Azure calls in flight) → <c>active</c> (password handed to the caller) → <c>revoking</c> (expired, revoked or failed;
/// the janitor deletes the token, then the scope map) → <c>closed</c>. See <c>Awid.ControlPlane.Registry.RegistryCredentialStore</c>.
/// </summary>
public sealed class RegistryCredential
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public User User { get; set; } = null!;

    /// <summary>One of <see cref="Awid.ControlPlane.Registry.RegistryCredentialStates"/>.</summary>
    public required string State { get; set; }

    public DateTimeOffset RequestedAt { get; set; }

    /// <summary>When the password was generated (the row became <c>active</c>).</summary>
    public DateTimeOffset? IssuedAt { get; set; }

    /// <summary>When the password stops working. Set together with <see cref="IssuedAt"/>.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>Azure token name, derived from <see cref="Id"/> (<c>awid-t-&lt;32 hex&gt;</c>), unique.</summary>
    public required string TokenName { get; set; }

    /// <summary>Azure scope-map name, derived from <see cref="Id"/> (<c>awid-s-&lt;32 hex&gt;</c>), unique.</summary>
    public required string ScopeMapName { get; set; }

    /// <summary>The Azure credential (password) slot the password was generated into.</summary>
    public required string PasswordName { get; set; }

    /// <summary>The registry namespace this credential may write to and read from: the owner's user id.</summary>
    public required string RepositoryPrefix { get; set; }

    /// <summary>One of <see cref="Awid.ControlPlane.Registry.RegistryRevokeReasons"/>; set when the row leaves <c>pending</c>/<c>active</c>.</summary>
    public string? RevokeReason { get; set; }

    public DateTimeOffset? RevokeRequestedAt { get; set; }

    public DateTimeOffset? TokenDeletedAt { get; set; }

    public DateTimeOffset? ScopeMapDeletedAt { get; set; }

    public DateTimeOffset? ClosedAt { get; set; }

    /// <summary>Failed cleanup attempts since the last success; drives the exponential back-off.</summary>
    public int CleanupAttempts { get; set; }

    /// <summary>Earliest time the janitor may try this <c>revoking</c> row again. Null = now.</summary>
    public DateTimeOffset? NextAttemptAt { get; set; }

    /// <summary>The last cleanup failure, already sanitized (never a secret, a URL query or a response body). At most 512 characters.</summary>
    public string? LastError { get; set; }

    /// <summary>A janitor instance owns the row until this time (several Gateway instances can run; a crashed one's claim simply lapses).</summary>
    public DateTimeOffset? LeaseUntil { get; set; }
}

/// <summary>The registry's single settings row (<see cref="Id"/> is always 1). It exists so the operator's pause survives a restart.</summary>
public sealed class RegistrySettings
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;

    public bool IssuancePaused { get; set; }

    public DateTimeOffset? PausedAt { get; set; }

    /// <summary>Operator note. Not shown to users.</summary>
    public string? Note { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
