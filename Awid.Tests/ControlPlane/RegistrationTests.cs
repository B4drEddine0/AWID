using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Awid.ControlPlane.Email;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.ControlPlane;

/// <summary>
/// Integration tests for the registration flow, focusing on email verification.
/// Each test runs against its own throwaway PostgreSQL database.
/// </summary>
public sealed class RegistrationTests
{
    private const string TestEmail = "user@example.com";
    private const string TestPassword = "correct horse battery";

    // ---- Email verification on registration ----------------------------------------

    /// <summary>
    /// Registering a new account must automatically send an email-verification message
    /// without requiring the user to request it manually.
    /// </summary>
    [PostgresFact]
    public async Task Registration_sends_email_verification_on_success()
    {
        var emailSender = new FakeEmailSender();
        await using var host = await ControlPlaneHost.StartAsync(emailSender: emailSender);

        using var response = await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/register", new { email = TestEmail, password = TestPassword });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Single(emailSender.Sent);
        Assert.Contains("verify", emailSender.Sent[0].Subject, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/verify-email?token=", emailSender.Sent[0].TextBody, StringComparison.Ordinal);
    }

    /// <summary>
    /// If the email sender is unavailable or throttled, registration must still return
    /// 201 — email verification failure is non-critical.
    /// </summary>
    [PostgresFact]
    public async Task Registration_succeeds_even_when_email_send_fails()
    {
        var emailSender = new FakeEmailSender { NextResult = EmailSendResult.Failed };
        await using var host = await ControlPlaneHost.StartAsync(emailSender: emailSender);

        using var response = await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/register", new { email = TestEmail, password = TestPassword });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        // FakeEmailSender does not capture when NextResult != Sent; the user is still created.
        Assert.Empty(emailSender.Sent);
    }

    /// <summary>
    /// The verification link in the registration email must use the configured DashboardUrl,
    /// not an empty-host (http:///) or bare-path form.
    /// </summary>
    [PostgresFact]
    public async Task Registration_verification_link_uses_configured_dashboard_url()
    {
        var emailSender = new FakeEmailSender();
        await using var host = await ControlPlaneHost.StartAsync(
            overrides: new Dictionary<string, string?> { ["ControlPlane:DashboardUrl"] = "https://awid.test" },
            emailSender: emailSender);

        await host.CreateClient().Http.PostAsJsonAsync(
            "/api/auth/register", new { email = TestEmail, password = TestPassword });

        var body = emailSender.Sent[0].TextBody;
        Assert.Contains("https://awid.test/verify-email?token=", body, StringComparison.Ordinal);
        Assert.DoesNotContain("http:///", body, StringComparison.Ordinal);
        Assert.DoesNotContain("\n/verify-email", body, StringComparison.Ordinal);
    }

    // ---- Email verification enforcement -------------------------------------------

    /// <summary>Extracts the token value from the plain-text verify/reset link in the email body.</summary>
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

    private static async Task VerifyEmailAsync(ControlPlaneHost host, FakeEmailSender emailSender)
    {
        var token = ExtractToken(emailSender.Sent[0].TextBody);
        using var response = await host.CreateClient().Http.PostAsJsonAsync(
            "/api/account/email/verify/confirm", new { token });
        response.EnsureSuccessStatusCode();
    }

    [PostgresFact]
    public async Task Unverified_user_cannot_create_tokens()
    {
        var emailSender = new FakeEmailSender();
        await using var host = await ControlPlaneHost.StartAsync(emailSender: emailSender);
        var client = await host.CreateUserAsync("alice@example.com", verifyEmail: false);

        using var response = await client.Http.PostAsJsonAsync("/api/tokens", new { name = "ci", expiresInDays = (int?)null });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("EMAIL_NOT_VERIFIED", json.GetProperty("code").GetString());
    }

    [PostgresFact]
    public async Task Verified_user_can_create_tokens()
    {
        var emailSender = new FakeEmailSender();
        await using var host = await ControlPlaneHost.StartAsync(emailSender: emailSender);
        var client = await host.CreateUserAsync("alice@example.com", verifyEmail: false);

        await VerifyEmailAsync(host, emailSender);

        using var response = await client.Http.PostAsJsonAsync("/api/tokens", new { name = "ci", expiresInDays = (int?)null });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [PostgresFact]
    public async Task Unverified_user_cannot_reserve_subdomains()
    {
        var emailSender = new FakeEmailSender();
        await using var host = await ControlPlaneHost.StartAsync(emailSender: emailSender);
        var client = await host.CreateUserAsync("alice@example.com", verifyEmail: false);

        // Create a project first (project creation is not gated).
        using var proj = await client.Http.PostAsJsonAsync("/api/projects", new { name = "my-project" });
        Assert.Equal(HttpStatusCode.Created, proj.StatusCode);
        var projectId = JsonDocument.Parse(await proj.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;

        using var response = await client.Http.PostAsJsonAsync(
            $"/api/projects/{projectId}/subdomains", new { subdomain = "my-app" });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("EMAIL_NOT_VERIFIED", json.GetProperty("code").GetString());
    }

    [PostgresFact]
    public async Task Verified_user_can_reserve_subdomains()
    {
        var emailSender = new FakeEmailSender();
        await using var host = await ControlPlaneHost.StartAsync(emailSender: emailSender);
        var client = await host.CreateUserAsync("alice@example.com", verifyEmail: false);

        await VerifyEmailAsync(host, emailSender);

        using var proj = await client.Http.PostAsJsonAsync("/api/projects", new { name = "my-project" });
        Assert.Equal(HttpStatusCode.Created, proj.StatusCode);
        var projectId = JsonDocument.Parse(await proj.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;

        using var response = await client.Http.PostAsJsonAsync(
            $"/api/projects/{projectId}/subdomains", new { subdomain = "my-app" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }
}
