using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>
/// Endpoint filter that validates the <c>Authorization: Bearer</c> token sent by the Gateway.
/// Returns 401 if the token is missing or wrong. Returns 404 if the Deploy API is not configured
/// to accept Gateway requests (i.e., <see cref="DeployOptions.GatewayDeployServiceTokenSha256"/>
/// is empty).
/// </summary>
public sealed class GatewayTokenAuthFilter(IOptions<DeployOptions> options) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var expectedHash = options.Value.GatewayDeployServiceTokenSha256;

        if (string.IsNullOrEmpty(expectedHash))
            return Results.NotFound();

        var http = context.HttpContext;

        if (!http.Request.Headers.TryGetValue("Authorization", out var authHeader)
            || authHeader.ToString() is not { } auth
            || !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Unauthorized();
        }

        var presented = auth["Bearer ".Length..].Trim();
        var presentedHash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(presented))).ToLowerInvariant();

        if (!CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(presentedHash),
            System.Text.Encoding.UTF8.GetBytes(expectedHash.ToLowerInvariant())))
        {
            return Results.Unauthorized();
        }

        return await next(context);
    }
}
