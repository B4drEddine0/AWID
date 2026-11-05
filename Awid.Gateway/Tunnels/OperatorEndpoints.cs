using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Awid.Contracts;

namespace Awid.Gateway.Tunnels;

/// <summary>
/// Lets the gateway operator stop an abusive tunnel by its subdomain, whoever owns it:
/// <c>DELETE /api/operator/tunnels/{subdomain}[?block=true]</c> with <c>Authorization: Bearer &lt;operator token&gt;</c>.
/// The token is configured only as a SHA-256 digest (<see cref="GatewayOptions.OperatorTokenSha256"/>); without one
/// the endpoint answers 404 as if it did not exist. <c>block=true</c> also refuses further anonymous tunnels from
/// the same client network until the gateway restarts.
/// </summary>
public static class OperatorEndpoints
{
    public static bool IsValidDigest(string hex) =>
        hex.Length == SHA256.HashSizeInBytes * 2 && hex.All(Uri.IsHexDigit);

    public static async Task<IResult> StopTunnelAsync(
        string subdomain,
        bool? block,
        HttpContext context,
        TunnelRegistry registry,
        AnonymousTunnelPolicy anonymousPolicy,
        IOptions<GatewayOptions> options,
        ILoggerFactory loggers)
    {
        var configured = options.Value.OperatorTokenSha256;
        if (string.IsNullOrEmpty(configured))
        {
            return Results.NotFound();
        }

        var logger = loggers.CreateLogger(typeof(OperatorEndpoints).FullName!);
        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : "";
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        if (token.Length == 0 || !CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(configured)))
        {
            // Never log the presented value; the address is enough to spot guessing.
            logger.LogWarning("Rejected operator request from {RemoteIp}: missing or wrong operator token", context.Connection.RemoteIpAddress);
            return Results.Unauthorized();
        }

        if (!registry.TryGet(subdomain.ToLowerInvariant(), out var session))
        {
            return Results.NotFound();
        }

        if (block == true && session.Principal.AnonymousSource is { } source)
        {
            anonymousPolicy.Block(source);
            logger.LogWarning("Operator blocked anonymous tunnels from {Source}", source);
        }

        logger.LogWarning("Operator stopped tunnel {Subdomain} ({TunnelId}, user {UserId})", session.Subdomain, session.TunnelId, session.UserId);
        // Unregister before answering: terminating only starts the disconnect (the client has up to 5 s to close),
        // and the connection handler removes the session later, on its own task. An anonymous name is quarantined
        // first, so it is never free for an explicit claim in between; the handler's own cleanup then repeats both.
        if (session.Principal.IsAnonymous)
        {
            anonymousPolicy.Released(session.Subdomain);
        }

        registry.Remove(session);
        await session.TerminateAsync(ProtocolErrorCodes.TunnelTerminated, "This tunnel was stopped by the gateway operator.");
        return Results.NoContent();
    }
}
