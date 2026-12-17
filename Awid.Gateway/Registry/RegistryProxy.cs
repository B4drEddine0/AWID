using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.Registry;

/// <summary>
/// The registry under AWID's own name (<c>Gateway:Registry:PublicHost</c>). Docker, the CLI and the image builder talk the Docker Registry protocol to this host; what they say is forwarded
/// to the real registry, whose name (it identifies a cloud account) appears in nothing that goes back: not in the authentication challenge, a header, a redirect, an error or a token.
///
/// <list type="bullet">
///   <item>It adds no way in: the real registry checks every credential (the short-lived ones of <see cref="RegistryCredentialService"/>) and what it may touch. A request without a token this
///   class handed out is answered here and never forwarded.</item>
///   <item>The real registry's tokens name it (they are readable JWTs), so a client gets an encrypted one that only this process can open. After a restart a client signs in again by itself.</item>
///   <item>Layers are streamed, never buffered. Only the methods a push or a pull needs exist; nothing can be deleted.</item>
/// </list>
/// </summary>
public sealed class RegistryProxyMiddleware(RequestDelegate next, IOptions<GatewayOptions> options, IHttpClientFactory clients, ILogger<RegistryProxyMiddleware> logger) : IDisposable
{
    public const string HttpClientName = "registry-proxy";
    private const string ApiVersion = "Docker-Distribution-Api-Version";
    private const int MaxTokenRequestBytes = 16 * 1024;
    private const int MaxSmallBody = 256 * 1024;

    private static readonly string[] RequestHeaders = ["Accept", "Range", "Content-Range", "If-None-Match", "Docker-Upload-Uuid"];
    private static readonly string[] ResponseHeaders = ["Docker-Content-Digest", "Docker-Upload-UUID", "ETag", "Range", "Accept-Ranges", ApiVersion, "OCI-Subject", "OCI-Filters-Applied", "Retry-After"];

    private readonly IDataProtector _tokens = new EphemeralDataProtectionProvider().CreateProtector("registry-token");
    private readonly ConcurrencyLimiter _transfers = new(new() { PermitLimit = 64, QueueLimit = 128 });
    private readonly PartitionedRateLimiter<string> _signIns = PartitionedRateLimiter.Create<string, string>(ip =>
        RateLimitPartition.GetSlidingWindowLimiter(ip, _ => new() { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 6, QueueLimit = 0 }));

    private RegistryOptions Settings => options.Value.Registry;

    public Task InvokeAsync(HttpContext http)
    {
        var host = http.Request.Host.Host.TrimEnd('.');
        return Settings is { Enabled: true, PublicHost.Length: > 0 } && host.Equals(Settings.PublicHost, StringComparison.OrdinalIgnoreCase) ? HandleAsync(http) : next(http);
    }

    public void Dispose()
    {
        _transfers.Dispose();
        _signIns.Dispose();
    }

    private async Task HandleAsync(HttpContext http)
    {
        var path = http.Request.Path.Value ?? "/";
        var method = http.Request.Method;
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        try
        {
            if (path == "/oauth2/token" && (HttpMethods.IsGet(method) || HttpMethods.IsPost(method))) await TokenAsync(http);
            else if (path is "/v2" or "/v2/" || path.StartsWith("/v2/", StringComparison.Ordinal)) await RegistryAsync(http, path);
            else if (path == "/") await http.Response.WriteAsync("AWID managed registry. Images are pushed here by 'awid deploy push'.\n", http.RequestAborted);
            else await ErrorAsync(http, 404, "NOT_FOUND", "There is nothing here.");
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { /* the client went away */ }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            logger.LogWarning("The registry proxy could not complete {Method}: {ExceptionType}", method, ex.GetType().Name);   // never the message: it can quote an address
            if (http.Response.HasStarted) http.Abort();
            else await ErrorAsync(http, 503, "UNAVAILABLE", "The registry is temporarily unavailable. Try again.");
        }
    }

    // ---- sign in --------------------------------------------------------------------------------------------------------------------

    private async Task TokenAsync(HttpContext http)
    {
        using var lease = _signIns.AttemptAcquire(http.Connection.RemoteIpAddress?.ToString() ?? "");
        if (!lease.IsAcquired)
        {
            http.Response.Headers.RetryAfter = "60";
            await ErrorAsync(http, 429, "TOOMANYREQUESTS", "Too many sign-ins. Try again in a minute.");
            return;
        }

        var values = new List<KeyValuePair<string, string?>>();
        if (HttpMethods.IsPost(http.Request.Method))
        {
            if (!http.Request.HasFormContentType || http.Request.ContentLength is null or > MaxTokenRequestBytes)
            {
                await ErrorAsync(http, 400, "UNSUPPORTED", "The sign-in request is not valid.");
                return;
            }
            foreach (var (key, value) in await http.Request.ReadFormAsync(http.RequestAborted)) foreach (var v in value) values.Add(new(key, v));
        }
        else foreach (var (key, value) in http.Request.Query) foreach (var v in value) values.Add(new(key, v));

        for (var i = 0; i < values.Count; i++)
        {
            if (values[i].Key == "service") values[i] = new("service", Settings.LoginServer);
            else if (values[i].Key is "refresh_token" or "access_token" && values[i].Value is { } sealedToken)
            {
                if (Open(sealedToken) is not { } opened)
                {
                    await ErrorAsync(http, 401, "UNAUTHORIZED", "Sign in again.");
                    return;
                }
                values[i] = new(values[i].Key, opened);
            }
        }

        using var request = new HttpRequestMessage(new HttpMethod(http.Request.Method), Upstream("/oauth2/token") + (HttpMethods.IsPost(http.Request.Method) ? "" : QueryString.Create(values)));
        if (HttpMethods.IsPost(http.Request.Method)) request.Content = new FormUrlEncodedContent(values!);
        if (http.Request.Headers.Authorization.ToString() is var authorization && authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) request.Headers.TryAddWithoutValidation("Authorization", authorization);

        using var response = await SendAsync(request, http.RequestAborted);
        var body = await ReadSmallAsync(response, http.RequestAborted);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode is >= 400 and < 500 and not 404 ? (int)response.StatusCode : 503;
            await ErrorAsync(http, status, status == 503 ? "UNAVAILABLE" : "UNAUTHORIZED", status == 503 ? "The registry is temporarily unavailable. Try again." : "The registry did not accept the credential. It may have expired.");
            return;
        }

        using var document = JsonDocument.Parse(body);
        var answer = new Dictionary<string, object> { ["expires_in"] = 3600 };
        foreach (var name in (string[])["access_token", "refresh_token"])
            if (document.RootElement.TryGetProperty(name, out var token) && token.GetString() is { Length: > 0 } text) answer[name] = _tokens.Protect(text);
        if (answer.TryGetValue("access_token", out var access)) answer["token"] = access;
        await http.Response.WriteAsJsonAsync(answer, http.RequestAborted);
    }

    private string? Open(string sealedToken)
    {
        try { return _tokens.Unprotect(sealedToken); }
        catch (CryptographicException) { return null; }
    }

    // ---- the registry ---------------------------------------------------------------------------------------------------------------

    private async Task RegistryAsync(HttpContext http, string path)
    {
        var method = http.Request.Method;
        var authorization = http.Request.Headers.Authorization.ToString();
        var token = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? Open(authorization["Bearer ".Length..].Trim()) : null;
        if (token is null)
        {
            await ChallengeAsync(http, ScopeOf(path, method));
            return;
        }
        if (path is "/v2" or "/v2/")
        {
            http.Response.Headers[ApiVersion] = "registry/2.0";
            await http.Response.WriteAsJsonAsync(new { }, http.RequestAborted);
            return;
        }

        var reads = HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
        if (!reads && !HttpMethods.IsPost(method) && !HttpMethods.IsPatch(method) && !HttpMethods.IsPut(method))
        {
            await ErrorAsync(http, 405, "UNSUPPORTED", "The registry does not support this.");
            return;
        }
        if (http.Request.ContentLength > Settings.MaxLayerBytes)
        {
            await ErrorAsync(http, 413, "SIZE_INVALID", $"A layer may be at most {Settings.MaxLayerBytes / 1024 / 1024} MB.");
            return;
        }
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = Settings.MaxLayerBytes;

        using var lease = await _transfers.AcquireAsync(1, http.RequestAborted);
        if (!lease.IsAcquired)
        {
            http.Response.Headers.RetryAfter = "10";
            await ErrorAsync(http, 429, "TOOMANYREQUESTS", "The registry is busy. Try again.");
            return;
        }

        // The path goes on as it was sent (escapes included); the query may carry the registry's own upload state.
        var raw = http.Features.Get<IHttpRequestFeature>()?.RawTarget is { } target && target.StartsWith("/v2/", StringComparison.Ordinal) ? target : path + http.Request.QueryString.Value;
        using var request = new HttpRequestMessage(new HttpMethod(method), Upstream(raw));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        foreach (var name in RequestHeaders)
            if (name != "Content-Range" && http.Request.Headers.TryGetValue(name, out var values)) request.Headers.TryAddWithoutValidation(name, (IEnumerable<string>)values);
        if (!reads)
        {
            request.Content = new StreamContent(http.Request.Body, 128 * 1024);
            if (http.Request.ContentLength is { } length) request.Content.Headers.ContentLength = length;
            if (http.Request.ContentType is { } type) request.Content.Headers.TryAddWithoutValidation("Content-Type", type);
            if (http.Request.Headers.TryGetValue("Content-Range", out var range)) request.Content.Headers.TryAddWithoutValidation("Content-Range", (IEnumerable<string>)range);
        }

        var response = await SendAsync(request, http.RequestAborted);
        try
        {
            // Layers are stored elsewhere; that address names the account too, so it is read from here and the client never sees it.
            if (reads && (int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                var blob = new Uri(new Uri(Upstream("/")), location);
                response.Dispose();
                if (blob.Scheme != Uri.UriSchemeHttps || !blob.Host.EndsWith(".blob.core.windows.net", StringComparison.OrdinalIgnoreCase)) throw new HttpRequestException("unexpected redirect");
                using var storage = new HttpRequestMessage(new HttpMethod(method), blob);   // without the token
                if (http.Request.Headers.TryGetValue("Range", out var part)) storage.Headers.TryAddWithoutValidation("Range", (IEnumerable<string>)part);
                response = await SendAsync(storage, http.RequestAborted);
                if (!response.IsSuccessStatusCode) throw new HttpRequestException("the layer could not be read");
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await ChallengeAsync(http, ScopeOf(path, method));
                return;
            }

            http.Response.StatusCode = (int)response.StatusCode;
            foreach (var name in ResponseHeaders)
                if (response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values)) http.Response.Headers[name] = values.ToArray();
            if (response.Content.Headers.ContentRange is { } contentRange) http.Response.Headers.ContentRange = contentRange.ToString();
            if (response.Headers.Location is { } next) http.Response.Headers.Location = Public(next.IsAbsoluteUri ? next.PathAndQuery : next.OriginalString);
            if (response.Headers.TryGetValues("Link", out var links)) http.Response.Headers.Link = links.Select(Public).ToArray();
            http.Response.ContentType = response.Content.Headers.ContentType?.ToString();

            if (!response.IsSuccessStatusCode && !HttpMethods.IsHead(method))
            {
                var text = Public(await ReadSmallAsync(response, http.RequestAborted));
                await http.Response.WriteAsync(text, http.RequestAborted);
                return;
            }
            http.Response.ContentLength = response.Content.Headers.ContentLength;
            if (!HttpMethods.IsHead(method)) await response.Content.CopyToAsync(http.Response.Body, http.RequestAborted);
        }
        finally { response.Dispose(); }
    }

    private string Upstream(string pathAndQuery) => $"https://{Settings.LoginServer}{pathAndQuery}";

    private string PublicUrl => $"{options.Value.PublicScheme}://{Settings.PublicHost}{(options.Value.PublicPort is { } port ? ":" + port : "")}";

    private string Public(string text) => text.Replace(Settings.LoginServer, Settings.PublicHost, StringComparison.OrdinalIgnoreCase);

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        clients.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

    private static async Task<string> ReadSmallAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxSmallBody];
        var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    /// <summary>The scope a client should ask a token for: the repository of the path, and push when it writes.</summary>
    internal static string? ScopeOf(string path, string method)
    {
        var rest = path.Length > 4 ? path[4..] : "";
        var end = new[] { "/blobs/", "/manifests/", "/tags/", "/referrers/" }.Select(s => rest.IndexOf(s, StringComparison.Ordinal)).Where(i => i > 0).DefaultIfEmpty(-1).Min();
        if (end < 0) return null;
        var repository = rest[..end];
        if (!repository.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.')) return null;
        return $"repository:{repository}:{(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) ? "pull" : "pull,push")}";
    }

    private Task ChallengeAsync(HttpContext http, string? scope)
    {
        http.Response.Headers[ApiVersion] = "registry/2.0";
        http.Response.Headers.WWWAuthenticate = $"Bearer realm=\"{PublicUrl}/oauth2/token\",service=\"{Settings.PublicHost}\"" + (scope is null ? "" : $",scope=\"{scope}\"");
        return ErrorAsync(http, 401, "UNAUTHORIZED", "Sign in first.");
    }

    private static Task ErrorAsync(HttpContext http, int status, string code, string message)
    {
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(new { errors = new[] { new { code, message } } }, http.RequestAborted);
    }
}
