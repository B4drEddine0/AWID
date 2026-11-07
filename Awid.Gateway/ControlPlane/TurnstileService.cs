using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Awid.ControlPlane;

namespace Awid.Gateway.ControlPlane;

/// <summary>
/// Validates Cloudflare Turnstile CAPTCHA tokens for browser-facing authentication endpoints.
///
/// When <c>ControlPlane:TurnstileSecretKey</c> is not set every call returns <c>true</c>, so dev/test
/// environments and deployments without CAPTCHA are unaffected (opt-in).
///
/// CLI and device-code flows never send a token; callers on those code paths must not invoke this service.
///
/// Network failures fail open: Cloudflare being unreachable does not lock users out. IP-based rate
/// limiting (<see cref="GatewayApplication.AuthPolicy"/>) remains active as a second line of defence.
/// </summary>
public sealed class TurnstileService(
    IHttpClientFactory http,
    IOptions<ControlPlaneOptions> controlPlane,
    IOptions<GatewayOptions> gateway,
    ILogger<TurnstileService> logger)
{
    private const string SiteVerifyUrl = "https://challenges.cloudflare.com/turnstile/v1/siteverify";

    /// <summary><c>true</c> when <c>ControlPlane:TurnstileSecretKey</c> is configured.</summary>
    public bool IsEnabled => !string.IsNullOrWhiteSpace(controlPlane.Value.TurnstileSecretKey);

    /// <summary>
    /// Validates <paramref name="token"/> against Cloudflare's siteverify endpoint.
    /// <list type="bullet">
    ///   <item>Returns <c>true</c> when CAPTCHA is not configured (key absent).</item>
    ///   <item>Returns <c>false</c> when the key is set but <paramref name="token"/> is null/empty.</item>
    ///   <item>Returns <c>false</c> when Cloudflare returns <c>success: false</c> or a hostname mismatch.</item>
    ///   <item>Returns <c>true</c> (fail open) when Cloudflare's API is unreachable.</item>
    /// </list>
    /// </summary>
    public async Task<bool> ValidateAsync(string? token, string? remoteIp, CancellationToken cancellationToken)
    {
        var secret = controlPlane.Value.TurnstileSecretKey;
        if (string.IsNullOrWhiteSpace(secret))
        {
            return true; // CAPTCHA not configured: pass.
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return false; // Secret is set but the client supplied no token.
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
                // Unexpected HTTP error from Cloudflare: fail open, log for alerting.
                logger.LogWarning("Turnstile siteverify returned HTTP {Status}; failing open", (int)response.StatusCode);
                return true;
            }

            var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);

            if (!json.GetProperty("success").GetBoolean())
            {
                // Token was invalid, expired, or already consumed.
                return false;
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
                return false;
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // DNS, TLS, or timeout failures: fail open.
            logger.LogWarning(ex, "Turnstile network error; failing open (rate limiting still active)");
            return true;
        }
    }
}
