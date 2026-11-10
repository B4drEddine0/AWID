using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Awid.ControlPlane.Data;
using Awid.ControlPlane.Email;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.ControlPlane;

/// <summary>
/// Integration tests for the password-reset and email-verification flows.
/// Each test runs against its own throwaway PostgreSQL database.
/// </summary>
public sealed class PasswordResetTests
{
    // ---- Constants ----------------------------------------------------------------

    private const string DefaultPassword = "correct horse battery";
    private const string NewPassword = "new-password-horsebattery";
    private const string TestEmail = "user@example.com";

    // ---- Helpers ------------------------------------------------------------------

    private static async Task<(ControlPlaneHost Host, FakeEmailSender Email)> StartAsync(
        IDictionary<string, string?>? overrides = null)
    {
        var emailSender = new FakeEmailSender();
        var host = await ControlPlaneHost.StartAsync(overrides, emailSender: emailSender);
        return (host, emailSender);
    }

    private static async Task<ApiClient> RegisterAsync(
        ControlPlaneHost host, string email = TestEmail, string password = DefaultPassword,
        FakeEmailSender? clearSenderAfter = null)
    {
        var client = host.CreateClient();
        var response = await client.Http.PostAsJsonAsync("/api/auth/register", new { email, password });
        response.EnsureSuccessStatusCode();
        // Registration now sends a verification email; callers that test only password-reset emails pass
        // their FakeEmailSender here so the registration email is discarded before assertions.
        clearSenderAfter?.Clear();
        return client;
    }

    /// <summary>Extracts the token value from the plain-text reset/verify link in the email body.</summary>
    private static string ExtractToken(string text)
    {
        const string marker = "?token=";
        var idx = text.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"Could not find '{marker}' in email body");
        var start = idx + marker.Length;
        var end = text.IndexOfAny(['\n', '\r', ' '], start);
        var encoded = end < 0 ? text[start..] : text[start..end];
        return Uri.UnescapeDataString(encoded.Trim());
    }

    // ---- Password reset request --------------------------------------------------

    [PostgresFact]
    public async Task Request_returns_200_for_registered_email()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        await RegisterAsync(host, clearSenderAfter: emailSender);
        var response = await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/request", new { email = TestEmail });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(emailSender.Sent);
        Assert.Contains("reset", emailSender.Sent[0].Subject, StringComparison.OrdinalIgnoreCase);
    }

    [PostgresFact]
    public async Task Request_returns_200_for_unknown_email_enumeration_resistance()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        var response = await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/request", new { email = "nobody@example.com" });

        // Always 200 regardless of whether the address exists.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(emailSender.Sent);
    }

    [PostgresFact]
    public async Task Duplicate_request_is_silently_suppressed_by_cooldown()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        await RegisterAsync(host, clearSenderAfter: emailSender);
        var client = host.CreateClient();

        await client.Http.PostAsJsonAsync("/api/auth/password-reset/request", new { email = TestEmail });
        await client.Http.PostAsJsonAsync("/api/auth/password-reset/request", new { email = TestEmail });

        // Second request must not send a second email (cooldown active via partial unique index).
        Assert.Single(emailSender.Sent);
    }

    [PostgresFact]
    public async Task Email_contains_reset_link_with_token()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        await RegisterAsync(host, clearSenderAfter: emailSender);
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/request", new { email = TestEmail });

        var body = emailSender.Sent[0].TextBody;
        Assert.Contains("/reset-password?token=", body, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Email_reset_link_uses_configured_https_base_url()
    {
        var (host, emailSender) = await StartAsync(new Dictionary<string, string?>
        {
            ["ControlPlane:DashboardUrl"] = "https://awid.test",
        });
        await using var _ = host;

        await RegisterAsync(host, clearSenderAfter: emailSender);
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/request", new { email = TestEmail });

        var body = emailSender.Sent[0].TextBody;

        // The plain-text body must contain a fully-qualified HTTPS reset link.
        Assert.Contains("https://awid.test/reset-password?token=", body, StringComparison.Ordinal);

        // Confirm no empty-host (http:///) or bare-path (\n/reset-password) form is present.
        Assert.DoesNotContain("http:///", body, StringComparison.Ordinal);
        Assert.DoesNotContain("\n/reset-password", body, StringComparison.Ordinal);
    }

    /// <summary>
    /// When <see cref="ControlPlaneOptions.DashboardUrl"/> is configured, the HTML email body
    /// must also carry a correctly-formed href — not an empty-host or relative URL.
    /// </summary>
    [PostgresFact]
    public async Task Email_reset_link_is_well_formed_in_html_body()
    {
        var (host, emailSender) = await StartAsync(new Dictionary<string, string?>
        {
            ["ControlPlane:DashboardUrl"] = "https://awid.test",
        });
        await using var _ = host;

        await RegisterAsync(host, clearSenderAfter: emailSender);
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/request", new { email = TestEmail });

        var html = emailSender.Sent[0].HtmlBody;

        // The href attribute in the button must be the full HTTPS URL.
        Assert.Contains("href=\"https://awid.test/reset-password?token=", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"http:///", html, StringComparison.Ordinal);
    }

    // ---- Password reset confirm --------------------------------------------------

    [PostgresFact]
    public async Task Confirm_changes_password_and_returns_204()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        await RegisterAsync(host, clearSenderAfter: emailSender);
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/request", new { email = TestEmail });

        var token = ExtractToken(emailSender.Sent[0].TextBody);
        var response = await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/confirm", new { token, newPassword = NewPassword });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [PostgresFact]
    public async Task Confirm_allows_login_with_new_password()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        await RegisterAsync(host, clearSenderAfter: emailSender);
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/request", new { email = TestEmail });
        var token = ExtractToken(emailSender.Sent[0].TextBody);
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/confirm", new { token, newPassword = NewPassword });

        var loginResponse = await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/login", new { email = TestEmail, password = NewPassword });
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
    }

    [PostgresFact]
    public async Task Confirm_rejects_old_password_after_reset()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        await RegisterAsync(host, clearSenderAfter: emailSender);
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/request", new { email = TestEmail });
        var token = ExtractToken(emailSender.Sent[0].TextBody);
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/confirm", new { token, newPassword = NewPassword });

        var response = await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/login", new { email = TestEmail, password = DefaultPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [PostgresFact]
    public async Task Confirm_revokes_all_sessions_on_success()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        var userClient = await RegisterAsync(host, clearSenderAfter: emailSender);

        // Confirm the user is signed in.
        Assert.Equal(HttpStatusCode.OK, (await userClient.Http.GetAsync("/api/me")).StatusCode);

        // Request and confirm reset.
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/request", new { email = TestEmail });
        var token = ExtractToken(emailSender.Sent[0].TextBody);
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/confirm", new { token, newPassword = NewPassword });

        // The original session is now revoked.
        var afterReset = await userClient.Http.GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.Unauthorized, afterReset.StatusCode);
    }

    [PostgresFact]
    public async Task Confirm_revokes_all_access_tokens_on_success()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        var userClient = await RegisterAsync(host, clearSenderAfter: emailSender);

        // Verify email so the token-creation gate does not block this test (which is about revocation, not verification).
        await host.VerifyEmailAsync(TestEmail);

        // Create a personal access token.
        var createResponse = await userClient.Http.PostAsJsonAsync("/api/tokens", new { name = "ci-token" });
        createResponse.EnsureSuccessStatusCode();
        var created = await createResponse.Content.ReadFromJsonAsync<CreatedTokenResponse>();
        Assert.NotNull(created?.Secret);

        // Reset password.
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/request", new { email = TestEmail });
        var resetToken = ExtractToken(emailSender.Sent[0].TextBody);
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/confirm", new { token = resetToken, newPassword = NewPassword });

        // The access token is revoked — whoami returns 401.
        using var cliClient = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        cliClient.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", created.Secret);
        Assert.Equal(HttpStatusCode.Unauthorized, (await cliClient.GetAsync("/api/cli/whoami")).StatusCode);
    }

    [PostgresFact]
    public async Task Confirm_returns_400_for_invalid_token()
    {
        var (host, _) = await StartAsync();
        await using var _ = host;

        var response = await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/confirm", new { token = "not-a-real-token", newPassword = NewPassword });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [PostgresFact]
    public async Task Confirm_returns_400_if_token_already_used()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        await RegisterAsync(host, clearSenderAfter: emailSender);
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/request", new { email = TestEmail });
        var token = ExtractToken(emailSender.Sent[0].TextBody);

        // First confirm succeeds.
        var first = await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/confirm", new { token, newPassword = NewPassword });
        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);

        // Second confirm with the same token fails.
        var second = await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/confirm", new { token, newPassword = NewPassword });
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
    }

    [PostgresFact]
    public async Task Confirm_rejects_weak_password()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        await RegisterAsync(host, clearSenderAfter: emailSender);
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/request", new { email = TestEmail });
        var token = ExtractToken(emailSender.Sent[0].TextBody);

        var response = await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/confirm", new { token, newPassword = "short" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [PostgresFact]
    public async Task Concurrent_confirm_requests_one_succeeds_one_fails()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        await RegisterAsync(host, clearSenderAfter: emailSender);
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/request", new { email = TestEmail });
        var token = ExtractToken(emailSender.Sent[0].TextBody);

        // Fire two confirms simultaneously against the same token.
        var t1 = host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/confirm", new { token, newPassword = NewPassword });
        var t2 = host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/confirm", new { token, newPassword = NewPassword });

        var results = await Task.WhenAll(t1, t2);
        var statuses = results.Select(r => r.StatusCode).OrderBy(s => s).ToList();

        // Exactly one must succeed (204) and one must fail (400 — token already consumed).
        // OrderBy sorts numerically: NoContent (204) < BadRequest (400).
        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.BadRequest], statuses);
    }

    [PostgresFact]
    public async Task New_request_allowed_after_token_is_consumed()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        await RegisterAsync(host, clearSenderAfter: emailSender);

        // First cycle: request → confirm.
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/request", new { email = TestEmail });
        var token = ExtractToken(emailSender.Sent[0].TextBody);
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/confirm", new { token, newPassword = NewPassword });

        emailSender.Clear();

        // Second request should work now that the first token is consumed.
        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/password-reset/request", new { email = TestEmail });
        Assert.Single(emailSender.Sent);
    }

    // ---- Email verification ------------------------------------------------------

    [PostgresFact]
    public async Task Verify_request_sends_email()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        var userClient = await RegisterAsync(host);
        var response = await userClient.Http.PostAsync("/api/account/email/verify/request", null);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Single(emailSender.Sent);
        Assert.Contains("verify", emailSender.Sent[0].Subject, StringComparison.OrdinalIgnoreCase);
    }

    [PostgresFact]
    public async Task Verify_confirm_sets_email_verified_at()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        var userClient = await RegisterAsync(host);
        await userClient.Http.PostAsync("/api/account/email/verify/request", null);

        var token = ExtractToken(emailSender.Sent[0].TextBody);
        var response = await host.CreateClient().Http.PostAsJsonAsync(
            "/api/account/email/verify/confirm", new { token });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        var user = await db.Users.FirstAsync(u => u.Email == TestEmail);
        Assert.NotNull(user.EmailVerifiedAt);
    }

    [PostgresFact]
    public async Task Verify_confirm_returns_400_for_invalid_token()
    {
        var (host, _) = await StartAsync();
        await using var _ = host;

        var response = await host.CreateClient().Http.PostAsJsonAsync(
            "/api/account/email/verify/confirm", new { token = "bad-token" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [PostgresFact]
    public async Task Verify_confirm_second_use_returns_400()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        var userClient = await RegisterAsync(host);
        await userClient.Http.PostAsync("/api/account/email/verify/request", null);

        var token = ExtractToken(emailSender.Sent[0].TextBody);
        var first = await host.CreateClient().Http.PostAsJsonAsync(
            "/api/account/email/verify/confirm", new { token });
        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);

        var second = await host.CreateClient().Http.PostAsJsonAsync(
            "/api/account/email/verify/confirm", new { token });
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
    }

    [PostgresFact]
    public async Task Verify_request_is_no_op_if_already_verified()
    {
        var (host, emailSender) = await StartAsync();
        await using var _ = host;

        var userClient = await RegisterAsync(host);

        // Verify via first token.
        await userClient.Http.PostAsync("/api/account/email/verify/request", null);
        var token = ExtractToken(emailSender.Sent[0].TextBody);
        await host.CreateClient().Http.PostAsJsonAsync("/api/account/email/verify/confirm", new { token });

        emailSender.Clear();

        // A second verify request should be silently ignored (already verified).
        var response = await userClient.Http.PostAsync("/api/account/email/verify/request", null);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(emailSender.Sent);
    }

    // ---- Per-email rate limit ----------------------------------------------------

    /// <summary>
    /// After exhausting the per-email permit quota (PasswordResetEmailRequestsPerHour=1),
    /// further requests return 200 but do not send an email. The response is indistinguishable
    /// from the "user not found" case — enumeration resistance is preserved.
    /// </summary>
    [PostgresFact]
    public async Task Email_rate_limit_silently_suppresses_request_and_returns_200()
    {
        // Tight limit so the test does not need many request+confirm cycles.
        var (host, emailSender) = await StartAsync(new Dictionary<string, string?>
        {
            ["ControlPlane:PasswordResetEmailRequestsPerHour"] = "1",
        });
        await using var _ = host;

        await RegisterAsync(host, clearSenderAfter: emailSender);
        var client = host.CreateClient();

        // First request: permit acquired, email sent.
        var r1 = await client.Http.PostAsJsonAsync("/api/auth/password-reset/request", new { email = TestEmail });
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        Assert.Single(emailSender.Sent);

        // Consume the DB token so the database cooldown is not the reason the next request is suppressed.
        var token = ExtractToken(emailSender.Sent[0].TextBody);
        await client.Http.PostAsJsonAsync("/api/auth/password-reset/confirm", new { token, newPassword = NewPassword });
        emailSender.Clear();

        // Second request: per-email limit exhausted → 200, no email.
        var r2 = await client.Http.PostAsJsonAsync("/api/auth/password-reset/request", new { email = TestEmail });
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        Assert.Empty(emailSender.Sent);
    }

    [PostgresFact]
    public async Task Email_rate_limit_does_not_affect_different_addresses()
    {
        var (host, emailSender) = await StartAsync(new Dictionary<string, string?>
        {
            ["ControlPlane:PasswordResetEmailRequestsPerHour"] = "1",
        });
        await using var _ = host;

        const string emailA = "alice@example.com";
        const string emailB = "bob@example.com";

        await RegisterAsync(host, emailA, DefaultPassword, emailSender);
        await RegisterAsync(host, emailB, DefaultPassword, emailSender);

        var client = host.CreateClient();

        // Exhaust the per-email limit for alice.
        await client.Http.PostAsJsonAsync("/api/auth/password-reset/request", new { email = emailA });
        Assert.Single(emailSender.Sent);

        var tokenA = ExtractToken(emailSender.Sent[0].TextBody);
        await client.Http.PostAsJsonAsync("/api/auth/password-reset/confirm", new { token = tokenA, newPassword = NewPassword });
        emailSender.Clear();

        // alice's limit is now exhausted (1/1 used).
        await client.Http.PostAsJsonAsync("/api/auth/password-reset/request", new { email = emailA });
        Assert.Empty(emailSender.Sent); // rate limited

        // bob's limit is completely independent — his request goes through.
        await client.Http.PostAsJsonAsync("/api/auth/password-reset/request", new { email = emailB });
        Assert.Single(emailSender.Sent);
    }

    /// <summary>
    /// Requests using different casings of the same address share one rate-limit bucket
    /// because <see cref="Awid.ControlPlane.Services.PasswordResetService"/> normalizes the
    /// email before passing it to the limiter.
    /// </summary>
    [PostgresFact]
    public async Task Email_rate_limit_is_case_insensitive_via_normalization()
    {
        var (host, emailSender) = await StartAsync(new Dictionary<string, string?>
        {
            ["ControlPlane:PasswordResetEmailRequestsPerHour"] = "1",
        });
        await using var _ = host;

        // Register with lowercase.
        await RegisterAsync(host, TestEmail, DefaultPassword, emailSender);
        var client = host.CreateClient();

        // First request (lowercase) uses the single permit.
        await client.Http.PostAsJsonAsync("/api/auth/password-reset/request", new { email = TestEmail });
        Assert.Single(emailSender.Sent);

        var token = ExtractToken(emailSender.Sent[0].TextBody);
        await client.Http.PostAsJsonAsync("/api/auth/password-reset/confirm", new { token, newPassword = NewPassword });
        emailSender.Clear();

        // Same address in uppercase: normalized → same bucket → rate limited.
        var upper = TestEmail.ToUpperInvariant();
        var r = await client.Http.PostAsJsonAsync("/api/auth/password-reset/request", new { email = upper });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode); // still 200 — enumeration resistance
        Assert.Empty(emailSender.Sent);                // but no email (rate limited)
    }

    /// <summary>
    /// Rate-limited requests MUST return 200, never 429. 429 would reveal to an attacker
    /// that the address is being targeted, breaking enumeration resistance.
    /// </summary>
    [PostgresFact]
    public async Task Email_rate_limit_returns_200_not_429_when_throttled()
    {
        var (host, emailSender) = await StartAsync(new Dictionary<string, string?>
        {
            ["ControlPlane:PasswordResetEmailRequestsPerHour"] = "1",
        });
        await using var _ = host;

        await RegisterAsync(host, clearSenderAfter: emailSender);
        var client = host.CreateClient();

        // Use up the single permit.
        await client.Http.PostAsJsonAsync("/api/auth/password-reset/request", new { email = TestEmail });
        var token = ExtractToken(emailSender.Sent[0].TextBody);
        await client.Http.PostAsJsonAsync("/api/auth/password-reset/confirm", new { token, newPassword = NewPassword });
        emailSender.Clear();

        // Rate-limited request must return 200, not 429.
        for (var i = 0; i < 5; i++)
        {
            var r = await client.Http.PostAsJsonAsync("/api/auth/password-reset/request", new { email = TestEmail });
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }

        Assert.Empty(emailSender.Sent);
    }

    // ---- Private DTOs ------------------------------------------------------------

    private sealed record CreatedTokenResponse(TokenRecord Token, string Secret);
    private sealed record TokenRecord(string Id);
}
