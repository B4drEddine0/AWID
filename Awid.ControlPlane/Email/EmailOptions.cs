namespace Awid.ControlPlane.Email;

public sealed class EmailOptions
{
    public const string SectionName = "Email";

    /// <summary>
    /// Set to <c>false</c> to disable email delivery entirely — no <see cref="ConnectionString"/> required.
    /// Defaults to <c>true</c>. In non-Development environments, either set this to <c>false</c> or
    /// configure <see cref="ConnectionString"/> and <see cref="SenderAddress"/>.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Azure Communication Services email resource connection string.
    /// Format: <c>endpoint=https://...;accesskey=...</c>
    /// Required in Production when <see cref="Enabled"/> is <c>true</c>.
    /// </summary>
    public string? ConnectionString { get; set; }

    /// <summary>
    /// The "From" address for all outgoing emails.
    /// Example: <c>DoNotReply@your-acs-domain.azurecomm.net</c> or a verified custom domain address.
    /// Required when <see cref="ConnectionString"/> is set.
    /// </summary>
    public string? SenderAddress { get; set; }

    /// <summary>Display name shown as the sender. Optional.</summary>
    public string? SenderName { get; set; }
}
