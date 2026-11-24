using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Awid.Runtime;

/// <summary>
/// Thin client for the Caddy admin API, communicating via the Unix socket at <c>/run/caddy/admin.sock</c>. Manages dynamic
/// per-deployment HTTP routes. Only a validated hostname (a non-reserved deployment name under the public domain) and an
/// upstream inside the tenant address pool are ever written into a route, so a route can neither shadow an AWID endpoint
/// (deploy.&lt;domain&gt;, the health probe) nor point at awid-infra or a host address.
///
/// ADDRESSING (Caddy admin API, to be confirmed against the pinned Caddy in Stage 2): routes carry an <c>@id</c> and are
/// addressed as <c>/id/&lt;id&gt;</c>. An existing route is replaced with PATCH; a new one is inserted at index 0 of the named
/// server's route list with PUT, so it is evaluated before the Caddyfile's wildcard catch-all. The server name is pinned in the
/// Caddyfile (<c>servers :443 { name deploy }</c>); a Caddyfile otherwise names its server <c>srv0</c>.
/// </summary>
public sealed class CaddyClient(IHttpClientFactory httpClientFactory, IFirewallGate gate, IOptions<RuntimeOptions> options, KeyedLocks locks, ILogger<CaddyClient> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string RouteId(string deploymentId) => $"deploy-{deploymentId}";

    /// <summary>The route document for a deployment. Public so the exact payload can be asserted.</summary>
    public object BuildRoute(string deploymentId, string deploymentName, string containerIp, int port)
    {
        TenantNaming.RequireDeploymentId(deploymentId);
        if (TenantNaming.DeploymentNameProblem(deploymentName) is { } problem) throw new ArgumentException(problem, nameof(deploymentName));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (!IPAddress.TryParse(containerIp, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new ArgumentException("Upstream must be an IPv4 address.", nameof(containerIp));
        if (!IPNetwork.Parse(options.Value.TenantAddressPool).Contains(ip))
            throw new ArgumentException($"Upstream {containerIp} is outside the tenant address pool {options.Value.TenantAddressPool}.", nameof(containerIp));

        var hostname = $"{deploymentName}.{options.Value.PublicDomain}";

        // A dictionary, not an anonymous type: the key must be the literal "@id" (a C# identifier cannot contain '@', so an
        // anonymous property named @id would serialise as "id", which Caddy would ignore and /id/<id> would never find).
        return new Dictionary<string, object>
        {
            ["@id"] = RouteId(deploymentId),
            ["match"] = new[] { new { host = new[] { hostname } } },   // one exact host, never a wildcard
            ["handle"] = new object[]
            {
                // The Caddyfile's request_body limit lives inside its site block, which a route inserted ahead of that block never
                // reaches; without this handler a tenant route would accept bodies of any size.
                new Dictionary<string, object> { ["handler"] = "request_body", ["max_size"] = options.Value.MaxRequestBodyBytes },
                new
                {
                    handler = "reverse_proxy",
                    upstreams = new[] { new { dial = $"{containerIp}:{port}" } },
                    headers = new { request = new { set = new Dictionary<string, string[]> { ["X-Forwarded-Host"] = [hostname] } } },
                },
            },
            ["terminal"] = true,
        };
    }

    /// <summary>
    /// The hostname is already served by a route of ANOTHER deployment. Routes are inserted first, so a second route for the
    /// same host would silently take that host over from its owner; it is refused instead.
    /// </summary>
    public sealed class HostnameInUseException(string hostname, string otherRoute)
        : InvalidOperationException($"Hostname '{hostname}' is already served by route '{otherRoute}'.");

    /// <summary>Adds or replaces the Caddy route that proxies <c>{deploymentName}.{domain}</c> to the container.</summary>
    public async Task UpsertRouteAsync(string deploymentId, string deploymentName, string containerIp, int port, CancellationToken ct)
    {
        var route = BuildRoute(deploymentId, deploymentName, containerIp, port);
        var routeId = RouteId(deploymentId);
        var hostname = $"{deploymentName}.{options.Value.PublicDomain}";
        var client = httpClientFactory.CreateClient("caddy-admin");

        // Check and write are ONE critical section per hostname: two deployments cannot both pass the check and then both insert,
        // which would let the later insert (they go in first) take the hostname over from the earlier one.
        using var hostLock = await locks.LockAsync(KeyedLocks.HostKey(hostname), ct);

        await EnsureHostnameFreeAsync(client, hostname, routeId, ct);

        // EXPOSURE POINT: a route is what publishes the tenant. The CURRENT verdict is read here, immediately before the write (the image pull
        // and the container start that came before can take minutes, longer than a verdict stays valid), so every caller fails closed by
        // construction. Removing a route is never gated.
        var verdict = await gate.CheckAsync(ct);
        if (!verdict.Ok) throw new FirewallNotVerifiedException(verdict.Reason);

        // Replace if it exists ...
        var replace = await client.PatchAsJsonAsync($"http://localhost/id/{Uri.EscapeDataString(routeId)}", route, JsonOptions, ct);
        if (!replace.IsSuccessStatusCode && replace.StatusCode != HttpStatusCode.NotFound)
            throw new InvalidOperationException($"Caddy route replace failed for {deploymentName} ({replace.StatusCode}): {await replace.Content.ReadAsStringAsync(ct)}");

        // ... otherwise insert it first, ahead of the Caddyfile's catch-all.
        if (replace.StatusCode == HttpStatusCode.NotFound)
        {
            var server = Uri.EscapeDataString(options.Value.CaddyServerName);
            var insert = await client.PutAsJsonAsync($"http://localhost/config/apps/http/servers/{server}/routes/0", route, JsonOptions, ct);
            if (!insert.IsSuccessStatusCode)
                throw new InvalidOperationException($"Caddy route upsert failed for {deploymentName} ({insert.StatusCode}): {await insert.Content.ReadAsStringAsync(ct)}");
        }

        logger.LogInformation("Caddy route {RouteId} configured for {Hostname}", routeId, hostname);
    }

    private async Task EnsureHostnameFreeAsync(HttpClient client, string hostname, string ownRouteId, CancellationToken ct)
    {
        var server = Uri.EscapeDataString(options.Value.CaddyServerName);
        var response = await client.GetAsync($"http://localhost/config/apps/http/servers/{server}/routes", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return;   // no route list yet
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Caddy route list failed ({response.StatusCode}); refusing to add a route without checking the hostname.");

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (document.RootElement.ValueKind != JsonValueKind.Array) return;   // "null" when there are no routes

        foreach (var existing in document.RootElement.EnumerateArray())
        {
            var id = existing.TryGetProperty("@id", out var idElement) ? idElement.GetString() : null;
            if (id == ownRouteId) continue;
            if (!existing.TryGetProperty("match", out var matchers) || matchers.ValueKind != JsonValueKind.Array) continue;
            foreach (var matcher in matchers.EnumerateArray())
            {
                if (!matcher.TryGetProperty("host", out var hosts) || hosts.ValueKind != JsonValueKind.Array) continue;
                if (hosts.EnumerateArray().Any(h => string.Equals(h.GetString(), hostname, StringComparison.OrdinalIgnoreCase)))
                    throw new HostnameInUseException(hostname, id ?? "(no id)");
            }
        }
    }

    /// <summary>A managed route as Caddy holds it.</summary>
    public sealed record RouteInfo(string DeploymentId, string? Host, string? Dial, long? MaxBodyBytes);

    /// <summary>The routes this Runtime Manager manages (ids <c>deploy-&lt;32 hex&gt;</c>) in the named server; anything else is ignored.</summary>
    public async Task<IReadOnlyList<RouteInfo>> ListManagedRoutesAsync(CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient("caddy-admin");
        var server = Uri.EscapeDataString(options.Value.CaddyServerName);
        var response = await client.GetAsync($"http://localhost/config/apps/http/servers/{server}/routes", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return [];
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Caddy route list failed ({response.StatusCode}).");

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (document.RootElement.ValueKind != JsonValueKind.Array) return [];

        var routes = new List<RouteInfo>();
        foreach (var route in document.RootElement.EnumerateArray())
        {
            var id = route.TryGetProperty("@id", out var idElement) ? idElement.GetString() : null;
            if (id is null || !id.StartsWith("deploy-", StringComparison.Ordinal) || !TenantNaming.IsValidDeploymentId(id["deploy-".Length..])) continue;

            string? host = null, dial = null;
            long? maxBody = null;
            if (route.TryGetProperty("match", out var matchers) && matchers.ValueKind == JsonValueKind.Array)
                foreach (var matcher in matchers.EnumerateArray())
                    if (matcher.TryGetProperty("host", out var hosts) && hosts.ValueKind == JsonValueKind.Array && hosts.GetArrayLength() > 0) host ??= hosts[0].GetString();
            if (route.TryGetProperty("handle", out var handlers) && handlers.ValueKind == JsonValueKind.Array)
                foreach (var handler in handlers.EnumerateArray())
                {
                    var kind = handler.TryGetProperty("handler", out var k) ? k.GetString() : null;
                    if (kind == "request_body" && handler.TryGetProperty("max_size", out var max) && max.TryGetInt64(out var m)) maxBody = m;
                    if (kind == "reverse_proxy" && handler.TryGetProperty("upstreams", out var ups) && ups.ValueKind == JsonValueKind.Array && ups.GetArrayLength() > 0
                        && ups[0].TryGetProperty("dial", out var d)) dial ??= d.GetString();
                }
            routes.Add(new RouteInfo(id["deploy-".Length..], host, dial, maxBody));
        }
        return routes;
    }

    /// <summary>Removes the Caddy route for the given deployment. No-ops if the route does not exist.</summary>
    public async Task RemoveRouteAsync(string deploymentId, CancellationToken ct)
    {
        var routeId = RouteId(TenantNaming.RequireDeploymentId(deploymentId));
        var client = httpClientFactory.CreateClient("caddy-admin");

        var response = await client.DeleteAsync($"http://localhost/id/{Uri.EscapeDataString(routeId)}", ct);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            logger.LogDebug("Caddy route {RouteId} not found, nothing to remove", routeId);
            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            // Not swallowed: a route that cannot be removed keeps pointing at an address that will be reused.
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"Caddy route removal failed for {routeId} ({response.StatusCode}): {body}");
        }

        logger.LogInformation("Caddy route {RouteId} removed", routeId);
    }

    /// <summary>True when the Caddy admin API answers on the socket.</summary>
    public async Task<bool> IsHealthyAsync(CancellationToken ct)
    {
        try
        {
            var client = httpClientFactory.CreateClient("caddy-admin");
            var response = await client.GetAsync("http://localhost/config/", ct);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }
}
