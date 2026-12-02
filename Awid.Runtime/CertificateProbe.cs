using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Awid.Runtime;

/// <summary>
/// Whether Caddy serves a TRUSTED certificate for a custom host name: a TLS handshake with that name as SNI against Caddy's HTTPS listener on this host, validated
/// against the system's trusted roots and the host name. Caddy obtains the certificate itself (automatic HTTPS for the names on its routes); this only reports
/// what a browser would see, so the Deploy API never calls a custom domain ready before HTTPS really is.
/// </summary>
public static class CertificateProbe
{
    /// <summary>
    /// <c>Status</c>: <c>issued</c> (trusted, valid for the name), <c>expiring</c> (trusted but ending within 7 days: Caddy renews 30 days ahead, so this signals a
    /// renewal problem), <c>pending</c> (no certificate yet: the handshake is refused while Caddy obtains one), <c>invalid</c> (a certificate that a browser would
    /// reject, with the reason) or <c>unreachable</c> (Caddy could not be reached).
    /// </summary>
    public sealed record Result(string Status, DateTimeOffset? NotAfter, string? Issuer, string? Detail);

    public static async Task<Result> ProbeAsync(string hostname, string endpoint, DateTimeOffset now, TimeSpan timeout, CancellationToken ct)
    {
        var separator = endpoint.LastIndexOf(':');
        var host = endpoint[..separator];
        var port = int.Parse(endpoint[(separator + 1)..], System.Globalization.CultureInfo.InvariantCulture);

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(timeout);
        using var tcp = new TcpClient();
        try { await tcp.ConnectAsync(host, port, bounded.Token); }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return new Result("unreachable", null, null, $"The HTTPS listener at {endpoint} could not be reached ({ex.GetType().Name}).");
        }

        var errors = SslPolicyErrors.None;
        using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = hostname,
                // Record the verdict instead of failing, so an untrusted or mismatched certificate is reported as such (and never as "issued").
                RemoteCertificateValidationCallback = (_, _, _, policyErrors) => { errors = policyErrors; return true; },
            }, bounded.Token);
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Caddy refuses the handshake for a name it holds no certificate for (yet).
            return new Result("pending", null, null, "No certificate is served for this name yet; it is being obtained.");
        }

        if (ssl.RemoteCertificate is not { } remote) return new Result("pending", null, null, "No certificate is served for this name yet; it is being obtained.");
        using var certificate = new X509Certificate2(remote);
        var notAfter = new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero);
        var issuer = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: true);

        if (errors != SslPolicyErrors.None)
        {
            var why = errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) ? "the certificate is for another name"
                : errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors) ? "the certificate is not trusted (self-signed, expired or an unknown issuer)"
                : "the certificate was rejected";
            return new Result("invalid", notAfter, issuer, $"A browser would reject it: {why}.");
        }
        return notAfter - now < TimeSpan.FromDays(7)
            ? new Result("expiring", notAfter, issuer, "The certificate ends within 7 days and has not been renewed yet.")
            : new Result("issued", notAfter, issuer, null);
    }
}
