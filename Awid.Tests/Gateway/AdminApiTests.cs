using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Awid.ControlPlane.Data;
using Awid.Tests.Deploy;
using Awid.Tests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Gateway;

/// <summary>
/// The administration API (<c>/api/admin/*</c>) behind the real Gateway and database: who may reach it (only configured administrators, only with the dashboard session, never with a CLI
/// token, never without CSRF), account states and their effect on sign-in and on Deploy access, plan changes, platform switches, the append-only audit trail, and deployment
/// management through the real Deploy API endpoints (in-memory runtime). Skipped without AWID_TEST_POSTGRES.
/// </summary>
public sealed class AdminApiTests
{
    private static readonly Guid AdminId = Guid.Parse("aaaaaaaa-1111-2222-3333-444444444444");
    private const string AdminEmail = "admin@example.com";
    private const string Password = "correct horse battery";
    private const string ServiceSecret = "internal-service-secret-for-admin-tests";

    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static Dictionary<string, string?> Settings(bool admins = true, string? deployApiUrl = null)
    {
        var s = new Dictionary<string, string?> { ["Gateway:DeployServiceTokenSha256"] = Sha256(ServiceSecret) };
        if (admins) s["Gateway:Admin:UserIds"] = AdminId.ToString();
        if (deployApiUrl is not null)
        {
            s["Gateway:GatewayDeployServiceTokenSha256"] = Sha256(DeployApp.Token);
            s["Gateway:GatewayDeployServiceSecret"] = DeployApp.Token;
            s["Gateway:DeployApiUrl"] = deployApiUrl;
        }
        return s;
    }

    /// <summary>Creates the administrator's account with the configured id, then signs it in like a browser.</summary>
    private static async Task<ApiClient> AdminAsync(ControlPlaneHost host)
    {
        await using (var scope = host.Gateway.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
            db.Users.Add(new User
            {
                Id = AdminId, Email = AdminEmail, PasswordHash = new PasswordHasher<User>().HashPassword(null!, Password), CreatedAt = DateTimeOffset.UtcNow, EmailVerifiedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        var client = host.CreateClient();
        using var login = await client.Http.PostAsJsonAsync("/api/auth/login", new { email = AdminEmail, password = Password });
        login.EnsureSuccessStatusCode();
        return client;
    }

    private static async Task<(ApiClient Client, Guid Id)> UserAsync(ControlPlaneHost host, string email)
    {
        var client = await host.CreateUserAsync(email);
        var me = JsonDocument.Parse(await client.Http.GetStringAsync("/api/me")).RootElement;
        return (client, Guid.Parse(me.GetProperty("id").GetString()!));
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static async Task<HttpResponseMessage> InternalEntitlementsAsync(ControlPlaneHost host, Guid userId)
    {
        using var http = new HttpClient { BaseAddress = host.Gateway.BaseUri };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ServiceSecret);
        return await http.GetAsync($"/api/internal/users/{userId}/entitlements");
    }

    // ---- who may reach it ------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task Only_a_configured_administrator_with_a_session_reaches_the_admin_api()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var admin = await AdminAsync(host);
        var (user, _) = await UserAsync(host, "someone@example.com");

        Assert.Equal(HttpStatusCode.OK, (await admin.Http.GetAsync("/api/admin/overview")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await user.Http.GetAsync("/api/admin/overview")).StatusCode);              // a signed-in non-administrator
        Assert.Equal(HttpStatusCode.NotFound, (await host.CreateClient().Http.GetAsync("/api/admin/overview")).StatusCode);   // anonymous

        // A request with an Authorization header (a CLI token) is refused even when the administrator's cookie is there too.
        using var withToken = new HttpRequestMessage(HttpMethod.Get, "/api/admin/overview");
        withToken.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "awid_anything");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Http.SendAsync(withToken)).StatusCode);

        // A change without the CSRF header is refused before anything happens.
        using var noCsrf = new HttpRequestMessage(HttpMethod.Put, "/api/admin/settings/announcement") { Content = JsonContent.Create(new { value = "x", reason = "r" }) };
        noCsrf.Headers.Remove("X-Awid-Csrf");
        using var bare = new HttpClient(new HttpClientHandler { CookieContainer = admin.Cookies }) { BaseAddress = host.Gateway.BaseUri };
        Assert.Equal(HttpStatusCode.Forbidden, (await bare.SendAsync(noCsrf)).StatusCode);
        // ...and a non-administrator learns nothing, not even that the endpoint exists: 404 before the CSRF check.
        using var userNoCsrf = new HttpRequestMessage(HttpMethod.Put, "/api/admin/settings/announcement") { Content = JsonContent.Create(new { value = "x", reason = "r" }) };
        using var userBare = new HttpClient(new HttpClientHandler { CookieContainer = user.Cookies }) { BaseAddress = host.Gateway.BaseUri };
        Assert.Equal(HttpStatusCode.NotFound, (await userBare.SendAsync(userNoCsrf)).StatusCode);

        // The dashboard is told who is an administrator (only to show the link).
        Assert.True((await JsonAsync(await admin.Http.GetAsync("/api/me"))).GetProperty("isAdmin").GetBoolean());
        Assert.False((await JsonAsync(await user.Http.GetAsync("/api/me"))).GetProperty("isAdmin").GetBoolean());
    }

    [PostgresFact]
    public async Task Without_configured_administrators_the_admin_api_does_not_exist()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings(admins: false));
        var admin = await AdminAsync(host);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Http.GetAsync("/api/admin/overview")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Http.GetAsync("/api/admin/users")).StatusCode);
    }

    // ---- accounts ----------------------------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task A_suspension_needs_a_reason_takes_away_deploy_access_with_that_reason_and_is_audited()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var admin = await AdminAsync(host);
        var (user, id) = await UserAsync(host, "suspend-me@example.com");
        await JsonAsync(await admin.Http.PostAsJsonAsync($"/api/admin/users/{id}/plan", new { plan = "pro", months = 1, reason = "pilot customer" }));
        Assert.Equal("subscription", (await JsonAsync(await user.Http.GetAsync("/api/me/deploy"))).GetProperty("access").GetString());

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Http.PostAsJsonAsync($"/api/admin/users/{id}/suspend", new { reason = "  " })).StatusCode);
        await JsonAsync(await admin.Http.PostAsJsonAsync($"/api/admin/users/{id}/suspend", new { reason = "Crypto mining" }));

        var deploy = await JsonAsync(await user.Http.GetAsync("/api/me/deploy"));
        Assert.Equal(("suspended", 0, "Crypto mining"), (deploy.GetProperty("access").GetString(), deploy.GetProperty("maxDeployments").GetInt32(), deploy.GetProperty("suspensionReason").GetString()));
        var internalAnswer = await JsonAsync(await InternalEntitlementsAsync(host, id));
        Assert.Equal(JsonValueKind.Null, internalAnswer.GetProperty("deploy").ValueKind);   // what the Deploy API enforces
        Assert.Equal("suspended", internalAnswer.GetProperty("access").GetString());
        Assert.Equal(HttpStatusCode.OK, (await user.Http.GetAsync("/api/me")).StatusCode);   // a suspended account can still sign in and see its data

        await JsonAsync(await admin.Http.PostAsJsonAsync($"/api/admin/users/{id}/unsuspend", new { reason = "resolved" }));
        Assert.Equal("subscription", (await JsonAsync(await user.Http.GetAsync("/api/me/deploy"))).GetProperty("access").GetString());

        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        var trail = await db.AdminAuditEvents.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
        Assert.Equal(["plan.changed", "user.suspend", "user.unsuspend"], trail.Select(a => a.Action));
        Assert.All(trail, a => Assert.Equal((AdminId, AdminEmail, "user", id.ToString()), (a.AdminUserId, a.AdminEmail, a.TargetType, a.TargetId)));
        Assert.Equal("Crypto mining", trail[1].Reason);
        Assert.Equal("status: active -> suspended", trail[1].Changes);
        Assert.Contains(await db.AuditEvents.AsNoTracking().Where(a => a.UserId == id).Select(a => a.Type).ToListAsync(), t => t == "user.suspended");

        // Append-only: the trail cannot be rewritten or erased.
        await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("UPDATE admin_audit_events SET reason = 'nothing happened'"));
        await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM admin_audit_events"));
    }

    [PostgresFact]
    public async Task A_ban_signs_the_account_out_and_keeps_it_out_until_it_is_unbanned_and_administrators_cannot_ban_themselves()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var admin = await AdminAsync(host);
        var (user, id) = await UserAsync(host, "banned@example.com");

        Assert.Equal(HttpStatusCode.Conflict, (await admin.Http.PostAsJsonAsync($"/api/admin/users/{AdminId}/ban", new { reason = "test" })).StatusCode);

        await JsonAsync(await admin.Http.PostAsJsonAsync($"/api/admin/users/{id}/ban", new { reason = "Phishing pages" }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.Http.GetAsync("/api/me")).StatusCode);   // the session is gone
        using var login = await host.CreateClient().Http.PostAsJsonAsync("/api/auth/login", new { email = "banned@example.com", password = Password });
        Assert.False(login.IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.Http.PostAsJsonAsync($"/api/admin/users/{id}/reactivate", new { reason = "x" })).StatusCode);   // unban, not reactivate

        var detail = await JsonAsync(await admin.Http.GetAsync($"/api/admin/users/{id}"));
        Assert.Equal(("banned", "Phishing pages"), (detail.GetProperty("user").GetProperty("status").GetString(), detail.GetProperty("user").GetProperty("banReason").GetString()));

        await JsonAsync(await admin.Http.PostAsJsonAsync($"/api/admin/users/{id}/unban", new { reason = "appeal accepted" }));
        using var again = await host.CreateClient().Http.PostAsJsonAsync("/api/auth/login", new { email = "banned@example.com", password = Password });
        Assert.True(again.IsSuccessStatusCode);
    }

    [PostgresFact]
    public async Task The_user_list_searches_by_email_and_filters_by_status_and_plan()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var admin = await AdminAsync(host);
        var (_, pro) = await UserAsync(host, "pro-customer@example.com");
        await UserAsync(host, "plain@example.com");
        await host.CreateUserAsync("unverified@example.com", verifyEmail: false);
        await JsonAsync(await admin.Http.PostAsJsonAsync($"/api/admin/users/{pro}/plan", new { plan = "pro", reason = "pilot" }));

        static IEnumerable<string?> Emails(JsonElement page) => page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("email").GetString());
        Assert.Equal(["pro-customer@example.com"], Emails(await JsonAsync(await admin.Http.GetAsync("/api/admin/users?q=PRO-cust"))));
        Assert.Equal(["pro-customer@example.com"], Emails(await JsonAsync(await admin.Http.GetAsync("/api/admin/users?plan=pro"))));
        Assert.Equal(["unverified@example.com"], Emails(await JsonAsync(await admin.Http.GetAsync("/api/admin/users?status=unverified"))));
        var item = (await JsonAsync(await admin.Http.GetAsync("/api/admin/users?q=pro-customer"))).GetProperty("items")[0];
        Assert.Equal(("subscription", "pro"), (item.GetProperty("access").GetString(), item.GetProperty("plan").GetString()));
    }

    [PostgresFact]
    public async Task An_administrators_plan_grant_replaces_only_grants_and_none_removes_it()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var admin = await AdminAsync(host);
        var (user, id) = await UserAsync(host, "granted@example.com");

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Http.PostAsJsonAsync($"/api/admin/users/{id}/plan", new { plan = "platinum", reason = "x" })).StatusCode);
        await JsonAsync(await admin.Http.PostAsJsonAsync($"/api/admin/users/{id}/plan", new { plan = "starter", months = 0, reason = "partner" }));
        await JsonAsync(await admin.Http.PostAsJsonAsync($"/api/admin/users/{id}/plan", new { plan = "business", months = 3, reason = "upgrade" }));
        var deploy = await JsonAsync(await user.Http.GetAsync("/api/me/deploy"));
        Assert.Equal(("business", 15), (deploy.GetProperty("plan").GetString(), deploy.GetProperty("maxDeployments").GetInt32()));

        await JsonAsync(await admin.Http.PostAsJsonAsync($"/api/admin/users/{id}/plan", new { plan = "none", reason = "ended" }));
        Assert.Equal("none", (await JsonAsync(await user.Http.GetAsync("/api/me/deploy"))).GetProperty("access").GetString());
    }

    // ---- platform switches -------------------------------------------------------------------------------------------------------------

    /// <summary>The measured Deploy VM's PROPOSED tenant capacity (docs/deploy-operations.md): 4 deployments, 4 GB, 1 vCPU, 60 GB of container disk.</summary>
    private static Awid.Runtime.RuntimeDiagnosticsResponse Diagnostics(string mode = "Enforced", int? tenants = 4, long? memory = 4096, double? cpu = 1, long? disk = 61_440) => new()
    {
        Firewall = "verified", FirewallOk = true, CapacityMode = mode, Deployments = 0, DeploymentsByStatus = [], Stopping = [], ReservedMemoryMb = 0, ReservedCpuCores = 0, ReservedDiskMb = 0,
        TenantImageBytes = 0, CapacityMaxTenants = tenants, CapacityMaxTotalMemoryMb = memory, CapacityMaxTotalCpuCores = cpu, CapacityMaxTotalDiskMb = disk,
    };

    [PostgresFact]
    public async Task A_plan_is_offered_only_when_the_runtime_capacity_holds_one_account_at_its_limits()
    {
        await using var deployApp = DeployApp.Start();
        await using var host = await ControlPlaneHost.StartAsync(Settings(deployApiUrl: deployApp.Address));
        var admin = await AdminAsync(host);
        async Task<HttpResponseMessage> OfferAsync(string key) => await admin.Http.PutAsJsonAsync($"/api/admin/settings/{key}", new { value = "true", reason = "launch" });

        // The capacity cannot be read: nothing is turned on (fail closed).
        deployApp.Runtime.Diagnostics = null;
        Assert.Equal(HttpStatusCode.Conflict, (await OfferAsync("plans.starter.available")).StatusCode);

        // The measured VM's proposal (1 vCPU for tenants): Free fits (2 x 0.5 vCPU), Starter (1.5 vCPU), Pro (6) and Business (15) do not.
        deployApp.Runtime.Diagnostics = Diagnostics();
        Assert.Equal(HttpStatusCode.OK, (await OfferAsync("deploy.free_plan.open")).StatusCode);
        var starter = await OfferAsync("plans.starter.available");
        Assert.Equal(HttpStatusCode.Conflict, starter.StatusCode);
        Assert.Contains("CPU 1.5 > 1 vCPU", await starter.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await OfferAsync("plans.business.available")).StatusCode);

        // A testing-mode host never qualifies, whatever its numbers.
        deployApp.Runtime.Diagnostics = Diagnostics(mode: "TestingUnlimited", tenants: 100, memory: 100_000, cpu: 64, disk: 1_000_000);
        Assert.Equal(HttpStatusCode.Conflict, (await OfferAsync("plans.pro.available")).StatusCode);

        // A host with the room for one Business account at its limits (15 x 512 MB, 15 vCPU, 30 GB): Business can be offered.
        deployApp.Runtime.Diagnostics = Diagnostics(tenants: 20, memory: 16_384, cpu: 16, disk: 61_440);
        Assert.Equal(HttpStatusCode.OK, (await OfferAsync("plans.business.available")).StatusCode);

        var settings = await JsonAsync(await admin.Http.GetAsync("/api/admin/settings"));
        Assert.True(settings.GetProperty("planCapacity").EnumerateArray().Single(p => p.GetProperty("plan").GetString() == "business").GetProperty("fits").GetBoolean());

        // Refusals are audited too.
        await using var scope = host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        Assert.Equal(4, await db.AdminAuditEvents.CountAsync(a => a.Outcome == "failed" && a.Action == "setting.changed"));

        // A plan GRANT is the administrator's choice; the answer says when the host cannot hold the account at that plan's limits.
        deployApp.Runtime.Diagnostics = Diagnostics();
        var (_, id) = await UserAsync(host, "big-customer@example.com");
        var grant = await JsonAsync(await admin.Http.PostAsJsonAsync($"/api/admin/users/{id}/plan", new { plan = "pro", reason = "contract" }));
        Assert.Contains("Does not fit", grant.GetProperty("capacityWarning").GetString());
    }

    [PostgresFact]
    public async Task Platform_switches_close_registrations_and_open_the_free_plan_and_unknown_keys_are_refused()
    {
        await using var deployApp = DeployApp.Start();
        deployApp.Runtime.Diagnostics = Diagnostics();
        await using var host = await ControlPlaneHost.StartAsync(Settings(deployApiUrl: deployApp.Address));
        var admin = await AdminAsync(host);
        var (user, _) = await UserAsync(host, "free@example.com");
        Assert.Equal("none", (await JsonAsync(await user.Http.GetAsync("/api/me/deploy"))).GetProperty("access").GetString());   // off by default

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Http.PutAsJsonAsync("/api/admin/settings/registry.enabled", new { value = "true", reason = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Http.PutAsJsonAsync("/api/admin/settings/registrations.open", new { value = "maybe", reason = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Http.PutAsJsonAsync("/api/admin/settings/registrations.open", new { value = "false" })).StatusCode);   // no reason

        await JsonAsync(await admin.Http.PutAsJsonAsync("/api/admin/settings/registrations.open", new { value = "false", reason = "spam wave" }));
        using var register = await host.CreateClient().Http.PostAsJsonAsync("/api/auth/register", new { email = "late@example.com", password = Password });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, register.StatusCode);

        await JsonAsync(await admin.Http.PutAsJsonAsync("/api/admin/settings/deploy.free_plan.open", new { value = "true", reason = "launch" }));
        var deploy = await JsonAsync(await user.Http.GetAsync("/api/me/deploy"));
        Assert.Equal(("preview", "free"), (deploy.GetProperty("access").GetString(), deploy.GetProperty("plan").GetString()));

        await JsonAsync(await admin.Http.PutAsJsonAsync("/api/admin/settings/announcement", new { value = "Maintenance tonight 22:00", reason = "ops" }));
        Assert.Equal("Maintenance tonight 22:00", (await JsonAsync(await user.Http.GetAsync("/api/me"))).GetProperty("announcement").GetString());

        var settings = await JsonAsync(await admin.Http.GetAsync("/api/admin/settings"));
        Assert.Contains(settings.GetProperty("settings").EnumerateArray(), s => s.GetProperty("key").GetString() == "registrations.open" && s.GetProperty("value").GetString() == "false");
    }

    // ---- deployments through the real Deploy API ----------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task An_administrator_lists_stops_starts_and_deletes_a_users_deployment_with_reasons_and_a_typed_confirmation()
    {
        await using var deployApp = DeployApp.Start();
        await using var host = await ControlPlaneHost.StartAsync(Settings(deployApiUrl: deployApp.Address));
        var admin = await AdminAsync(host);
        var (_, owner) = await UserAsync(host, "owner@example.com");
        const string id = "e1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
        var row = DeployTestData.Row(id, user: owner);
        row.Name = "shop";
        row.EnvVarsJson = TestEnvironment.Stored(TestEnvironment.Shared, ("DB_PASSWORD", "hunter2-admin-test"));
        deployApp.Repo.Seed(row);

        var list = await admin.Http.GetAsync("/api/admin/deployments?userId=owner@example.com");
        var text = await list.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.DoesNotContain("hunter2-admin-test", text);
        var item = JsonDocument.Parse(text).RootElement.GetProperty("items")[0];
        Assert.Equal(("shop", "owner@example.com"), (item.GetProperty("deployment").GetProperty("name").GetString(), item.GetProperty("ownerEmail").GetString()));

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Http.PostAsJsonAsync($"/api/admin/deployments/{id}/stop", new { })).StatusCode);   // a reason is required
        await JsonAsync(await admin.Http.PostAsJsonAsync($"/api/admin/deployments/{id}/stop", new { reason = "abuse report #12" }));
        Assert.Equal([id], deployApp.Runtime.SuspendCalls);
        Assert.Empty(deployApp.Runtime.StopCalls);
        Assert.Equal("admin", deployApp.Repo.All.Single().StoppedBy);

        await JsonAsync(await admin.Http.PostAsJsonAsync($"/api/admin/deployments/{id}/start", new { reason = "cleared" }));
        Assert.Single(deployApp.Runtime.StartCalls);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Http.PostAsJsonAsync($"/api/admin/deployments/{id}/delete", new { confirmName = "sho", reason = "tos" })).StatusCode);
        Assert.Empty(deployApp.Runtime.StopCalls);
        var deleted = await admin.Http.PostAsJsonAsync($"/api/admin/deployments/{id}/delete", new { confirmName = "shop", reason = "terms of service" });
        Assert.True(deleted.IsSuccessStatusCode, await deleted.Content.ReadAsStringAsync());
        Assert.Equal([id], deployApp.Runtime.StopCalls);

        var detail = await JsonAsync(await admin.Http.GetAsync($"/api/admin/deployments/{id}"));
        Assert.Equal(["deployment.delete", "deployment.start", "deployment.stop"], detail.GetProperty("adminActions").EnumerateArray().Select(a => a.GetProperty("action").GetString()));
        Assert.DoesNotContain("hunter2-admin-test", detail.ToString());

        var logs = await JsonAsync(await admin.Http.GetAsync("/api/admin/logs?source=deployment&q=shop"));
        Assert.Contains(logs.EnumerateArray(), e => e.GetProperty("type").GetString() == "stopped" && e.GetProperty("actor").GetString() == "admin");
        var overview = await JsonAsync(await admin.Http.GetAsync("/api/admin/overview"));
        Assert.Equal("ok", overview.GetProperty("services").GetProperty("deployApi").GetString());
    }

    [PostgresFact]
    public async Task A_ban_stops_the_accounts_deployments_without_deleting_them()
    {
        await using var deployApp = DeployApp.Start();
        await using var host = await ControlPlaneHost.StartAsync(Settings(deployApiUrl: deployApp.Address));
        var admin = await AdminAsync(host);
        var (_, owner) = await UserAsync(host, "abuser@example.com");
        deployApp.Repo.Seed(DeployTestData.Row("f1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4", user: owner));

        var answer = await JsonAsync(await admin.Http.PostAsJsonAsync($"/api/admin/users/{owner}/ban", new { reason = "malware hosting" }));

        Assert.Single(answer.GetProperty("stoppedDeployments").EnumerateArray());
        Assert.Single(deployApp.Runtime.SuspendCalls);
        Assert.Empty(deployApp.Runtime.StopCalls);
        Assert.Null(deployApp.Repo.All.Single().StoppedAt);
    }

    [PostgresFact]
    public async Task Administrators_see_billing_problems_and_mark_them_resolved_with_a_reason()
    {
        await using var host = await ControlPlaneHost.StartAsync(Settings());
        var admin = await AdminAsync(host);
        var (user, _) = await UserAsync(host, "billing-user@example.com");
        await using (var scope = host.Gateway.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
            var now = DateTimeOffset.UtcNow;
            db.PaymentProviderEvents.AddRange(
                new PaymentProviderEvent { Provider = "paddle", EventId = "evt_ok", EventType = "transaction.completed", OccurredAt = now, ReceivedAt = now, Outcome = PaymentEventOutcomes.Applied },
                new PaymentProviderEvent
                {
                    Provider = "paddle", EventId = "evt_dup", EventType = "transaction.completed", OccurredAt = now, ReceivedAt = now, Outcome = PaymentEventOutcomes.Problem,
                    Detail = "DUPLICATE: refund this payment", ProviderTransactionRef = "txn_1", AmountMinor = 500, Currency = "USD",
                });
            await db.SaveChangesAsync();
        }

        // Not an administrator: the billing log does not exist for them.
        Assert.Equal(HttpStatusCode.NotFound, (await user.Http.GetAsync("/api/admin/logs?source=billing")).StatusCode);

        var all = JsonDocument.Parse(await admin.Http.GetStringAsync("/api/admin/logs?source=billing")).RootElement;
        Assert.Equal(2, all.GetArrayLength());
        var attention = JsonDocument.Parse(await admin.Http.GetStringAsync("/api/admin/logs?source=billing&attention=true")).RootElement;
        var problem = Assert.Single(attention.EnumerateArray());
        Assert.Equal(("evt_dup", "problem", "txn_1"), (problem.GetProperty("eventId").GetString(), problem.GetProperty("outcome").GetString(), problem.GetProperty("providerTransactionRef").GetString()));
        var id = problem.GetProperty("id").GetInt64();

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Http.PostAsJsonAsync($"/api/admin/billing/events/{id}/resolve", new { reason = "" })).StatusCode);
        using (var resolved = await admin.Http.PostAsJsonAsync($"/api/admin/billing/events/{id}/resolve", new { reason = "Refunded in the Paddle sandbox dashboard." }))
            Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);
        Assert.Equal(0, JsonDocument.Parse(await admin.Http.GetStringAsync("/api/admin/logs?source=billing&attention=true")).RootElement.GetArrayLength());

        await using (var scope = host.Gateway.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
            var row = await db.PaymentProviderEvents.AsNoTracking().SingleAsync(e => e.Id == id);
            Assert.Equal(AdminEmail, row.ResolvedBy);
            var audit = await db.AdminAuditEvents.AsNoTracking().SingleAsync(a => a.Action == "billing.event.resolved");
            Assert.Equal(("billing_event", id.ToString(), "Refunded in the Paddle sandbox dashboard."), (audit.TargetType, audit.TargetId, audit.Reason));
        }
    }
}
