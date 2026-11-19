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
    BearerFailureLimiter bearerFailures,
    ILoggerFactory loggers) : IMiddleware
{
    private const string PathPrefix = "/api/deploy";
    private const string DeploymentCreationPath = "/api/deploy/deployments";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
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
        var caller = await ResolveCallerAsync(context);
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

        // Rate limit: prevent rapid container creation (POST /api/deploy/deployments only).
        if (HttpMethods.IsPost(method)
            && context.Request.Path.Equals(DeploymentCreationPath, StringComparison.OrdinalIgnoreCase))
        {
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
        var timeout = isStreaming ? StreamingTimeout : DefaultTimeout;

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
        const long MaxRequestBodyBytes = 1 * 1024 * 1024; // 1 MB
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsDelete(method))
        {
            if (context.Request.ContentLength > MaxRequestBodyBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }

            upstream.Content = new StreamContent(new LimitedStream(context.Request.Body, MaxRequestBodyBytes));
            if (context.Request.ContentType is { } ct2)
            {
                upstream.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(ct2);
            }

            if (context.Request.ContentLength is { } len)
            {
                upstream.Content.Headers.ContentLength = len;
            }
        }

        try
        {
            var http = httpClientFactory.CreateClient("deploy-proxy");
            var response = await http.SendAsync(upstream, HttpCompletionOption.ResponseHeadersRead, cts.Token);

            // Redirects are never followed (the client is configured with AllowAutoRedirect = false) and never relayed: the Deploy API does not redirect, so a 3xx means
            // a misconfigured DEPLOY_API_URL (for example a plain-http or wrong-host address in front of it) and its Location would only leak the upstream address.
            if ((int)response.StatusCode is >= 300 and < 400 && response.StatusCode != HttpStatusCode.NotModified)
            {
                _log.LogWarning("Deploy API answered {Status} (a redirect) for {Path}; check Gateway:DeployApiUrl", (int)response.StatusCode, upstreamPath);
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
            // Browser disconnected — normal.
        }
        catch (OperationCanceledException)
        {
            // Timed out waiting for Deploy API.
            _log.LogWarning("Deploy proxy timed out for {Path}", upstreamPath);
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
            }
        }
        catch (HttpRequestException ex)
        {
            _log.LogWarning(ex, "Deploy API unavailable for {Path}", upstreamPath);
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                context.Response.Headers.RetryAfter = "30";
            }
        }
    }

    /// <summary>The identity the Gateway vouches for to the Deploy API.</summary>
    private sealed record DeployCaller(Guid UserId, string Email, bool EmailVerified);

    /// <summary>
    /// Authenticates the caller, or writes the failure response and returns null.
    ///
    /// An <c>Authorization</c> header, when present, GOVERNS: it must be exactly one <c>Bearer</c> credential in the access-token format and it must validate
    /// (unknown, malformed, wrong secret, expired, revoked, or owned by a disabled user: 401). There is no fallback to the cookie, so a valid cookie does not
    /// rescue an invalid token and a request never has two possible identities. The service secret and any other credential format are simply invalid here.
    /// Without an <c>Authorization</c> header only the dashboard's cookie session is accepted, as before.
    ///
    /// Only this proxy accepts bearer tokens: the default authentication scheme is unchanged, so account, session, password and token-management endpoints
    /// remain cookie-only. Failed attempts are charged to the client address; a client over its budget gets 429 before any token is looked up.
    /// </summary>
    private async Task<DeployCaller?> ResolveCallerAsync(HttpContext context)
    {
        var header = context.Request.Headers.Authorization;
        if (header.Count == 0)
        {
            if (!(context.User.Identity?.IsAuthenticated ?? false))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return null;
            }

            return new DeployCaller(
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

        return new DeployCaller(accessToken.UserId, accessToken.User.Email, accessToken.User.EmailVerifiedAt.HasValue);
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
