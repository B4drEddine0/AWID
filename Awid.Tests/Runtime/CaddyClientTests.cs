using System.Net;
using System.Text;
using System.Text.Json;
using Awid.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Runtime;

/// <summary>
/// The Caddy admin API client: addressing, payload, and the rules that keep a tenant route from taking over an AWID
/// endpoint, another tenant's hostname, or an address outside the tenant pool. (Caddy's real handling of these requests is
/// confirmed against the pinned Caddy image in Stage 2.)
/// </summary>
public sealed class CaddyClientTests
{
    private sealed record Seen(HttpMethod Method, string Path, string Body);

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage>? respond = null) : HttpMessageHandler
    {
        public List<Seen> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(new Seen(request.Method, request.RequestUri!.AbsolutePath, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return respond?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("null") };
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static CaddyClient Client(RecordingHandler handler, Action<RuntimeOptions>? configure = null)
    {
        var options = new RuntimeOptions();
        configure?.Invoke(options);
        return new CaddyClient(new Factory(handler), new FakeGate(), Options.Create(options), new KeyedLocks(), NullLogger<CaddyClient>.Instance);
    }

    private static string RoutePath(string id) => $"/id/deploy-{id}";
    private const string InsertPath = "/config/apps/http/servers/deploy/routes/0";
    private const string ListPath = "/config/apps/http/servers/deploy/routes";

    /// <summary>List returns "null" (no routes); PATCH of an unknown @id answers 404, as Caddy does.</summary>
    private static HttpResponseMessage NewRoute(HttpRequestMessage r) =>
        r.Method == HttpMethod.Patch ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("null") };

    // ---- the route document ---------------------------------------------------------------------------------------------------

    [Fact]
    public void A_route_matches_one_exact_host_and_proxies_to_exactly_one_tenant_upstream()
    {
        var client = Client(new RecordingHandler());
        var json = JsonSerializer.Serialize(client.BuildRoute(Rig.A, "my-app", "172.31.2.5", 8080));
        using var doc = JsonDocument.Parse(json);
        var route = doc.RootElement;

        Assert.Equal($"deploy-{Rig.A}", route.GetProperty("@id").GetString());
        var hosts = route.GetProperty("match")[0].GetProperty("host");
        Assert.Equal(1, hosts.GetArrayLength());
        Assert.Equal("my-app.awid.tech", hosts[0].GetString());
        Assert.DoesNotContain("*", hosts[0].GetString()!);                          // never a wildcard
        var handlers = route.GetProperty("handle");
        var handler = handlers.EnumerateArray().Single(h => h.GetProperty("handler").GetString() == "reverse_proxy");
        Assert.Equal("reverse_proxy", handler.GetProperty("handler").GetString());
        Assert.Equal("172.31.2.5:8080", handler.GetProperty("upstreams")[0].GetProperty("dial").GetString());
        Assert.Equal(1, handler.GetProperty("upstreams").GetArrayLength());
        Assert.True(route.GetProperty("terminal").GetBoolean());
    }

    [Theory]
    [InlineData("deploy")]       // deploy.<domain> is the Deploy API
    [InlineData("admin")]
    [InlineData("api")]
    [InlineData("www")]
    [InlineData("metrics")]
    public async Task A_tenant_cannot_register_the_hostname_of_an_awid_endpoint(string name)
    {
        var handler = new RecordingHandler();
        await Assert.ThrowsAsync<ArgumentException>(() => Client(handler).UpsertRouteAsync(Rig.A, name, "172.31.2.5", 8080, default));
        Assert.Empty(handler.Requests);   // refused before anything reached Caddy
    }

    [Theory]
    [InlineData("*")]
    [InlineData("a.b")]
    [InlineData("a b")]
    [InlineData("UPPER")]
    [InlineData("")]
    public async Task Hostnames_with_wildcards_dots_spaces_or_capitals_are_refused(string name)
    {
        var handler = new RecordingHandler();
        await Assert.ThrowsAsync<ArgumentException>(() => Client(handler).UpsertRouteAsync(Rig.A, name, "172.31.2.5", 8080, default));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("172.30.0.2")]      // awid-infra: Caddy, PostgreSQL, the Deploy API
    [InlineData("172.30.0.3")]
    [InlineData("172.17.0.2")]      // docker0
    [InlineData("10.0.0.4")]        // the VNet
    [InlineData("127.0.0.1")]       // the host
    [InlineData("169.254.169.254")] // IMDS
    [InlineData("8.8.8.8")]
    public async Task A_route_can_only_point_inside_the_tenant_address_pool(string upstream)
    {
        var handler = new RecordingHandler();
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Client(handler).UpsertRouteAsync(Rig.A, "my-app", upstream, 8080, default));
        Assert.Contains("tenant address pool", ex.Message);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("not an address")]
    [InlineData("")]
    public async Task An_upstream_that_is_not_an_ipv4_address_is_refused(string upstream)
    {
        var handler = new RecordingHandler();
        await Assert.ThrowsAsync<ArgumentException>(() => Client(handler).UpsertRouteAsync(Rig.A, "my-app", upstream, 8080, default));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public async Task Ports_outside_the_valid_range_are_refused(int port)
    {
        var handler = new RecordingHandler();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Client(handler).UpsertRouteAsync(Rig.A, "my-app", "172.31.2.5", port, default));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task An_invalid_deployment_id_is_refused()
    {
        var handler = new RecordingHandler();
        await Assert.ThrowsAsync<ArgumentException>(() => Client(handler).UpsertRouteAsync("../../config", "my-app", "172.31.2.5", 8080, default));
        await Assert.ThrowsAsync<ArgumentException>(() => Client(handler).RemoveRouteAsync("../../config", default));
        Assert.Empty(handler.Requests);
    }

    // ---- addressing ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_new_route_is_checked_for_hostname_conflicts_then_inserted_first_in_the_named_server()
    {
        var handler = new RecordingHandler(NewRoute);
        await Client(handler).UpsertRouteAsync(Rig.A, "my-app", "172.31.2.5", 8080, default);

        Assert.Equal([(HttpMethod.Get, ListPath), (HttpMethod.Patch, RoutePath(Rig.A)), (HttpMethod.Put, InsertPath)], handler.Requests.Select(r => (r.Method, r.Path)).ToList());
    }

    [Fact]
    public async Task An_existing_route_is_replaced_in_place_by_its_id_without_an_insert()
    {
        var handler = new RecordingHandler();   // PATCH answers 200
        await Client(handler).UpsertRouteAsync(Rig.A, "my-app", "172.31.2.5", 8080, default);

        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Put);
        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Patch && r.Path == RoutePath(Rig.A));
    }

    [Fact]
    public async Task The_server_name_comes_from_the_options_so_the_caddyfile_and_the_client_agree()
    {
        var handler = new RecordingHandler(NewRoute);
        await Client(handler, o => o.CaddyServerName = "srv0").UpsertRouteAsync(Rig.A, "my-app", "172.31.2.5", 8080, default);

        Assert.Contains(handler.Requests, r => r.Path == "/config/apps/http/servers/srv0/routes/0");
        Assert.Equal("deploy", new RuntimeOptions().CaddyServerName);
    }

    [Fact]
    public async Task A_failed_replace_or_insert_is_reported()
    {
        var replaceFails = new RecordingHandler(r => r.Method == HttpMethod.Patch ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("null") });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Client(replaceFails).UpsertRouteAsync(Rig.A, "my-app", "172.31.2.5", 8080, default));

        var insertFails = new RecordingHandler(r => r.Method == HttpMethod.Patch ? new HttpResponseMessage(HttpStatusCode.NotFound) : r.Method == HttpMethod.Put ? new HttpResponseMessage(HttpStatusCode.BadRequest) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("null") });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Client(insertFails).UpsertRouteAsync(Rig.A, "my-app", "172.31.2.5", 8080, default));
    }

    // ---- G9: one tenant must not take over another tenant's (or the platform's) hostname ----------------------------------------

    private static HttpResponseMessage WithRoutes(string routesJson, HttpRequestMessage r) =>
        r.Method == HttpMethod.Get ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(routesJson, Encoding.UTF8, "application/json") } : NewRoute(r);

    [Fact]
    public async Task A_hostname_already_served_by_another_deployment_is_refused_so_it_cannot_be_taken_over()
    {
        var existing = $$"""[{"@id":"deploy-{{Rig.B}}","match":[{"host":["my-app.awid.tech"]}],"handle":[]}]""";
        var handler = new RecordingHandler(r => WithRoutes(existing, r));

        var ex = await Assert.ThrowsAsync<CaddyClient.HostnameInUseException>(() => Client(handler).UpsertRouteAsync(Rig.A, "my-app", "172.31.2.5", 8080, default));

        Assert.Contains($"deploy-{Rig.B}", ex.Message);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Put || r.Method == HttpMethod.Patch);   // nothing was written
    }

    [Fact]
    public async Task The_hostname_check_is_case_insensitive_and_also_covers_routes_without_an_id()
    {
        var existing = """[{"match":[{"host":["MY-APP.AWID.TECH"]}],"handle":[]}]""";
        var handler = new RecordingHandler(r => WithRoutes(existing, r));
        await Assert.ThrowsAsync<CaddyClient.HostnameInUseException>(() => Client(handler).UpsertRouteAsync(Rig.A, "my-app", "172.31.2.5", 8080, default));
    }

    [Fact]
    public async Task A_deployment_may_update_its_own_route_and_other_hostnames_do_not_conflict()
    {
        var existing = $$"""
            [{"match":[{"host":["awid.tech","*.awid.tech"]},{"path":["/x"]}],"handle":[]},
             {"@id":"deploy-{{Rig.A}}","match":[{"host":["my-app.awid.tech"]}]},
             {"@id":"deploy-{{Rig.B}}","match":[{"host":["other.awid.tech"]}]}]
            """;
        var handler = new RecordingHandler(r => WithRoutes(existing, r));

        await Client(handler).UpsertRouteAsync(Rig.A, "my-app", "172.31.2.5", 8080, default);   // no exception

        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task Each_tenants_route_points_only_at_its_own_container()
    {
        var handlerA = new RecordingHandler(NewRoute);
        var handlerB = new RecordingHandler(NewRoute);
        await Client(handlerA).UpsertRouteAsync(Rig.A, "app-a", "172.31.2.5", 8080, default);
        await Client(handlerB).UpsertRouteAsync(Rig.B, "app-b", "172.31.3.7", 3000, default);

        var bodyA = handlerA.Requests.Single(r => r.Method == HttpMethod.Put).Body;
        var bodyB = handlerB.Requests.Single(r => r.Method == HttpMethod.Put).Body;
        Assert.Contains("172.31.2.5:8080", bodyA);
        Assert.DoesNotContain("172.31.3.7", bodyA);
        Assert.Contains("172.31.3.7:3000", bodyB);
        Assert.DoesNotContain("172.31.2.5", bodyB);
        Assert.DoesNotContain("app-b", bodyA);
        Assert.DoesNotContain("app-a", bodyB);
    }

    [Fact]
    public async Task A_route_list_that_cannot_be_read_stops_the_upsert_instead_of_adding_a_route_unchecked()
    {
        var handler = new RecordingHandler(r => r.Method == HttpMethod.Get ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : NewRoute(r));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Client(handler).UpsertRouteAsync(Rig.A, "my-app", "172.31.2.5", 8080, default));
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Put);
    }

    // ---- removal --------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Removal_deletes_the_route_by_id()
    {
        var handler = new RecordingHandler();
        await Client(handler).RemoveRouteAsync(Rig.A, default);
        var request = Assert.Single(handler.Requests);
        Assert.Equal((HttpMethod.Delete, RoutePath(Rig.A)), (request.Method, request.Path));
    }

    [Fact]
    public async Task Removing_a_route_that_does_not_exist_is_a_no_op()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        await Client(handler).RemoveRouteAsync(Rig.A, default);   // no exception
    }

    [Fact]
    public async Task A_route_that_cannot_be_removed_is_reported_because_its_address_will_be_reused()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Client(handler).RemoveRouteAsync(Rig.A, default));
    }
}
