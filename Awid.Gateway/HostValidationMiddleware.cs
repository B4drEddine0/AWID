using Microsoft.Extensions.Options;
using Awid.Gateway.Tunnels;

namespace Awid.Gateway;

/// <summary>
/// Rejects requests whose <c>Host</c> authority does not match the gateway's configured public domain.
///
/// This is defense-in-depth: in production, Caddy already enforces the host pattern and only proxies
/// requests for <c>{PublicDomain}</c> and <c>*.{PublicDomain}</c>. This middleware catches any traffic
/// that bypasses Caddy and reaches the gateway directly with a foreign authority.
///
/// Only active when <c>Gateway:PublicScheme</c> is <c>https</c>, so development and test environments
/// (which use <c>http</c> and may send requests with IP-based hosts) are unaffected.
/// </summary>
public sealed class HostValidationMiddleware(RequestDelegate next, IOptions<GatewayOptions> options)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var opts = options.Value;

        // Extract the host label; Kestrel strips the port from Request.Host.Host.
        var host = context.Request.Host.Host;

        // Normalize fully-qualified DNS notation (trailing dot): "awid.dev." → "awid.dev"
        if (host.EndsWith('.'))
        {
            host = host[..^1];
        }

        // 1. IP-address-based host: Docker health checks, test clients, and direct-to-socket
        //    connections always use a numeric IP as the Host. In production, Caddy never forwards
        //    external requests with an IP host, so passing these through is safe.
        if (System.Net.IPAddress.TryParse(host, out _))
        {
            await next(context);
            return;
        }

        // 2. Exact match: the gateway's own domain (dashboard, API, distribution paths).
        if (host.Equals(opts.PublicDomain, StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        // 3. Single-label subdomain: a valid tunnel host (or a reserved-subdomain request that falls
        //    through to the gateway).
        if (Subdomains.TryExtract(host, opts.PublicDomain, out _))
        {
            await next(context);
            return;
        }

        // 4. Alternative apex domains (e.g. the sslip.io IP-embedding name in staging). Apex only;
        //    subdomains of AltDomains are not routed and must not be accepted here.
        if (opts.AltDomains.Any(d => host.Equals(d, StringComparison.OrdinalIgnoreCase)))
        {
            await next(context);
            return;
        }

        // 5. Unknown or malformed authority — 421 Misdirected Request.
        //    RFC 7540 §9.1.2: "An origin server MUST NOT provide a response ... for a request that
        //    is not intended for that server."
        context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
        context.Response.Headers.StrictTransportSecurity = "max-age=31536000";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(
            $"421 Misdirected Request: this server does not handle requests for '{context.Request.Host}'.\n");
    }
}
