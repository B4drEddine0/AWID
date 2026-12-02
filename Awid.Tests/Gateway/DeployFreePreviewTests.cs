using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Awid.ControlPlane.Data;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Gateway;

/// <summary>
/// Who may use AWID Deploy, through the real Gateway and a real database. Both endpoints that answer it, the dashboard's <c>GET /api/me/deploy</c> and the Deploy API's
/// <c>GET /api/internal/users/{id}/entitlements</c>, are asked about the same user every time and must say the same thing (<see cref="AssertBothAsync"/>).
/// </summary>
public sealed class DeployFreePreviewTests
{
    private const string OperatorToken = "operator-token-for-free-preview-tests";
    private const string ServiceSecret = "internal-service-secret-for-free-preview-tests";

    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <param name="preview">Null leaves <c>Gateway:DeployFreePreview:Enabled</c> unset (the default).</param>
    private static Dictionary<string, string?> Settings(bool? preview)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Gateway:OperatorTokenSha256"] = Sha256(OperatorToken),
            ["Gateway:DeployServiceTokenSha256"] = Sha256(ServiceSecret),
        };
        if (preview is { } enabled)
        {
            settings["Gateway:DeployFreePreview:Enabled"] = enabled ? "true" : "false";
        }

        return settings;
    }

    private sealed record Person(ApiClient Client, Guid Id);

    private static async Task<Person> NewUserAsync(ControlPlaneHost host, string email, bool verified = true)
    {
        var client = await host.CreateUserAsync(email, verifyEmail: verified);
        using var me = await client.Http.GetAsync("/api/me");
        me.EnsureSuccessStatusCode();
        return new Person(client, Guid.Parse(JsonDocument.Parse(await me.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!));
    }

    private static HttpClient OperatorClient(ControlPlaneHost host)
    {
        var http = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", OperatorToken);
        http.DefaultRequestHeaders.Add("X-Awid-Csrf", "1");
        return http;
    }

    private static async Task GrantBetaAsync(ControlPlaneHost host, Guid userId)
    {
        using var http = OperatorClient(host);
        using var response = await http.PostAsJsonAsync("/api/operator/beta-entitlements", new { userId, product = "deploy" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static async Task RevokeBetaAsync(ControlPlaneHost host, Guid userId)
    {
        using var http = OperatorClient(host);
        using var response = await http.DeleteAsync($"/api/operator/beta-entitlements/{userId}/deploy");
        Assert.True(response.IsSuccessStatusCode, $"revoke answered {(int)response.StatusCode}");
    }

    private static async Task GrantSubscriptionAsync(ControlPlaneHost host, Guid userId, string plan)
    {
        using var http = OperatorClient(host);
        using var response = await http.PostAsJsonAsync("/api/operator/subscriptions", new
        {
            userId,
            product = "deploy",
            plan,
            startsAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            endsAt = DateTimeOffset.UtcNow.AddDays(30),
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static async Task<JsonElement> InternalAsync(ControlPlaneHost host, Guid userId)
    {
        using var http = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ServiceSecret);
        using var response = await http.GetAsync($"/api/internal/users/{userId}/entitlements");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static async Task<JsonElement> StatusAsync(Person person)
    {
        using var response = await person.Client.Http.GetAsync("/api/me/deploy");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    /// <summary>
    /// Asks both endpoints and requires the same answer from them: the access source, and for every field of the limits the same number
    /// (all zero in the dashboard's answer, no <c>deploy</c> object in the internal one, when there is no access).
    /// </summary>
    private static async Task AssertBothAsync(ControlPlaneHost host, Person person, string access, (int Running, int Saved, int MemoryMb, double Cpu, int DiskMb)? limits, bool betaAccess = false)
    {
        var status = await StatusAsync(person);
        var inner = await InternalAsync(host, person.Id);

        Assert.Equal(access, status.GetProperty("access").GetString());
        Assert.Equal(access, inner.GetProperty("access").GetString());
        Assert.Equal(betaAccess, status.GetProperty("betaAccess").GetBoolean());   // kept for existing clients: true only for "beta"

        // (running, saved, memory, CPU, disk). The older single count "maxDeployments" is the saved count, in both answers.
        var expected = limits ?? (0, 0, 0, 0.0, 0);
        Assert.Equal(expected, (
            status.GetProperty("maxActiveDeployments").GetInt32(), status.GetProperty("maxSavedProjects").GetInt32(), status.GetProperty("maxMemoryMb").GetInt32(),
            status.GetProperty("maxCpuCores").GetDouble(), status.GetProperty("maxDiskMb").GetInt32()));
        Assert.Equal(expected.Saved, status.GetProperty("maxDeployments").GetInt32());

        var deploy = inner.GetProperty("deploy");
        if (limits is null)
        {
            Assert.Equal(JsonValueKind.Null, deploy.ValueKind);
        }
        else
        {
            Assert.Equal(expected, (
                deploy.GetProperty("maxActiveDeployments").GetInt32(), deploy.GetProperty("maxSavedProjects").GetInt32(), deploy.GetProperty("maxMemoryMb").GetInt32(),
                deploy.GetProperty("maxCpuCores").GetDouble(), deploy.GetProperty("maxDiskMb").GetInt32()));
            Assert.Equal(expected.Saved, deploy.GetProperty("maxDeployments").GetInt32());   // what an older Deploy API enforces: the saved count
        }
    }

    // (running, saved, memory MB, CPU, disk MB): the Free plan (what the preview grants), the beta allowlist (unchanged since before the plans), and two paid plans.
    private static readonly (int, int, int, double, int) PreviewLimits = (1, 2, 256, 0.1, 512);
    private static readonly (int, int, int, double, int) BetaLimits = (2, 2, 256, 0.5, 512);
    private static readonly (int, int, int, double, int) ProLimits = (2, 5, 512, 0.25, 1024);
    private static readonly (int, int, int, double, int) StarterLimits = (1, 3, 512, 0.25, 1024);

    // ---- the preview is off unless configured ---------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task With_the_setting_absent_a_verified_account_has_no_deploy_access()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: null));
        var person = await NewUserAsync(host, "default-off@example.com");

        await AssertBothAsync(host, person, "none", null);
    }

    [PostgresFact]
    public async Task With_the_setting_false_a_verified_account_has_no_deploy_access()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: false));
        var person = await NewUserAsync(host, "explicit-off@example.com");

        await AssertBothAsync(host, person, "none", null);
    }

    // ---- the preview, when on ---------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task A_verified_account_gets_the_free_preview_limits_when_it_is_enabled()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: true));
        var person = await NewUserAsync(host, "verified-preview@example.com");

        await AssertBothAsync(host, person, "preview", PreviewLimits);
    }

    [PostgresFact]
    public async Task An_unverified_account_gets_nothing_until_its_email_is_verified()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: true));
        var person = await NewUserAsync(host, "unverified-preview@example.com", verified: false);

        await AssertBothAsync(host, person, "none", null);

        await host.VerifyEmailAsync("unverified-preview@example.com");   // takes effect at once, without signing in again

        await AssertBothAsync(host, person, "preview", PreviewLimits);
    }

    [PostgresFact]
    public async Task A_disabled_account_gets_nothing_the_deploy_api_asks_and_the_dashboard_cannot_be_asked()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: true));
        var person = await NewUserAsync(host, "disabled-preview@example.com");
        await AssertBothAsync(host, person, "preview", PreviewLimits);

        await using (var scope = host.Gateway.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<AwidDbContext>().Users
                .Where(u => u.Id == person.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.DisabledAt, DateTimeOffset.UtcNow));
        }

        var inner = await InternalAsync(host, person.Id);
        Assert.Equal("none", inner.GetProperty("access").GetString());
        Assert.Equal(JsonValueKind.Null, inner.GetProperty("deploy").ValueKind);

        // A disabled account's session is no longer valid, so the dashboard endpoint cannot be asked at all.
        using var dashboard = await person.Client.Http.GetAsync("/api/me/deploy");
        Assert.Equal(HttpStatusCode.Unauthorized, dashboard.StatusCode);
    }

    [PostgresFact]
    public async Task A_revoked_beta_entitlement_blocks_the_preview_while_an_account_without_one_gets_it()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: true));
        var revoked = await NewUserAsync(host, "revoked-beta@example.com");
        var never = await NewUserAsync(host, "never-beta@example.com");

        await GrantBetaAsync(host, revoked.Id);
        await AssertBothAsync(host, revoked, "beta", BetaLimits, betaAccess: true);

        await RevokeBetaAsync(host, revoked.Id);

        await AssertBothAsync(host, revoked, "none", null);            // an explicit refusal: not the preview
        await AssertBothAsync(host, never, "preview", PreviewLimits);  // the same host, the same flag, no row: the preview
    }

    // ---- precedence --------------------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task An_active_beta_entitlement_is_reported_as_beta_even_with_the_preview_on()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: true));
        var person = await NewUserAsync(host, "beta-wins@example.com");
        await GrantBetaAsync(host, person.Id);

        await AssertBothAsync(host, person, "beta", BetaLimits, betaAccess: true);
    }

    [PostgresFact]
    public async Task A_subscription_keeps_its_own_limits_with_the_preview_on_and_beta_still_comes_first()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: true));
        var person = await NewUserAsync(host, "subscriber@example.com");

        await AssertBothAsync(host, person, "preview", PreviewLimits);            // verified, nothing else yet

        await GrantSubscriptionAsync(host, person.Id, "pro");
        await AssertBothAsync(host, person, "subscription", ProLimits);           // the subscription, not the preview, and not downgraded to its limits

        await GrantBetaAsync(host, person.Id);
        await AssertBothAsync(host, person, "beta", BetaLimits, betaAccess: true);   // beta before the subscription, as before (2 deployments, not 5)

        await RevokeBetaAsync(host, person.Id);
        await AssertBothAsync(host, person, "subscription", ProLimits);           // the revoked row blocks the preview only; the subscription still stands
    }

    [PostgresFact]
    public async Task A_subscription_still_applies_with_the_preview_off_and_with_an_unverified_email()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: false));
        var person = await NewUserAsync(host, "subscriber-off@example.com", verified: false);
        await GrantSubscriptionAsync(host, person.Id, "starter");

        await AssertBothAsync(host, person, "subscription", StarterLimits);
    }

    // ---- both endpoints, every state ----------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task The_dashboard_and_the_deploy_api_agree_through_every_state_an_account_can_pass_through()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: true));
        var person = await NewUserAsync(host, "journey@example.com", verified: false);

        await AssertBothAsync(host, person, "none", null);                                   // new, unverified
        await host.VerifyEmailAsync("journey@example.com");
        await AssertBothAsync(host, person, "preview", PreviewLimits);                       // verified
        await GrantBetaAsync(host, person.Id);
        await AssertBothAsync(host, person, "beta", BetaLimits, betaAccess: true);        // beta allowlist
        await RevokeBetaAsync(host, person.Id);
        await AssertBothAsync(host, person, "none", null);                                   // revoked: refused, not the preview
        await GrantSubscriptionAsync(host, person.Id, "pro");
        await AssertBothAsync(host, person, "subscription", ProLimits);                      // a subscription is independent of the revoked beta row
    }

    [PostgresFact]
    public async Task An_unknown_user_is_a_404_from_the_internal_endpoint_as_before()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: true));
        using var http = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ServiceSecret);

        using var response = await http.GetAsync($"/api/internal/users/{Guid.NewGuid()}/entitlements");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
