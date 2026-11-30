using System.Net.Http.Headers;
using System.Text.Json;
using Awid.ControlPlane.Data;
using Awid.Gateway.ControlPlane;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.Admin;

/// <summary>The administrator behind the current request (set by <see cref="AdminAccess.FilterAsync"/>).</summary>
public sealed record AdminCaller(Guid UserId, string Email, string? IpAddress);

/// <summary>
/// Authorization of every <c>/api/admin</c> endpoint, on the SERVER (the dashboard only hides the link). A request passes only when ALL hold:
/// <list type="number">
///   <item>administrators are configured (<c>Gateway:Admin:UserIds</c>); otherwise every admin endpoint is 404, as if it did not exist;</item>
///   <item>it comes with the dashboard's session cookie - never a CLI access token (a request with an Authorization header is refused): a leaked CLI token can never administer;</item>
///   <item>the signed-in user is listed as an administrator (otherwise 404: a non-administrator cannot even tell the endpoints exist);</item>
///   <item>the administrator's email address is verified (the session itself is only valid for an account that is not disabled);</item>
///   <item>a state-changing request carries the CSRF header (the group's filter) and stays within the sensitive rate limit.</item>
/// </list>
/// </summary>
public static class AdminAccess
{
    public const string CallerKey = "awid.admin";

    public static async ValueTask<object?> FilterAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var options = http.RequestServices.GetRequiredService<IOptions<GatewayOptions>>().Value;
        if (options.Admin.ParsedUserIds().Count == 0) return Results.NotFound();

        if (http.Request.Headers.ContainsKey("Authorization")) return Results.NotFound();   // tokens never administer
        if (!(http.User.Identity?.IsAuthenticated ?? false)) return Results.NotFound();

        var userId = http.User.GetUserId();
        if (!options.Admin.IsAdmin(userId))
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Awid.Gateway.Admin")
                .LogWarning("A non-administrator ({UserId}) called {Method} {Path}.", userId, http.Request.Method, http.Request.Path);
            return Results.NotFound();
        }

        if (!http.User.HasClaim(c => c.Type == ControlPlaneSetup.EmailVerifiedClaim && c.Value == "true"))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Verify your email address to use the administration dashboard.");

        http.Items[CallerKey] = new AdminCaller(userId, http.User.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value ?? "", http.Connection.RemoteIpAddress?.ToString());
        return await next(context);
    }

    public static AdminCaller Caller(this HttpContext http) => (AdminCaller)http.Items[CallerKey]!;
}

/// <summary>Writes the administrators' audit trail (<see cref="AdminAuditEvent"/>) into the current unit of work, so it commits together with the change it describes.</summary>
public sealed class AdminAudit(AwidDbContext db, TimeProvider clock)
{
    public void Record(AdminCaller admin, string action, string targetType, string targetId, string? changes, string? reason, string outcome = "succeeded") =>
        db.AdminAuditEvents.Add(new AdminAuditEvent
        {
            AdminUserId = admin.UserId,
            AdminEmail = admin.Email.Length > 254 ? admin.Email[..254] : admin.Email,
            Action = action,
            TargetType = targetType,
            TargetId = targetId.Length > 64 ? targetId[..64] : targetId,
            Changes = changes is { Length: > 1024 } ? changes[..1024] : changes,
            Reason = reason is { Length: > 500 } ? reason[..500] : reason,
            Outcome = outcome,
            IpAddress = admin.IpAddress,
            CreatedAt = clock.GetUtcNow(),
        });
}

/// <summary>An answer of the Deploy API to an administrator's request: the status and the JSON body (or null when it could not be reached).</summary>
public sealed record DeployAdminAnswer(int Status, JsonElement? Body, string? Problem)
{
    public bool Ok => Status is >= 200 and < 300;
}

/// <summary>
/// Calls the Deploy API's administrator routes (<c>/api/operator/admin/*</c>, and the operator takedown) with the service secret and the marker header. Never forwards anything the
/// browser sent; the only identity passed is the administrator's id (for the Deploy API's logs).
/// </summary>
public sealed class DeployAdminClient(IHttpClientFactory httpClients, IOptions<GatewayOptions> options, ILogger<DeployAdminClient> logger)
{
    public bool Configured => !string.IsNullOrEmpty(options.Value.DeployApiUrl) && !string.IsNullOrEmpty(options.Value.GatewayDeployServiceSecret);

    public Task<DeployAdminAnswer> GetAsync(string path, AdminCaller admin, CancellationToken ct) => SendAsync(HttpMethod.Get, path, admin, TimeSpan.FromSeconds(30), "admin", ct);

    public Task<DeployAdminAnswer> PostAsync(string path, AdminCaller admin, CancellationToken ct) => SendAsync(HttpMethod.Post, path, admin, options.Value.DeployUpdateTimeout, "admin", ct);

    /// <summary>The permanent delete (the operator takedown route of the Deploy API).</summary>
    public Task<DeployAdminAnswer> DeleteAsync(string deploymentId, AdminCaller admin, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, $"/api/operator/deployments/{deploymentId}", admin, TimeSpan.FromSeconds(60), "takedown", ct, absolute: true);

    private async Task<DeployAdminAnswer> SendAsync(HttpMethod method, string path, AdminCaller admin, TimeSpan timeout, string marker, CancellationToken ct, bool absolute = false)
    {
        if (!Configured) return new DeployAdminAnswer(503, null, "AWID Deploy is not configured on this Gateway.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        using var request = new HttpRequestMessage(method, $"{options.Value.DeployApiUrl!.TrimEnd('/')}{(absolute ? path : "/api/operator/admin" + path)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.GatewayDeployServiceSecret);
        request.Headers.Add(OperatorDeployEndpoints.OperatorHeader, marker);
        request.Headers.Add("X-Awid-Admin-Id", admin.UserId.ToString("D"));
        try
        {
            using var response = await httpClients.CreateClient("deploy-proxy").SendAsync(request, deadline.Token);
            var text = await response.Content.ReadAsStringAsync(deadline.Token);
            JsonElement? body = null;
            if (text.Length > 0)
            {
                try { body = JsonDocument.Parse(text).RootElement.Clone(); } catch (JsonException) { }
            }
            var problem = response.IsSuccessStatusCode ? null
                : body is { ValueKind: JsonValueKind.Object } b && b.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()
                : $"The Deploy API answered {(int)response.StatusCode}.";
            return new DeployAdminAnswer((int)response.StatusCode, body, problem);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Deploy API admin request {Method} {Path} timed out.", method, path);
            return new DeployAdminAnswer(504, null, "The Deploy API did not answer in time; the action may still complete. Look at the deployment again in a moment.");
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Deploy API admin request {Method} {Path} could not be sent.", method, path);
            return new DeployAdminAnswer(503, null, "The Deploy API could not be reached; nothing was done.");
        }
    }
}
