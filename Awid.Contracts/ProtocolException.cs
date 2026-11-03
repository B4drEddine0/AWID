namespace Awid.Contracts;

public static class ProtocolErrorCodes
{
    public const string InvalidMessage = "invalid_message";
    public const string MessageTooLarge = "message_too_large";
    public const string UnexpectedMessage = "unexpected_message";
    public const string FlowControlViolation = "flow_control_violation";
    public const string NotRegistered = "not_registered";
    public const string RegistrationTimeout = "registration_timeout";
    public const string UnsupportedProtocolVersion = "unsupported_protocol_version";
    public const string Unauthorized = "unauthorized";
    public const string InvalidSubdomain = "invalid_subdomain";
    public const string SubdomainUnavailable = "subdomain_unavailable";
    public const string TunnelLimitReached = "tunnel_limit_reached";

    /// <summary>The registration asked for something only an authenticated client may have, such as a chosen subdomain.</summary>
    public const string LoginRequired = "login_required";

    /// <summary>Too many temporary (anonymous) tunnels were started from this network recently.</summary>
    public const string RateLimited = "rate_limited";

    /// <summary>The per-network or gateway-wide limit of concurrent temporary (anonymous) tunnels is reached.</summary>
    public const string AnonymousLimitReached = "anonymous_limit_reached";

    /// <summary>Temporary (anonymous) tunnels are not available to this client.</summary>
    public const string AnonymousNotAllowed = "anonymous_not_allowed";

    /// <summary>
    /// Sent as an <c>error</c> message just before the gateway closes a registered tunnel that reached its maximum
    /// lifetime. The client should stop rather than reconnect.
    /// </summary>
    public const string TunnelExpired = "tunnel_expired";

    /// <summary>Sent before the gateway operator closes a tunnel. The client should stop rather than reconnect.</summary>
    public const string TunnelTerminated = "tunnel_terminated";
}

/// <summary>The peer violated the tunnel protocol. The connection should be closed.</summary>
public sealed class ProtocolException(string code, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public string Code { get; } = code;
}
