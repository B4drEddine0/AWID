using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.ControlPlane;

/// <summary>
/// Reverse-proxy middleware for <c>/api/deploy/*</c> requests.
///
/// Security model:
/// <list type="bullet">
///   <item>Requires an authenticated caller: a CLI access token (<c>Authorization: Bearer</c>, which then governs) or the dashboard session (cookie). Returns 401 otherwise; failed token attempts are throttled per client address (429).</item>
///   <item>Requires the <c>X-Awid-Csrf</c> header on mutation methods (POST, PUT, DELETE, PATCH). Returns 403 if missing.</item>
///   <item>Strips ALL incoming <c>X-Awid-*</c> headers before forwarding — prevents header injection from the browser.</item>
///   <item>Injects trusted identity headers: <c>X-Awid-User-Id</c>, <c>X-Awid-Email</c>, <c>X-Awid-Email-Verified</c> from the validated session or token record.</item>
///   <item>Adds <c>Authorization: Bearer &lt;raw gateway-deploy service secret&gt;</c> (the raw secret, not the hash).</item>
/// </list>
///
/// Only active when <c>Gateway:GatewayDeployServiceTokenSha256</c> is configured.
/// When unconfigured, the middleware passes through (the SPA fallback or 404 handles it).
/// </summary>
public sealed class DeployProxy(
    IOptions<GatewayOptions> options,
    IHttpClientFactory httpClientFactory,
    DeployRateLimiter deployRateLimiter,
    ApiCallerResolver callers,
    ILoggerFactory loggers) : IMiddleware
{
    private const string PathPrefix = "/api/deploy";
    private const string DeploymentCreationPath = "/api/deploy/deployments";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SourceUploadTimeout = TimeSpan.FromMinutes(10);
    private const long MaxSourceBytes = 51L * 1024 * 1024;   // the Deploy API's own limit (Deploy:MaxSourceBytes) says it in words
    private static readonly TimeSpan StreamingTimeout = TimeSpan.FromMinutes(30);
    private readonly ILogger _log = loggers.CreateLogger(typeof(DeployProxy).FullName!);

    /// <summary>The only incoming request headers passed on to the Deploy API (see the allowlist comment where they are copied).</summary>
    private static readonly string[] ForwardedRequestHeaders = ["Accept", "Accept-Language"];

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var opts = options.Value;

        // Only handle /api/deploy/* paths.
        if (!context.Request.Path.StartsWithSegments(PathPrefix))
        {
            await next(context);
            return;
        }

        // Not configured — act as if the proxy does not exist (pass through to 404).
        if (string.IsNullOrEmpty(opts.GatewayDeployServiceTokenSha256) || string.IsNullOrEmpty(opts.DeployApiUrl))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // Who is calling: a CLI access token (Authorization: Bearer) or the dashboard's cookie session. Nothing else.
        var caller = await callers.ResolveAsync(context);
        if (caller is null) return;   // the response (401 or 429) has been written

        // CSRF check on mutation methods.
        var method = context.Request.Method;
        var isMutation = !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method);
        if (isMutation)
        {
            if (!context.Request.Headers.ContainsKey(ApiEndpoints.CsrfHeader)
                && !context.Request.Headers.ContainsKey(ApiEndpoints.LegacyCsrfHeader))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
        }

        // Email-verified gate: mutations require a verified email address.
        // The Deploy API enforces this too, but we enforce it here to avoid forwarding unnecessary requests.
        if (isMutation && !caller.EmailVerified)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/problem+json";
            await context.Response.WriteAsJsonAsync(new
            {
                title = "Please verify your email address before deploying.",
                status = 403,
                extensions = new { code = "EMAIL_NOT_VERIFIED" },
            }, context.RequestAborted);
            return;
        }

        // Rate limit: prevent rapid container creation (POST /api/deploy/deployments) and rapid updates (PUT /api/deploy/deployments/{id}), each with its own per-user budget.
        // After the CSRF, authentication and email checks, so that a request that would be refused anyway costs the user nothing; before anything is forwarded.
        var isRestart = HttpMethods.IsPost(method) && IsRestartPath(context.Request.Path);
        var lifecycleAction = HttpMethods.IsPost(method) ? LifecycleAction(context.Request.Path) : null;   // "stop" or "start"
        var isEnvironmentChange = HttpMethods.IsPost(method) && IsEnvironmentPath(context.Request.Path);
        // A change of address, of the build variables, or a build: the same per-user budget as an update, but it is answered at once (the timeout, the audit and the wording of an update are not its own).
        var isOtherChange = OtherChange(method, context.Request.Path);
        var isSourceUpload = HttpMethods.IsPut(method) && SubresourceOf(context.Request.Path) is ["source"];
        var isUpdate = (HttpMethods.IsPut(method) && IsDeploymentItemPath(context.Request.Path)) || isRestart || isEnvironmentChange;   // a restart and an environment save replace the container too: the same budget, wait and answers
        if (HttpMethods.IsPost(method)
            && context.Request.Path.Equals(DeploymentCreationPath, StringComparison.OrdinalIgnoreCase))
        {
            // The administrators' switch: while new deployments are paused, a creation is refused here (existing deployments are not affected).
            if (!await context.RequestServices.GetRequiredService<Admin.PlatformSettings>().GetBoolAsync(Admin.PlatformSettings.DeployCreationOpen, context.RequestAborted))
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                context.Response.Headers.RetryAfter = "600";
                await context.Response.WriteAsJsonAsync(new { title = "New deployments are paused", status = 503, detail = "The platform is not accepting new deployments right now. Your existing deployments are not affected. Try again later." },
                    options: null, contentType: "application/problem+json", context.RequestAborted);
                return;
            }

            var rateLimitUserId = caller.UserId;
            using var lease = deployRateLimiter.TryAcquireForCreate(rateLimitUserId);
            if (!lease.IsAcquired)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers.RetryAfter = "60";
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync("Deployment creation rate limit exceeded. Try again in a minute.", context.RequestAborted);
                return;
            }
        }
        else if (IsDomainChangeRequest(method, context.Request.Path))   // a custom-domain change or DNS check: its own per-user budget
        {
            using var lease = deployRateLimiter.TryAcquireForDomain(caller.UserId);
            if (!lease.IsAcquired)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers.RetryAfter = "60";
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync("Too many domain changes or checks. Try again in a minute.", context.RequestAborted);
                return;
            }
        }
        else if (isUpdate || isOtherChange || isSourceUpload || lifecycleAction == "start")   // a start uses resources like an update: the same per-user budget (a stop is never throttled: stopping must always work)
        {
            using var lease = deployRateLimiter.TryAcquireForUpdate(caller.UserId);
            if (!lease.IsAcquired)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers.RetryAfter = "60";
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync("Deployment update rate limit exceeded. Try again in a minute.", context.RequestAborted);
                return;
            }
        }

        // Identity comes from the validated server-side record (session or access token), never from the client. It is re-read on every request.
        var userId = caller.UserId.ToString();
        var email = caller.Email;
        if (email.Any(char.IsControl))
        {
            email = ""; // never let control characters (CR/LF) reach an outbound header
        }
        var emailVerified = caller.EmailVerified;

        // The raw service token (Gateway:GatewayDeployServiceSecret). Startup validation requires it whenever the integration is enabled, so this is a safety net only.
        var rawSecret = opts.GatewayDeployServiceSecret;

        if (string.IsNullOrEmpty(rawSecret))
        {
            _log.LogError("Gateway:GatewayDeployServiceSecret is not configured; cannot proxy to Deploy API");
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.RetryAfter = "60";
            return;
        }

        // Detect streaming (SSE / log tails) by content-type hint or Accept: text/event-stream.
        var isStreaming = context.Request.Headers.Accept.ToString().Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);
        var isCreate = HttpMethods.IsPost(method) && context.Request.Path.Equals(DeploymentCreationPath, StringComparison.OrdinalIgnoreCase);
        var timeout = isSourceUpload ? SourceUploadTimeout : TimeoutFor(isStreaming, isUpdate || isOtherChange || lifecycleAction is not null, opts, isCreate);

        // Build the upstream request.
        var upstreamPath = context.Request.Path.ToString();
        var upstreamQuery = context.Request.QueryString.Value ?? "";
        var upstreamUrl = $"{opts.DeployApiUrl.TrimEnd('/')}{upstreamPath}{upstreamQuery}";

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        cts.CancelAfter(timeout);

        var upstream = new HttpRequestMessage
        {
            Method = new HttpMethod(method),
            RequestUri = new Uri(upstreamUrl),
        };

        // Forward ONLY the headers the Deploy API needs (an allowlist). Everything else the client sent is dropped: Cookie and Authorization (the user's credentials must
        // never leave the gateway), X-Awid-* (forged identity), X-Forwarded-*/Forwarded and CDN or proxy headers (not the Deploy API's business), Host, hop-by-hop headers.
        // Content-Type and Content-Length are set on the body below.
        foreach (var name in ForwardedRequestHeaders)
        {
            if (context.Request.Headers.TryGetValue(name, out var values))
                upstream.Headers.TryAddWithoutValidation(name, (IEnumerable<string>)values);
        }

        // Add trusted identity headers (injected by Gateway after stripping client-supplied ones).
        upstream.Headers.Add("X-Awid-User-Id", userId);
        upstream.Headers.Add("X-Awid-Email", email);
        upstream.Headers.Add("X-Awid-Email-Verified", emailVerified ? "true" : "false");
        // Service token: Gateway authenticates to the Deploy API.
        upstream.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawSecret);

        // Forward the request body (cap at 1 MB to prevent large payloads reaching the Deploy API).
        // The source of an app (awid deploy push --save-source) is the one exception.
        var maxRequestBodyBytes = isSourceUpload ? MaxSourceBytes : 1L * 1024 * 1024;
        if (isSourceUpload && context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit) bodyLimit.MaxRequestBodySize = maxRequestBodyBytes;
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsDelete(method))
        {
            if (context.Request.ContentLength > maxRequestBodyBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }

            upstream.Content = new StreamContent(new LimitedStream(context.Request.Body, maxRequestBodyBytes));
            if (context.Request.ContentType is { } ct2)
            {
                upstream.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(ct2);
            }

            if (context.Request.ContentLength is { } len)
            {
                upstream.Content.Headers.ContentLength = len;
            }
        }

        // What the update audit needs (see RecordUpdateAuditAsync): the status the Deploy API answered, or why there was no answer.
        HttpStatusCode? upstreamStatus = null;
        string? noAnswer = null;

        try
        {
            var http = httpClientFactory.CreateClient("deploy-proxy");
            var response = await http.SendAsync(upstream, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            upstreamStatus = response.StatusCode;

            // Redirects are never followed (the client is configured with AllowAutoRedirect = false) and never relayed: the Deploy API does not redirect, so a 3xx means
            // a misconfigured DEPLOY_API_URL (for example a plain-http or wrong-host address in front of it) and its Location would only leak the upstream address.
            if ((int)response.StatusCode is >= 300 and < 400 && response.StatusCode != HttpStatusCode.NotModified)
            {
                _log.LogWarning("Deploy API answered {Status} (a redirect) for {Path}; check Gateway:DeployApiUrl", (int)response.StatusCode, upstreamPath);
                upstreamStatus = HttpStatusCode.BadGateway;
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            context.Response.StatusCode = (int)response.StatusCode;

            // Copy response headers (skip hop-by-hop headers).
            foreach (var (name, values) in response.Headers)
            {
                if (IsHopByHopHeader(name)) continue;
                context.Response.Headers[name] = values.ToArray();
            }

            foreach (var (name, values) in response.Content.Headers)
            {
                if (IsHopByHopHeader(name)) continue;
                context.Response.Headers[name] = values.ToArray();
            }

            // Stream the response body.
            await response.Content.CopyToAsync(context.Response.Body, cts.Token);

            // Audit log: record successful deploy creates and deletes.
            await RecordDeployAuditAsync(context, method, upstreamPath, response.StatusCode, userId, cts.Token);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Browser disconnected — normal. (For an update the Deploy API carries on regardless: it never stops an update because its caller went away.)
            noAnswer = "client_disconnected";
        }
        catch (OperationCanceledException)
        {
            // Timed out waiting for Deploy API.
            noAnswer = "timeout";
            _log.LogWarning("Deploy proxy timed out for {Path}", upstreamPath);
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
                if (isUpdate)
                {
                    // The request WAS forwarded (and is never repeated by the Gateway): the Deploy API finishes or rolls back the update by itself. Say so, and do not say "failed".
                    context.Response.Headers.RetryAfter = "15";
                    await context.Response.WriteAsJsonAsync(new
                    {
                        title = "The update is taking longer than expected",
                        status = 504,
                        detail = "The update (or restart) was sent and is still being applied, or has just finished. Do not assume it failed and do not send it again yet: check the deployment's status.",
                        outcome = "unknown",
                    }, options: null, contentType: "application/problem+json", CancellationToken.None);
                }
            }
        }
        catch (HttpRequestException ex)
        {
            noAnswer = "upstream_unreachable";
            _log.LogWarning(ex, "Deploy API unavailable for {Path}", upstreamPath);
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                context.Response.Headers.RetryAfter = "30";
                if (isUpdate)
                {
                    // The connection may have broken AFTER the Deploy API began the update: the same "unknown outcome" as a timeout, not a refusal.
                    await context.Response.WriteAsJsonAsync(new
                    {
                        title = "The Deploy API could not be reached",
                        status = 503,
                        detail = "The update (or restart) may or may not have been applied. Check the deployment's status before sending it again.",
                        outcome = "unknown",
                    }, options: null, contentType: "application/problem+json", CancellationToken.None);
                }
            }
        }
        finally
        {
            if (isUpdate) await RecordUpdateAuditAsync(context, upstreamPath, upstreamStatus, noAnswer, userId, isRestart);
            if (lifecycleAction is not null) await RecordLifecycleAuditAsync(context, upstreamPath, lifecycleAction, upstreamStatus, userId);
        }
    }

    /// <summary>
    /// A custom-domain CHANGE or DNS check, which has its own per-user budget: <c>POST .../deployments/{id}/domains</c> (a claim),
    /// <c>POST .../domains/{domainId}/verify|suspend|resume</c> and <c>DELETE .../domains/{domainId}</c>. Matched ignoring case, exactly as the Deploy API's
    /// router matches its routes, so a path spelled in other letters (<c>/DOMAINS/{id}/Verify</c>) cannot reach the endpoint without being counted.
    /// </summary>
    public static bool IsDomainChangeRequest(string method, PathString path)
    {
        var parts = (path.Value ?? "").Trim('/').Split('/');
        if (parts.Length < 5 || !Is(parts[0], "api") || !Is(parts[1], "deploy") || !Is(parts[2], "deployments") || parts[3].Length == 0 || !Is(parts[4], "domains")) return false;
        if (HttpMethods.IsPost(method))
            return parts.Length == 5 || (parts.Length == 7 && parts[5].Length > 0 && (Is(parts[6], "verify") || Is(parts[6], "suspend") || Is(parts[6], "resume")));
        return HttpMethods.IsDelete(method) && parts.Length == 6 && parts[5].Length > 0;

        static bool Is(string segment, string name) => segment.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What follows <c>/api/deploy/deployments/{id}/</c>, in lower case; empty when the path is something else.</summary>
    private static string[] SubresourceOf(PathString path)
    {
        var value = path.Value;
        if (value is null || !value.StartsWith(DeploymentCreationPath + "/", StringComparison.OrdinalIgnoreCase)) return [];
        var parts = value[(DeploymentCreationPath.Length + 1)..].TrimEnd('/').ToLowerInvariant().Split('/');
        return parts.Length > 1 && parts[0].Length > 0 ? parts[1..] : [];
    }

    /// <summary><c>PUT …/address</c>, <c>POST …/build-variables</c> and <c>POST …/builds</c>. (Cancelling a build or removing a saved source is never throttled.)</summary>
    public static bool OtherChange(string method, PathString path) => SubresourceOf(path) switch
    {
        ["address"] => HttpMethods.IsPut(method),
        ["build-variables"] or ["builds"] => HttpMethods.IsPost(method),
        _ => false,
    };

    /// <summary>Only <c>/api/deploy/deployments/{id}</c>: exactly one non-empty segment after the collection (not <c>/logs</c>, not the collection itself).</summary>
    public static bool IsDeploymentItemPath(PathString path)
    {
        var value = path.Value;
        if (value is null || !value.StartsWith(DeploymentCreationPath + "/", StringComparison.OrdinalIgnoreCase)) return false;
        var rest = value[(DeploymentCreationPath.Length + 1)..].TrimEnd('/');
        return rest.Length > 0 && !rest.Contains('/');
    }

    /// <summary>Only <c>POST /api/deploy/deployments/{id}/restart</c>: one non-empty id segment, then exactly <c>restart</c>.</summary>
    public static bool IsRestartPath(PathString path)
    {
        var value = path.Value;
        if (value is null || !value.StartsWith(DeploymentCreationPath + "/", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = value[(DeploymentCreationPath.Length + 1)..].TrimEnd('/').Split('/');
        return parts.Length == 2 && parts[0].Length > 0 && parts[1].Equals("restart", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary><c>stop</c> or <c>start</c> for <c>/api/deploy/deployments/{id}/stop|start</c> (the caller checks the method); null otherwise.</summary>
    public static string? LifecycleAction(PathString path)
    {
        var value = path.Value;
        if (value is null || !value.StartsWith(DeploymentCreationPath + "/", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = value[(DeploymentCreationPath.Length + 1)..].TrimEnd('/').Split('/');
        if (parts.Length != 2 || parts[0].Length == 0) return null;
        return parts[1].ToLowerInvariant() is "stop" or "start" ? parts[1].ToLowerInvariant() : null;
    }

    /// <summary>Audits a stop or a start for the user: 200 → stopped/started, 202 → stop pending, a failed start (4xx after acceptance, 5xx) → start_failed. Never throws.</summary>
    private async Task RecordLifecycleAuditAsync(HttpContext context, string path, string action, HttpStatusCode? status, string userId)
    {
        if (status is null) return;
        var code = (int)status.Value;
        var type = (action, code) switch
        {
            ("stop", 200) => Awid.ControlPlane.Services.AuditTypes.DeployStopped,
            ("stop", 202) => Awid.ControlPlane.Services.AuditTypes.DeployStopPending,
            ("start", 200) => Awid.ControlPlane.Services.AuditTypes.DeployStarted,
            ("start", 422 or 409 or >= 500) => Awid.ControlPlane.Services.AuditTypes.DeployStartFailed,
            _ => null,
        };
        if (type is null) return;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var audit = context.RequestServices.GetRequiredService<Awid.ControlPlane.Services.AuditLog>();
            var db = context.RequestServices.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
            Guid.TryParse(userId, out var userGuid);
            audit.Record(type, userGuid == Guid.Empty ? null : userGuid, context.Connection.RemoteIpAddress?.ToString(), $"{path} status={code}");
            await db.SaveChangesAsync(deadline.Token);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to record deploy audit event {Type} for user {UserId}", type, userId);
        }
    }

    /// <summary>Only <c>/api/deploy/deployments/{id}/env</c> (the caller checks the method): one non-empty id segment, then exactly <c>env</c>. Saving an environment replaces the container, so it is an update.</summary>
    public static bool IsEnvironmentPath(PathString path)
    {
        var value = path.Value;
        if (value is null || !value.StartsWith(DeploymentCreationPath + "/", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = value[(DeploymentCreationPath.Length + 1)..].TrimEnd('/').Split('/');
        return parts.Length == 2 && parts[0].Length > 0 && parts[1].Equals("env", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The longest the Gateway waits for the Deploy API: a log tail streams, an update gets <see cref="GatewayOptions.DeployUpdateTimeout"/>, a create gets <see cref="GatewayOptions.DeployCreateTimeout"/>, everything else is quick.</summary>
    public static TimeSpan TimeoutFor(bool streaming, bool update, GatewayOptions options, bool create = false) =>
        streaming ? StreamingTimeout : update ? options.DeployUpdateTimeout : create ? options.DeployCreateTimeout : DefaultTimeout;

    /// <summary>
    /// Audits the outcome of an update (PUT) from what the Gateway saw. 200 → updated. 409, 422 and every 5xx → failed (the detail has the status). No answer (timeout, unreachable,
    /// caller gone) → unconfirmed: the update may still be running, and "failed" would be a claim the Gateway cannot make. Requests refused on their face (400, 401, 403, 404, 413)
    /// are not audited: nothing was begun. Never throws, and uses its own short deadline: the request may already be over.
    /// </summary>
    private async Task RecordUpdateAuditAsync(HttpContext context, string path, HttpStatusCode? status, string? noAnswer, string userId, bool restart = false)
    {
        string? type;
        string detail;
        if (status is null)
        {
            type = restart ? Awid.ControlPlane.Services.AuditTypes.DeployRestartUnconfirmed : Awid.ControlPlane.Services.AuditTypes.DeployUpdateUnconfirmed;
            detail = $"{path} {noAnswer ?? "no_answer"}";
        }
        else
        {
            var code = (int)status.Value;
            type = code is >= 200 and < 300 ? (restart ? Awid.ControlPlane.Services.AuditTypes.DeployRestarted : Awid.ControlPlane.Services.AuditTypes.DeployUpdated)
                : code is 409 or 422 or >= 500 ? (restart ? Awid.ControlPlane.Services.AuditTypes.DeployRestartFailed : Awid.ControlPlane.Services.AuditTypes.DeployUpdateFailed)
                : null;
            detail = $"{path} status={code}";
        }
        if (type is null) return;

        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var audit = context.RequestServices.GetRequiredService<Awid.ControlPlane.Services.AuditLog>();
            var db = context.RequestServices.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
            Guid.TryParse(userId, out var userGuid);
            audit.Record(type, userGuid == Guid.Empty ? null : userGuid, context.Connection.RemoteIpAddress?.ToString(), detail);
            await db.SaveChangesAsync(deadline.Token);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to record deploy audit event {Type} for user {UserId}", type, userId);
        }
    }

    private async Task RecordDeployAuditAsync(
        HttpContext context,
        string method,
        string path,
        HttpStatusCode statusCode,
        string userId,
        CancellationToken ct)
    {
        // Only audit successful creates and deletes.
        var isSuccess = (int)statusCode >= 200 && (int)statusCode < 300;
        if (!isSuccess) return;

        string? auditType = null;
        if (HttpMethods.IsPost(method)
            && path.Equals(DeploymentCreationPath, StringComparison.OrdinalIgnoreCase)
            && statusCode == HttpStatusCode.Created)
        {
            auditType = Awid.ControlPlane.Services.AuditTypes.DeployCreated;
        }
        else if (HttpMethods.IsDelete(method)
            && path.StartsWith(DeploymentCreationPath + "/", StringComparison.OrdinalIgnoreCase))
        {
            // 204: the Runtime Manager confirmed the teardown. 202: the delete is recorded and still pending - it must not be audited as "deleted".
            auditType = statusCode == HttpStatusCode.Accepted
                ? Awid.ControlPlane.Services.AuditTypes.DeployDeletePending
                : Awid.ControlPlane.Services.AuditTypes.DeployDeleted;
        }

        if (auditType is null) return;

        try
        {
            var audit = context.RequestServices.GetRequiredService<Awid.ControlPlane.Services.AuditLog>();
            var db = context.RequestServices.GetRequiredService<Awid.ControlPlane.Data.AwidDbContext>();
            var ip = context.Connection.RemoteIpAddress?.ToString();
            Guid.TryParse(userId, out var userGuid);
            audit.Record(auditType, userGuid == Guid.Empty ? null : userGuid, ip, path);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to record deploy audit event {Type} for user {UserId}", auditType, userId);
        }
    }

    private static bool IsHopByHopHeader(string name) =>
        name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Proxy-Authenticate", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
        || name.Equals("TE", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Trailers", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Wraps a stream and throws if more than <c>limit</c> bytes are read.</summary>
internal sealed class LimitedStream(Stream inner, long limit) : Stream
{
    private long _read;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = inner.Read(buffer, offset, (int)Math.Min(count, limit - _read));
        _read += n;
        if (_read > limit) throw new InvalidOperationException("Request body exceeds size limit.");
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var toRead = (int)Math.Min(buffer.Length, limit - _read);
        if (toRead <= 0) return 0;
        var n = await inner.ReadAsync(buffer[..toRead], ct);
        _read += n;
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
}
