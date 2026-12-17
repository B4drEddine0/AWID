using Awid.Gateway.ControlPlane;
using Awid.ControlPlane.Registry;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.Registry;

/// <summary>
/// <c>/api/registry/*</c>: the registry credential API used by the CLI (<c>awid deploy push</c>) and, read-only, by the dashboard.
///
/// <list type="bullet">
///   <item>Answers 404 for everything while <c>Gateway:Registry:Enabled</c> is off, as if the feature did not exist.</item>
///   <item>Authentication is <see cref="ApiCallerResolver"/>: a CLI access token (the header governs) or the dashboard cookie, exactly as at the deploy proxy. Mutations need the
///   <c>X-Awid-Csrf</c> header, as everywhere else.</item>
///   <item>Every response is <c>Cache-Control: no-store</c>. The password appears in exactly one place, the body of one 201.</item>
///   <item>The namespace of a credential is the AUTHENTICATED user's id. Nothing in a request body or query string can name another.</item>
///   <item>Problem responses carry a stable machine-readable <c>code</c>; the 5xx bodies are generic (no Azure text, ever).</item>
/// </list>
/// </summary>
public static class RegistryEndpoints
{
    private const string CallerKey = "awid.registry.caller";

    public static void MapRegistryApi(this WebApplication app)
    {
        var registry = app.MapGroup("/api/registry").AddEndpointFilter(AuthenticateAsync);
        registry.MapGet("", GetStatusAsync);
        registry.MapPost("/credentials", IssueAsync).RequireRateLimiting(GatewayApplication.SensitivePolicy);
        registry.MapDelete("/credentials/{id:guid}", RevokeByIdAsync);
        registry.MapDelete("/credentials/current", RevokeCurrentAsync);
    }

    /// <summary>404 when off, no-store, authentication (401/429), then the CSRF header on mutations (403).</summary>
    private static async ValueTask<object?> AuthenticateAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!http.RequestServices.GetRequiredService<IOptions<GatewayOptions>>().Value.Registry.Enabled)
            return Results.NotFound();

        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";

        var caller = await http.RequestServices.GetRequiredService<ApiCallerResolver>().ResolveAsync(http);
        if (caller is null) return Results.StatusCode(http.Response.StatusCode);   // 401 or 429, already prepared by the resolver

        var request = http.Request;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)
            && !request.Headers.ContainsKey(ApiEndpoints.CsrfHeader) && !request.Headers.ContainsKey(ApiEndpoints.LegacyCsrfHeader))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: $"Missing {ApiEndpoints.CsrfHeader} header.", extensions: Code("CSRF_HEADER_REQUIRED"));

        http.Items[CallerKey] = caller;
        return await next(context);
    }

    private static ApiCaller Caller(HttpContext http) => (ApiCaller)http.Items[CallerKey]!;

    private static string? Ip(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();

    private static Dictionary<string, object?> Code(string code, Dictionary<string, object?>? more = null)
    {
        var extensions = new Dictionary<string, object?> { ["code"] = code };
        if (more is not null) foreach (var (key, value) in more) extensions[key] = value;
        return extensions;
    }

    private static int Seconds(TimeSpan span) => (int)Math.Max(1, Math.Ceiling(span.TotalSeconds));

    private static IResult Problem(HttpContext http, int status, string title, string code, TimeSpan? retryAfter = null, Dictionary<string, object?>? more = null)
    {
        if (retryAfter is { } wait) http.Response.Headers.RetryAfter = Seconds(wait).ToString();
        return Results.Problem(statusCode: status, title: title, extensions: Code(code, more));
    }

    // ---- GET /api/registry ------------------------------------------------------------------------------------------------------

    private static async Task<IResult> GetStatusAsync(HttpContext http, RegistryCredentialService service, CancellationToken cancellationToken)
    {
        var view = await service.GetStatusAsync(Caller(http), cancellationToken);
        return Results.Ok(new
        {
            registry = view.Registry,
            @namespace = view.Namespace,
            credentialLifetimeMinutes = view.CredentialLifetimeMinutes,
            access = view.Access,
            paused = view.Paused,
            activeCredential = view.ActiveCredential is { } active
                ? new { credentialId = active.CredentialId, state = active.State, createdAt = active.CreatedAt, expiresAt = active.ExpiresAt }
                : null,
            issuance = new { limitPerHour = view.LimitPerHour, usedLastHour = view.UsedLastHour },
        });
    }

    // ---- POST /api/registry/credentials -----------------------------------------------------------------------------------------

    private static async Task<IResult> IssueAsync(HttpContext http, RegistryCredentialService service, CancellationToken cancellationToken)
    {
        // No request body is read: who the credential is for and what it may touch come only from the authenticated caller.
        var caller = Caller(http);
        var result = await service.IssueAsync(caller, Ip(http), cancellationToken);
        switch (result.Status)
        {
            case RegistryIssueStatus.Issued:
            {
                var credential = result.Credential!;
                return Results.Json(new
                {
                    credentialId = result.Row!.Id,
                    registry = http.RequestServices.GetRequiredService<IOptions<GatewayOptions>>().Value.Registry.UserFacingHost,
                    username = credential.Username,
                    password = credential.Password,
                    expiresAt = credential.ExpiresAt,
                    repositoryPrefix = service.RepositoryPrefix(caller.UserId),
                }, statusCode: StatusCodes.Status201Created);
            }

            case RegistryIssueStatus.EmailNotVerified:
                return Problem(http, StatusCodes.Status403Forbidden, "Please verify your email address before pushing images.", "EMAIL_NOT_VERIFIED");

            case RegistryIssueStatus.AccessRequired:
                return Problem(http, StatusCodes.Status403Forbidden, "AWID Deploy needs an active Starter, Pro or Business subscription. Choose a plan in the dashboard (Plans and billing).", "DEPLOY_ACCESS_REQUIRED");

            case RegistryIssueStatus.ActiveCredential:
            {
                var row = result.Row!;
                return Problem(http, StatusCodes.Status409Conflict,
                    "A registry credential is already active. Wait for it to expire or revoke it first.", "REGISTRY_CREDENTIAL_ACTIVE", result.RetryAfter,
                    new Dictionary<string, object?>
                    {
                        ["credentialId"] = row.Id,
                        ["createdAt"] = row.RequestedAt,
                        ["expiresAt"] = row.ExpiresAt,
                        ["retryAfterSeconds"] = Seconds(result.RetryAfter ?? TimeSpan.Zero),
                    });
            }

            case RegistryIssueStatus.RateLimited:
                return Problem(http, StatusCodes.Status429TooManyRequests, "Too many registry credentials were requested. Try again later.", "REGISTRY_RATE_LIMITED", result.RetryAfter,
                    new Dictionary<string, object?> { ["retryAfterSeconds"] = Seconds(result.RetryAfter ?? TimeSpan.Zero) });

            case RegistryIssueStatus.Paused:
                return Problem(http, StatusCodes.Status503ServiceUnavailable, "Registry access is temporarily paused. Try again later.", "REGISTRY_PAUSED", result.RetryAfter);

            case RegistryIssueStatus.AtCapacity:
                return Problem(http, StatusCodes.Status503ServiceUnavailable, "The registry is busy. Try again in a minute.", "REGISTRY_CAPACITY", result.RetryAfter);

            case RegistryIssueStatus.Unavailable:
                return Problem(http, StatusCodes.Status503ServiceUnavailable, "The registry is temporarily unavailable. Try again shortly.", "REGISTRY_UNAVAILABLE", result.RetryAfter);

            case RegistryIssueStatus.ClientGone:
                // nginx-style "client closed request": nobody is listening, and nothing secret was written.
                return Results.StatusCode(499);

            default:
                return Problem(http, StatusCodes.Status502BadGateway, "The registry could not issue a credential.", "REGISTRY_ERROR");
        }
    }

    // ---- DELETE /api/registry/credentials/... -----------------------------------------------------------------------------------

    private static Task<IResult> RevokeByIdAsync(Guid id, HttpContext http, RegistryCredentialService service, CancellationToken cancellationToken) =>
        RevokeAsync(id, http, service, cancellationToken);

    private static Task<IResult> RevokeCurrentAsync(HttpContext http, RegistryCredentialService service, CancellationToken cancellationToken) =>
        RevokeAsync(null, http, service, cancellationToken);

    private static async Task<IResult> RevokeAsync(Guid? id, HttpContext http, RegistryCredentialService service, CancellationToken cancellationToken)
    {
        var result = await service.RevokeAsync(Caller(http), id, Ip(http), cancellationToken);
        return result.Outcome == RegistryRevokeOutcome.NotFound
            ? Problem(http, StatusCodes.Status404NotFound, "No such registry credential.", "REGISTRY_CREDENTIAL_NOT_FOUND")
            : Results.NoContent();
    }
}
