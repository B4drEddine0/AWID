using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.ControlPlane;

/// <summary>
/// Minimal API endpoint filter that authenticates service-to-service calls on the
/// <c>/api/internal/*</c> routes using a bearer token compared against
/// <see cref="GatewayOptions.DeployServiceTokenSha256"/> (constant-time SHA-256).
/// When <c>DeployServiceTokenSha256</c> is not configured, the endpoint returns 404 as if
/// it does not exist — the internal API is disabled by default.
/// Never logs the presented token value.
/// </summary>
public sealed class ServiceTokenAuthFilter(IOptions<GatewayOptions> options, ILoggerFactory loggers)
    : IEndpointFilter
{
    private readonly ILogger _log = loggers.CreateLogger(typeof(ServiceTokenAuthFilter).FullName!);

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var configured = options.Value.DeployServiceTokenSha256;
        if (string.IsNullOrEmpty(configured))
        {
            // Not configured — behave as if the endpoint does not exist.
            return Results.NotFound();
        }

        var header = context.HttpContext.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header["Bearer ".Length..].Trim()
            : "";

        if (token.Length == 0)
        {
            _log.LogWarning("Internal API: missing Authorization header from {RemoteIp}", context.HttpContext.Connection.RemoteIpAddress);
            return Results.Unauthorized();
        }

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        if (!CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(configured)))
        {
            _log.LogWarning("Internal API: rejected invalid service token from {RemoteIp}", context.HttpContext.Connection.RemoteIpAddress);
            return Results.Unauthorized();
        }

        return await next(context);
    }
}
