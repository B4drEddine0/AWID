using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// Custom host names on a deployment's Caddy route: they are added only through <see cref="DeploymentService.SetCustomHostnamesAsync"/> (the Deploy API, after
/// verification), live on the deployment's OWN route (so they follow its container, stop and delete), can never be served by two deployments, and survive a restart
/// of the Runtime Manager. Plus the certificate check that decides when HTTPS is ready.
/// </summary>
public sealed class CustomDomainRoutingTests
{
    private const string A = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private const string B = "b1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";

    private static string[] HostsOf(JsonObject? route) =>
        route?["match"]?[0]?["host"]?.AsArray().Select(h => (string)h!).ToArray() ?? [];

    private static string ForwardedHost(JsonObject route) =>
        (string)route["handle"]![1]!["headers"]!["request"]!["set"]!["X-Forwarded-Host"]![0]!;

    [Fact]
    public async Task Without_custom_domains_the_route_is_exactly_what_it_was()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(A, "shop"), default);
        var route = rig.CaddyAdmin.Route(A)!;
        Assert.Equal(["shop.awid.tech"], HostsOf(route));
        Assert.Equal("shop.awid.tech", ForwardedHost(route));
    }

    [Fact]
    public async Task Verified_custom_domains_are_added_to_the_running_deployments_own_route_and_removed_again()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(A, "shop"), default);
        var dialBefore = (string)rig.CaddyAdmin.Route(A)!["handle"]![1]!["upstreams"]![0]!["dial"]!;

        Assert.True(await rig.Deployments.SetCustomHostnamesAsync(A, ["shop.example.com", "example.com"], default));
        var route = rig.CaddyAdmin.Route(A)!;
        Assert.Equal(["shop.awid.tech", "shop.example.com", "example.com"], HostsOf(route));
        Assert.Equal("{http.request.host}", ForwardedHost(route));   // the matched host, which the matcher limits to this deployment's names
        Assert.Equal(dialBefore, (string)route["handle"]![1]!["upstreams"]![0]!["dial"]!);
        Assert.Single(rig.CaddyAdmin.Routes, r => (string?)r["@id"] == $"deploy-{A}");   // one route, not one per name

        Assert.True(await rig.Deployments.SetCustomHostnamesAsync(A, [], default));
        Assert.Equal(["shop.awid.tech"], HostsOf(rig.CaddyAdmin.Route(A)));
    }

    [Fact]
    public async Task A_name_already_served_by_another_deployment_is_refused_and_nothing_changes()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(A, "shop"), default);
        await rig.Deployments.StartAsync(Rig.Request(B, "blog"), default);
        await rig.Deployments.SetCustomHostnamesAsync(A, ["www.example.com"], default);

        await Assert.ThrowsAsync<CaddyClient.HostnameInUseException>(() => rig.Deployments.SetCustomHostnamesAsync(B, ["www.example.com"], default));
        Assert.Equal(["blog.awid.tech"], HostsOf(rig.CaddyAdmin.Route(B)));                    // B's route unchanged
        Assert.Null(rig.Caddy.CustomHostnamesOf(B));                                            // and its list restored (unknown, as before)
        Assert.Equal(["shop.awid.tech", "www.example.com"], HostsOf(rig.CaddyAdmin.Route(A)));  // A keeps it

        // Another deployment's AWID name can never be claimed as a custom name either.
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Deployments.SetCustomHostnamesAsync(B, ["shop.awid.tech"], default));
    }

    [Theory]
    [InlineData("https://www.example.com")]
    [InlineData("WWW.EXAMPLE.COM")]
    [InlineData("10.0.0.1")]
    [InlineData("*.example.com")]
    [InlineData("deploy.awid.tech")]
    public async Task Only_normalised_acceptable_names_reach_a_route(string bad)
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(A, "shop"), default);
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Deployments.SetCustomHostnamesAsync(A, [bad], default));
        Assert.Equal(["shop.awid.tech"], HostsOf(rig.CaddyAdmin.Route(A)));
    }

    [Fact]
    public async Task A_stopped_deployment_keeps_its_names_for_the_next_start_and_a_restart_or_replacement_keeps_serving_them()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(A, "shop"), default);
        await rig.Deployments.SetCustomHostnamesAsync(A, ["shop.example.com"], default);

        await rig.Deployments.SuspendAsync(A, default);
        Assert.Null(rig.CaddyAdmin.Route(A));                                                    // stopped: no route at all, custom names included
        Assert.False(await rig.Deployments.SetCustomHostnamesAsync(A, ["shop.example.com", "www.example.com"], default));   // not running: kept for later

        await rig.Deployments.StartAsync(Rig.Request(A, "shop"), default);
        Assert.Equal(["shop.awid.tech", "shop.example.com", "www.example.com"], HostsOf(rig.CaddyAdmin.Route(A)));
    }

    [Fact]
    public async Task Deleting_a_deployment_removes_its_route_and_forgets_its_names_so_a_new_deployment_never_inherits_them()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(A, "shop"), default);
        await rig.Deployments.SetCustomHostnamesAsync(A, ["shop.example.com"], default);

        await rig.Deployments.StopAsync(A, default);
        Assert.Empty(rig.CaddyAdmin.HostsOf("shop.example.com"));
        Assert.False(rig.Deployments.ServesCustomHostname("shop.example.com"));

        // Another tenant reuses the NAME "shop": its route serves shop.awid.tech only.
        await rig.Deployments.StartAsync(Rig.Request(B, "shop"), default);
        Assert.Equal(["shop.awid.tech"], HostsOf(rig.CaddyAdmin.Route(B)));
        Assert.Empty(rig.CaddyAdmin.HostsOf("shop.example.com"));
    }

    [Fact]
    public async Task After_a_runtime_restart_the_names_on_the_routes_are_adopted_and_kept_until_the_deploy_api_sets_them_again()
    {
        var first = new Rig();
        await first.Deployments.StartAsync(Rig.Request(A, "shop"), default);
        await first.Deployments.SetCustomHostnamesAsync(A, ["shop.example.com"], default);

        // A new Runtime Manager process on the same Docker and Caddy: it knows nothing about custom names yet.
        var second = new Rig(docker: first.Docker, caddy: first.CaddyAdmin);
        Assert.Null(second.Caddy.CustomHostnamesOf(A));
        await second.Reconciler.ReconcileAsync(default);
        Assert.Equal(["shop.example.com"], second.Caddy.CustomHostnamesOf(A));
        Assert.Equal(["shop.awid.tech", "shop.example.com"], HostsOf(second.CaddyAdmin.Route(A)));

        // The Deploy API's list always wins over what was adopted.
        await second.Deployments.SetCustomHostnamesAsync(A, [], default);
        await second.Reconciler.ReconcileAsync(default);
        Assert.Equal(["shop.awid.tech"], HostsOf(second.CaddyAdmin.Route(A)));
    }

    [Fact]
    public async Task Names_the_deploy_api_stops_confirming_leave_the_route_when_their_lease_ends_and_renewals_keep_them()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(A, "shop"), default);
        await rig.Deployments.SetCustomHostnamesAsync(A, ["shop.example.com"], default);
        var lease = new RuntimeOptions().CustomHostnameLease;

        // The Deploy API keeps confirming (its monitor sends the list every few minutes): served past the lease.
        rig.Time.Advance(lease - TimeSpan.FromMinutes(1));
        await rig.Deployments.SetCustomHostnamesAsync(A, ["shop.example.com"], default);
        rig.Time.Advance(TimeSpan.FromMinutes(2));
        await rig.Reconciler.ReconcileAsync(default);
        Assert.Equal(["shop.awid.tech", "shop.example.com"], HostsOf(rig.CaddyAdmin.Route(A)));
        Assert.True(rig.Deployments.ServesCustomHostname("shop.example.com"));

        // It stops (rolled back, switched off without withdrawing, broken): once the lease ends the reconciler takes the name off; the AWID name stays.
        rig.Time.Advance(lease);
        var report = await rig.Reconciler.ReconcileAsync(default);
        Assert.Contains(report.Problems, p => p.Contains("not confirmed its custom host names", StringComparison.Ordinal));
        Assert.Equal(["shop.awid.tech"], HostsOf(rig.CaddyAdmin.Route(A)));
        Assert.False(rig.Deployments.ServesCustomHostname("shop.example.com"));
        Assert.Equal([], rig.Caddy.CustomHostnamesOf(A));   // "none", not "unknown": never adopted again from a stale route
    }

    [Fact]
    public async Task After_a_restart_names_still_on_a_route_are_kept_only_briefly_unless_the_deploy_api_confirms_them_so_a_released_name_cannot_come_back()
    {
        var first = new Rig();
        await first.Deployments.StartAsync(Rig.Request(A, "shop"), default);
        await first.Deployments.SetCustomHostnamesAsync(A, ["shop.example.com"], default);

        // The Deploy API released the name while the Runtime Manager was down (its empty list never arrived); a new process adopts what the route carries ...
        var second = new Rig(docker: first.Docker, caddy: first.CaddyAdmin);
        await second.Reconciler.ReconcileAsync(default);
        Assert.Equal(["shop.awid.tech", "shop.example.com"], HostsOf(second.CaddyAdmin.Route(A)));

        // ... for the adoption grace only: nobody confirms it, so it leaves the route, and a later reconcile never brings it back.
        second.Time.Advance(new RuntimeOptions().CustomHostnameAdoptionGrace + TimeSpan.FromSeconds(1));
        await second.Reconciler.ReconcileAsync(default);
        Assert.Equal(["shop.awid.tech"], HostsOf(second.CaddyAdmin.Route(A)));
        await second.Reconciler.ReconcileAsync(default);
        Assert.Equal(["shop.awid.tech"], HostsOf(second.CaddyAdmin.Route(A)));
        Assert.False(second.Caddy.AdoptCustomHostnames(A, ["shop.example.com"]));   // an ended lease is a decision, not "unknown"
    }

    [Fact]
    public async Task Confirming_an_unchanged_list_renews_the_lease_without_reconfiguring_caddy()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(A, "shop"), default);
        await rig.Deployments.SetCustomHostnamesAsync(A, ["shop.example.com"], default);
        var writes = rig.CaddyAdmin.Log.Count(l => l.StartsWith("PATCH", StringComparison.Ordinal) || l.StartsWith("PUT", StringComparison.Ordinal));

        Assert.True(await rig.Deployments.SetCustomHostnamesAsync(A, ["shop.example.com"], default));
        Assert.Equal(writes, rig.CaddyAdmin.Log.Count(l => l.StartsWith("PATCH", StringComparison.Ordinal) || l.StartsWith("PUT", StringComparison.Ordinal)));

        Assert.True(await rig.Deployments.SetCustomHostnamesAsync(A, ["shop.example.com", "www.example.com"], default));   // a change is written
        Assert.True(rig.CaddyAdmin.Log.Count(l => l.StartsWith("PATCH", StringComparison.Ordinal) || l.StartsWith("PUT", StringComparison.Ordinal)) > writes);
    }

    [Fact]
    public async Task The_reconciler_repairs_a_route_that_lost_its_custom_names()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(A, "shop"), default);
        await rig.Deployments.SetCustomHostnamesAsync(A, ["shop.example.com"], default);

        // Caddy restarted with only the Caddyfile, then the route came back without the custom name (as an older Runtime would have written it).
        var route = rig.CaddyAdmin.Route(A)!;
        rig.CaddyAdmin.Restart();
        route["match"] = new JsonArray(new JsonObject { ["host"] = new JsonArray("shop.awid.tech") });
        rig.CaddyAdmin.AddRaw(route);

        var report = await rig.Reconciler.ReconcileAsync(default);
        Assert.Contains(A, report.RoutesUpserted);
        Assert.Equal(["shop.awid.tech", "shop.example.com"], HostsOf(rig.CaddyAdmin.Route(A)));
    }

    // ---- the certificate check ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Nothing_listening_is_unreachable_never_ready()
    {
        var port = FreePort();
        var result = await CertificateProbe.ProbeAsync("shop.example.com", $"127.0.0.1:{port}", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5), default);
        Assert.Equal("unreachable", result.Status);
    }

    [Fact]
    public async Task A_listener_that_refuses_the_handshake_means_the_certificate_is_still_pending()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        // Reset the connection only after the client's hello has arrived: that way the connect has certainly completed and it is the HANDSHAKE that is refused. Resetting right
        // after the accept races the client's connect on Linux, which then (correctly) reports the listener as unreachable.
        var server = Task.Run(async () => { using var c = await listener.AcceptTcpClientAsync(); await c.GetStream().ReadAsync(new byte[1]); c.Client.LingerState = new LingerOption(true, 0); });
        var result = await CertificateProbe.ProbeAsync("shop.example.com", $"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5), default);
        await server;
        Assert.Equal("pending", result.Status);
    }

    [Fact]
    public async Task An_untrusted_or_mismatched_certificate_is_invalid_never_issued()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=shop.example.com", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("shop.example.com"); request.CertificateExtensions.Add(san.Build());
        using var selfSigned = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(60));
        using var exportable = X509CertificateLoader.LoadPkcs12(selfSigned.Export(X509ContentType.Pfx), null);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var c = await listener.AcceptTcpClientAsync();
            using var ssl = new SslStream(c.GetStream());
            try { await ssl.AuthenticateAsServerAsync(exportable); } catch (Exception) { }
        });
        var result = await CertificateProbe.ProbeAsync("shop.example.com", $"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(10), default);
        await server;
        Assert.Equal("invalid", result.Status);
        Assert.Contains("not trusted", result.Detail);
    }

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}
