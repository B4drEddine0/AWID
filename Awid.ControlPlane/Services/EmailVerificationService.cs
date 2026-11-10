using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Awid.ControlPlane.Data;
using Awid.ControlPlane.Email;
using Awid.ControlPlane.Security;

namespace Awid.ControlPlane.Services;

/// <summary>
/// Email-verification flow: send a one-time link, then confirm it to stamp <c>User.EmailVerifiedAt</c>.
///
/// Email verification is entirely informational:
/// <list type="bullet">
///   <item>A null <c>EmailVerifiedAt</c> never blocks login, dashboard access, or CLI usage.</item>
///   <item>Existing accounts created before this feature shipped remain fully functional.</item>
///   <item>Verification is opt-in; callers may trigger it at registration or on demand.</item>
/// </list>
/// </summary>
public sealed class EmailVerificationService(
    AwidDbContext db,
    IEmailSender email,
    AuditLog audit,
    IOptions<ControlPlaneOptions> options,
    TimeProvider clock,
    ILogger<EmailVerificationService> logger)
{
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromDays(7);

    /// <summary>
    /// Sends a verification link to the user's email address.
    /// No-ops silently if the user is already verified or not found.
    /// </summary>
    public async Task SendVerificationAsync(Guid userId, string? ipAddress, CancellationToken cancellationToken)
    {
        var user = await db.Users.FindAsync([userId], cancellationToken);
        if (user is null || user.EmailVerifiedAt is not null)
        {
            return;
        }

        var now = clock.GetUtcNow();

        // Clear any expired tokens so an expiry doesn't permanently block re-sending.
        await db.EmailVerificationTokens
            .Where(t => t.UserId == userId && t.UsedAt == null && t.ExpiresAt <= now)
            .ExecuteDeleteAsync(cancellationToken);

        var opaque = Secrets.CreateOpaque(32);
        var tokenHash = Secrets.Hash(opaque);
        var token = new EmailVerificationToken
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            TokenHash = tokenHash,
            CreatedAt = now,
            ExpiresAt = now.Add(TokenLifetime),
        };

        db.EmailVerificationTokens.Add(token);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // Another unconsumed token already exists; the previous email is still valid.
            db.Entry(token).State = EntityState.Detached;
            return;
        }

        audit.Record(AuditTypes.EmailVerificationSent, userId, ipAddress);
        await db.SaveChangesAsync(cancellationToken);

        var dashboardUrl = options.Value.DashboardUrl?.TrimEnd('/') ?? "";
        var verifyLink = $"{dashboardUrl}/verify-email?token={Uri.EscapeDataString(opaque)}";
        var message = EmailTemplates.EmailVerification(user.Email, verifyLink);

        // Email verification failure is non-critical: the user can re-request via the dashboard.
        // We do not delete the token on failure — the token remains valid for the full 7 days.
        var result = await email.SendAsync(message, cancellationToken);
        if (result != EmailSendResult.Sent)
        {
            logger.LogWarning("Email verification send for user {UserId} completed with result {Result}", userId, result);
        }
    }

    /// <summary>
    /// Confirms a verification token and stamps <c>User.EmailVerifiedAt</c>.
    /// Returns <c>true</c> on success, <c>false</c> if the token is invalid, expired, or already used.
    /// </summary>
    public async Task<bool> ConfirmAsync(string tokenValue, string? ipAddress, CancellationToken cancellationToken)
    {
        var tokenHash = Secrets.Hash(tokenValue);
        var now = clock.GetUtcNow();

        // Atomically claim the token.
        var claimed = await db.EmailVerificationTokens
            .Where(t => t.TokenHash == tokenHash && t.UsedAt == null && t.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.UsedAt, now), cancellationToken);

        if (claimed == 0)
        {
            return false;
        }

        var userId = await db.EmailVerificationTokens
            .Where(t => t.TokenHash == tokenHash)
            .Select(t => t.UserId)
            .FirstAsync(cancellationToken);

        var user = await db.Users.SingleAsync(u => u.Id == userId, cancellationToken);

        // Set EmailVerifiedAt if not already stamped (idempotent).
        user.EmailVerifiedAt ??= now;
        audit.Record(AuditTypes.EmailVerified, userId, ipAddress);
        await db.SaveChangesAsync(cancellationToken);

        return true;
    }
}
