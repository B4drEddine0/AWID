using Awid.ControlPlane.Email;

namespace Awid.Gateway.ControlPlane;

/// <summary>
/// No-op email sender used when <c>Email:Enabled = false</c> is set explicitly.
/// Returns <see cref="EmailSendResult.Sent"/> so callers do not raise errors;
/// email-dependent flows (password reset, email verification) simply do not deliver email.
/// </summary>
public sealed class DisabledEmailSender : IEmailSender
{
    public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken) =>
        Task.FromResult(EmailSendResult.Sent);
}
