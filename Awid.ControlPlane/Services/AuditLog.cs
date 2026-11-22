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
