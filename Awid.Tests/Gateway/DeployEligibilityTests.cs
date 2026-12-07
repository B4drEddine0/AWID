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
/// Who may use AWID Deploy, through the real Gateway and a real database: ONLY an account with an active subscription to a paid plan (Starter, Pro or Business), paid or granted by
/// an administrator. Both endpoints that answer it, the dashboard's <c>GET /api/me/deploy</c> and the Deploy API's <c>GET /api/internal/users/{id}/entitlements</c>, are asked about
/// the same user every time and must say the same thing (<see cref="AssertBothAsync"/>).
/// </summary>
public sealed class DeployEligibilityTests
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
    private static async Task AssertBothAsync(ControlPlaneHost host, Person person, string access, (int Running, int Saved, int MemoryMb, double Cpu, int DiskMb)? limits)
    {
        var status = await StatusAsync(person);
        var inner = await InternalAsync(host, person.Id);

        Assert.Equal(access, status.GetProperty("access").GetString());
        Assert.Equal(access, inner.GetProperty("access").GetString());
        Assert.False(status.GetProperty("betaAccess").GetBoolean());   // kept for existing clients; the beta allowlist no longer grants anything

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

    // (running, saved, memory MB, CPU, disk MB) of two paid plans.
    private static readonly (int, int, int, double, int) ProLimits = (2, 5, 512, 0.25, 1024);
    private static readonly (int, int, int, double, int) StarterLimits = (1, 3, 512, 0.25, 1024);

    /// <summary>Writes a subscription row as the billing service or an administrator would (a paid one: <c>payment</c> from Paddle).</summary>
    private static async Task<Guid> SubscribeAsync(ControlPlaneHost host, Guid userId, string plan, string status, string source = SubscriptionSources.Payment,
        TimeSpan? endsIn = null, bool canceled = false)
    {
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        var now = DateTimeOffset.UtcNow;
        var row = new Subscription
        {
            Id = Guid.CreateVersion7(), UserId = userId, Product = "deploy", Plan = plan, Status = status, Source = source, Provider = source == SubscriptionSources.Payment ? "paddle" : null,
            StartsAt = now.AddDays(-3), EndsAt = now + (endsIn ?? TimeSpan.FromDays(27)), CanceledAt = canceled ? now.AddHours(-1) : null, CreatedAt = now.AddDays(-3),
            AmountMinor = source == SubscriptionSources.Payment ? 500 : 0, Currency = "USD",
        };
        db.Subscriptions.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private static async Task SetStatusAsync(ControlPlaneHost host, Guid subscriptionId, string status, bool canceled = false)
    {
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AwidDbContext>().Subscriptions.Where(s => s.Id == subscriptionId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, status)
            .SetProperty(x => x.CanceledAt, canceled ? DateTimeOffset.UtcNow : null));
    }

    // ---- the Free plan, the old beta allowlist and the old free preview grant nothing ------------------------------------------------------------

    [PostgresFact]
    public async Task A_verified_Free_account_has_no_deploy_access_even_with_the_old_free_preview_switched_on()
    {
        foreach (var preview in new bool?[] { null, false, true })
        {
            await using var host = await ControlPlaneHost.StartAsync(Settings(preview));
            var person = await NewUserAsync(host, $"free-{preview?.ToString() ?? "unset"}@example.com");
            await AssertBothAsync(host, person, "none", null);
        }
    }

    [PostgresFact]
    public async Task The_old_admin_switch_that_opened_Deploy_to_the_Free_plan_is_gone_and_a_stored_value_is_ignored()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: null));
        var person = await NewUserAsync(host, "stored-switch@example.com");
        await using (var scope = host.Gateway.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
            db.PlatformSettings.Add(new PlatformSetting { Key = "deploy.free_plan.open", Value = "true", UpdatedAt = DateTimeOffset.UtcNow });   // a value stored before the change
            await db.SaveChangesAsync();
        }
        Assert.DoesNotContain(Awid.Gateway.Admin.PlatformSettings.Definitions, d => d.Key == "deploy.free_plan.open");
        await AssertBothAsync(host, person, "none", null);
    }

    [PostgresFact]
    public async Task A_beta_allowlist_entry_no_longer_grants_deploy()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: true));
        var person = await NewUserAsync(host, "former-beta@example.com");
        await GrantBetaAsync(host, person.Id);
        await AssertBothAsync(host, person, "none", null);
        await RevokeBetaAsync(host, person.Id);
        await AssertBothAsync(host, person, "none", null);
    }

    // ---- active paid subscriptions grant Deploy, whoever granted them ----------------------------------------------------------------------

    [PostgresFact]
    public async Task An_active_paid_subscription_grants_its_plans_limits_whether_paid_or_granted_by_an_administrator()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: null));
        var payer = await NewUserAsync(host, "payer@example.com");
        await SubscribeAsync(host, payer.Id, "starter", SubscriptionStatuses.Active);
        await AssertBothAsync(host, payer, "subscription", StarterLimits);

        var granted = await NewUserAsync(host, "granted@example.com");
        await GrantSubscriptionAsync(host, granted.Id, "pro");   // an administrator's grant of a paid plan
        await AssertBothAsync(host, granted, "subscription", ProLimits);

        var unverified = await NewUserAsync(host, "unverified-payer@example.com", verified: false);
        await SubscribeAsync(host, unverified.Id, "starter", SubscriptionStatuses.Active);
        await AssertBothAsync(host, unverified, "subscription", StarterLimits);   // the plan decides, not the email check (pushing images asks for it separately)
    }

    [PostgresFact]
    public async Task An_administrators_grant_of_the_Free_plan_grants_no_deploy()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: true));
        var person = await NewUserAsync(host, "free-grant@example.com");
        await SubscribeAsync(host, person.Id, "free", SubscriptionStatuses.Active, SubscriptionSources.Admin, endsIn: TimeSpan.FromDays(3650));
        await AssertBothAsync(host, person, "none", null);
    }

    // ---- inactive subscriptions grant nothing -----------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Pending_past_due_canceled_expired_and_ended_subscriptions_grant_nothing()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: true));
        var cases = new (string Email, string Status, bool Canceled, TimeSpan? EndsIn, string Access)[]
        {
            ("pending@example.com", SubscriptionStatuses.Pending, false, null, "none"),            // a checkout whose payment was never verified
            ("pastdue@example.com", SubscriptionStatuses.PastDue, false, null, "payment_due"),      // the renewal payment failed
            ("cancelled@example.com", SubscriptionStatuses.Cancelled, false, null, "none"),
            ("canceled-at@example.com", SubscriptionStatuses.Active, true, null, "none"),            // canceled now (refund, chargeback)
            ("expired@example.com", SubscriptionStatuses.Expired, false, null, "none"),
            ("ended@example.com", SubscriptionStatuses.Active, false, TimeSpan.FromMinutes(-1), "none"),   // its period is over
        };
        foreach (var c in cases)
        {
            var person = await NewUserAsync(host, c.Email);
            await SubscribeAsync(host, person.Id, "business", c.Status, endsIn: c.EndsIn, canceled: c.Canceled);
            await AssertBothAsync(host, person, c.Access, null);
        }
    }

    [PostgresFact]
    public async Task A_paid_subscription_loses_and_regains_access_through_its_lifecycle()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: true));
        var person = await NewUserAsync(host, "lifecycle@example.com");
        await AssertBothAsync(host, person, "none", null);                                         // Free

        var id = await SubscribeAsync(host, person.Id, "starter", SubscriptionStatuses.Pending);
        await AssertBothAsync(host, person, "none", null);                                         // checkout started, not paid
        await SetStatusAsync(host, id, SubscriptionStatuses.Active);
        await AssertBothAsync(host, person, "subscription", StarterLimits);                        // payment verified
        await SetStatusAsync(host, id, SubscriptionStatuses.PastDue);
        await AssertBothAsync(host, person, "payment_due", null);                                  // renewal failed: nothing granted
        await SetStatusAsync(host, id, SubscriptionStatuses.Active);
        await AssertBothAsync(host, person, "subscription", StarterLimits);                        // the retry succeeded: back by itself
        await SetStatusAsync(host, id, SubscriptionStatuses.Cancelled, canceled: true);
        await AssertBothAsync(host, person, "none", null);                                         // canceled
    }

    [PostgresFact]
    public async Task An_active_paid_plan_next_to_a_past_due_one_keeps_access()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: null));
        var person = await NewUserAsync(host, "two-plans@example.com");
        await SubscribeAsync(host, person.Id, "starter", SubscriptionStatuses.PastDue);
        await GrantSubscriptionAsync(host, person.Id, "pro");
        await AssertBothAsync(host, person, "subscription", ProLimits);
    }

    [PostgresFact]
    public async Task A_suspended_account_gets_nothing_even_with_an_active_paid_plan()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: null));
        var person = await NewUserAsync(host, "suspended-payer@example.com");
        await SubscribeAsync(host, person.Id, "business", SubscriptionStatuses.Active);
        await using (var scope = host.Gateway.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<AwidDbContext>().Users.Where(u => u.Id == person.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.SuspendedAt, DateTimeOffset.UtcNow));
        }
        var inner = await InternalAsync(host, person.Id);
        Assert.Equal("suspended", inner.GetProperty("access").GetString());
        Assert.Equal(JsonValueKind.Null, inner.GetProperty("deploy").ValueKind);
    }

    [PostgresFact]
    public async Task An_unknown_user_is_a_404_from_the_internal_endpoint_as_before()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(preview: null));
        using var http = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ServiceSecret);

        using var response = await http.GetAsync($"/api/internal/users/{Guid.NewGuid()}/entitlements");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
