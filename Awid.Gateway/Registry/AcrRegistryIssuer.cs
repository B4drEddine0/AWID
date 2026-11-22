using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Awid.ControlPlane.Registry;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.Registry;

/// <summary>
/// Creates and deletes Azure Container Registry tokens and scope maps through Azure Resource Manager (<c>Microsoft.ContainerRegistry</c>,
/// api-version <see cref="RegistryAzureEndpoints.ArmApiVersion"/>), authenticating with the managed identity's token from <see cref="ImdsTokenSource"/>.
///
/// The security properties, each pinned by contract tests against a fake ARM server:
/// <list type="bullet">
///   <item><b>Confinement:</b> the scope map's two actions are built only from the credential's namespace, validated to be a canonical user id
///   (<c>repositories/{id}/*/content/read</c> and <c>.../write</c>); resource names must be ones <see cref="RegistryNaming"/> creates, so the path can never be steered.</item>
///   <item><b>The bearer token never leaves ARM:</b> redirects are not followed, and every URL ARM hands back (<c>Azure-AsyncOperation</c>, <c>Location</c>, <c>nextLink</c>)
///   must be on the configured ARM origin and under this subscription, or the response is rejected before any request is made to it.</item>
///   <item><b>No secret in a message or log:</b> errors carry the operation, the status and ARM's short error code, never a body, a query string, a token or the password.</item>
///   <item><b>Bounded:</b> per-request timeouts, attempt limits, a poll limit, a response-size limit; a slow or hostile server cannot hold the issuance beyond the caller's deadline.</item>
/// </list>
///
/// Long-running operations are handled in every shape Azure uses: a synchronous 200/201, a 201 whose <c>provisioningState</c> is still Creating (poll the resource),
/// 202 with <c>Azure-AsyncOperation</c> (poll the status, then read the result from <c>Location</c>), and 202 with <c>Location</c> only.
/// </summary>
public sealed partial class AcrRegistryIssuer : IRegistryIssuer
{
    public const string HttpClientName = "registry-arm";

    private enum Operation { Put, Delete, Post }

    private readonly IHttpClientFactory _httpClients;
    private readonly IOptions<GatewayOptions> _options;
    private readonly RegistryAzureEndpoints _endpoints;
    private readonly ImdsTokenSource _tokens;
    private readonly ILogger _log;

    public AcrRegistryIssuer(IHttpClientFactory httpClients, IOptions<GatewayOptions> options, RegistryAzureEndpoints endpoints, ImdsTokenSource tokens, ILoggerFactory loggers)
    {
        _httpClients = httpClients;
        _options = options;
        _endpoints = endpoints;
        _tokens = tokens;
        _log = loggers.CreateLogger(typeof(AcrRegistryIssuer).FullName!);
    }

    // ---- public API -------------------------------------------------------------------------------------------------------------

    public async Task<RegistryIssuedCredential> IssueAsync(RegistryIssueRequest request, CancellationToken cancellationToken)
    {
        // Everything that ends up in a URL or a body is validated first: nothing is sent for a request that is not exactly what the Gateway itself would create.
        if (!Guid.TryParseExact(request.Namespace, "D", out var ns) || ns == Guid.Empty || !string.Equals(request.Namespace, ns.ToString("D"), StringComparison.Ordinal))
            throw new ArgumentException("The namespace must be a canonical, lower-case user id.", nameof(request));
        RequireOurToken(request.TokenName);
        RequireOurScopeMap(request.ScopeMapName);
        if (!string.Equals(request.PasswordName, RegistryNaming.PasswordName, StringComparison.Ordinal))
            throw new ArgumentException("Only the standard password slot may be generated.", nameof(request));

        // 1. The scope map: read and write, confined to the user's own namespace.
        var scopeMapUrl = RegistryUrl($"scopeMaps/{request.ScopeMapName}");
        var scopeMapBody = new
        {
            properties = new
            {
                description = "AWID push credential",
                actions = new[] { $"repositories/{request.Namespace}/*/content/read", $"repositories/{request.Namespace}/*/content/write" },
            },
        };
        (await ExecuteAsync(Operation.Put, scopeMapUrl, scopeMapBody, "create scope map", cancellationToken))?.Dispose();

        // 2. The token, bound to that scope map.
        var tokenUrl = RegistryUrl($"tokens/{request.TokenName}");
        var tokenBody = new { properties = new { scopeMapId = ResourceId("scopeMaps", request.ScopeMapName), status = "enabled" } };
        (await ExecuteAsync(Operation.Put, tokenUrl, tokenBody, "create token", cancellationToken))?.Dispose();

        // 3. The one password. The name is always sent: without it Azure generates BOTH password slots.
        var generateUrl = RegistryUrl("generateCredentials");
        var generateBody = new
        {
            tokenId = ResourceId("tokens", request.TokenName),
            expiry = request.ExpiresAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            name = request.PasswordName,
        };
        using var result = await ExecuteAsync(Operation.Post, generateUrl, generateBody, "generate credentials", cancellationToken)
            ?? throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, "generate credentials returned no result.");
        return ParseCredentials(result.RootElement, request);
    }

    public async Task DeleteTokenAsync(string tokenName, CancellationToken cancellationToken)
    {
        RequireOurToken(tokenName);
        (await ExecuteAsync(Operation.Delete, RegistryUrl($"tokens/{tokenName}"), null, "delete token", cancellationToken))?.Dispose();
    }

    public async Task DeleteScopeMapAsync(string scopeMapName, CancellationToken cancellationToken)
    {
        RequireOurScopeMap(scopeMapName);
        (await ExecuteAsync(Operation.Delete, RegistryUrl($"scopeMaps/{scopeMapName}"), null, "delete scope map", cancellationToken))?.Dispose();
    }

    public Task<IReadOnlyList<string>> ListTokenNamesAsync(CancellationToken cancellationToken) => ListNamesAsync("tokens", cancellationToken);

    public Task<IReadOnlyList<string>> ListScopeMapNamesAsync(CancellationToken cancellationToken) => ListNamesAsync("scopeMaps", cancellationToken);

    // ---- URLs -------------------------------------------------------------------------------------------------------------------

    private RegistryOptions Registry => _options.Value.Registry;

    private string ArmOrigin => _endpoints.ArmBase.GetLeftPart(UriPartial.Authority);

    private string RegistryPath => $"/subscriptions/{Registry.SubscriptionId}/resourceGroups/{Registry.ResourceGroup}/providers/Microsoft.ContainerRegistry/registries/{Registry.RegistryName}";

    private string ResourceId(string kind, string name) => $"{RegistryPath}/{kind}/{name}";

    private Uri RegistryUrl(string relative) => new($"{ArmOrigin}{RegistryPath}/{relative}?api-version={RegistryAzureEndpoints.ArmApiVersion}");

    private static void RequireOurToken(string name)
    {
        if (!RegistryNaming.IsOurToken(name)) throw new ArgumentException("Not a token name created by this feature.", nameof(name));
    }

    private static void RequireOurScopeMap(string name)
    {
        if (!RegistryNaming.IsOurScopeMap(name)) throw new ArgumentException("Not a scope-map name created by this feature.", nameof(name));
    }

    /// <summary>
    /// Accepts a URL that ARM returned (a poll URL, a result URL, a next page) only if it is on the configured ARM origin, has no credentials or fragment in it and sits under
    /// this subscription. The bearer token is attached to every request the issuer makes, so a URL anywhere else would be a token leak.
    /// </summary>
    private Uri RequireArmUrl(string value, string what)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) && !Uri.TryCreate(_endpoints.ArmBase, value, out url))
            throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, $"ARM returned a {what} that is not a URL.");

        var arm = _endpoints.ArmBase;
        var sameOrigin = string.Equals(url.Scheme, arm.Scheme, StringComparison.Ordinal)
            && string.Equals(url.Host, arm.Host, StringComparison.OrdinalIgnoreCase)
            && url.Port == arm.Port;
        var underSubscription = url.AbsolutePath.StartsWith($"/subscriptions/{Registry.SubscriptionId}/", StringComparison.OrdinalIgnoreCase);
        if (!sameOrigin || url.UserInfo.Length > 0 || url.Fragment.Length > 0 || !underSubscription)
            throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, $"ARM returned a {what} outside the configured Azure endpoint and subscription; it was not followed.");
        return url;
    }

    // ---- requests ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// One logical ARM call, however Azure chooses to complete it. Returns the result document (PUT and POST) or null (DELETE), which the caller disposes.
    /// </summary>
    private async Task<JsonDocument?> ExecuteAsync(Operation operation, Uri url, object? body, string what, CancellationToken cancellationToken)
    {
        var method = operation switch { Operation.Put => HttpMethod.Put, Operation.Delete => HttpMethod.Delete, _ => HttpMethod.Post };
        var json = body is null ? null : JsonSerializer.Serialize(body);
        using var response = await SendWithRetryAsync(method, url, json, what, cancellationToken);
        var status = (int)response.StatusCode;

        if (operation == Operation.Delete && status is 200 or 204 or 404)
            return null;   // gone (404: it never existed or already went: the same thing for a delete)

        if (status is 200 or 201)
        {
            var document = await ReadJsonAsync(response, what, cancellationToken);
            if (operation == Operation.Put && ProvisioningState(document) is { } state && state != "Succeeded")
            {
                if (state is "Failed" or "Canceled")
                {
                    document.Dispose();
                    throw new RegistryIssuerException(RegistryIssuerFailure.Rejected, $"{what}: provisioning ended as {state}.", status);
                }

                document.Dispose();
                return await PollResourceAsync(url, what, cancellationToken);   // 201 Creating: the resource itself reports progress
            }

            return document;
        }

        if (status == 202)
        {
            var asyncOperation = Header(response, "Azure-AsyncOperation");
            var location = Header(response, "Location");
            if (asyncOperation is null && location is null)
                throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, $"{what}: HTTP 202 without a status location.", status);

            var asyncUrl = asyncOperation is null ? null : RequireArmUrl(asyncOperation, "Azure-AsyncOperation URL");
            var locationUrl = location is null ? null : RequireArmUrl(location, "Location URL");
            var retryAfter = RetryAfterOf(response);

            if (asyncUrl is not null)
            {
                await PollOperationAsync(asyncUrl, retryAfter, what, cancellationToken);
                // The status document says "done", not "what". For a POST the result is behind Location.
                if (operation != Operation.Post) return null;
                if (locationUrl is null)
                    throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, $"{what}: the operation finished but no result location was given.", status);
                return await PollLocationAsync(locationUrl, TimeSpan.Zero, operation, what, cancellationToken);
            }

            return await PollLocationAsync(locationUrl!, retryAfter, operation, what, cancellationToken);
        }

        throw FailureFor(response, what);
    }

    /// <summary>Polls the <c>Azure-AsyncOperation</c> status document until it says Succeeded; Failed and Canceled are failures.</summary>
    private async Task PollOperationAsync(Uri statusUrl, TimeSpan? firstDelay, string what, CancellationToken cancellationToken)
    {
        var delay = firstDelay;
        for (var poll = 1; poll <= _endpoints.MaxPolls; poll++)
        {
            await Task.Delay(PollDelay(delay), cancellationToken);
            using var response = await SendWithRetryAsync(HttpMethod.Get, statusUrl, null, what, cancellationToken);
            if ((int)response.StatusCode != 200) throw FailureFor(response, what);
            using var document = await ReadJsonAsync(response, what, cancellationToken);
            var state = document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;
            switch (state)
            {
                case "Succeeded": return;
                case "Failed" or "Canceled":
                    throw new RegistryIssuerException(RegistryIssuerFailure.Rejected, $"{what}: the operation ended as {state}.", 200, SafeCode(document.RootElement));
                case "InProgress" or "Running" or "Accepted" or "NotStarted" or "Creating" or "Updating" or "Deleting":
                    delay = RetryAfterOf(response);
                    break;
                default:
                    throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, $"{what}: the operation status was not understood.", 200);
            }
        }

        throw new RegistryIssuerException(RegistryIssuerFailure.Unavailable, $"{what}: the operation did not finish after {_endpoints.MaxPolls} polls.");
    }

    /// <summary>Polls a <c>Location</c> URL: 202 means still running, 200 carries the result, 204 means done with no content (404 also ends a delete).</summary>
    private async Task<JsonDocument?> PollLocationAsync(Uri locationUrl, TimeSpan? firstDelay, Operation operation, string what, CancellationToken cancellationToken)
    {
        var delay = firstDelay;
        for (var poll = 1; poll <= _endpoints.MaxPolls; poll++)
        {
            await Task.Delay(PollDelay(delay), cancellationToken);
            using var response = await SendWithRetryAsync(HttpMethod.Get, locationUrl, null, what, cancellationToken);
            var status = (int)response.StatusCode;
            switch (status)
            {
                case 202:
                    delay = RetryAfterOf(response);
                    continue;
                case 200:
                    return operation == Operation.Delete ? null : await ReadJsonAsync(response, what, cancellationToken);
                case 204 or 404 when operation == Operation.Delete:
                    return null;
                case 204 when operation == Operation.Put:
                    return null;
                default:
                    throw FailureFor(response, what);
            }
        }

        throw new RegistryIssuerException(RegistryIssuerFailure.Unavailable, $"{what}: the operation did not finish after {_endpoints.MaxPolls} polls.");
    }

    /// <summary>Polls the resource itself after a PUT that answered <c>provisioningState: Creating</c> (or Updating...).</summary>
    private async Task<JsonDocument?> PollResourceAsync(Uri resourceUrl, string what, CancellationToken cancellationToken)
    {
        for (var poll = 1; poll <= _endpoints.MaxPolls; poll++)
        {
            await Task.Delay(PollDelay(null), cancellationToken);
            using var response = await SendWithRetryAsync(HttpMethod.Get, resourceUrl, null, what, cancellationToken);
            if ((int)response.StatusCode != 200) throw FailureFor(response, what);
            var document = await ReadJsonAsync(response, what, cancellationToken);
            switch (ProvisioningState(document))
            {
                case null or "Succeeded":
                    return document;
                case "Failed" or "Canceled":
                    document.Dispose();
                    throw new RegistryIssuerException(RegistryIssuerFailure.Rejected, $"{what}: provisioning ended unsuccessfully.", 200);
                default:
                    document.Dispose();
                    break;
            }
        }

        throw new RegistryIssuerException(RegistryIssuerFailure.Unavailable, $"{what}: provisioning did not finish after {_endpoints.MaxPolls} polls.");
    }

    private async Task<IReadOnlyList<string>> ListNamesAsync(string kind, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        var url = RegistryUrl(kind);
        for (var page = 0; page < 1000; page++)
        {
            using var response = await SendWithRetryAsync(HttpMethod.Get, url, null, $"list {kind}", cancellationToken);
            if ((int)response.StatusCode != 200) throw FailureFor(response, $"list {kind}");
            using var document = await ReadJsonAsync(response, $"list {kind}", cancellationToken);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array)
                throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, $"list {kind}: the response has no value array.");
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 and <= 128 } text)
                    names.Add(text);
            }

            if (root.TryGetProperty("nextLink", out var next) && next.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(next.GetString()))
                url = RequireArmUrl(next.GetString()!, "nextLink");
            else
                return names;
        }

        throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, $"list {kind}: more than 1000 pages.");
    }

    // ---- one HTTP exchange ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Sends one request with the managed identity's token, retrying transient failures (network errors, timeouts, 429 and 5xx) up to <see cref="RegistryAzureEndpoints.MaxAttempts"/>
    /// times, and a 401 once with a freshly fetched token. Returns the final response (which may still be an error: the caller maps it).
    /// </summary>
    private async Task<HttpResponseMessage> SendWithRetryAsync(HttpMethod method, Uri url, string? json, string what, CancellationToken cancellationToken)
    {
        var client = _httpClients.CreateClient(HttpClientName);
        var refreshedAfter401 = false;
        for (var attempt = 1; ; attempt++)
        {
            var token = await _tokens.GetTokenAsync(cancellationToken);
            HttpResponseMessage? response = null;
            string? transient = null;
            try
            {
                using var request = new HttpRequestMessage(method, url);
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                request.Headers.Accept.ParseAdd("application/json");
                if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_endpoints.RequestTimeout);
                response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                transient = "timeout";
            }
            catch (HttpRequestException e)
            {
                transient = e.InnerException is null ? e.GetType().Name : e.InnerException.GetType().Name;
            }

            if (response is not null)
            {
                var status = (int)response.StatusCode;
                if (status is >= 300 and < 400)
                {
                    response.Dispose();
                    throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, $"{what}: ARM answered with a redirect (HTTP {status}); redirects are never followed.", status);
                }

                if (status == 401 && !refreshedAfter401)
                {
                    refreshedAfter401 = true;
                    _tokens.Invalidate(token);
                    response.Dispose();
                    continue;
                }

                if (status != 429 && status < 500) return response;

                // Transient. Out of attempts: hand the response back so the caller reports the real status.
                if (attempt >= _endpoints.MaxAttempts) return response;
                var wait = RetryAfterOf(response);
                response.Dispose();
                if (wait is { } requested && requested > _endpoints.MaxRetryDelay) return await ReissueAsOutcomeAsync(status, requested, what);
                await Task.Delay(wait ?? Backoff(attempt), cancellationToken);
                continue;
            }

            if (attempt >= _endpoints.MaxAttempts)
            {
                _log.LogWarning("{What}: ARM unreachable after {Attempts} attempts (last: {Reason}).", what, attempt, transient);
                throw new RegistryIssuerException(RegistryIssuerFailure.Unavailable, $"{what}: ARM could not be reached after {attempt} attempts (last: {transient}).");
            }

            await Task.Delay(Backoff(attempt), cancellationToken);
        }
    }

    /// <summary>A server asked for a longer wait than the issuance can afford: report it immediately instead of sleeping through the caller's deadline.</summary>
    private static Task<HttpResponseMessage> ReissueAsOutcomeAsync(int status, TimeSpan retryAfter, string what) =>
        throw new RegistryIssuerException(
            status == 429 ? RegistryIssuerFailure.Throttled : RegistryIssuerFailure.Unavailable,
            $"{what}: Azure answered HTTP {status} and asked to wait {retryAfter.TotalSeconds:0} s.", status, retryAfter: retryAfter);

    private TimeSpan Backoff(int attempt)
    {
        var delay = TimeSpan.FromTicks(_endpoints.RetryBackoff.Ticks << Math.Min(attempt - 1, 10));
        return delay > _endpoints.MaxRetryDelay ? _endpoints.MaxRetryDelay : delay;
    }

    private TimeSpan PollDelay(TimeSpan? requested)
    {
        var delay = requested ?? _endpoints.PollInterval;
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        return delay > _endpoints.MaxPollDelay ? _endpoints.MaxPollDelay : delay;
    }

    // ---- reading responses ------------------------------------------------------------------------------------------------------

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static TimeSpan? RetryAfterOf(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta) return delta;
        if (header?.Date is { } date) return date - DateTimeOffset.UtcNow;
        return null;
    }

    private static string? ProvisioningState(JsonDocument document)
    {
        var root = document.RootElement;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object
            && props.TryGetProperty("provisioningState", out var state) && state.ValueKind == JsonValueKind.String
            ? state.GetString()
            : null;
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, string what, CancellationToken cancellationToken)
    {
        try
        {
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, $"{what}: the response is not valid JSON.", (int)response.StatusCode);
        }
    }

    /// <summary>The short <c>error.code</c> of an ARM error envelope, only when it is made of safe characters. Never the message, which can quote request content.</summary>
    private static string? SafeCode(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object) return null;
        if (!error.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.String) return null;
        var text = code.GetString();
        return text is { Length: > 0 and <= 64 } && SafeCodeRegex().IsMatch(text) ? text : null;
    }

    private static RegistryIssuerException FailureFor(HttpResponseMessage response, string what)
    {
        var status = (int)response.StatusCode;
        string? code = null;
        try
        {
            using var document = JsonDocument.Parse(response.Content.ReadAsStream());
            code = SafeCode(document.RootElement);
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException)
        {
            // An error without a readable envelope is still an error: the status says enough.
        }

        var suffix = code is null ? "" : $" ({code})";
        var retryAfter = RetryAfterOf(response);
        return status switch
        {
            401 or 403 => new RegistryIssuerException(RegistryIssuerFailure.Unauthorized, $"{what}: ARM refused the managed identity (HTTP {status}){suffix}. Check its role assignment.", status, code),
            429 => new RegistryIssuerException(RegistryIssuerFailure.Throttled, $"{what}: Azure is throttling requests (HTTP 429){suffix}.", status, code, retryAfter),
            >= 500 => new RegistryIssuerException(RegistryIssuerFailure.Unavailable, $"{what}: Azure answered HTTP {status}{suffix}.", status, code, retryAfter),
            _ => new RegistryIssuerException(RegistryIssuerFailure.Rejected, $"{what}: Azure rejected the request (HTTP {status}){suffix}.", status, code),
        };
    }

    private static RegistryIssuedCredential ParseCredentials(JsonElement root, RegistryIssueRequest request)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("username", out var username) || username.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("passwords", out var passwords) || passwords.ValueKind != JsonValueKind.Array)
            throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, "generate credentials: the result has no username and passwords.");

        // The login name must be the token we asked for: anything else would hand the caller a credential for some other principal.
        if (!string.Equals(username.GetString(), request.TokenName, StringComparison.Ordinal))
            throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, "generate credentials: the result names a different token than the one created.");

        foreach (var password in passwords.EnumerateArray())
        {
            if (password.ValueKind != JsonValueKind.Object
                || !password.TryGetProperty("name", out var name) || name.GetString() != request.PasswordName
                || !password.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(value.GetString()))
                continue;

            var expiry = request.ExpiresAt;
            if (password.TryGetProperty("expiry", out var e) && e.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(e.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var reported))
                expiry = reported;   // trust what Azure says the password lasts, not what we asked for

            return new RegistryIssuedCredential(request.TokenName, value.GetString()!, expiry);
        }

        throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, "generate credentials: the result holds no password for the requested slot.");
    }

    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex SafeCodeRegex();
}
