using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.Registry;

/// <summary>
/// Obtains Azure Resource Manager access tokens for the Gateway's user-assigned managed identity from the Instance Metadata Service, and caches them.
///
/// <list type="bullet">
///   <item>The identity is always named (<c>client_id</c>), so a VM that ever gets a second identity cannot make the Gateway act as the wrong one; a response that
///   names another client id is refused.</item>
///   <item>Concurrent callers share one fetch. A cached token is refreshed <see cref="RegistryAzureEndpoints.TokenRefreshMargin"/> before it expires.
///   <see cref="Invalidate"/> drops a token ARM rejected, but only if it is still the cached one, so a burst of 401s causes one refetch, not many.</item>
///   <item>IMDS is retried on 404, 410, 429 and 5xx as Microsoft advises, and never on 400/401/403 ("identity not found": a configuration problem).</item>
///   <item>Redirects are never followed and no proxy is used. The token is never logged and never appears in an exception message.</item>
/// </list>
/// </summary>
public sealed class ImdsTokenSource : IDisposable
{
    public const string HttpClientName = "registry-imds";

    private readonly IHttpClientFactory _httpClients;
    private readonly IOptions<GatewayOptions> _options;
    private readonly RegistryAzureEndpoints _endpoints;
    private readonly TimeProvider _clock;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private string? _token;
    private DateTimeOffset _refreshAt;

    public ImdsTokenSource(IHttpClientFactory httpClients, IOptions<GatewayOptions> options, RegistryAzureEndpoints endpoints, TimeProvider clock, ILoggerFactory loggers)
    {
        _httpClients = httpClients;
        _options = options;
        _endpoints = endpoints;
        _clock = clock;
        _log = loggers.CreateLogger(typeof(ImdsTokenSource).FullName!);
    }

    /// <summary>A valid ARM bearer token. The caller must not log it, store it or send it anywhere but ARM.</summary>
    public async Task<string> GetTokenAsync(CancellationToken cancellationToken)
    {
        if (TryCached(out var cached)) return cached;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (TryCached(out cached)) return cached;   // another caller fetched while this one waited

            var fetched = await FetchAsync(cancellationToken);
            lock (_sync)
            {
                _token = fetched.Token;
                _refreshAt = fetched.RefreshAt;
            }

            return fetched.Token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>ARM said the token is no good: forget it. A no-op when a newer token has already replaced it.</summary>
    public void Invalidate(string rejectedToken)
    {
        lock (_sync)
        {
            if (string.Equals(_token, rejectedToken, StringComparison.Ordinal)) _token = null;
        }
    }

    private bool TryCached(out string token)
    {
        lock (_sync)
        {
            if (_token is { } current && _clock.GetUtcNow() < _refreshAt)
            {
                token = current;
                return true;
            }
        }

        token = "";
        return false;
    }

    private async Task<(string Token, DateTimeOffset RefreshAt)> FetchAsync(CancellationToken cancellationToken)
    {
        var clientId = _options.Value.Registry.ManagedIdentityClientId;
        var uri = new Uri(_endpoints.ImdsBase,
            $"/metadata/identity/oauth2/token?api-version={RegistryAzureEndpoints.ImdsApiVersion}&resource={Uri.EscapeDataString(_endpoints.ArmResource)}&client_id={Uri.EscapeDataString(clientId)}");
        var client = _httpClients.CreateClient(HttpClientName);

        for (var attempt = 1; ; attempt++)
        {
            string transient;
            using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
            {
                request.Headers.Add("Metadata", "true");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_endpoints.ImdsRequestTimeout);
                try
                {
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
                    var status = (int)response.StatusCode;
                    if (status == 200) return await ParseAsync(response, clientId, cancellationToken);
                    if (status is 400 or 401 or 403)
                    {
                        // IMDS answers 400 "Identity not found" when no identity with that client id is assigned to the VM. Retrying cannot fix it.
                        throw new RegistryIssuerException(RegistryIssuerFailure.Unauthorized,
                            $"IMDS refused to issue a token for the configured managed identity (HTTP {status}). Is the identity assigned to this VM?", status);
                    }

                    if (status is 404 or 410 or 429 or >= 500) transient = $"HTTP {status}";
                    else throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, $"IMDS answered with unexpected HTTP {status}.", status);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    transient = "timeout";
                }
                catch (HttpRequestException e)
                {
                    transient = e.GetType().Name;
                }
            }

            if (attempt >= _endpoints.ImdsAttempts)
            {
                _log.LogWarning("IMDS did not return a token after {Attempts} attempts (last: {Reason}).", attempt, transient);
                throw new RegistryIssuerException(RegistryIssuerFailure.Unavailable, $"IMDS did not return a token after {attempt} attempts (last: {transient}).");
            }

            await Task.Delay(Backoff(attempt), cancellationToken);
        }
    }

    private TimeSpan Backoff(int attempt)
    {
        var delay = TimeSpan.FromTicks(_endpoints.RetryBackoff.Ticks << Math.Min(attempt - 1, 10));
        return delay > _endpoints.MaxRetryDelay ? _endpoints.MaxRetryDelay : delay;
    }

    private async Task<(string Token, DateTimeOffset RefreshAt)> ParseAsync(HttpResponseMessage response, string expectedClientId, CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, "IMDS returned a response that is not JSON.");
        }

        using (document)
        {
            var root = document.RootElement;
            string? Text(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var p) ? p.ValueKind switch
            {
                JsonValueKind.String => p.GetString(),
                JsonValueKind.Number => p.GetRawText(),
                _ => null,
            } : null;

            var token = Text("access_token");
            if (string.IsNullOrEmpty(token) || token.Length > 16 * 1024)
                throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, "IMDS returned no usable access token.");
            if (!string.Equals(Text("token_type"), "Bearer", StringComparison.OrdinalIgnoreCase))
                throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, "IMDS returned a token that is not a bearer token.");
            if (Text("resource") is { } resource && !string.Equals(resource.TrimEnd('/'), _endpoints.ArmResource.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, "IMDS returned a token for a different resource.");
            if (Text("client_id") is { } client && !string.Equals(client, expectedClientId, StringComparison.OrdinalIgnoreCase))
                throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, "IMDS returned a token for a different managed identity than the one configured.");

            var now = _clock.GetUtcNow();
            DateTimeOffset expiresAt;
            if (Text("expires_on") is { } on && long.TryParse(on, NumberStyles.None, CultureInfo.InvariantCulture, out var epoch) && epoch > 0 && epoch < 32_503_680_000)
                expiresAt = DateTimeOffset.FromUnixTimeSeconds(epoch);
            else if (Text("expires_in") is { } inSeconds && long.TryParse(inSeconds, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and < 31_536_000)
                expiresAt = now.AddSeconds(seconds);
            else
                throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, "IMDS returned a token without a usable expiry.");

            if (expiresAt <= now.AddMinutes(1))
                throw new RegistryIssuerException(RegistryIssuerFailure.Protocol, "IMDS returned a token that is already (nearly) expired.");

            // Refresh before expiry, but never so early that a short-lived token would be refetched on every call.
            var refreshAt = expiresAt - _endpoints.TokenRefreshMargin;
            var floor = now.AddSeconds(30);
            return (token, refreshAt < floor ? floor : refreshAt);
        }
    }

    public void Dispose() => _gate.Dispose();
}
