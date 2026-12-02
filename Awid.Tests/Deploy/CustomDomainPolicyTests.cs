using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Deploy;

/// <summary>
/// The custom-domain policies around the DNS checks, through the real Deploy API endpoints: what a plan change does (downgrade, upgrade, lapse, renewal, a Core that
/// does not answer) and the owner's choice of which domains stay served; the races between removal, activation, the monitor and a manual check; deletion and takedown;
/// the certificate's end; bounded texts; and an operator's release.
/// </summary>
public sealed class CustomDomainPolicyTests
{
    private static async Task<JsonElement> JsonAsync(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<string> CreateDeploymentAsync(DeployApp app, string name = "my-app")
    {
        using var r = await app.Client.SendAsync(app.Request(HttpMethod.Post, "/api/deploy/deployments", DeployApp.ValidBody(name)));
        Assert.True(r.StatusCode == HttpStatusCode.Created, await r.Content.ReadAsStringAsync());
        return (await JsonAsync(r)).GetProperty("deploymentId").GetString()!;
    }

    private static CustomDomain Row(DeployApp app, string hostname) => app.Domains.All.Single(d => d.Hostname == hostname && d.RemovedAt == null);
    private static string[] Routed(DeployApp app, string deploymentId) => app.Runtime.Hostnames.TryGetValue(deploymentId, out var h) ? h : [];
    private static string Path(string id, CustomDomain d, string? action = null) => $"/api/deploy/deployments/{id}/domains/{d.Id}{(action is null ? "" : "/" + action)}";

    private static Task<HttpResponseMessage> PostAsync(DeployApp app, string path) => app.Client.SendAsync(app.Request(HttpMethod.Post, path));

    /// <summary>Adds and connects one domain (TXT and CNAME in place, checked once).</summary>
    private static async Task ConnectAsync(DeployApp app, string id, string hostname)
    {
        using (var added = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{id}/domains", new { hostname })))
            Assert.True(added.StatusCode == HttpStatusCode.Created, await added.Content.ReadAsStringAsync());
        app.Dns.Txt(Row(app, hostname)).Cname(hostname, "my-app.awid.tech");
        using var verified = await PostAsync(app, Path(id, Row(app, hostname), "verify"));
        Assert.True(verified.IsSuccessStatusCode, await verified.Content.ReadAsStringAsync());
        Assert.Equal(CustomDomainStatuses.Active, Row(app, hostname).Status);
    }

    private static async Task MonitorAsync(DeployApp app)
    {
        await using var scope = app.App.Services.CreateAsyncScope();
        await DomainMonitor.RunOnceAsync(scope.ServiceProvider, default);
    }

    // ---- plans ------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_downgrade_suspends_the_newest_domains_beyond_the_new_allowance_and_keeps_every_record_and_the_awid_address()
    {
        await using var app = DeployApp.Start(maxCustomDomains: 3);
        var id = await CreateDeploymentAsync(app);
        foreach (var h in new[] { "a.example.com", "b.example.com", "c.example.com" }) { await ConnectAsync(app, id, h); app.Clock.Advance(TimeSpan.FromMinutes(1)); }

        app.Plan.MaxCustomDomains = 1;   // Pro -> Starter
        await MonitorAsync(app);

        Assert.Equal(["a.example.com"], Routed(app, id));   // the oldest stays served
        foreach (var h in new[] { "b.example.com", "c.example.com" })
        {
            var d = Row(app, h);
            Assert.Equal(CustomDomainStatuses.Suspended, d.Status);
            Assert.Equal(CustomDomainSuspensions.PlanLimit, d.Suspension);
            Assert.NotNull(d.VerifiedAt);                     // kept: nothing to prove again
        }
        Assert.Equal(3, app.Domains.All.Count(d => d.RemovedAt == null));
        Assert.Equal(2, app.Events.All.Count(e => e.Type == DeploymentEventTypes.DomainSuspended));
        Assert.Null((await app.Repo.GetAsync(id, default))!.StoppedAt);                   // the deployment and its address are untouched
        using var list = await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{id}/domains"));
        var views = (await JsonAsync(list)).GetProperty("domains").EnumerateArray().ToList();
        Assert.Equal("plan_limit", views.Single(v => v.GetProperty("hostname").GetString() == "c.example.com").GetProperty("suspension").GetString());
        Assert.False(views.Single(v => v.GetProperty("hostname").GetString() == "c.example.com").GetProperty("httpsReady").GetBoolean());
    }

    [Fact]
    public async Task After_a_downgrade_the_owner_chooses_which_domain_stays_served_and_cannot_exceed_the_allowance()
    {
        await using var app = DeployApp.Start(maxCustomDomains: 2);
        var id = await CreateDeploymentAsync(app);
        await ConnectAsync(app, id, "keep-old.example.com");
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        await ConnectAsync(app, id, "wanted.example.com");
        app.Plan.MaxCustomDomains = 1;
        await MonitorAsync(app);
        Assert.Equal(["keep-old.example.com"], Routed(app, id));

        // Resuming the wanted one first is refused: the allowance is in use.
        using (var refused = await PostAsync(app, Path(id, Row(app, "wanted.example.com"), "resume")))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("Suspend or remove another one first", await refused.Content.ReadAsStringAsync());
        }

        // Suspend the old one, then resume the wanted one: swapped, both records kept.
        using (var suspended = await PostAsync(app, Path(id, Row(app, "keep-old.example.com"), "suspend"))) Assert.Equal(HttpStatusCode.OK, suspended.StatusCode);
        Assert.Empty(Routed(app, id));
        using (var resumed = await PostAsync(app, Path(id, Row(app, "wanted.example.com"), "resume")))
        {
            Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
            Assert.Equal("active", (await JsonAsync(resumed)).GetProperty("status").GetString());
        }
        Assert.Equal(["wanted.example.com"], Routed(app, id));
        Assert.Equal(CustomDomainSuspensions.Owner, Row(app, "keep-old.example.com").Suspension);

        // The monitor respects the choice: the owner's suspension is never undone by the plan.
        await MonitorAsync(app);
        Assert.Equal(["wanted.example.com"], Routed(app, id));
    }

    [Fact]
    public async Task An_upgrade_resumes_what_the_plan_had_suspended_but_never_what_the_owner_suspended()
    {
        await using var app = DeployApp.Start(maxCustomDomains: 3);
        var id = await CreateDeploymentAsync(app);
        foreach (var h in new[] { "a.example.com", "b.example.com", "c.example.com" }) { await ConnectAsync(app, id, h); app.Clock.Advance(TimeSpan.FromMinutes(1)); }
        app.Plan.MaxCustomDomains = 1;
        await MonitorAsync(app);
        using (var s = await PostAsync(app, Path(id, Row(app, "a.example.com"), "suspend"))) Assert.Equal(HttpStatusCode.OK, s.StatusCode);   // the owner's choice

        app.Plan.MaxCustomDomains = 3;   // upgrade
        await MonitorAsync(app);
        Assert.Equal(["b.example.com", "c.example.com"], Routed(app, id).Order());
        Assert.Equal(CustomDomainSuspensions.Owner, Row(app, "a.example.com").Suspension);
        Assert.Null(Row(app, "b.example.com").Suspension);
        Assert.Contains(app.Events.All, e => e.Type == DeploymentEventTypes.DomainActivated && e.Message!.Contains("served again"));
    }

    [Fact]
    public async Task A_lapsed_subscription_suspends_every_custom_domain_keeps_the_deployment_and_a_renewal_serves_them_again()
    {
        await using var app = DeployApp.Start(maxCustomDomains: 3);
        var id = await CreateDeploymentAsync(app);
        await ConnectAsync(app, id, "a.example.com");
        await ConnectAsync(app, id, "b.example.com");

        app.Plan.None = true;   // the subscription lapsed: no Deploy plan
        await MonitorAsync(app);
        Assert.Empty(Routed(app, id));
        Assert.All(new[] { "a.example.com", "b.example.com" }, h => Assert.Equal(CustomDomainSuspensions.PlanLapsed, Row(app, h).Suspension));
        Assert.Null((await app.Repo.GetAsync(id, default))!.StoppedAt);                       // the deployment, and its AWID address, are not touched
        Assert.Equal(2, app.Domains.All.Count(d => d.RemovedAt == null));
        using (var add = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{id}/domains", new { hostname = "c.example.com" })))
            Assert.Equal(HttpStatusCode.Forbidden, add.StatusCode);
        using (var resume = await PostAsync(app, Path(id, Row(app, "a.example.com"), "resume")))
            Assert.Equal(HttpStatusCode.Forbidden, resume.StatusCode);   // no plan, no resume

        app.Plan.None = false;   // renewed
        await MonitorAsync(app);
        Assert.Equal(["a.example.com", "b.example.com"], Routed(app, id).Order());
        Assert.All(new[] { "a.example.com", "b.example.com" }, h => Assert.Null(Row(app, h).Suspension));
    }

    [Fact]
    public async Task A_core_that_does_not_answer_changes_nothing_and_activates_nothing()
    {
        await using var app = DeployApp.Start(maxCustomDomains: 3);
        var id = await CreateDeploymentAsync(app);
        await ConnectAsync(app, id, "served.example.com");
        using (var added = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{id}/domains", new { hostname = "new.example.com" })))
            Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        app.Dns.Txt(Row(app, "new.example.com")).Cname("new.example.com", "my-app.awid.tech");

        app.Plan.Down = true;
        app.Clock.Advance(TimeSpan.FromHours(2));
        await MonitorAsync(app);
        Assert.Equal(["served.example.com"], Routed(app, id));                     // nothing suspended on a guess ...
        Assert.NotEqual(CustomDomainStatuses.Active, Row(app, "new.example.com").Status);   // ... and nothing newly connected either
        using (var check = await PostAsync(app, Path(id, Row(app, "new.example.com"), "verify"))) Assert.Equal(HttpStatusCode.ServiceUnavailable, check.StatusCode);

        app.Plan.Down = false;
        app.Clock.Advance(TimeSpan.FromMinutes(15));
        await MonitorAsync(app);
        Assert.Equal(["new.example.com", "served.example.com"], Routed(app, id).Order());
    }

    [Fact]
    public async Task Concurrent_resumes_never_serve_more_domains_than_the_plan_allows()
    {
        await using var app = DeployApp.Start(maxCustomDomains: 4);
        var id = await CreateDeploymentAsync(app);
        var names = new[] { "a.example.com", "b.example.com", "c.example.com", "d.example.com" };
        foreach (var h in names) await ConnectAsync(app, id, h);
        foreach (var h in names)
            using (var s = await PostAsync(app, Path(id, Row(app, h), "suspend"))) Assert.Equal(HttpStatusCode.OK, s.StatusCode);
        app.Plan.MaxCustomDomains = 2;

        var answers = await Task.WhenAll(names.Select(h => Task.Run(async () =>
        {
            using var r = await PostAsync(app, Path(id, Row(app, h), "resume"));
            return r.StatusCode;
        })));
        Assert.Equal(2, answers.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(2, answers.Count(s => s == HttpStatusCode.Conflict));
        Assert.Equal(2, Routed(app, id).Length);
        Assert.Equal(2, app.Domains.All.Count(d => d.RemovedAt == null && d.Suspension is null));
    }

    [Fact]
    public async Task A_plan_change_racing_an_owners_resume_still_ends_within_the_allowance()
    {
        await using var app = DeployApp.Start(maxCustomDomains: 2);
        var id = await CreateDeploymentAsync(app);
        await ConnectAsync(app, id, "a.example.com");
        await ConnectAsync(app, id, "b.example.com");
        using (var s = await PostAsync(app, Path(id, Row(app, "b.example.com"), "suspend"))) Assert.Equal(HttpStatusCode.OK, s.StatusCode);

        for (var round = 0; round < 5; round++)
        {
            app.Plan.MaxCustomDomains = round % 2 == 0 ? 1 : 2;
            var resume = Task.Run(async () => { using var r = await PostAsync(app, Path(id, Row(app, "b.example.com"), "resume")); });
            var monitor = Task.Run(() => MonitorAsync(app));
            await Task.WhenAll(resume, monitor);
            await MonitorAsync(app);   // settled under the plan that is now in force
            Assert.True(app.Domains.All.Count(d => d.RemovedAt == null && d.Suspension is null) <= app.Plan.MaxCustomDomains);
            Assert.True(Routed(app, id).Length <= app.Plan.MaxCustomDomains);
        }
    }

    // ---- races ------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_removal_racing_an_activation_never_leaves_the_removed_name_on_the_route()
    {
        for (var round = 0; round < 10; round++)
        {
            await using var app = DeployApp.Start();
            var id = await CreateDeploymentAsync(app);
            using (var added = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{id}/domains", new { hostname = "race.example.com" })))
                Assert.Equal(HttpStatusCode.Created, added.StatusCode);
            var d = Row(app, "race.example.com");
            app.Dns.Txt(d).Cname("race.example.com", "my-app.awid.tech");
            // The activation's list leaves for the Runtime slowly: without the lock, a removal in between would be overtaken by it.
            app.Runtime.HostnamesBehavior = async (_, names) => { if (names.Count > 0) await Task.Delay(30); return true; };

            var verify = PostAsync(app, Path(id, d, "verify"));
            await Task.Delay(round * 3);
            var remove = app.Client.SendAsync(app.Request(HttpMethod.Delete, Path(id, d)));
            using (await verify) { }
            using (var removed = await remove) Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);

            Assert.NotNull(app.Domains.All.Single(x => x.Id == d.Id).RemovedAt);
            Assert.Empty(Routed(app, id));
            Assert.Empty(app.Runtime.HostnameCalls.Last(c => c.DeploymentId == id).Hostnames);   // the last word the Runtime got is the removal
        }
    }

    [Fact]
    public async Task The_monitor_racing_a_manual_check_connects_once_and_records_it_once()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        using (var added = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{id}/domains", new { hostname = "both.example.com" })))
            Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var d = Row(app, "both.example.com");
        app.Dns.Txt(d).Cname("both.example.com", "my-app.awid.tech");
        app.Runtime.HostnamesBehavior = async (_, _) => { await Task.Delay(20); return true; };

        var manual = Task.Run(async () => { using var r = await PostAsync(app, Path(id, d, "verify")); return r.StatusCode; });
        var monitor = Task.Run(() => MonitorAsync(app));
        await Task.WhenAll(manual, monitor);

        Assert.Equal(HttpStatusCode.OK, await manual);
        Assert.Equal(CustomDomainStatuses.Active, Row(app, "both.example.com").Status);
        Assert.Equal(["both.example.com"], Routed(app, id));
        Assert.Single(app.Events.All, e => e.Type == DeploymentEventTypes.DomainVerified);
        Assert.Single(app.Events.All, e => e.Type == DeploymentEventTypes.DomainActivated);
    }

    [Fact]
    public async Task Two_checks_of_one_domain_at_the_same_moment_are_taken_one_after_the_other()
    {
        for (var round = 0; round < 10; round++)
        {
            await using var app = DeployApp.Start();
            var id = await CreateDeploymentAsync(app);
            using (var added = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{id}/domains", new { hostname = "twice.example.com" })))
                Assert.Equal(HttpStatusCode.Created, added.StatusCode);
            var d = Row(app, "twice.example.com");
            app.Dns.Txt(d).Cname("twice.example.com", "my-app.awid.tech");
            app.Runtime.HostnamesBehavior = async (_, _) => { await Task.Delay(10); return true; };
            var deployment = (await app.Repo.GetAsync(id, default))!;

            // What the monitor and a user's "check now" each call, from their own scopes, at once.
            async Task CheckAsync()
            {
                await using var scope = app.App.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<DomainService>().CheckAsync(d.Id, deployment, DeploymentActors.System, mayActivate: true, default);
            }
            await Task.WhenAll(Task.Run(CheckAsync), Task.Run(CheckAsync));

            Assert.Equal(CustomDomainStatuses.Active, Row(app, "twice.example.com").Status);
            Assert.Equal(["twice.example.com"], Routed(app, id));
            Assert.Single(app.Events.All, e => e.Type == DeploymentEventTypes.DomainVerified);
            Assert.Single(app.Events.All, e => e.Type == DeploymentEventTypes.DomainActivated);
        }
    }

    // ---- deletion, takedown, release --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Deleting_a_deployment_records_each_released_domain_in_its_history()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        await ConnectAsync(app, id, "a.example.com");
        await ConnectAsync(app, id, "b.example.com");
        using (var deleted = await app.Client.SendAsync(app.Request(HttpMethod.Delete, $"/api/deploy/deployments/{id}"))) Assert.True(deleted.IsSuccessStatusCode);

        var released = app.Events.All.Where(e => e.Type == DeploymentEventTypes.DomainRemoved).Select(e => e.Message!).ToList();
        Assert.Equal(2, released.Count);
        Assert.All(released, m => Assert.Contains("the deployment was deleted", m));
        Assert.All(app.Events.All, e => Assert.DoesNotContain(Row2(app, "a.example.com").VerificationToken, e.Message ?? ""));
    }

    private static CustomDomain Row2(DeployApp app, string hostname) => app.Domains.All.Last(d => d.Hostname == hostname);

    [Fact]
    public async Task A_takedown_releases_the_deployments_domains_records_each_and_the_names_can_be_claimed_by_their_owner_again()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        await ConnectAsync(app, id, "taken.example.com");

        var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/operator/deployments/{id}");
        request.Headers.Add("X-Awid-Operator", "takedown");
        using (var takedown = await app.Client.SendAsync(request)) Assert.True(takedown.IsSuccessStatusCode, await takedown.Content.ReadAsStringAsync());

        Assert.Equal("deployment taken down", Row2(app, "taken.example.com").RemovedReason);
        Assert.Contains(app.Events.All, e => e.Type == DeploymentEventTypes.DomainRemoved && e.Actor == DeploymentActors.Admin && e.Message!.Contains("taken.example.com"));
        Assert.Equal(0, await app.Domains.CountOpenForUserAsync(DeployApp.UserId, default));
    }

    private static Task<HttpResponseMessage> OperatorAsync(DeployApp app, HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, $"/api/operator/admin/{path}");
        request.Headers.Add("X-Awid-Operator", AdminEndpoints.Marker);
        request.Headers.Add("X-Awid-Admin-Id", Guid.NewGuid().ToString());
        return app.Client.SendAsync(request);
    }

    [Fact]
    public async Task An_operator_finds_who_holds_a_name_and_releases_it_off_the_route_for_good_without_ever_seeing_its_token()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        await ConnectAsync(app, id, "contested.example.com");
        var d = Row(app, "contested.example.com");

        using (var lookup = await OperatorAsync(app, HttpMethod.Get, "domains?hostname=CONTESTED.example.com."))
        {
            var text = await lookup.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, lookup.StatusCode);
            Assert.Contains(id, text);
            Assert.Contains(DeployApp.UserId.ToString(), text);
            Assert.DoesNotContain(d.VerificationToken, text);
        }

        using (var release = await OperatorAsync(app, HttpMethod.Post, $"domains/{d.Id}/release"))
        {
            var text = await release.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, release.StatusCode);
            Assert.True((await JsonAsync(release)).GetProperty("routeUpdated").GetBoolean());
            Assert.DoesNotContain(d.VerificationToken, text);
        }
        Assert.Empty(Routed(app, id));
        Assert.Equal("released by an administrator", Row2(app, "contested.example.com").RemovedReason);
        Assert.Contains(app.Events.All, e => e.Type == DeploymentEventTypes.DomainRemoved && e.Actor == DeploymentActors.Admin);

        // Nothing brings it back: the monitor sends the deployment's (empty) list again.
        await MonitorAsync(app);
        Assert.Empty(Routed(app, id));
        using (var again = await OperatorAsync(app, HttpMethod.Post, $"domains/{d.Id}/release")) Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        using (var noMarker = await app.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/api/operator/admin/domains/{d.Id}/release")))
            Assert.Equal(HttpStatusCode.Forbidden, noMarker.StatusCode);
    }

    [Fact]
    public async Task Operators_search_page_and_open_claims_with_their_dns_ownership_and_certificate_state_and_never_their_token()
    {
        await using var app = DeployApp.Start(maxCustomDomains: 10);
        var id = await CreateDeploymentAsync(app);
        foreach (var h in new[] { "a.shop.example.com", "b.shop.example.com", "blog.example.org" }) { await ConnectAsync(app, id, h); app.Clock.Advance(TimeSpan.FromMinutes(1)); }
        using (var added = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{id}/domains", new { hostname = "pending.example.net" })))
            Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var tokens = app.Domains.All.Select(d => d.VerificationToken).ToList();

        // A page of everything, newest first.
        using (var all = await OperatorAsync(app, HttpMethod.Get, "domains?limit=2"))
        {
            var text = await all.Content.ReadAsStringAsync();
            var body = JsonDocument.Parse(text).RootElement;
            Assert.Equal((4, 0, 2), (body.GetProperty("total").GetInt32(), body.GetProperty("offset").GetInt32(), body.GetProperty("limit").GetInt32()));
            Assert.Equal(["pending.example.net", "blog.example.org"], body.GetProperty("claims").EnumerateArray().Select(c => c.GetProperty("hostname").GetString()));
            Assert.All(tokens, t => Assert.DoesNotContain(t, text));
        }
        using (var next = await OperatorAsync(app, HttpMethod.Get, "domains?limit=2&offset=2"))
            Assert.Equal(["b.shop.example.com", "a.shop.example.com"], (await JsonAsync(next)).GetProperty("claims").EnumerateArray().Select(c => c.GetProperty("hostname").GetString()));

        // Part of a name (any case), and a status.
        using (var part = await OperatorAsync(app, HttpMethod.Get, "domains?q=SHOP"))
            Assert.Equal(2, (await JsonAsync(part)).GetProperty("total").GetInt32());
        using (var pending = await OperatorAsync(app, HttpMethod.Get, "domains?status=pending_verification"))
            Assert.Equal(["pending.example.net"], (await JsonAsync(pending)).GetProperty("claims").EnumerateArray().Select(c => c.GetProperty("hostname").GetString()));
        using (var bad = await OperatorAsync(app, HttpMethod.Get, "domains?status=everything")) Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        using (var badName = await OperatorAsync(app, HttpMethod.Get, "domains?hostname=http://x")) Assert.Equal(HttpStatusCode.BadRequest, badName.StatusCode);

        // One claim, with everything an operator needs to judge it.
        var d = Row(app, "a.shop.example.com");
        app.Runtime.Certificates["a.shop.example.com"] = new CertificateStatusResponse { Status = "issued", NotAfter = app.Clock.GetUtcNow() + TimeSpan.FromDays(60) };
        await using (var scope = app.App.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<DomainService>().RefreshCertificateAsync(d.Id, id, default);
        using (var one = await OperatorAsync(app, HttpMethod.Get, $"domains/{d.Id}"))
        {
            var text = await one.Content.ReadAsStringAsync();
            var v = JsonDocument.Parse(text).RootElement;
            Assert.Equal(("my-app", "active", true), (v.GetProperty("deploymentName").GetString(), v.GetProperty("status").GetString(), v.GetProperty("httpsReady").GetBoolean()));
            Assert.False(string.IsNullOrEmpty(v.GetProperty("deploymentState").GetString()));   // the deployment's own state, as the admin lists show it
            Assert.NotEqual(JsonValueKind.Null, v.GetProperty("routingConfirmedAt").ValueKind);
            Assert.NotEqual(JsonValueKind.Null, v.GetProperty("ownershipConfirmedAt").ValueKind);
            Assert.All(tokens, t => Assert.DoesNotContain(t, text));
            Assert.False(v.TryGetProperty("verificationToken", out _));
        }

        // An expired certificate is never "ready" for operators either; a released claim stays readable, with when and why.
        app.Clock.Advance(TimeSpan.FromDays(61));
        using (var expired = await OperatorAsync(app, HttpMethod.Get, $"domains/{d.Id}"))
        {
            var v = await JsonAsync(expired);
            Assert.False(v.GetProperty("httpsReady").GetBoolean());
            Assert.Equal("invalid", v.GetProperty("certificateStatus").GetString());
        }
        using (var released = await OperatorAsync(app, HttpMethod.Post, $"domains/{d.Id}/release"))
            Assert.Equal("released by an administrator", (await JsonAsync(released)).GetProperty("released").GetProperty("removedReason").GetString());
        using (var after = await OperatorAsync(app, HttpMethod.Get, $"domains/{d.Id}"))
        {
            var v = await JsonAsync(after);
            Assert.NotEqual(JsonValueKind.Null, v.GetProperty("removedAt").ValueKind);
            Assert.False(v.GetProperty("httpsReady").GetBoolean());
        }
        using (var unknown = await OperatorAsync(app, HttpMethod.Get, $"domains/{Guid.NewGuid()}")) Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using (var asUser = await app.Client.SendAsync(app.Request(HttpMethod.Get, "/api/operator/admin/domains"))) Assert.Equal(HttpStatusCode.Forbidden, asUser.StatusCode);
    }

    [Fact]
    public async Task A_release_the_runtime_did_not_confirm_is_accepted_and_finished_by_the_monitor()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        await ConnectAsync(app, id, "slow.example.com");
        var d = Row(app, "slow.example.com");
        app.Runtime.HostnamesBehavior = (_, _) => throw new RuntimeException("Runtime Manager hostnames request failed: HttpRequestException");

        using (var release = await OperatorAsync(app, HttpMethod.Post, $"domains/{d.Id}/release"))
        {
            Assert.Equal(HttpStatusCode.Accepted, release.StatusCode);
            Assert.False((await JsonAsync(release)).GetProperty("routeUpdated").GetBoolean());
        }
        Assert.NotNull(Row2(app, "slow.example.com").RemovedAt);   // released in any case

        app.Runtime.HostnamesBehavior = null;
        await MonitorAsync(app);
        Assert.Empty(Routed(app, id));
    }

    // ---- certificates -----------------------------------------------------------------------------------------------------------------

    private static async Task<JsonElement> ViewAsync(DeployApp app, string id, string hostname)
    {
        using var r = await app.Client.SendAsync(app.Request(HttpMethod.Get, Path(id, Row(app, hostname))));
        return await JsonAsync(r);
    }

    [Fact]
    public async Task An_expired_certificate_is_never_https_ready_even_before_it_is_probed_again()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        var notAfter = app.Clock.GetUtcNow() + TimeSpan.FromDays(20);
        app.Runtime.Certificates["tls.example.com"] = new CertificateStatusResponse { Status = "issued", NotAfter = notAfter };
        await ConnectAsync(app, id, "tls.example.com");
        Assert.True((await ViewAsync(app, id, "tls.example.com")).GetProperty("httpsReady").GetBoolean());

        // Renewal keeps failing: the probe reports "expiring" while it is still valid (still ready), and the name is probed often from now on.
        app.Runtime.Certificates["tls.example.com"] = new CertificateStatusResponse { Status = "expiring", NotAfter = notAfter, Detail = "The certificate ends within 7 days and has not been renewed yet." };
        app.Clock.Advance(TimeSpan.FromDays(14));
        await MonitorAsync(app);
        Assert.True((await ViewAsync(app, id, "tls.example.com")).GetProperty("httpsReady").GetBoolean());
        Assert.True(app.Services<DomainService>(s => s.CertificateDue(Row(app, "tls.example.com"), app.Clock.GetUtcNow() + TimeSpan.FromMinutes(6))));

        // It ends. Whatever was stored, the view never calls it ready (a restart reads the same stored state).
        app.Clock.Advance(TimeSpan.FromDays(6) + TimeSpan.FromMinutes(1));
        var view = await ViewAsync(app, id, "tls.example.com");
        Assert.False(view.GetProperty("httpsReady").GetBoolean());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("url").ValueKind);
        Assert.Equal("invalid", view.GetProperty("certificateStatus").GetString());
        Assert.Contains("expired", view.GetProperty("certificateDetail").GetString());

        // Recovery: Caddy renewed it; the next probe finds the new certificate.
        app.Runtime.Certificates["tls.example.com"] = new CertificateStatusResponse { Status = "issued", NotAfter = app.Clock.GetUtcNow() + TimeSpan.FromDays(90) };
        await MonitorAsync(app);
        Assert.True((await ViewAsync(app, id, "tls.example.com")).GetProperty("httpsReady").GetBoolean());
    }

    [Fact]
    public void A_stored_issued_certificate_without_an_end_date_or_past_it_is_not_ready()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.True(CustomDomainCertificates.Ready("issued", now.AddDays(1), now));
        Assert.True(CustomDomainCertificates.Ready("expiring", now.AddHours(1), now));
        Assert.False(CustomDomainCertificates.Ready("issued", now, now));
        Assert.False(CustomDomainCertificates.Ready("issued", now.AddSeconds(-1), now));
        Assert.False(CustomDomainCertificates.Ready("issued", null, now));
        Assert.False(CustomDomainCertificates.Ready("pending", now.AddDays(30), now));
        Assert.False(CustomDomainCertificates.Ready("invalid", now.AddDays(30), now));
    }

    // ---- bounded texts ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_huge_dns_answer_is_explained_in_a_bounded_message_and_never_breaks_the_check()
    {
        await using var app = DeployApp.Start();
        var id = await CreateDeploymentAsync(app);
        using (var added = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{id}/domains", new { hostname = "wide.example.com" })))
            Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        app.Dns.Txt(Row(app, "wide.example.com"));
        app.Dns.Set("wide.example.com", "A", [.. Enumerable.Range(1, 200).Select(i => $"198.51.{i / 250}.{i % 250}")]);

        using var check = await PostAsync(app, Path(id, Row(app, "wide.example.com"), "verify"));
        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var problem = Row(app, "wide.example.com").LastError!;
        Assert.True(problem.Length <= CustomDomainRules.MaxLastError);
        Assert.EndsWith("...", problem);
    }

    [Fact]
    public void Bounding_keeps_short_texts_and_cuts_long_ones_to_the_column()
    {
        Assert.Null(CustomDomainRules.Bound(null, 10));
        Assert.Equal("short", CustomDomainRules.Bound("short", 10));
        Assert.Equal("abcdefg...", CustomDomainRules.Bound("abcdefghijklmnop", 10));
        Assert.Equal(512, CustomDomainRules.Bound(new string('x', 5000), 512)!.Length);
    }
}

internal static class DeployAppServiceExtensions
{
    /// <summary>Runs <paramref name="use"/> with a scoped service of the test app.</summary>
    public static T Services<TService, T>(this DeployApp app, Func<TService, T> use) where TService : notnull
    {
        using var scope = app.App.Services.CreateScope();
        return use(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public static bool Services<TService>(this DeployApp app, Func<TService, bool> use) where TService : notnull => app.Services<TService, bool>(use);
}
