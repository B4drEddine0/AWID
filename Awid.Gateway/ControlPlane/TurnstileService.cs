using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Awid.ControlPlane;

namespace Awid.Gateway.ControlPlane;

/// <summary>
/// Result of a Turnstile CAPTCHA verification attempt.
/// </summary>
public enum TurnstileResult
{
    /// <summary>Token verified (or CAPTCHA not configured — opt-in).</summary>
    Passed,
    /// <summary>Token was invalid, expired, missing, or issued for a different site.</summary>
    Failed,
    /// <summary>
    /// Cloudflare's siteverify API was unreachable (HTTP error or network failure).
    /// Callers should respond with 503 Service Unavailable so the user can retry rather than silently
    /// letting unauthenticated requests through. IP-based rate limiting remains active as a second line
    /// of defence, but it cannot replace CAPTCHA verification; therefore this result is fail-closed.
    /// </summary>
    Unavailable,
}

/// <summary>
/// Validates Cloudflare Turnstile CAPTCHA tokens for browser-facing authentication endpoints.
///
/// When <c>ControlPlane:TurnstileSecretKey</c> is not set every call returns <see cref="TurnstileResult.Passed"/>,
/// so dev/test environments and deployments without CAPTCHA are unaffected (opt-in).
///
/// CLI and device-code flows never send a token; callers on those code paths must not invoke this service.
///
/// Network failures return <see cref="TurnstileResult.Unavailable"/> (fail-closed): the caller returns 503
/// so the user can retry once Cloudflare is reachable, rather than silently bypassing the check.
/// </summary>
public sealed class TurnstileService(
    IHttpClientFactory http,
    IOptions<ControlPlaneOptions> controlPlane,
    IOptions<GatewayOptions> gateway,
    ILogger<TurnstileService> logger)
{
    private const string SiteVerifyUrl = "https://challenges.cloudflare.com/turnstile/v0/siteverify";

    /// <summary><c>true</c> when <c>ControlPlane:TurnstileSecretKey</c> is configured.</summary>
    public bool IsEnabled => !string.IsNullOrWhiteSpace(controlPlane.Value.TurnstileSecretKey);

    /// <summary>
    /// Validates <paramref name="token"/> against Cloudflare's siteverify endpoint.
    /// <list type="bullet">
    ///   <item>Returns <see cref="TurnstileResult.Passed"/> when CAPTCHA is not configured (key absent).</item>
    ///   <item>Returns <see cref="TurnstileResult.Failed"/> when the key is set but <paramref name="token"/> is null/empty.</item>
    ///   <item>Returns <see cref="TurnstileResult.Failed"/> when Cloudflare returns <c>success: false</c> or a hostname mismatch.</item>
    ///   <item>Returns <see cref="TurnstileResult.Unavailable"/> when Cloudflare's API is unreachable (fail-closed).</item>
    /// </list>
    /// </summary>
    public async Task<TurnstileResult> ValidateAsync(string? token, string? remoteIp, CancellationToken cancellationToken)
    {
        var secret = controlPlane.Value.TurnstileSecretKey;
        if (string.IsNullOrWhiteSpace(secret))
        {
            return TurnstileResult.Passed; // CAPTCHA not configured: pass.
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return TurnstileResult.Failed; // Secret is set but the client supplied no token.
        }

        var form = new List<KeyValuePair<string, string>>
        {
            new("secret", secret),
            new("response", token),
        };
        if (!string.IsNullOrWhiteSpace(remoteIp))
        {
            form.Add(new("remoteip", remoteIp));
        }

        try
        {
            var client = http.CreateClient("turnstile");
            using var response = await client.PostAsync(
                SiteVerifyUrl,
                new FormUrlEncodedContent(form),
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                // Unexpected HTTP error from Cloudflare: fail closed so the check is not bypassed silently.
                logger.LogWarning("Turnstile siteverify returned HTTP {Status}; failing closed", (int)response.StatusCode);
                return TurnstileResult.Unavailable;
            }

            var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);

            if (!json.GetProperty("success").GetBoolean())
            {
                // Token was invalid, expired, or already consumed.
                return TurnstileResult.Failed;
            }

            // Hostname binding: a token issued on a different site must not be accepted here.
            // The "hostname" field is omitted for localhost in test mode, so only reject on explicit mismatch.
            var expected = gateway.Value.PublicDomain;
            if (json.TryGetProperty("hostname", out var hostnameEl)
                && hostnameEl.ValueKind == JsonValueKind.String
                && hostnameEl.GetString() is { Length: > 0 } actual
                && !string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Turnstile hostname mismatch: expected {Expected}, got {Actual}", expected, actual);
                return TurnstileResult.Failed;
            }

            return TurnstileResult.Passed;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // DNS, TLS, or timeout failures: fail closed.
            logger.LogWarning(ex, "Turnstile network error; failing closed");
            return TurnstileResult.Unavailable;
        }
    }
}
