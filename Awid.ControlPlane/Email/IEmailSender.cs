namespace Awid.ControlPlane.Email;

/// <summary>Result of an attempt to dispatch a single email message.</summary>
public enum EmailSendResult
{
    /// <summary>Message accepted for delivery.</summary>
    Sent,

    /// <summary>Provider rate limit reached; the caller should retry after a delay.</summary>
    Throttled,

    /// <summary>Unrecoverable delivery failure (bad address format, provider internal error, etc.).</summary>
    Failed,
}

/// <summary>An outgoing email message. Never put secrets, tokens, or PII beyond the recipient address in here.</summary>
public sealed record EmailMessage(
    string To,
    string Subject,
    string HtmlBody,
    string TextBody);

/// <summary>
/// Dispatches email messages. The concrete implementation is selected at startup based on environment and
/// configuration: <c>AcsEmailSender</c> in production, <c>DevEmailSender</c> in development, or
/// <c>DisabledEmailSender</c> when <c>Email:Enabled = false</c>.
/// </summary>
public interface IEmailSender
{
    Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken);
}
