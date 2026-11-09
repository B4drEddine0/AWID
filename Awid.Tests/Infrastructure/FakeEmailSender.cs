using Awid.ControlPlane.Email;

namespace Awid.Tests.Infrastructure;

/// <summary>
/// In-memory email sender for integration tests.
/// Captures all messages sent so tests can assert on what would be delivered.
/// </summary>
public sealed class FakeEmailSender : IEmailSender
{
    private readonly List<EmailMessage> _sent = [];

    /// <summary>All messages sent since the last <see cref="Clear"/>.</summary>
    public IReadOnlyList<EmailMessage> Sent => _sent;

    /// <summary>Return value for the next <see cref="SendAsync"/> call. Defaults to <see cref="EmailSendResult.Sent"/>.</summary>
    public EmailSendResult NextResult { get; set; } = EmailSendResult.Sent;

    public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        if (NextResult == EmailSendResult.Sent)
        {
            _sent.Add(message);
        }

        return Task.FromResult(NextResult);
    }

    public void Clear() => _sent.Clear();
}
