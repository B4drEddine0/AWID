using Microsoft.Extensions.Options;

namespace Awid.Gateway.Tunnels;

/// <summary>Responses the gateway itself produces for visitors when a tunnelled request cannot be completed.</summary>
public static class GatewayErrors
{
    public const string ErrorHeader = "X-Awid-Error";

    public static async Task WriteAsync(HttpContext context, int statusCode, string code, string message)
    {
        if (context.Response.HasStarted)
        {
            // Headers already went out; the only honest signal left is to abort the connection.
            context.Abort();
            return;
        }

        context.Response.Clear();
        context.Response.StatusCode = statusCode;
        context.Response.Headers[ErrorHeader] = code;
        context.Response.Headers.CacheControl = "no-store";

        // Tunnel error responses bypass the security-header middleware (which runs after TunnelRoutingMiddleware).
        // Add HSTS explicitly so browsers do not fall back to HTTP after encountering a 404 or 429 on a tunnel.
        var opts = context.RequestServices.GetService<IOptions<GatewayOptions>>()?.Value;
        if (opts?.PublicScheme == "https")
        {
            context.Response.Headers.StrictTransportSecurity = "max-age=31536000";
        }

        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync($"AWID: {message}\n");
    }
}
