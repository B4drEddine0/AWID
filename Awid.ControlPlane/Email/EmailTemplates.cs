using System.Net;

namespace Awid.ControlPlane.Email;

/// <summary>
/// Builds <see cref="EmailMessage"/> instances for each transactional email type.
/// Plain text alternatives are always included for accessibility and spam-filter compatibility.
/// </summary>
public static class EmailTemplates
{
    /// <summary>Sent when a user requests a password reset link.</summary>
    public static EmailMessage PasswordReset(string recipientEmail, string resetLink) =>
        new(
            To: recipientEmail,
            Subject: "Reset your AWID password",
            HtmlBody: $"""
                <!DOCTYPE html>
                <html lang="en">
                <body style="font-family:sans-serif;max-width:600px;margin:0 auto;padding:24px">
                  <h2>Reset your password</h2>
                  <p>Someone requested a password reset for your AWID account.</p>
                  <p>
                    <a href="{WebUtility.HtmlEncode(resetLink)}" style="display:inline-block;padding:10px 20px;background:#0070f3;color:#fff;text-decoration:none;border-radius:4px">
                      Reset my password
                    </a>
                  </p>
                  <p>This link expires in <strong>1 hour</strong>. If you did not request a password reset, you can safely ignore this email.</p>
                </body>
                </html>
                """,
            TextBody: $"""
                Reset your AWID password

                Someone requested a password reset for your AWID account.

                Reset your password: {resetLink}

                This link expires in 1 hour. If you did not request a password reset, you can safely ignore this email.
                """);

    /// <summary>Sent to confirm a user's email address after registration or on demand.</summary>
    public static EmailMessage EmailVerification(string recipientEmail, string verifyLink) =>
        new(
            To: recipientEmail,
            Subject: "Verify your AWID email address",
            HtmlBody: $"""
                <!DOCTYPE html>
                <html lang="en">
                <body style="font-family:sans-serif;max-width:600px;margin:0 auto;padding:24px">
                  <h2>Verify your email address</h2>
                  <p>Welcome to AWID! Please verify your email address to complete your account setup.</p>
                  <p>
                    <a href="{WebUtility.HtmlEncode(verifyLink)}" style="display:inline-block;padding:10px 20px;background:#0070f3;color:#fff;text-decoration:none;border-radius:4px">
                      Verify my email
                    </a>
                  </p>
                  <p>This link expires in <strong>7 days</strong>. If you did not create an AWID account, you can safely ignore this email.</p>
                </body>
                </html>
                """,
            TextBody: $"""
                Verify your AWID email address

                Welcome to AWID! Please verify your email address to complete your account setup.

                Verify your email: {verifyLink}

                This link expires in 7 days. If you did not create an AWID account, you can safely ignore this email.
                """);
}
