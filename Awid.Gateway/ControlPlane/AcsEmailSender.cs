using Azure;
using AcsEmail = Azure.Communication.Email;
using Awid.ControlPlane.Email;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.ControlPlane;

/// <summary>
/// Sends transactional email via Azure Communication Services.
/// Configured via <c>Email:ConnectionString</c> (ACS connection string) and <c>Email:SenderAddress</c>.
/// </summary>
public sealed class AcsEmailSender(
    AcsEmail.EmailClient client,
    IOptions<EmailOptions> emailOptions,
    ILogger<AcsEmailSender> logger) : IEmailSender
{
    public async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        try
        {
            var opts = emailOptions.Value;
            var senderAddress = opts.SenderAddress;
            if (string.IsNullOrWhiteSpace(senderAddress))
            {
                throw new InvalidOperationException(
                    "Email:SenderAddress is required but was not configured. " +
                    "This should have been caught at startup by ValidateOnStart.");
            }

            var content = new AcsEmail.EmailContent(message.Subject)
            {
                Html = message.HtmlBody,
                PlainText = message.TextBody,
            };

            var acsMessage = new AcsEmail.EmailMessage(
                senderAddress,
                new AcsEmail.EmailRecipients([new AcsEmail.EmailAddress(message.To)]),
                content);

            var operation = await client.SendAsync(WaitUntil.Completed, acsMessage, cancellationToken);

            if (operation.Value.Status == AcsEmail.EmailSendStatus.Succeeded)
            {
                return EmailSendResult.Sent;
            }

            // Log the status code only — never log the recipient address or message body.
            logger.LogWarning("ACS email send completed with non-success status {Status}", operation.Value.Status);
            return EmailSendResult.Failed;
        }
        catch (RequestFailedException ex) when (ex.Status == 429)
        {
            logger.LogWarning("ACS email send throttled (HTTP 429)");
            return EmailSendResult.Throttled;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Log the exception type and message only; never include the email body or recipient.
            logger.LogWarning(ex, "ACS email send failed");
            return EmailSendResult.Failed;
        }
    }
}
