using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Awid.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Runtime;

/// <summary>Runs only when a real Caddy's admin API is reachable: set AWID_TEST_CADDY_ADMIN to host:port (the isolated test container starts one).</summary>
public sealed class CaddyFactAttribute : FactAttribute
{
    public static string? Endpoint => Environment.GetEnvironmentVariable("AWID_TEST_CADDY_ADMIN") is { Length: > 0 } e ? e : null;

    public CaddyFactAttribute()
    {
        if (Endpoint is null) Skip = "set AWID_TEST_CADDY_ADMIN=host:port of a real Caddy (the repo Caddyfile, admin on TCP) to run these.";
    }
}

/// <summary>
/// INTEGRATION: the real <see cref="CaddyClient"/> against a REAL Caddy (the pinned image, the repository's Caddyfile adapted for the
/// test), over real HTTP. This is what the in-memory <see cref="FakeCaddy"/> only models. It shows that Caddy accepts the generated route
/// including the request_body handler, orders it first, honours replace/remove by @id, and that the hostname lock holds against the real thing.
/// Each test uses its own deployment ids and hostnames and removes its routes.
/// </summary>
public sealed class CaddyAdminIntegrationTests
{
    private static CaddyClient NewClient(Action<RuntimeOptions>? configure = null, KeyedLocks? locks = null)
    {
        var parts = CaddyFactAttribute.Endpoint!.Split(':');
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(parts[0], int.Parse(parts[1]), ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
        };
        var options = new RuntimeOptions();
        configure?.Invoke(options);
        return new CaddyClient(new HandlerFactory(handler), new FakeGate(), Options.Create(options), locks ?? new KeyedLocks(), NullLogger<CaddyClient>.Instance);
    }

    private static async Task<JsonElement> RoutesAsync()
    {
        using var http = new HttpClient(new SocketsHttpHandler { ConnectCallback = async (_, ct) =>
        {
            var parts = CaddyFactAttribute.Endpoint!.Split(':');
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(parts[0], int.Parse(parts[1]), ct);
            return new NetworkStream(socket, ownsSocket: true);
        } });
        var text = await http.GetStringAsync("http://localhost/config/apps/http/servers/deploy/routes");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    [CaddyFact]
    public async Task A_new_route_is_accepted_by_caddy_inserted_first_and_carries_the_body_limit()
    {
        var client = NewClient();
        var id = NewId();
        try
        {
            await client.UpsertRouteAsync(id, "integ-a", "172.31.2.5", 8080, default);   // Caddy validated and accepted the JSON, request_body included

            var routes = await RoutesAsync();
            var first = routes[0];
            Assert.Equal($"deploy-{id}", first.GetProperty("@id").GetString());
            Assert.Equal("integ-a.awid.tech", first.GetProperty("match")[0].GetProperty("host")[0].GetString());
            var handlers = first.GetProperty("handle");
            Assert.Equal("request_body", handlers[0].GetProperty("handler").GetString());
            Assert.Equal(64L * 1024 * 1024, handlers[0].GetProperty("max_size").GetInt64());
            Assert.Equal("172.31.2.5:8080", handlers[1].GetProperty("upstreams")[0].GetProperty("dial").GetString());
            Assert.Contains(routes.EnumerateArray(), r => !r.TryGetProperty("@id", out _));   // the Caddyfile's own route is still there, after ours
        }
        finally { await client.RemoveRouteAsync(id, default); }
    }

    [CaddyFact]
    public async Task Replacing_a_route_keeps_exactly_one_and_removing_it_twice_is_harmless()
    {
        var client = NewClient();
        var id = NewId();
        try
        {
            await client.UpsertRouteAsync(id, "integ-b", "172.31.2.5", 8080, default);
            await client.UpsertRouteAsync(id, "integ-b", "172.31.2.6", 8080, default);

            var mine = (await RoutesAsync()).EnumerateArray().Where(r => r.TryGetProperty("@id", out var i) && i.GetString() == $"deploy-{id}").ToList();
            var route = Assert.Single(mine);
            Assert.Equal("172.31.2.6:8080", route.GetProperty("handle")[1].GetProperty("upstreams")[0].GetProperty("dial").GetString());
        }
        finally { await client.RemoveRouteAsync(id, default); }

        await client.RemoveRouteAsync(id, default);   // already gone: Caddy answers 404, the client treats that as done
        Assert.DoesNotContain((await RoutesAsync()).EnumerateArray(), r => r.TryGetProperty("@id", out var i) && i.GetString() == $"deploy-{id}");
    }

    [CaddyFact]
    public async Task A_second_deployment_cannot_take_over_a_hostname_even_against_a_real_caddy()
    {
        var client = NewClient();
        var (first, second) = (NewId(), NewId());
        try
        {
            await client.UpsertRouteAsync(first, "integ-c", "172.31.2.5", 8080, default);

            await Assert.ThrowsAsync<CaddyClient.HostnameInUseException>(() => client.UpsertRouteAsync(second, "integ-c", "172.31.3.5", 8080, default));

            Assert.Equal(1, (await RoutesAsync()).EnumerateArray().Count(r => r.TryGetProperty("match", out var m) && m.ToString().Contains("integ-c.awid.tech")));
        }
        finally { await client.RemoveRouteAsync(first, default); await client.RemoveRouteAsync(second, default); }
    }

    [CaddyFact]
    public async Task Concurrent_registrations_of_one_hostname_leave_exactly_one_route_in_a_real_caddy()
    {
        var client = NewClient();   // one client, one lock table: the Runtime Manager's situation
        var ids = Enumerable.Range(0, 6).Select(_ => NewId()).ToList();
        try
        {
            var results = await Task.WhenAll(ids.Select(async (id, i) =>
            {
                try { await client.UpsertRouteAsync(id, "integ-d", $"172.31.{i + 2}.5", 8080, default); return (Exception?)null; }
                catch (Exception ex) { return ex; }
            }));

            Assert.Single(results, r => r is null);
            Assert.Equal(5, results.Count(r => r is CaddyClient.HostnameInUseException));
            Assert.Equal(1, (await RoutesAsync()).EnumerateArray().Count(r => r.TryGetProperty("match", out var m) && m.ToString().Contains("integ-d.awid.tech")));
        }
        finally { foreach (var id in ids) await client.RemoveRouteAsync(id, default); }
    }

    [CaddyFact]
    public async Task The_managed_route_listing_matches_what_was_written_and_ignores_the_caddyfiles_own_route()
    {
        var client = NewClient();
        var id = NewId();
        try
        {
            await client.UpsertRouteAsync(id, "integ-e", "172.31.2.7", 3000, default);

            var listed = (await client.ListManagedRoutesAsync(default)).Single(r => r.DeploymentId == id);

            Assert.Equal(new CaddyClient.RouteInfo(id, "integ-e.awid.tech", "172.31.2.7:3000", 64L * 1024 * 1024), listed);
        }
        finally { await client.RemoveRouteAsync(id, default); }
    }

    [CaddyFact]
    public async Task A_route_for_a_reserved_name_or_an_upstream_outside_the_pool_never_reaches_caddy()
    {
        var client = NewClient();
        var before = (await RoutesAsync()).GetArrayLength();

        await Assert.ThrowsAsync<ArgumentException>(() => client.UpsertRouteAsync(NewId(), "deploy", "172.31.2.5", 8080, default));
        await Assert.ThrowsAsync<ArgumentException>(() => client.UpsertRouteAsync(NewId(), "integ-f", "172.30.0.2", 8080, default));

        Assert.Equal(before, (await RoutesAsync()).GetArrayLength());
    }
}
