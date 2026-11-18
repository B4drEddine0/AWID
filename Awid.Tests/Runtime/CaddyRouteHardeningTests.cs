using System.Text.Json;
using System.Text.Json.Nodes;
using Awid.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Runtime;

/// <summary>
/// M8 (the body limit on generated routes), M4 (hostname registration under concurrency) and L2 (network audit), against the in-memory
/// Caddy and Docker. The same client calls are checked against a REAL Caddy by <c>CaddyAdminIntegrationTests</c> when one is reachable.
/// </summary>
public sealed class CaddyRouteHardeningTests
{
    private static CaddyClient NewClient(FakeCaddy caddy, Action<RuntimeOptions>? configure = null, KeyedLocks? locks = null)
    {
        var options = new RuntimeOptions();
        configure?.Invoke(options);
        return new CaddyClient(new HandlerFactory(caddy), new FakeGate(), Options.Create(options), locks ?? new KeyedLocks(), NullLogger<CaddyClient>.Instance);
    }

    // ---- M8: the request body limit -----------------------------------------------------------------------------------------------

    [Fact]
    public void A_generated_route_limits_the_request_body_before_it_proxies()
    {
        var route = JsonSerializer.SerializeToNode(NewClient(new FakeCaddy()).BuildRoute(Rig.A, "my-app", "172.31.2.5", 8080))!.AsObject();
        var handlers = route["handle"]!.AsArray();

        Assert.Equal("request_body", (string?)handlers[0]!["handler"]);
        Assert.Equal(64L * 1024 * 1024, (long?)handlers[0]!["max_size"]);       // the same 64 MB as the Caddyfile's site block
        Assert.Equal("reverse_proxy", (string?)handlers[1]!["handler"]);         // the limit is applied before the request is proxied
        Assert.Equal(2, handlers.Count);
    }

    [Fact]
    public void The_body_limit_follows_the_configured_value()
    {
        var route = JsonSerializer.SerializeToNode(NewClient(new FakeCaddy(), o => o.MaxRequestBodyBytes = 1_048_576).BuildRoute(Rig.A, "my-app", "172.31.2.5", 8080))!.AsObject();
        Assert.Equal(1_048_576L, (long?)route["handle"]![0]!["max_size"]);
    }

    [Fact]
    public async Task The_route_that_is_stored_has_the_body_limit_and_survives_a_replace()
    {
        var caddy = new FakeCaddy();
        var client = NewClient(caddy);

        await client.UpsertRouteAsync(Rig.A, "my-app", "172.31.2.5", 8080, default);
        await client.UpsertRouteAsync(Rig.A, "my-app", "172.31.2.6", 8080, default);   // a restart gives a new address

        var routes = caddy.Routes.Where(r => r["@id"] is not null).ToList();
        var route = Assert.Single(routes);
        Assert.Equal(64L * 1024 * 1024, (long?)route["handle"]![0]!["max_size"]);
        Assert.Equal("172.31.2.6:8080", (string?)route["handle"]![1]!["upstreams"]![0]!["dial"]);
    }

    // ---- listing what Caddy holds (used by the reconciler) ----------------------------------------------------------------------------

    [Fact]
    public async Task The_managed_route_listing_parses_host_upstream_and_limit_and_ignores_everything_else()
    {
        var caddy = new FakeCaddy();
        var client = NewClient(caddy);
        await client.UpsertRouteAsync(Rig.A, "my-app", "172.31.2.5", 8080, default);
        caddy.AddRaw(JsonNode.Parse("""{"@id":"some-other-id","match":[{"host":["x.awid.tech"]}],"handle":[]}""")!.AsObject());
        caddy.AddRaw(JsonNode.Parse("""{"@id":"deploy-not-a-valid-id","match":[{"host":["y.awid.tech"]}],"handle":[]}""")!.AsObject());

        var routes = await client.ListManagedRoutesAsync(default);

        var route = Assert.Single(routes);   // the Caddyfile's own route and the two foreign ids are ignored
        Assert.Equal(new CaddyClient.RouteInfo(Rig.A, "my-app.awid.tech", "172.31.2.5:8080", 64L * 1024 * 1024), route);
    }

    [Fact]
    public async Task An_empty_or_missing_route_list_is_an_empty_listing()
    {
        var caddy = new FakeCaddy();
        caddy.Restart();
        Assert.Empty(await NewClient(caddy).ListManagedRoutesAsync(default));
        caddy.Server = "nope";   // the client asks for a server that does not exist: Caddy answers 400/404 in the fake, never a crash
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => NewClient(caddy).ListManagedRoutesAsync(default));
    }

    // ---- M4: hostnames under concurrency --------------------------------------------------------------------------------------------

    [Fact]
    public async Task Parallel_upserts_of_the_same_hostname_by_different_deployments_register_it_for_exactly_one()
    {
        var caddy = new FakeCaddy { ListLatency = TimeSpan.FromMilliseconds(60) };
        var client = NewClient(caddy);
        var ids = new[] { Rig.A, Rig.B, Rig.C, new string('d', 32), new string('e', 32) };

        var results = await Task.WhenAll(ids.Select(async (id, i) =>
        {
            try { await client.UpsertRouteAsync(id, "shop", $"172.31.{i + 2}.5", 8080, default); return (Exception?)null; }
            catch (Exception ex) { return ex; }
        }));

        Assert.Single(results, r => r is null);
        Assert.Equal(4, results.Count(r => r is CaddyClient.HostnameInUseException));
        Assert.Single(caddy.HostsOf("shop.awid.tech"));
    }

    [Fact]
    public async Task Parallel_upserts_of_different_hostnames_all_succeed_and_do_not_wait_for_each_other_more_than_necessary()
    {
        var caddy = new FakeCaddy { ListLatency = TimeSpan.FromMilliseconds(80) };
        var client = NewClient(caddy);
        var ids = new[] { Rig.A, Rig.B, Rig.C };

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(ids.Select((id, i) => client.UpsertRouteAsync(id, $"app-{i}", $"172.31.{i + 2}.5", 8080, default)));
        watch.Stop();

        Assert.Equal(3, caddy.Routes.Count(r => r["@id"] is not null));
        Assert.True(watch.ElapsedMilliseconds < 3 * 80 + 400, $"different hostnames must not be serialised behind one lock ({watch.ElapsedMilliseconds} ms)");
    }

    [Fact]
    public async Task The_same_deployment_may_update_its_own_route_concurrently_without_a_conflict_with_itself()
    {
        var caddy = new FakeCaddy { ListLatency = TimeSpan.FromMilliseconds(30) };
        var client = NewClient(caddy);
        await client.UpsertRouteAsync(Rig.A, "my-app", "172.31.2.5", 8080, default);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(i => client.UpsertRouteAsync(Rig.A, "my-app", $"172.31.2.{10 + i}", 8080, default)));

        Assert.Single(caddy.Routes.Where(r => r["@id"] is not null));
    }

    // ---- L2: the network audit ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_tenant_network_outside_the_tenant_pool_is_refused_even_when_every_option_is_right()
    {
        var rig = new Rig();
        rig.Docker.AddTenantNetwork(Rig.A, n => n.Subnets = ["10.5.0.0/24"]);

        var ex = await Assert.ThrowsAsync<NetworkConfigurationException>(() => rig.Networks.EnsureNetworkAsync(Rig.A, default));

        Assert.Contains(ex.Problems, p => p.Contains("outside the tenant address pool"));
    }

    [Theory]
    [InlineData("172.30.0.0/24")]   // awid-infra's own range
    [InlineData("172.17.0.0/16")]   // docker0 default
    [InlineData("172.31.0.0/15")]   // wider than the pool
    public async Task Subnets_that_overlap_other_ranges_or_exceed_the_pool_are_refused(string subnet)
    {
        var rig = new Rig();
        rig.Docker.AddTenantNetwork(Rig.A, n => n.Subnets = [subnet]);
        await Assert.ThrowsAsync<NetworkConfigurationException>(() => rig.Networks.EnsureNetworkAsync(Rig.A, default));
    }

    [Fact]
    public async Task Two_ipv4_subnets_or_none_are_refused()
    {
        var rig = new Rig();
        rig.Docker.AddTenantNetwork(Rig.A, n => n.Subnets = ["172.31.2.0/24", "172.31.3.0/24"]);
        var two = await Assert.ThrowsAsync<NetworkConfigurationException>(() => rig.Networks.EnsureNetworkAsync(Rig.A, default));
        Assert.Contains(two.Problems, p => p.Contains("exactly one IPv4 subnet"));

        var rig2 = new Rig();
        rig2.Docker.AddTenantNetwork(Rig.B, n => n.Subnets = []);
        await Assert.ThrowsAsync<NetworkConfigurationException>(() => rig2.Networks.EnsureNetworkAsync(Rig.B, default));
    }

    [Fact]
    public async Task The_audit_flags_any_container_other_than_the_tenant_and_caddy()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);
        rig.Docker.AddContainer(ContainerManager.ContainerName(Rig.A), running: true);
        var network = rig.Docker.Networks[NetworkManager.NetworkName(Rig.A)];
        network.Endpoints[ContainerManager.ContainerName(Rig.A)] = "172.31.2.2";
        network.Endpoints[Rig.CaddyName] = "172.31.2.3";

        var clean = rig.Networks.AuditProblems((await rig.Networks.FindAsync(Rig.A, default))!, Rig.A);
        Assert.Empty(clean);

        rig.Docker.AddContainer("stranger", running: true);
        network.Endpoints["stranger"] = "172.31.2.9";
        var dirty = rig.Networks.AuditProblems((await rig.Networks.FindAsync(Rig.A, default))!, Rig.A);
        Assert.Contains(dirty, p => p.Contains("stranger"));
    }

    [Fact]
    public async Task Concurrent_ensure_calls_for_the_same_deployment_create_the_network_once()
    {
        var rig = new Rig();
        rig.Docker.Latency = TimeSpan.FromMilliseconds(20);

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => rig.Networks.EnsureNetworkAsync(Rig.A, default)));

        Assert.Single(results, r => r.Created);
        Assert.Single(rig.Docker.Calls.Where(c => c == $"Networks.Create {NetworkManager.NetworkName(Rig.A)}"));
    }
}
