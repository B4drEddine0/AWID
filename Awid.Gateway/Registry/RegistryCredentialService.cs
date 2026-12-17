using Awid.ControlPlane.Data;
using Awid.ControlPlane.Registry;
using Awid.ControlPlane.Services;
using Awid.Gateway.ControlPlane;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.Registry;

public enum RegistryIssueStatus
{
    Issued,

    /// <summary>403 EMAIL_NOT_VERIFIED.</summary>
    EmailNotVerified,

    /// <summary>403 DEPLOY_ACCESS_REQUIRED: the user has no AWID Deploy entitlement.</summary>
    AccessRequired,

    /// <summary>503 REGISTRY_PAUSED: the operator stopped new issuance.</summary>
    Paused,

    /// <summary>409 REGISTRY_CREDENTIAL_ACTIVE: the user already holds an open credential (never superseded).</summary>
    ActiveCredential,

    /// <summary>429 REGISTRY_RATE_LIMITED.</summary>
    RateLimited,

    /// <summary>503 REGISTRY_CAPACITY: the registry-wide cap on live credentials is reached.</summary>
    AtCapacity,

    /// <summary>503 REGISTRY_UNAVAILABLE: Azure is slow, throttling or down. Retry later.</summary>
    Unavailable,

    /// <summary>502 REGISTRY_ERROR: Azure refused the Gateway or answered nonsense. An operator problem, not something retrying fixes.</summary>
    Error,

    /// <summary>The client went away while the credential was being made; it was revoked and nothing was returned.</summary>
    ClientGone,
}

/// <param name="Credential">Set only for <see cref="RegistryIssueStatus.Issued"/>. The only place the password exists.</param>
/// <param name="Row">The credential's database row (the open one for <see cref="RegistryIssueStatus.ActiveCredential"/>).</param>
/// <param name="RetryAfter">How long the client should wait before trying again, for every status where waiting helps.</param>
public sealed record RegistryIssueResult(RegistryIssueStatus Status, RegistryIssuedCredential? Credential = null, RegistryCredential? Row = null, TimeSpan? RetryAfter = null);

public sealed record RegistryActiveCredentialView(Guid CredentialId, string State, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt);

/// <summary>What <c>GET /api/registry</c> reports. Holds no secret by construction: there is no field a password could be in.</summary>
public sealed record RegistryStatusView(
    string Registry,
    string Namespace,
    int CredentialLifetimeMinutes,
    string Access,
    bool Paused,
    RegistryActiveCredentialView? ActiveCredential,
    int LimitPerHour,
    int UsedLastHour);

/// <summary>
/// The use cases of the registry credential feature: the status a user sees, issuing a credential, revoking one. Orchestrates the gates, the database
/// (<see cref="RegistryCredentialStore"/>) and Azure (<see cref="IRegistryIssuer"/>); the HTTP layer only translates its answers.
///
/// Issuing, in order: the gates (verified email, the operator's pause, a Deploy entitlement); the database decision (409, 429 or capacity, otherwise a
/// <c>pending</c> row), and only THEN Azure, with no database transaction held and with a deadline that does NOT depend on the client's connection. The
/// <c>pending</c> row is what makes every failure after that recoverable: it names the Azure resources, so a crash, a timeout, a client that disconnects or a
/// janitor that gets there first all end the same way - the resources are deleted and no password escapes.
/// </summary>
public sealed class RegistryCredentialService(
    RegistryCredentialStore store,
    IRegistryIssuer issuer,
    DeployEntitlementResolver entitlements,
    AwidDbContext db,
    AuditLog audit,
    RegistryJanitorSignal janitor,
    RegistryMetrics metrics,
    IOptions<GatewayOptions> options,
    TimeProvider clock,
    ILoggerFactory loggers)
{
    private static readonly TimeSpan PausedRetry = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CapacityRetry = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan UnavailableRetry = TimeSpan.FromSeconds(30);

    private readonly ILogger _log = loggers.CreateLogger(typeof(RegistryCredentialService).FullName!);

    private RegistryOptions Settings => options.Value.Registry;

    /// <summary>The image reference prefix a user may push to: <c>{registry}/{user id}</c>. Every image reference must start with it, followed by <c>/</c>.</summary>
    public string RepositoryPrefix(Guid userId) => $"{Settings.UserFacingHost}/{RegistryNaming.Namespace(userId)}";

    // ---- status -----------------------------------------------------------------------------------------------------------------

    public async Task<RegistryStatusView> GetStatusAsync(ApiCaller caller, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var entitlement = await entitlements.ResolveAsync(caller.UserId, cancellationToken) ?? new DeployEntitlementResult(DeployAccessSource.None, null);
        var paused = (await store.GetSettingsAsync(cancellationToken)).IssuancePaused;
        var open = await store.GetOpenAsync(caller.UserId, cancellationToken);
        // A password past its expiry no longer works: it is not an "active credential" even if the janitor has not retired the row yet.
        RegistryActiveCredentialView? active = open is null || (open.State == RegistryCredentialStates.Active && open.ExpiresAt <= now)
            ? null
            : new RegistryActiveCredentialView(open.Id, open.State, open.RequestedAt, open.ExpiresAt);
        var used = await store.CountRequestedSinceAsync(caller.UserId, now.AddHours(-1), cancellationToken);

        return new RegistryStatusView(
            Settings.UserFacingHost,
            RegistryNaming.Namespace(caller.UserId),
            (int)Settings.CredentialLifetime.TotalMinutes,
            entitlement.Access,
            paused,
            active,
            Settings.IssuancesPerUserPerHour,
            used);
    }

    // ---- issue ------------------------------------------------------------------------------------------------------------------

    public async Task<RegistryIssueResult> IssueAsync(ApiCaller caller, string? clientAddress, CancellationToken requestAborted)
    {
        var result = await IssueCoreAsync(caller, clientAddress, requestAborted);
        metrics.Issuance(RegistryMetrics.OutcomeName(result.Status));
        return result;
    }

    private async Task<RegistryIssueResult> IssueCoreAsync(ApiCaller caller, string? clientAddress, CancellationToken requestAborted)
    {
        // 1. Gates. Order: identity facts first, the operator's switch next, the entitlement last.
        if (!caller.EmailVerified) return new RegistryIssueResult(RegistryIssueStatus.EmailNotVerified);
        if ((await store.GetSettingsAsync(requestAborted)).IssuancePaused) return new RegistryIssueResult(RegistryIssueStatus.Paused, RetryAfter: PausedRetry);
        var entitlement = await entitlements.ResolveAsync(caller.UserId, requestAborted);
        // Only an active paid plan: "none", "payment_due" (a failed renewal) and "suspended" all have no limits, and get no push credential.
        if (entitlement?.Limits is null) return new RegistryIssueResult(RegistryIssueStatus.AccessRequired);

        // 2. The database decides, atomically (see RegistryCredentialStore.OpenAsync). Nothing has gone to Azure yet.
        var now = clock.GetUtcNow();
        var opened = await store.OpenAsync(caller.UserId, now, new RegistryIssuanceLimits(Settings.IssuancesPerUserPerHour, Settings.MaxLiveCredentials), requestAborted);
        switch (opened.Outcome)
        {
            case RegistryOpenOutcome.AlreadyOpen:
                return new RegistryIssueResult(RegistryIssueStatus.ActiveCredential, Row: opened.Credential, RetryAfter: RetryUntilFree(opened.Credential!, now));
            case RegistryOpenOutcome.RateLimited:
                return new RegistryIssueResult(RegistryIssueStatus.RateLimited, RetryAfter: opened.RetryAfter);
            case RegistryOpenOutcome.AtCapacity:
                return new RegistryIssueResult(RegistryIssueStatus.AtCapacity, RetryAfter: CapacityRetry);
        }

        // 3. From here the row exists and names whatever Azure is about to create. The Azure work is bound by its own deadline, NOT by the client's connection:
        //    abandoning it half way would leave resources whose password nobody ever received.
        var row = opened.Credential!;
        RegistryIssuedCredential issued;
        using (var deadline = new CancellationTokenSource(Settings.IssueDeadline))
        {
            try
            {
                issued = await issuer.IssueAsync(
                    new RegistryIssueRequest(row.Id, row.RepositoryPrefix, row.TokenName, row.ScopeMapName, row.PasswordName, now + Settings.CredentialLifetime),
                    deadline.Token);
            }
            catch (Exception e)
            {
                return await FailAsync(row, e, deadline.IsCancellationRequested);
            }
        }

        var issuedAt = clock.GetUtcNow();
        // A password that is about to expire (Azure reported less than a minute) is not worth handing out.
        if (issued.ExpiresAt <= issuedAt.AddMinutes(1))
        {
            _log.LogError("Azure reported an expiry of {Expiry:O} for registry credential {CredentialId}, shorter than requested; it was revoked.", issued.ExpiresAt, row.Id);
            return await RevokeFailedAsync(row.Id, new RegistryIssueResult(RegistryIssueStatus.Error));
        }

        // 4. The client went away: nobody will ever receive this password. Revoke now instead of leaving a live credential to expire.
        if (requestAborted.IsCancellationRequested)
        {
            if (await store.BeginRevokeAsync(row.Id, RegistryRevokeReasons.Abandoned, clock.GetUtcNow(), CancellationToken.None))
                metrics.Revoked(RegistryRevokeReasons.Abandoned);
            janitor.Nudge();
            return new RegistryIssueResult(RegistryIssueStatus.ClientGone);
        }

        // 5. pending -> active, once. False means the janitor (or an operator revoke-all) got there first: the credential is already being deleted,
        //    so the password must NOT be returned.
        if (!await store.MarkActiveAsync(row.Id, issuedAt, issued.ExpiresAt, CancellationToken.None))
        {
            _log.LogWarning("Registry credential {CredentialId} was revoked while it was being issued; no password was returned.", row.Id);
            janitor.Nudge();
            return new RegistryIssueResult(RegistryIssueStatus.Unavailable, RetryAfter: UnavailableRetry);
        }

        await RecordAuditAsync(AuditTypes.RegistryCredentialIssued, caller.UserId, clientAddress, row.Id);
        return new RegistryIssueResult(RegistryIssueStatus.Issued, issued, row);
    }

    // ---- revoke -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The user's own revoke: always allowed, whatever their entitlement or the operator's pause (a user must be able to destroy their own credential).
    /// </summary>
    public async Task<RegistryRevokeResult> RevokeAsync(ApiCaller caller, Guid? credentialId, string? clientAddress, CancellationToken cancellationToken)
    {
        var result = await store.RevokeForUserAsync(caller.UserId, credentialId, clock.GetUtcNow(), cancellationToken);
        if (result.Outcome == RegistryRevokeOutcome.Revoked)
        {
            await RecordAuditAsync(AuditTypes.RegistryCredentialRevoked, caller.UserId, clientAddress, result.CredentialId!.Value);
            metrics.Revoked(RegistryRevokeReasons.RevokedByUser);
            janitor.Nudge();
        }

        return result;
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------------------

    /// <summary>How long until the open credential no longer blocks a new one: its expiry, or (while still being made) the issuance deadline.</summary>
    private TimeSpan RetryUntilFree(RegistryCredential open, DateTimeOffset now)
    {
        var until = open.ExpiresAt ?? open.RequestedAt + Settings.IssueDeadline;
        var wait = until - now;
        return wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait;
    }

    private async Task<RegistryIssueResult> FailAsync(RegistryCredential row, Exception exception, bool deadlineExpired)
    {
        RegistryIssueResult result;
        if (exception is RegistryIssuerException issuerException)
        {
            // The exception text is safe by construction (operation, status, short code), so it may be logged.
            result = issuerException.Kind is RegistryIssuerFailure.Unavailable or RegistryIssuerFailure.Throttled
                ? new RegistryIssueResult(RegistryIssueStatus.Unavailable, RetryAfter: issuerException.RetryAfter ?? UnavailableRetry)
                : new RegistryIssueResult(RegistryIssueStatus.Error);
            _log.Log(result.Status == RegistryIssueStatus.Error ? LogLevel.Error : LogLevel.Warning,
                "Registry credential {CredentialId} could not be issued: {Reason}", row.Id, issuerException.Message);
        }
        else if (exception is OperationCanceledException && deadlineExpired)
        {
            result = new RegistryIssueResult(RegistryIssueStatus.Unavailable, RetryAfter: UnavailableRetry);
            _log.LogWarning("Registry credential {CredentialId} was not issued within {Deadline}.", row.Id, Settings.IssueDeadline);
        }
        else
        {
            // Anything unexpected is a bug, not an Azure problem. The type is logged, never the message (it could quote request content).
            result = new RegistryIssueResult(RegistryIssueStatus.Error);
            _log.LogError("Registry credential {CredentialId} failed with an unexpected {ExceptionType}.", row.Id, exception.GetType().Name);
        }

        return await RevokeFailedAsync(row.Id, result);
    }

    /// <summary>The row goes to <c>revoking(failed)</c> so whatever was created is deleted, and the janitor is woken. Uses no request cancellation: this must happen.</summary>
    private async Task<RegistryIssueResult> RevokeFailedAsync(Guid credentialId, RegistryIssueResult result)
    {
        if (await store.BeginRevokeAsync(credentialId, RegistryRevokeReasons.Failed, clock.GetUtcNow(), CancellationToken.None))
            metrics.Revoked(RegistryRevokeReasons.Failed);
        janitor.Nudge();
        return result;
    }

    /// <summary>The audit trail records WHO and WHICH credential, never a password. A failure to write it is logged and does not take the credential back.</summary>
    private async Task RecordAuditAsync(string type, Guid userId, string? clientAddress, Guid credentialId)
    {
        try
        {
            audit.Record(type, userId, clientAddress, credentialId.ToString("D"));
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            _log.LogWarning("Could not record audit event {Type} for registry credential {CredentialId} ({ExceptionType}).", type, credentialId, e.GetType().Name);
        }
    }
}
