using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.ControlPlane;

/// <summary>
/// Lets the gateway operator take a DEPLOYMENT down, whoever owns it: <c>DELETE /api/operator/deployments/{idOrName}</c> with <c>Authorization: Bearer &lt;operator token&gt;</c>
/// (the same operator token as the tunnel and entitlement endpoints; without one configured the endpoint answers 404 as if it did not exist).
///
/// The Gateway authenticates the operator and passes the request to the Deploy API with the service token and the <see cref="OperatorHeader"/> marker. That route is not under
/// <c>/api/deploy</c>, so the user proxy (<see cref="DeployProxy"/>) can never forward a user's request to it, and the Deploy API refuses a request without the marker.
/// The Deploy API records the delete first (the deployment is no longer wanted, so nothing brings it back), asks the Runtime Manager to stop and remove it, and answers:
/// 200 <c>removed</c> (confirmed AND no longer reported), 202 <c>deleting</c> (not confirmed yet; it is retried, and a repeated call asks again), 502 <c>still_present</c>
/// (confirmed but still reported). The answer is passed on as it is. The action is audited for the OWNER of the deployment (<c>deploy.operator_removed</c>, with the outcome).
/// </summary>
public static class OperatorDeployEndpoints
{
    /// <summary>The marker header the Deploy API requires on its operator route (it must match <c>DeployEndpoints.OperatorHeader</c>).</summary>
    public const string OperatorHeader = "X-Awid-Operator";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public static void MapOperatorDeployApi(this WebApplication app) =>
        app.MapDelete("/api/operator/deployments/{idOrName}", TakedownAsync)
            .RequireRateLimiting(GatewayApplication.SensitivePolicy);

    private static async Task<IResult> TakedownAsync(
        string idOrName,
        HttpContext context,
        IOptions<GatewayOptions> options,
        IHttpClientFactory httpClientFactory,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        var opts = options.Value;
        if (OperatorBetaEndpoints.AuthOperator(context, opts, loggers) is { } reject) return reject;

        var logger = loggers.CreateLogger(typeof(OperatorDeployEndpoints).FullName!);

        // The integration must be on, as for the user proxy: otherwise there is nothing to take down through.
        if (string.IsNullOrEmpty(opts.GatewayDeployServiceTokenSha256) || string.IsNullOrEmpty(opts.DeployApiUrl) || string.IsNullOrEmpty(opts.GatewayDeployServiceSecret))
            return Results.NotFound();

        // Ids are 32 hex digits and names are DNS labels: nothing else is ever put in the path of the upstream request.
        if (idOrName.Length is < 1 or > 64 || !idOrName.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            return Results.Problem("Give a deployment id or a deployment name (lower-case letters, digits and '-').", statusCode: 400, title: "Invalid deployment");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        using var upstream = new HttpRequestMessage(HttpMethod.Delete, $"{opts.DeployApiUrl.TrimEnd('/')}/api/operator/deployments/{idOrName}");
        upstream.Headers.Authorization = new AuthenticationHeaderValue("Bearer", opts.GatewayDeployServiceSecret);
        upstream.Headers.Add(OperatorHeader, "takedown");

        HttpStatusCode status;
        string body;
        try
        {
            using var response = await httpClientFactory.CreateClient("deploy-proxy").SendAsync(upstream, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            status = response.StatusCode;
            if ((int)status is >= 300 and < 400)
            {
                logger.LogWarning("Operator takedown: the Deploy API answered {Status} (a redirect); check Gateway:DeployApiUrl", (int)status);
                return Results.StatusCode(StatusCodes.Status502BadGateway);
            }

            body = await response.Content.ReadAsStringAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The takedown WAS sent. The Deploy API carries on (and its retry loop finishes the delete), so this is not a failure: say what is known.
            logger.LogWarning("Operator takedown of {Target}: the Deploy API did not answer in time; the takedown may still complete.", idOrName);
            return Results.Json(new { title = "No answer in time", status = 504, detail = "The request was sent; the Deploy API did not answer in time. Repeat it to check: it is safe.", outcome = "unknown" }, statusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Operator takedown of {Target}: the Deploy API could not be reached.", idOrName);
            return Results.Json(new { title = "The Deploy API could not be reached", status = 503, detail = "Nothing was done. Try again." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        // 200 / 202 / 502 carry what happened to a deployment that exists: audit it for its owner. (404, 400, 403 and 409 did nothing.)
        string? owner = null, name = null, outcome = null;
        Guid ownerId = default;
        if (status is HttpStatusCode.OK or HttpStatusCode.Accepted or HttpStatusCode.BadGateway)
        {
            try
            {
                using var json = JsonDocument.Parse(body);
                owner = json.RootElement.TryGetProperty("userId", out var u) ? u.GetString() : null;
                name = json.RootElement.TryGetProperty("name", out var n) ? n.GetString() : null;
                outcome = json.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;
            }
            catch (JsonException) { /* not the Deploy API's answer: nothing to audit */ }
        }

        logger.LogWarning("Operator takedown of {Target}: the Deploy API answered {Status}{Detail}.", idOrName, (int)status,
            outcome is null ? "" : $" ({outcome}, deployment {name}, user {owner})");

        if (outcome is not null && Guid.TryParse(owner, out ownerId))
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var audit = context.RequestServices.GetRequiredService<Awid.ControlPlane.Services.AuditLog>();
                var db = context.RequestServices.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
                audit.Record(Awid.ControlPlane.Services.AuditTypes.DeployOperatorRemoved, ownerId, context.Connection.RemoteIpAddress?.ToString(), $"{name} {outcome}");
                await db.SaveChangesAsync(deadline.Token);
            }
            catch (Exception ex)
            {
                // The takedown has happened (or is under way); a failed audit write must not turn that into an error for the operator.
                logger.LogWarning(ex, "Operator takedown: could not record the audit event for user {UserId}.", ownerId);
            }
        }

        return Results.Content(body, "application/json", statusCode: (int)status);
    }
}
