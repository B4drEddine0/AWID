using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Deploy;

/// <summary>
/// Custom domains through the real Deploy API endpoints: claim, server-side DNS verification (ownership, then routing), activation on the deployment's route,
/// certificate state, removal, reassignment, plan allowance, cross-user isolation, and the monitor. DNS is <see cref="FakeDns"/>; the Runtime Manager is
/// <see cref="FakeRuntimeClient"/>, which refuses a name another deployment carries exactly like the real one.
/// </summary>
public sealed class CustomDomainApiTests
{
    private static readonly Guid Other = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<string> CreateDeploymentAsync(DeployApp app, string name = "my-app", Guid? user = null)
    {
        using var r = await app.Client.SendAsync(app.Request(HttpMethod.Post, "/api/deploy/deployments", DeployApp.ValidBody(name, user), user));
        Assert.True(r.StatusCode == HttpStatusCode.Created, await r.Content.ReadAsStringAsync());
        return (await JsonAsync(r)).GetProperty("deploymentId").GetString()!;
    }

    private static Task<HttpResponseMessage> AddAsync(DeployApp app, string deploymentId, string hostname, Guid? user = null) =>
        app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{deploymentId}/domains", new { hostname }, user));

    private static async Task<JsonElement> AddedAsync(DeployApp app, string deploymentId, string hostname, Guid? user = null)
    {
        using var r = await AddAsync(app, deploymentId, hostname, user);
        Assert.True(r.StatusCode == HttpStatusCode.Created, await r.Content.ReadAsStringAsync());
        return await JsonAsync(r);
    }

    private static async Task<JsonElement> VerifyAsync(DeployApp app, string deploymentId, JsonElement domain, Guid? user = null)
    {
        using var r = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{deploymentId}/domains/{domain.GetProperty("id").GetString()}/verify", null, user));
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return await JsonAsync(r);
    }

    private static CustomDomain Row(DeployApp app, JsonElement domain) => app.Domains.All.Single(d => d.Id == domain.GetProperty("id").GetGuid());

    private static async Task MonitorAsync(DeployApp app)
    {
        await using var scope = app.App.Services.CreateAsyncScope();
        await DomainMonitor.RunOnceAsync(scope.ServiceProvider, default);
    }

    private static string[] Routed(DeployApp app, string deploymentId) => app.Runtime.Hostnames.TryGetValue(deploymentId, out var h) ? h : [];

    // ---- claim -------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_claim_is_pending_and_shows_the_exact_dns_records_to_create()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);

        var domain = await AddedAsync(app, id, "  Shop.Example.COM. ");
        Assert.Equal(("shop.example.com", "pending_verification", false), (domain.GetProperty("hostname").GetString(), domain.GetProperty("status").GetString(), domain.GetProperty("httpsReady").GetBoolean()));
        Assert.Equal(JsonValueKind.Null, domain.GetProperty("url").ValueKind);

        var records = domain.GetProperty("records").EnumerateArray().ToList();
        var token = Row(app, domain).VerificationToken;
        Assert.Equal(52, token.Length);
        Assert.Equal(("TXT", "_awid-challenge.shop.example.com", $"awid-domain-verification={token}"),
            (records[0].GetProperty("type").GetString(), records[0].GetProperty("name").GetString(), records[0].GetProperty("value").GetString()));
        Assert.Equal(("CNAME", "shop.example.com", "my-app.awid.tech"),
            (records[1].GetProperty("type").GetString(), records[1].GetProperty("name").GetString(), records[1].GetProperty("value").GetString()));

        // Audited without the secret.
        var added = Assert.Single(app.Events.All, e => e.Type == DeploymentEventTypes.DomainAdded);
        Assert.Contains("shop.example.com", added.Message);
        Assert.DoesNotContain(token, added.Message);
        Assert.Empty(app.Runtime.HostnameCalls);   // nothing is routed for a claim
    }

    [Fact]
    public async Task An_apex_domain_gets_A_records_to_awid_instead_of_a_cname()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        app.Dns.Set("example.com", "SOA", "ns1.example.net. hostmaster.example.com. 1 7200 900 1209600 86400");
        var domain = await AddedAsync(app, id, "example.com");
        Assert.True(domain.GetProperty("apex").GetBoolean());
        var routing = domain.GetProperty("records").EnumerateArray().Skip(1).ToList();
        Assert.Equal(("A", "example.com", FakeDns.AwidIPv4), (routing[0].GetProperty("type").GetString(), routing[0].GetProperty("name").GetString(), routing[0].GetProperty("value").GetString()));
    }

    [Theory]
    [InlineData("https://shop.example.com", "without http")]
    [InlineData("shop.example.com/path", "without a path")]
    [InlineData("shop.example.com:8443", "without a port")]
    [InlineData("203.0.113.7", "IP addresses")]
    [InlineData("*.example.com", "Wildcard")]
    [InlineData("other.awid.tech", "belong to AWID")]
    [InlineData("deploy.awid.tech", "belong to AWID")]
    [InlineData("dashboard.awid.dev", "belong to AWID")]
    [InlineData("printer.local", "not public")]
    public async Task Malformed_or_unsafe_names_are_refused(string input, string reason)
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        using var r = await AddAsync(app, id, input);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains(reason, (await JsonAsync(r)).GetProperty("detail").GetString());
        Assert.Empty(app.Domains.All);
    }

    // ---- verification and routing -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Without_the_txt_record_nothing_is_verified_or_routed_even_when_the_name_already_points_to_awid()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        var domain = await AddedAsync(app, id, "shop.example.com");
        app.Dns.Cname("shop.example.com", "my-app.awid.tech");   // pointing here proves nothing about ownership

        var checkedNow = await VerifyAsync(app, id, domain);
        Assert.Equal("pending_verification", checkedNow.GetProperty("status").GetString());
        Assert.Contains("No TXT record _awid-challenge.shop.example.com", checkedNow.GetProperty("problem").GetString());
        await MonitorAsync(app);
        Assert.Empty(Routed(app, id));
        Assert.DoesNotContain(app.Runtime.HostnameCalls, c => c.Hostnames.Contains("shop.example.com"));
    }

    [Fact]
    public async Task Ownership_then_routing_activates_the_name_on_the_deployment_and_https_is_ready_only_with_a_trusted_certificate()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        var domain = await AddedAsync(app, id, "shop.example.com");

        app.Dns.Txt(Row(app, domain));
        var verified = await VerifyAsync(app, id, domain);
        Assert.Equal("verified", verified.GetProperty("status").GetString());
        Assert.Contains("does not resolve", verified.GetProperty("problem").GetString());
        Assert.Empty(Routed(app, id));

        app.Dns.Cname("shop.example.com", "my-app.awid.tech");
        var active = await VerifyAsync(app, id, domain);
        Assert.Equal(("active", "pending", false), (active.GetProperty("status").GetString(), active.GetProperty("certificateStatus").GetString(), active.GetProperty("httpsReady").GetBoolean()));
        Assert.Equal(JsonValueKind.Null, active.GetProperty("url").ValueKind);   // never presented as ready before the certificate is
        Assert.Equal(["shop.example.com"], Routed(app, id));

        app.Runtime.Certificates["shop.example.com"] = new CertificateStatusResponse { Status = "issued", NotAfter = DateTimeOffset.UtcNow.AddDays(89), Issuer = "R11" };
        app.Clock.Advance(TimeSpan.FromMinutes(10));
        await MonitorAsync(app);
        using var get = await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{id}/domains/{domain.GetProperty("id").GetString()}"));
        var ready = await JsonAsync(get);
        Assert.Equal(("issued", true, "https://shop.example.com"), (ready.GetProperty("certificateStatus").GetString(), ready.GetProperty("httpsReady").GetBoolean(), ready.GetProperty("url").GetString()));
        Assert.Contains(app.Events.All, e => e.Type == DeploymentEventTypes.DomainActivated);
    }

    [Fact]
    public async Task A_certificate_a_browser_would_reject_is_never_ready()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        var domain = await AddedAsync(app, id, "shop.example.com");
        app.Dns.Txt(Row(app, domain)).Cname("shop.example.com", "my-app.awid.tech");
        await VerifyAsync(app, id, domain);
        app.Runtime.Certificates["shop.example.com"] = new CertificateStatusResponse { Status = "invalid", Detail = "A browser would reject it: the certificate is not trusted." };

        var after = await VerifyAsync(app, id, domain);
        Assert.Equal(("invalid", false), (after.GetProperty("certificateStatus").GetString(), after.GetProperty("httpsReady").GetBoolean()));
        Assert.Contains("not trusted", after.GetProperty("certificateDetail").GetString());
    }

    [Theory]
    [InlineData("A", "203.0.113.99", "not AWID")]
    [InlineData("AAAA", "2001:db8::99", "AAAA (IPv6)")]
    public async Task A_name_that_also_points_elsewhere_is_not_routed_and_the_user_is_told_why(string type, string value, string reason)
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        var domain = await AddedAsync(app, id, "shop.example.com");
        app.Dns.Txt(Row(app, domain));
        if (type == "A") app.Dns.Set("shop.example.com", "A", FakeDns.AwidIPv4, value);
        else app.Dns.Set("shop.example.com", "A", FakeDns.AwidIPv4).Set("shop.example.com", "AAAA", value);

        var result = await VerifyAsync(app, id, domain);
        Assert.Equal("verified", result.GetProperty("status").GetString());
        Assert.Contains(reason, result.GetProperty("problem").GetString());
        Assert.Empty(Routed(app, id));
    }

    [Fact]
    public async Task A_caa_record_that_forbids_lets_encrypt_is_explained_before_any_certificate_is_requested()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        var domain = await AddedAsync(app, id, "shop.example.com");
        app.Dns.Txt(Row(app, domain)).Cname("shop.example.com", "my-app.awid.tech").Set("example.com", "CAA", "0 issue \"digicert.com\"");

        var result = await VerifyAsync(app, id, domain);
        Assert.Equal("verified", result.GetProperty("status").GetString());
        Assert.Contains("does not allow Let's Encrypt", result.GetProperty("problem").GetString());
        Assert.Empty(Routed(app, id));
    }

    [Fact]
    public async Task A_dns_failure_is_inconclusive_and_never_changes_anything()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        var domain = await AddedAsync(app, id, "shop.example.com");
        app.Dns.Txt(Row(app, domain)).Cname("shop.example.com", "my-app.awid.tech");
        await VerifyAsync(app, id, domain);
        Assert.Equal("active", Row(app, domain).Status);

        // The resolver fails for days: the active name stays active and routed.
        app.Dns.Fail(CustomDomainRules.TxtName("shop.example.com")).Fail("shop.example.com");
        app.Domains.Age(Row(app, domain).Id, TimeSpan.FromDays(10));
        var result = await VerifyAsync(app, id, domain);
        Assert.Equal("active", result.GetProperty("status").GetString());
        Assert.Contains("could not be checked right now", result.GetProperty("problem").GetString());
        Assert.Equal(["shop.example.com"], Routed(app, id));
    }

    // ---- ownership conflicts, isolation and takeover ------------------------------------------------------------------------------------

    [Fact]
    public async Task Pending_claims_never_block_the_real_owner_the_first_to_prove_ownership_wins_and_then_nobody_else_can_claim()
    {
        await using var app = DeployApp.Start();
        var mine = await CreateDeploymentAsync(app);
        var theirs = await CreateDeploymentAsync(app, "their-app", Other);

        var squatter = await AddedAsync(app, theirs, "shop.example.com", Other);   // a claim proves nothing
        var owner = await AddedAsync(app, mine, "shop.example.com");                // so the real owner can still claim it
        Assert.NotEqual(Row(app, squatter).VerificationToken, Row(app, owner).VerificationToken);

        app.Dns.Txt(Row(app, owner)).Cname("shop.example.com", "my-app.awid.tech");
        Assert.Equal("active", (await VerifyAsync(app, mine, owner)).GetProperty("status").GetString());

        // The other account cannot verify with the owner's record, nor claim the name again.
        var refused = await VerifyAsync(app, theirs, squatter, Other);
        Assert.Equal("pending_verification", refused.GetProperty("status").GetString());
        app.Dns.Set(CustomDomainRules.TxtName("shop.example.com"), "TXT", CustomDomainRules.TxtValue(Row(app, owner).VerificationToken), CustomDomainRules.TxtValue(Row(app, squatter).VerificationToken));
        var conflict = await VerifyAsync(app, theirs, squatter, Other);   // even a record with BOTH values: the name is verified by someone else
        Assert.Contains("already connected to another AWID deployment", conflict.GetProperty("problem").GetString());
        using (var again = await AddAsync(app, theirs, "www.shop.example.com", Other)) Assert.Equal(HttpStatusCode.Created, again.StatusCode);   // other names are fine
        using (var taken = await AddAsync(app, theirs, "shop.example.com", Other)) Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Equal(["shop.example.com"], Routed(app, mine));
        Assert.Empty(Routed(app, theirs));
    }

    [Fact]
    public async Task Another_user_cannot_see_verify_remove_or_add_to_someone_elses_domains()
    {
        await using var app = DeployApp.Start();
        var mine = await CreateDeploymentAsync(app);
        var domain = await AddedAsync(app, mine, "shop.example.com");
        var path = $"/api/deploy/deployments/{mine}/domains/{domain.GetProperty("id").GetString()}";

        foreach (var (method, p) in new[] { (HttpMethod.Get, $"/api/deploy/deployments/{mine}/domains"), (HttpMethod.Get, path), (HttpMethod.Post, path + "/verify"), (HttpMethod.Delete, path) })
        {
            using var r = await app.Client.SendAsync(app.Request(method, p, null, Other));
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }
        using (var r = await AddAsync(app, mine, "evil.example.com", Other)) Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);

        // A domain id of one deployment is not reachable through another deployment of the same user either.
        var second = await CreateDeploymentAsync(app, "second-app");
        using (var r = await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{second}/domains/{domain.GetProperty("id").GetString()}")))
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        Assert.Single(app.Domains.All, d => d.RemovedAt is null);
    }

    [Fact]
    public async Task Removing_a_domain_takes_it_off_the_route_at_once_and_a_new_owner_must_prove_ownership_with_their_own_token()
    {
        await using var app = DeployApp.Start();
        var mine = await CreateDeploymentAsync(app);
        var theirs = await CreateDeploymentAsync(app, "their-app", Other);
        var domain = await AddedAsync(app, mine, "shop.example.com");
        app.Dns.Txt(Row(app, domain)).Cname("shop.example.com", "my-app.awid.tech");
        await VerifyAsync(app, mine, domain);
        Assert.Equal(["shop.example.com"], Routed(app, mine));

        using (var removed = await app.Client.SendAsync(app.Request(HttpMethod.Delete, $"/api/deploy/deployments/{mine}/domains/{domain.GetProperty("id").GetString()}")))
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Empty(Routed(app, mine));
        Assert.Contains(app.Events.All, e => e.Type == DeploymentEventTypes.DomainRemoved);

        // The old TXT record and the CNAME are still in DNS: another account's new claim gets its own token, so the leftover record verifies nothing.
        var claim = await AddedAsync(app, theirs, "shop.example.com", Other);
        Assert.Equal("pending_verification", (await VerifyAsync(app, theirs, claim, Other)).GetProperty("status").GetString());
        Assert.Empty(Routed(app, theirs));

        // Only after THEY publish their own value (they control the DNS now) is the name theirs, and it is routed to their deployment only.
        app.Dns.Txt(Row(app, claim)).Cname("shop.example.com", "their-app.awid.tech");
        Assert.Equal("active", (await VerifyAsync(app, theirs, claim, Other)).GetProperty("status").GetString());
        Assert.Equal(["shop.example.com"], Routed(app, theirs));
        Assert.Empty(Routed(app, mine));
    }

    [Fact]
    public async Task A_removal_the_runtime_did_not_confirm_is_retried_and_the_name_never_reaches_another_tenant_while_it_is_still_routed()
    {
        await using var app = DeployApp.Start();
        var mine = await CreateDeploymentAsync(app);
        var theirs = await CreateDeploymentAsync(app, "their-app", Other);
        var domain = await AddedAsync(app, mine, "shop.example.com");
        app.Dns.Txt(Row(app, domain)).Cname("shop.example.com", "my-app.awid.tech");
        await VerifyAsync(app, mine, domain);

        app.Runtime.HostnamesBehavior = (_, _) => throw new RuntimeException("Runtime Manager unavailable", HttpStatusCode.ServiceUnavailable);
        using (var removed = await app.Client.SendAsync(app.Request(HttpMethod.Delete, $"/api/deploy/deployments/{mine}/domains/{domain.GetProperty("id").GetString()}")))
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Equal(["shop.example.com"], Routed(app, mine));   // not confirmed yet

        // Meanwhile another account verifies the name (with its own record): its activation is refused while the old route still carries the name.
        app.Runtime.HostnamesBehavior = null;
        app.Runtime.Hostnames[mine] = ["shop.example.com"];
        var claim = await AddedAsync(app, theirs, "shop.example.com", Other);
        app.Dns.Txt(Row(app, claim)).Cname("shop.example.com", "their-app.awid.tech");
        var refused = await VerifyAsync(app, theirs, claim, Other);
        Assert.Equal("verified", refused.GetProperty("status").GetString());
        Assert.Contains("still being released", refused.GetProperty("problem").GetString());
        Assert.Empty(Routed(app, theirs));

        // The monitor finishes the removal; the next check activates the new owner's name.
        await MonitorAsync(app);
        Assert.Empty(Routed(app, mine));
        app.Clock.Advance(TimeSpan.FromMinutes(11));
        await MonitorAsync(app);
        Assert.Equal(["shop.example.com"], Routed(app, theirs));
    }

    [Fact]
    public async Task Deleting_a_deployment_releases_its_domains()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        var domain = await AddedAsync(app, id, "shop.example.com");
        app.Dns.Txt(Row(app, domain)).Cname("shop.example.com", "my-app.awid.tech");
        await VerifyAsync(app, id, domain);

        using (var deleted = await app.Client.SendAsync(app.Request(HttpMethod.Delete, $"/api/deploy/deployments/{id}")))
            Assert.True(deleted.IsSuccessStatusCode);
        Assert.All(app.Domains.All, d => Assert.Equal("deployment deleted", d.RemovedReason));
        Assert.Equal(0, await app.Domains.CountOpenForUserAsync(DeployApp.UserId, default));   // the allowance is free again
    }

    [Fact]
    public async Task Starting_a_stopped_deployment_serves_its_custom_domains_again_at_once()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        var domain = await AddedAsync(app, id, "shop.example.com");
        app.Dns.Txt(Row(app, domain)).Cname("shop.example.com", "my-app.awid.tech");
        await VerifyAsync(app, id, domain);
        Assert.Equal(["shop.example.com"], Routed(app, id));

        using (var stopped = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{id}/stop")))
            Assert.True(stopped.IsSuccessStatusCode, await stopped.Content.ReadAsStringAsync());
        app.Runtime.Hostnames.Remove(id);   // what the real Runtime Manager does on a stop: it forgets the names with the container

        using (var started = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{id}/start")))
            Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());
        Assert.Equal(["shop.example.com"], Routed(app, id));   // without waiting for the monitor
        Assert.Equal(CustomDomainStatuses.Active, Row(app, domain).Status);
    }

    [Fact]
    public async Task Switching_custom_domains_off_takes_connected_names_off_their_routes_once_and_switching_on_serves_them_again()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        var pending = await CreateDeploymentAsync(app, "other-app");
        var domain = await AddedAsync(app, id, "shop.example.com");
        await AddedAsync(app, pending, "never.example.com");   // pending only: nothing to withdraw, no call
        app.Dns.Txt(Row(app, domain)).Cname("shop.example.com", "my-app.awid.tech");
        await VerifyAsync(app, id, domain);
        Assert.Equal(["shop.example.com"], Routed(app, id));

        app.Options.CustomDomains.Enabled = false;
        var done = new HashSet<string>();
        await using (var scope = app.App.Services.CreateAsyncScope())
        {
            await DomainMonitor.WithdrawAsync(scope.ServiceProvider, done, default);
            var calls = app.Runtime.HostnameCalls.Count;
            await DomainMonitor.WithdrawAsync(scope.ServiceProvider, done, default);   // once: the second pass sends nothing
            Assert.Equal(calls, app.Runtime.HostnameCalls.Count);
        }
        Assert.Empty(Routed(app, id));
        Assert.DoesNotContain(app.Runtime.HostnameCalls, c => c.DeploymentId == pending);
        Assert.Equal(CustomDomainStatuses.Active, Row(app, domain).Status);   // the claim is kept

        using (var list = await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{id}/domains")))
            Assert.False((await JsonAsync(list)).GetProperty("available").GetBoolean());

        app.Options.CustomDomains.Enabled = true;
        await MonitorAsync(app);
        Assert.Equal(["shop.example.com"], Routed(app, id));
    }

    // ---- plan allowance ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_plans_allowance_counts_every_open_claim_and_a_plan_without_custom_domains_gets_a_clear_refusal()
    {
        await using (var none = DeployApp.Start(maxCustomDomains: 0))
        {
            var id = await CreateDeploymentAsync(none);
            using var r = await AddAsync(none, id, "shop.example.com");
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
            Assert.Contains("does not include custom domains", (await JsonAsync(r)).GetProperty("detail").GetString());
        }

        await using var app = DeployApp.Start(maxCustomDomains: 2);
        var a = await CreateDeploymentAsync(app);
        var b = await CreateDeploymentAsync(app, "second-app");
        await AddedAsync(app, a, "one.example.com");
        await AddedAsync(app, b, "two.example.com");               // the allowance is per account, across deployments
        using (var third = await AddAsync(app, a, "three.example.com"))
        {
            Assert.Equal(HttpStatusCode.Conflict, third.StatusCode);
            Assert.Contains("up to 2 custom domains", (await JsonAsync(third)).GetProperty("detail").GetString());
        }
        using (var list = await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{a}/domains")))
        {
            var body = await JsonAsync(list);
            Assert.Equal((true, 2, 2), (body.GetProperty("available").GetBoolean(), body.GetProperty("used").GetInt32(), body.GetProperty("max").GetInt32()));
        }
    }

    [Fact]
    public async Task Concurrent_claims_never_exceed_the_allowance()
    {
        await using var app = DeployApp.Start(maxCustomDomains: 3);
        var id = await CreateDeploymentAsync(app);
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
        {
            using var r = await AddAsync(app, id, $"site{i}.example.com");
            return r.StatusCode;
        }));
        Assert.Equal(3, results.Count(s => s == HttpStatusCode.Created));
        Assert.Equal(3, app.Domains.All.Count(d => d.RemovedAt is null));
    }

    [Fact]
    public async Task Off_by_default_until_the_platform_is_configured()
    {
        await using var app = DeployApp.Start(o => o.CustomDomains.Enabled = false);
        var id = await CreateDeploymentAsync(app);
        using (var add = await AddAsync(app, id, "shop.example.com")) Assert.Equal(HttpStatusCode.ServiceUnavailable, add.StatusCode);
        using var list = await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{id}/domains"));
        Assert.False((await JsonAsync(list)).GetProperty("available").GetBoolean());
        Assert.False(new CustomDomainOptions().Available);   // and the defaults are off
    }

    // ---- the monitor ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_monitor_connects_a_domain_by_itself_once_its_records_propagate()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        var domain = await AddedAsync(app, id, "shop.example.com");
        app.Dns.Txt(Row(app, domain)).Cname("shop.example.com", "my-app.awid.tech");

        await MonitorAsync(app);
        Assert.Equal("active", Row(app, domain).Status);
        Assert.Equal(["shop.example.com"], Routed(app, id));
    }

    [Fact]
    public async Task The_monitor_expires_unverified_claims_takes_off_names_that_moved_away_and_releases_names_whose_ownership_record_is_gone()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        var stale = await AddedAsync(app, id, "stale.example.com");
        var moved = await AddedAsync(app, id, "moved.example.com");
        var sold = await AddedAsync(app, id, "sold.example.com");
        foreach (var d in new[] { moved, sold }) app.Dns.Txt(Row(app, d)).Cname(d.GetProperty("hostname").GetString()!, "my-app.awid.tech");
        await MonitorAsync(app);
        Assert.Equal(["moved.example.com", "sold.example.com"], Routed(app, id).Order());

        // Eight days later: the unverified claim expired; one name now points elsewhere; the other lost its TXT record (sold, perhaps).
        app.Dns.Set("moved.example.com", "A", "203.0.113.50").Clear("moved.example.com", "CNAME");
        app.Dns.Clear(CustomDomainRules.TxtName("sold.example.com"), "TXT");
        foreach (var d in new[] { stale, moved, sold }) app.Domains.Age(Row(app, d).Id, TimeSpan.FromDays(8));
        await MonitorAsync(app);

        Assert.Equal("not verified in time", app.Domains.All.Single(d => d.Hostname == "stale.example.com").RemovedReason);
        Assert.Equal("verified", app.Domains.All.Single(d => d.Hostname == "moved.example.com").Status);           // off the route, still the user's
        // The missing TXT record was only just SEEN missing: that starts the clock (served for a day, then off the route, then released; see the ownership tests).
        var sold2 = app.Domains.All.Single(d => d.Hostname == "sold.example.com");
        Assert.Null(sold2.RemovedAt);
        Assert.Equal(app.Clock.GetUtcNow(), sold2.OwnershipLostSince);
        Assert.Equal(["sold.example.com"], Routed(app, id));
        Assert.Contains(app.Events.All, e => e.Type == DeploymentEventTypes.DomainDeactivated);
    }

    // ---- ownership loss ---------------------------------------------------------------------------------------------------------------

    private static async Task<(DeployApp App, string Deployment, JsonElement Domain)> ConnectedAsync(int maxCustomDomains = 3)
    {
        var app = DeployApp.Start(maxCustomDomains: maxCustomDomains);
        var id = await CreateDeploymentAsync(app);
        var domain = await AddedAsync(app, id, "shop.example.com");
        app.Dns.Txt(Row(app, domain)).Cname("shop.example.com", "my-app.awid.tech");
        await VerifyAsync(app, id, domain);
        Assert.Equal(["shop.example.com"], Routed(app, id));
        return (app, id, domain);
    }

    /// <summary>One monitor pass after the clock moved on by <paramref name="by"/> (every claim is due again).</summary>
    private static async Task LaterAsync(DeployApp app, TimeSpan by)
    {
        app.Clock.Advance(by);
        await MonitorAsync(app);
    }

    [Fact]
    public async Task A_lost_ownership_record_takes_the_name_off_the_old_tenants_route_after_a_day_and_releases_it_to_others_after_three()
    {
        var (app, id, domain) = await ConnectedAsync();
        await using var _ = app;
        var lostAt = app.Clock.GetUtcNow() + TimeSpan.FromHours(1);
        app.Dns.Clear(CustomDomainRules.TxtName("shop.example.com"), "TXT");   // the domain changed hands

        await LaterAsync(app, TimeSpan.FromHours(1));
        Assert.Equal(lostAt, Row(app, domain).OwnershipLostSince);
        Assert.Equal(["shop.example.com"], Routed(app, id));                     // a day's grace for a mistake
        Assert.Contains("stops being served", Row(app, domain).LastError);

        await LaterAsync(app, TimeSpan.FromHours(24) + TimeSpan.FromMinutes(1));   // a day after it was first found missing
        Assert.Empty(Routed(app, id));                                           // the old tenant no longer receives the name's traffic
        Assert.Equal(CustomDomainStatuses.Suspended, Row(app, domain).Status);
        Assert.Contains(app.Events.All, e => e.Type == DeploymentEventTypes.DomainSuspended && e.Message!.Contains("ownership TXT record"));

        // Still reserved: nobody else can claim it yet ...
        var other = await CreateDeploymentAsync(app, "new-owner", Other);
        using (var early = await AddAsync(app, other, "shop.example.com", Other)) Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        // ... and it stays off the route, even when the name points to AWID (the new owner's CNAME to their deployment).
        app.Dns.Cname("shop.example.com", "new-owner.awid.tech");
        await LaterAsync(app, TimeSpan.FromHours(24));
        Assert.Empty(Routed(app, id));

        await LaterAsync(app, TimeSpan.FromHours(24));
        Assert.Equal("ownership TXT record missing", app.Domains.All.Single(d => d.Id == Row(app, domain).Id).RemovedReason);   // released after three days
        var claim = await AddedAsync(app, other, "shop.example.com", Other);
        app.Dns.Txt(Row(app, claim));
        await VerifyAsync(app, other, claim, Other);
        Assert.Equal(["shop.example.com"], Routed(app, other));                  // reassigned to its new owner, proven with their own token
        Assert.Empty(Routed(app, id));
    }

    [Fact]
    public async Task A_record_that_comes_back_in_time_serves_the_name_again_and_restarts_the_clock()
    {
        var (app, id, domain) = await ConnectedAsync();
        await using var _ = app;
        var record = CustomDomainRules.TxtValue(Row(app, domain).VerificationToken);
        app.Dns.Clear(CustomDomainRules.TxtName("shop.example.com"), "TXT");
        await LaterAsync(app, TimeSpan.FromHours(1));
        await LaterAsync(app, TimeSpan.FromHours(25));
        Assert.Empty(Routed(app, id));

        app.Dns.Set(CustomDomainRules.TxtName("shop.example.com"), "TXT", record);   // restored before the release
        await LaterAsync(app, TimeSpan.FromMinutes(15));
        Assert.Equal(["shop.example.com"], Routed(app, id));
        Assert.Null(Row(app, domain).OwnershipLostSince);
        Assert.Equal(CustomDomainStatuses.Active, Row(app, domain).Status);
        Assert.Contains(app.Events.All, e => e.Type == DeploymentEventTypes.DomainResumed);

        // A new loss starts a new clock: a short gap now does not take it off the route.
        app.Dns.Clear(CustomDomainRules.TxtName("shop.example.com"), "TXT");
        await LaterAsync(app, TimeSpan.FromHours(2));
        Assert.Equal(["shop.example.com"], Routed(app, id));
    }

    [Fact]
    public async Task Resolver_failures_are_never_counted_as_a_lost_ownership_record()
    {
        var (app, id, domain) = await ConnectedAsync();
        await using var _ = app;
        app.Dns.Fail(CustomDomainRules.TxtName("shop.example.com"));   // SERVFAIL for days: no conclusion either way
        for (var i = 0; i < 6; i++) await LaterAsync(app, TimeSpan.FromHours(12));
        Assert.Null(Row(app, domain).OwnershipLostSince);
        Assert.Equal(["shop.example.com"], Routed(app, id));

        // A single conclusive answer after a long outage only STARTS the clock: it is not three days old.
        app.Dns.Heal(CustomDomainRules.TxtName("shop.example.com")).Clear(CustomDomainRules.TxtName("shop.example.com"), "TXT");
        await LaterAsync(app, TimeSpan.FromHours(1));
        Assert.NotNull(Row(app, domain).OwnershipLostSince);
        Assert.Null(Row(app, domain).RemovedAt);
        Assert.Equal(["shop.example.com"], Routed(app, id));

        // Failures in the middle of a loss neither stop nor reset it.
        app.Dns.Fail(CustomDomainRules.TxtName("shop.example.com"));
        await LaterAsync(app, TimeSpan.FromHours(24));
        Assert.NotNull(Row(app, domain).OwnershipLostSince);
        Assert.Equal(["shop.example.com"], Routed(app, id));   // still only inconclusive answers since: not taken off on a guess ...
        app.Dns.Heal(CustomDomainRules.TxtName("shop.example.com"));
        await LaterAsync(app, TimeSpan.FromMinutes(15));
        Assert.Empty(Routed(app, id));                         // ... but the next conclusive answer finds it gone for over a day
    }
}
