namespace Awid.Gateway.ControlPlane;

/// <summary>The identity the Gateway vouches for: who is calling an <c>/api/deploy/*</c> or <c>/api/registry/*</c> endpoint.</summary>
public sealed record ApiCaller(Guid UserId, string Email, bool EmailVerified);

/// <summary>
/// Authenticates a caller of the endpoints that accept BOTH the dashboard session and a CLI access token. Extracted unchanged from <see cref="DeployProxy"/>
/// so the registry endpoints use exactly the same rules instead of a second copy of the security logic; the deploy proxy's tests pin this behavior.
///
/// An <c>Authorization</c> header, when present, GOVERNS: it must be exactly one <c>Bearer</c> credential in the access-token format and it must validate
/// (unknown, malformed, wrong secret, expired, revoked, or owned by a disabled user: 401). There is no fallback to the cookie, so a valid cookie does not
/// rescue an invalid token and a request never has two possible identities. The service secret and any other credential format are simply invalid here.
/// Without an <c>Authorization</c> header only the dashboard's cookie session is accepted, as before.
///
/// Only the endpoints that use this resolver accept bearer tokens: the default authentication scheme is unchanged, so account, session, password and
/// token-management endpoints remain cookie-only. Failed attempts are charged to the client address; a client over its budget gets 429 before any token is
/// looked up.
/// </summary>
public sealed class ApiCallerResolver(BearerFailureLimiter bearerFailures)
{
    /// <summary>The authenticated caller, or null after writing the failure response (401, or 429 for a client over its failure budget).</summary>
    public async Task<ApiCaller?> ResolveAsync(HttpContext context)
    {
        var header = context.Request.Headers.Authorization;
        if (header.Count == 0)
        {
            if (!(context.User.Identity?.IsAuthenticated ?? false))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return null;
            }

            return new ApiCaller(
                context.User.GetUserId(),
                context.User.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value ?? "",
                // Email and the verified flag are derived from the account record on every request during session validation
                // (see ControlPlaneSetup.WithAccountClaims); they are never taken from the client.
                context.User.HasClaim(c => c.Type == ControlPlaneSetup.EmailVerifiedClaim && c.Value == "true"));
        }

        var client = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (bearerFailures.IsBlocked(client))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = "60";
            return null;
        }

        string? secret = null;
        if (header.Count == 1 && header[0] is { } value && value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            secret = value["Bearer ".Length..].Trim();

        var accessToken = secret is { Length: > 0 }
            ? await context.RequestServices.GetRequiredService<Awid.ControlPlane.Services.AccessTokenService>().ValidateAsync(secret, context.RequestAborted)
            : null;
        if (accessToken is null)
        {
            bearerFailures.RecordFailure(client);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return null;
        }

        return new ApiCaller(accessToken.UserId, accessToken.User.Email, accessToken.User.EmailVerifiedAt.HasValue);
    }
}
