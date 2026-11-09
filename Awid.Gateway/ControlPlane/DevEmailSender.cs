using Awid.ControlPlane.Email;

namespace Awid.Gateway.ControlPlane;

/// <summary>
/// No-op email sender for Development and Testing environments.
/// Logs the subject and recipient so developers can observe what would be sent,
/// without requiring a real email service or leaking tokens/links to log aggregators.
/// Only the envelope metadata (To + Subject) is logged — never the body or any URL it contains.
/// </summary>
public sealed class DevEmailSender(ILogger<DevEmailSender> logger) : IEmailSender
{
    public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        // Log subject and recipient only. Never log the body, HTML, or any reset/verification links.
        logger.LogInformation(
            "[Dev] Email suppressed — To: {To} | Subject: {Subject}",
            message.To,
            message.Subject);

        return Task.FromResult(EmailSendResult.Sent);
    }
}
