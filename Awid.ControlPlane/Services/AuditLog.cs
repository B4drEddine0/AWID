using Awid.ControlPlane.Data;

namespace Awid.ControlPlane.Services;

public static class AuditTypes
{
    public const string UserRegistered = "user.registered";
    public const string LoginSucceeded = "user.login_succeeded";
    public const string LoginFailed = "user.login_failed";
    public const string Logout = "user.logout";
    public const string PasswordChanged = "user.password_changed";
    public const string TokenCreated = "token.created";
    public const string TokenRevoked = "token.revoked";
    public const string DeviceApproved = "device.approved";
    public const string DeviceDenied = "device.denied";
    public const string ProjectCreated = "project.created";
    public const string ProjectDeleted = "project.deleted";
    public const string SubdomainReserved = "subdomain.reserved";
    public const string SubdomainReleased = "subdomain.released";
    public const string TunnelStopped = "tunnel.stopped";
    public const string PasswordResetRequested = "user.password_reset_requested";
    public const string PasswordResetCompleted = "user.password_reset_completed";
    public const string EmailVerificationSent = "user.email_verification_sent";
    public const string EmailVerified = "user.email_verified";

    // Deploy events (M8)
    public const string DeployCreated = "deploy.created";
    /// <summary>The Deploy API confirmed that the deployment was torn down (HTTP 204).</summary>
    public const string DeployDeleted = "deploy.deleted";
    /// <summary>A delete was recorded but the teardown is not confirmed yet (HTTP 202): not "deleted".</summary>
    public const string DeployDeletePending = "deploy.delete_pending";
    /// <summary>The Deploy API answered 200 to an update (PUT): the new configuration runs (it may still be starting).</summary>
    public const string DeployUpdated = "deploy.updated";
    /// <summary>
    /// An update (PUT) did not take effect: the Deploy API refused it after the caller was authenticated (409: already updating, being created or deleted; 422: the image is not
    /// acceptable) or it failed (5xx: the previous version was restored, or is being). The detail has the HTTP status. Requests rejected on their face (400, 401, 403, 404, 413, 429) are not audited.
    /// </summary>
    public const string DeployUpdateFailed = "deploy.update_failed";
    /// <summary>
    /// The Gateway did not see the Deploy API's answer to an update (PUT): it timed out, the Deploy API was unreachable, or the caller went away. The update may still be running or have
    /// finished; it is NOT "failed". The detail has the reason. The deployment's own status says how it ended.
    /// </summary>
    public const string DeployUpdateUnconfirmed = "deploy.update_unconfirmed";
    /// <summary>The Deploy API answered 200 to a restart (POST .../restart): a new container with the same configuration runs (it may still be starting).</summary>
    public const string DeployRestarted = "deploy.restarted";
    /// <summary>A restart did not take effect (same rules as <see cref="DeployUpdateFailed"/>: 409, 422 and 5xx; the previous container was restored, or is being).</summary>
    public const string DeployRestartFailed = "deploy.restart_failed";
    /// <summary>The Gateway did not see the Deploy API's answer to a restart (same meaning as <see cref="DeployUpdateUnconfirmed"/>).</summary>
    public const string DeployRestartUnconfirmed = "deploy.restart_unconfirmed";
    /// <summary>
    /// The gateway operator took the deployment down (<c>DELETE /api/operator/deployments/{idOrName}</c>). Recorded for the OWNER of the deployment. The detail is its name and the
    /// outcome: <c>removed</c> (the Runtime Manager confirmed it and no longer reports it), <c>deleting</c> (not confirmed yet; being retried) or <c>still_present</c>.
    /// </summary>
    public const string DeployOperatorRemoved = "deploy.operator_removed";
    /// <summary>The owner stopped a deployment (it still exists; Start runs it again). <c>deploy.stop_pending</c>: recorded, not confirmed yet.</summary>
    public const string DeployStopped = "deploy.stopped";
    public const string DeployStopPending = "deploy.stop_pending";
    /// <summary>The owner started a stopped deployment; <c>deploy.start_failed</c>: it could not be started (it stays stopped).</summary>
    public const string DeployStarted = "deploy.started";
    public const string DeployStartFailed = "deploy.start_failed";
    /// <summary>An administrator acted on the user's deployment (stop, start, restart, delete). The detail names the action and the deployment.</summary>
    public const string DeployAdminAction = "deploy.admin_action";

    // Account state changes made by an administrator (recorded for the ACCOUNT, so the user's own activity shows them; who did it is in the admin audit trail).
    public const string AccountDeactivated = "user.deactivated";
    public const string AccountReactivated = "user.reactivated";
    public const string AccountSuspended = "user.suspended";
    public const string AccountUnsuspended = "user.unsuspended";
    public const string AccountBanned = "user.banned";
    public const string AccountUnbanned = "user.unbanned";
    public const string PlanChanged = "billing.plan_changed";

    // Registry credentials (docs/registry-operations.md). The detail is the credential id; a password, token name secret or Azure response is never recorded.
    public const string RegistryCredentialIssued = "registry.credential_issued";
    public const string RegistryCredentialRevoked = "registry.credential_revoked";
    public const string RegistryPaused = "registry.paused";
    public const string RegistryResumed = "registry.resumed";
    public const string RegistryRevokeAll = "registry.revoke_all";
}

/// <summary>Adds audit rows to the current unit of work so they commit atomically with the action they describe.</summary>
public sealed class AuditLog(AwidDbContext db, TimeProvider clock)
{
    public void Record(string type, Guid? userId, string? ipAddress, string? detail = null) =>
        db.AuditEvents.Add(new AuditEvent
        {
            Type = type,
            UserId = userId,
            IpAddress = ipAddress,
            Detail = detail is { Length: > 256 } ? detail[..256] : detail,
            CreatedAt = clock.GetUtcNow(),
        });
}
