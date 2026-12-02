using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Awid.ControlPlane.Data;
using Awid.Deploy.Data;
using Awid.Gateway.ControlPlane;
using Awid.Tests.Deploy;
using Awid.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Gateway;

/// <summary>
/// Custom domains through the REAL Gateway: its user proxy (session, CSRF, the per-user domain budget), its real entitlement answer (the plan's allowance), and the
/// Deploy API behind it. DNS and the Runtime Manager are the Deploy API test doubles. Skipped without AWID_TEST_POSTGRES.
/// </summary>
public sealed class CustomDomainCompositionTests
{
    private static async Task<JsonElement> JsonAsync(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task PaidAsync(GatewayDeployCompositionTests.Stack stack, Guid userId, string plan)
    {
        await using var scope = stack.Host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        db.Subscriptions.Add(new Subscription
        {
            Id = Guid.CreateVersion7(), UserId = userId, Product = "deploy", Plan = plan, Status = SubscriptionStatuses.Active, Source = SubscriptionSources.Payment, Provider = "paddle",
            ProviderSubscriptionRef = $"sub_{Guid.NewGuid():N}", AmountMinor = PlanCatalog.ChargedAmount(PlanCatalog.Find(plan)!), Currency = PlanCatalog.ChargeCurrency,
            StartsAt = DateTimeOffset.UtcNow.AddMinutes(-1), EndsAt = DateTimeOffset.UtcNow.AddMonths(1), CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    [PostgresFact]
    public async Task Through_the_gateway_the_plans_allowance_isolation_and_activation_hold_end_to_end()
    {
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync(freePreview: true);
        var (pro, proId) = await stack.CreateUserAsync("pro-domains@example.com", betaAccess: false);
        var (free, freeId) = await stack.CreateUserAsync("free-domains@example.com", betaAccess: false);
        using var _ = pro;
        using var __ = free;
        await PaidAsync(stack, proId, PlanCatalog.Pro);

        Assert.Equal(3, JsonDocument.Parse(await pro.Http.GetStringAsync("/api/me/deploy")).RootElement.GetProperty("maxCustomDomains").GetInt32());
        Assert.Equal(0, JsonDocument.Parse(await free.Http.GetStringAsync("/api/me/deploy")).RootElement.GetProperty("maxCustomDomains").GetInt32());

        string deployment;
        using (var created = await pro.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("pro-app", proId)))
            deployment = (await JsonAsync(created)).GetProperty("deploymentId").GetString()!;
        string freeDeployment;
        using (var created = await free.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("free-app", freeId)))
            freeDeployment = (await JsonAsync(created)).GetProperty("deploymentId").GetString()!;

        // Pro: three domains (its allowance, from the real Gateway's answer), then a clear refusal.
        var ids = new List<string>();
        for (var n = 1; n <= 3; n++)
        {
            using var added = await pro.Http.PostAsJsonAsync($"/api/deploy/deployments/{deployment}/domains", new { hostname = $"site{n}.example.com" });
            Assert.True(added.StatusCode == HttpStatusCode.Created, await added.Content.ReadAsStringAsync());
            ids.Add((await JsonAsync(added)).GetProperty("id").GetString()!);
        }
        using (var fourth = await pro.Http.PostAsJsonAsync($"/api/deploy/deployments/{deployment}/domains", new { hostname = "site4.example.com" }))
        {
            Assert.Equal(HttpStatusCode.Conflict, fourth.StatusCode);
            Assert.Contains("up to 3 custom domains", (await JsonAsync(fourth)).GetProperty("detail").GetString());
        }

        // Free: not included.
        using (var refused = await free.Http.PostAsJsonAsync($"/api/deploy/deployments/{freeDeployment}/domains", new { hostname = "free.example.com" }))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        // Another user cannot reach the Pro user's domains through the proxy.
        using (var peek = await free.Http.GetAsync($"/api/deploy/deployments/{deployment}/domains")) Assert.Equal(HttpStatusCode.NotFound, peek.StatusCode);
        using (var steal = await free.Http.DeleteAsync($"/api/deploy/deployments/{deployment}/domains/{ids[0]}")) Assert.Equal(HttpStatusCode.NotFound, steal.StatusCode);

        // The owner publishes the records; the check through the proxy activates the name on the deployment's route.
        var claim = stack.DeployApi.Domains.All.Single(d => d.Id == Guid.Parse(ids[0]));
        stack.DeployApi.Dns.Txt(claim).Cname("site1.example.com", "pro-app.awid.tech");
        using (var verified = await pro.Http.PostAsync($"/api/deploy/deployments/{deployment}/domains/{ids[0]}/verify", null))
            Assert.Equal("active", (await JsonAsync(verified)).GetProperty("status").GetString());
        Assert.Equal(["site1.example.com"], stack.DeployApi.Runtime.Hostnames[deployment]);
        Assert.False(stack.DeployApi.Runtime.Hostnames.ContainsKey(freeDeployment));
    }

    [PostgresFact]
    public async Task The_gateway_limits_how_often_one_user_can_claim_or_check_domains()
    {
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync();
        var (user, userId) = await stack.CreateUserAsync("busy-domains@example.com", betaAccess: false);
        using var _ = user;
        await PaidAsync(stack, userId, PlanCatalog.Business);
        string deployment;
        using (var created = await user.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("busy-app", userId)))
            deployment = (await JsonAsync(created)).GetProperty("deploymentId").GetString()!;

        var statuses = new List<HttpStatusCode>();
        for (var n = 0; n < DeployRateLimiter.DomainPermitsPerMinute + 2; n++)
        {
            using var r = await user.Http.PostAsJsonAsync($"/api/deploy/deployments/{deployment}/domains", new { hostname = $"busy{n}.example.com" });
            statuses.Add(r.StatusCode);
        }
        Assert.Equal(DeployRateLimiter.DomainPermitsPerMinute, statuses.Count(s => s == HttpStatusCode.Created));
        Assert.Equal(2, statuses.Count(s => s == HttpStatusCode.TooManyRequests));
        using var list = await user.Http.GetAsync($"/api/deploy/deployments/{deployment}/domains");   // reading is never throttled
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
    }

    [PostgresFact]
    public async Task Spelling_a_domain_path_in_other_letters_reaches_the_same_endpoint_and_is_still_counted()
    {
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync();
        var (user, userId) = await stack.CreateUserAsync("case-domains@example.com", betaAccess: false);
        using var _ = user;
        await PaidAsync(stack, userId, PlanCatalog.Business);
        string deployment;
        using (var created = await user.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("case-app", userId)))
            deployment = (await JsonAsync(created)).GetProperty("deploymentId").GetString()!;

        // The Deploy API's router ignores case, so each of these spellings is a real claim, a real DNS check or a real removal.
        string domainId;
        using (var first = await user.Http.PostAsJsonAsync($"/api/deploy/deployments/{deployment}/DOMAINS", new { hostname = "case0.example.com" }))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
            domainId = (await JsonAsync(first)).GetProperty("id").GetString()!;
        }
        var spellings = new Func<int, Task<HttpResponseMessage>>[]
        {
            n => user.Http.PostAsJsonAsync($"/api/deploy/deployments/{deployment}/Domains", new { hostname = $"case{n}.example.com" }),
            n => user.Http.PostAsync($"/api/deploy/deployments/{deployment}/domains/{domainId}/VERIFY", null),
            n => user.Http.PostAsync($"/api/deploy/deployments/{deployment}/dOmAiNs/{domainId}/Verify", null),
        };
        var statuses = new List<HttpStatusCode>();
        for (var n = 1; n < DeployRateLimiter.DomainPermitsPerMinute + 3; n++)
        {
            using var r = await spellings[n % spellings.Length](n);
            statuses.Add(r.StatusCode);
        }
        Assert.Equal(DeployRateLimiter.DomainPermitsPerMinute - 1, statuses.Count(s => s != HttpStatusCode.TooManyRequests));   // the first claim used one permit
        Assert.All(statuses.Where(s => s != HttpStatusCode.TooManyRequests), s => Assert.True(s is HttpStatusCode.Created or HttpStatusCode.OK, s.ToString()));
        using var removal = await user.Http.DeleteAsync($"/api/deploy/deployments/{deployment}/DOMAINS/{domainId}");
        Assert.Equal(HttpStatusCode.TooManyRequests, removal.StatusCode);   // a removal is a domain change too
    }
}
