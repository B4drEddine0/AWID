using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Awid.ControlPlane.Data;
using Awid.ControlPlane.Email;
using Awid.ControlPlane.Security;

namespace Awid.ControlPlane.Services;

public enum PasswordResetError
{
    None,
    InvalidToken,
    WeakPassword,
}

/// <summary>
/// Password reset flow: request a time-limited link by email, then confirm it to change the password.
///
/// Security properties:
/// <list type="bullet">
///   <item>Enumeration-safe: <see cref="RequestAsync"/> always returns without indicating whether the address
///     is registered (the HTTP layer always responds 200).</item>
///   <item>Rate-limited via partial unique index: at most one unconsumed token per user. Concurrent requests
///     for the same address yield a unique-violation instead of duplicate emails.</item>
///   <item>Atomic confirm: <see cref="ConfirmAsync"/> claims the token and completes all revocations in one
///     transaction. A crash mid-way rolls everything back; the user can retry.</item>
///   <item>Full revocation on success: all sessions, access tokens, device authorizations, and other reset
///     tokens for the user are invalidated. This matches the expectation that a password reset is a full
///     account takeover recovery, not a convenience feature.</item>
/// </list>
/// </summary>
public sealed class PasswordResetService(
    AwidDbContext db,
    IEmailSender email,
    IPasswordHasher<User> hasher,
    AuditLog audit,
    IOptions<ControlPlaneOptions> options,
    PasswordResetEmailLimiter rateLimiter,
    TimeProvider clock)
{
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(1);

    /// <summary>
    /// Sends a one-time reset link to <paramref name="emailAddress"/>, if that address is registered.
    /// Always completes without indicating whether the address exists (enumeration resistance).
    /// </summary>
    public async Task RequestAsync(string emailAddress, string? ipAddress, CancellationToken cancellationToken)
    {
        var normalized = AccountService.NormalizeEmail(emailAddress);

        // Per-email rate limit: checked before the database query so the limiter applies equally to
        // registered and unregistered addresses. A false result is silently swallowed — the HTTP layer
        // always returns 200 to preserve enumeration resistance and avoid revealing the limit state.
        if (!rateLimiter.TryAcquire(normalized))
        {
            _ = Secrets.Hash(emailAddress); // timing equalization
            return;
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == normalized, cancellationToken);

        if (user is null)
        {
            // Timing equalization: perform a cheap hash so the codepath is not trivially distinguishable
            // from the real path. Network latency across the internet dwarfs this, but it costs nothing.
            _ = Secrets.Hash(emailAddress);
            return;
        }

        var now = clock.GetUtcNow();

        // Remove any expired tokens for this user so an expired token does not permanently block new requests.
        await db.PasswordResetTokens
            .Where(t => t.UserId == user.Id && t.UsedAt == null && t.ExpiresAt <= now)
            .ExecuteDeleteAsync(cancellationToken);

        var opaque = Secrets.CreateOpaque(32);
        var tokenHash = Secrets.Hash(opaque);
        var token = new PasswordResetToken
        {
            Id = Guid.CreateVersion7(),
            UserId = user.Id,
            TokenHash = tokenHash,
            CreatedAt = now,
            ExpiresAt = now.Add(TokenLifetime),
        };

        db.PasswordResetTokens.Add(token);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // Another unconsumed token already exists for this user (cooldown active).
            // Silently return — the existing email is still valid; the user should wait or check spam.
            db.Entry(token).State = EntityState.Detached;
            return;
        }

        // Record the request in the audit log (not the token value — never log secrets).
        audit.Record(AuditTypes.PasswordResetRequested, user.Id, ipAddress);
        await db.SaveChangesAsync(cancellationToken);

        var dashboardUrl = options.Value.DashboardUrl?.TrimEnd('/') ?? "";
        var resetLink = $"{dashboardUrl}/reset-password?token={Uri.EscapeDataString(opaque)}";
        var message = EmailTemplates.PasswordReset(user.Email, resetLink);

        var result = await email.SendAsync(message, cancellationToken);
        if (result != EmailSendResult.Sent)
        {
            // If the email could not be sent, delete the token so the partial unique index is released
            // and the user can try again rather than being locked out for the full token lifetime.
            await db.PasswordResetTokens
                .Where(t => t.Id == token.Id)
                .ExecuteDeleteAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Consumes <paramref name="tokenValue"/>, changes the password, and revokes all sessions, access tokens,
    /// pending device authorizations, and other reset tokens for the account — all in one atomic transaction.
    /// </summary>
    public async Task<PasswordResetError> ConfirmAsync(
        string tokenValue, string newPassword, string? ipAddress, CancellationToken cancellationToken)
    {
        var opts = options.Value;
        var min = opts.MinPasswordLength;
        if (string.IsNullOrEmpty(newPassword) || newPassword.Length < min)
        {
            return PasswordResetError.WeakPassword;
        }

        if (newPassword.Length > 256)
        {
            return PasswordResetError.WeakPassword;
        }

        var tokenHash = Secrets.Hash(tokenValue);
        var now = clock.GetUtcNow();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // Atomically claim the token. Only one concurrent caller can win; the other sees claimed == 0.
        var claimed = await db.PasswordResetTokens
            .Where(t => t.TokenHash == tokenHash && t.UsedAt == null && t.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.UsedAt, now), cancellationToken);

        if (claimed == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return PasswordResetError.InvalidToken;
        }

        // Load the token and its user for the remaining work.
        var userId = await db.PasswordResetTokens
            .Where(t => t.TokenHash == tokenHash)
            .Select(t => t.UserId)
            .FirstAsync(cancellationToken);

        var user = await db.Users.SingleAsync(u => u.Id == userId, cancellationToken);

        // Update password.
        user.PasswordHash = hasher.HashPassword(user, newPassword);

        // Revoke ALL browser sessions (this is a full account recovery — sign out everywhere).
        await db.UserSessions
            .Where(s => s.UserId == userId && s.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), cancellationToken);

        // Revoke ALL personal access tokens (CLI tokens, automation tokens — all credentials are suspect).
        await db.AccessTokens
            .Where(t => t.UserId == userId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), cancellationToken);

        // Deny ALL approved-but-not-yet-consumed device authorizations for this user.
        await db.DeviceAuthorizations
            .Where(d => d.ApprovedByUserId == userId && d.ConsumedAt == null && d.DeniedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.DeniedAt, now), cancellationToken);

        // Invalidate any other outstanding reset tokens for this user (defensive cleanup).
        await db.PasswordResetTokens
            .Where(t => t.UserId == userId && t.TokenHash != tokenHash && t.UsedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.UsedAt, now), cancellationToken);

        audit.Record(AuditTypes.PasswordResetCompleted, userId, ipAddress);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return PasswordResetError.None;
    }
}
