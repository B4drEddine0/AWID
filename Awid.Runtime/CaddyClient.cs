using System.Collections.Concurrent;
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
///
/// CUSTOM DOMAINS: a deployment's route matches its own <c>&lt;name&gt;.&lt;domain&gt;</c> AND the verified custom host names the Deploy API activated for it
/// (<see cref="SetCustomHostnames"/>). They live on the SAME route, so they follow every container replacement, restart, stop and delete of the deployment with
/// no second route to keep in step. Each is checked with <see cref="CustomHostname"/> again here (never under the public domain), and no host of a route may be
/// served by another deployment's route. Caddy's automatic HTTPS obtains and renews a certificate for each such name (HTTP-01 / TLS-ALPN-01) because it appears in a
/// host matcher; the Caddyfile has NO on-demand TLS, so a name gets a certificate only after the Deploy API verified it and put it on a route.
///
/// LEASE: the custom names are held on a lease (<see cref="RuntimeOptions.CustomHostnameLease"/>) that only the Deploy API renews, by sending the list again (its
/// monitor does every few minutes). A name the Deploy API stops confirming - it was rolled back, switched off without withdrawing, or is broken - is no longer
/// part of the route once its lease ends, and the reconciler rewrites the route without it: a custom domain is never served without the Deploy API's ongoing checks.
/// </summary>
public sealed class CaddyClient(IHttpClientFactory httpClientFactory, IFirewallGate gate, IOptions<RuntimeOptions> options, KeyedLocks locks, ILogger<CaddyClient> logger,
    TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>A deployment's custom names and until when they hold. <paramref name="Adopted"/>: taken from Caddy's route after a restart, not (yet) set by the Deploy API.</summary>
    internal sealed record Lease(string[] Names, DateTimeOffset Until, bool Adopted);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string RouteId(string deploymentId) => $"deploy-{deploymentId}";

    // The custom host names of each deployment, as the Deploy API last set them, with their lease. A deployment without an entry is UNKNOWN (after a restart of this
    // process, before the reconciler adopted what Caddy holds or the Deploy API pushed them again); an empty list, or an ended lease, is a deliberate "none".
    private readonly ConcurrentDictionary<string, Lease> _customHostnames = new(StringComparer.Ordinal);

    // The subdomains of each deployment (current first). Unknown (no entry) means its own name: every deployment whose address was never changed.
    private readonly ConcurrentDictionary<string, string[]> _subdomains = new(StringComparer.Ordinal);

    /// <summary>A deployment is served at its current subdomain and, for a while after a change, at the one before.</summary>
    public const int MaxSubdomains = 2;

    /// <summary>The subdomains recorded for a deployment, current first; null when none were (it is served at its name).</summary>
    public IReadOnlyList<string>? SubdomainsOf(string deploymentId) => _subdomains.TryGetValue(deploymentId, out var names) ? names : null;

    /// <summary>Records a deployment's subdomains (validated with the rules of a deployment name). Does not touch Caddy.</summary>
    public IReadOnlyList<string> SetSubdomains(string deploymentId, IEnumerable<string> subdomains)
    {
        TenantNaming.RequireDeploymentId(deploymentId);
        var names = subdomains.Distinct(StringComparer.Ordinal).ToArray();
        if (names.Length is 0 or > MaxSubdomains) throw new ArgumentException($"A deployment has 1 to {MaxSubdomains} subdomains.", nameof(subdomains));
        foreach (var name in names)
            if (TenantNaming.DeploymentNameProblem(name) is { } problem) throw new ArgumentException(problem, nameof(subdomains));
        _subdomains[deploymentId] = names;
        return names;
    }

    /// <summary>After a restart of this process: takes the subdomains from what Caddy's route (or else the container's label) still says. Never overrides what is recorded.</summary>
    public void AdoptSubdomains(string deploymentId, IReadOnlyList<string> routeHosts, string? label)
    {
        if (_subdomains.ContainsKey(deploymentId)) return;
        var suffix = "." + options.Value.PublicDomain;
        var names = routeHosts.Where(h => h.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)).Select(h => h[..^suffix.Length].ToLowerInvariant())
            .Where(n => TenantNaming.DeploymentNameProblem(n) is null).Distinct(StringComparer.Ordinal).Take(MaxSubdomains).ToArray();
        if (names.Length == 0 && label is not null && TenantNaming.DeploymentNameProblem(label) is null) names = [label];
        if (names.Length > 0) _subdomains.TryAdd(deploymentId, names);
    }

    internal void RestoreSubdomains(string deploymentId, IReadOnlyList<string>? previous)
    {
        if (previous is null) _subdomains.TryRemove(deploymentId, out _);
        else _subdomains[deploymentId] = [.. previous];
    }

    /// <summary>The public URL of a deployment: its current subdomain.</summary>
    public string PublicUrlOf(string deploymentId, string deploymentName) => $"https://{HostsFor(deploymentId, deploymentName)[0]}";

    /// <summary>The suffixes no custom host name may have: the public domain (and its apex).</summary>
    private string[] ReservedSuffixes => [options.Value.PublicDomain];

    /// <summary>The custom host names of a deployment that hold now; empty when its lease ended; null when they are not known (see the field comment).</summary>
    public IReadOnlyList<string>? CustomHostnamesOf(string deploymentId) =>
        _customHostnames.TryGetValue(deploymentId, out var lease) ? (lease.Until > _time.GetUtcNow() ? lease.Names : []) : null;

    /// <summary>True when the deployment had custom names whose lease has ended (the Deploy API stopped confirming them).</summary>
    public bool LeaseEnded(string deploymentId) =>
        _customHostnames.TryGetValue(deploymentId, out var lease) && lease.Names.Length > 0 && lease.Until <= _time.GetUtcNow();

    internal Lease? LeaseOf(string deploymentId) => _customHostnames.TryGetValue(deploymentId, out var lease) ? lease : null;

    /// <summary>Records the custom host names of a deployment (validated; duplicates and the deployment's own name removed). Does not touch Caddy.</summary>
    public IReadOnlyList<string> SetCustomHostnames(string deploymentId, IEnumerable<string> hostnames)
    {
        TenantNaming.RequireDeploymentId(deploymentId);
        var list = new List<string>();
        foreach (var h in hostnames)
        {
            if (!CustomHostname.IsNormalized(h, ReservedSuffixes)) throw new ArgumentException($"'{h}' is not an acceptable custom host name.", nameof(hostnames));
            if (!list.Contains(h, StringComparer.Ordinal)) list.Add(h);
        }
        if (list.Count > options.Value.MaxCustomHostnamesPerDeployment)
            throw new ArgumentException($"At most {options.Value.MaxCustomHostnamesPerDeployment} custom host names per deployment.", nameof(hostnames));
        var array = list.ToArray();
        _customHostnames[deploymentId] = new Lease(array, _time.GetUtcNow() + options.Value.CustomHostnameLease, Adopted: false);
        return array;
    }

    /// <summary>
    /// After a restart of this process: keeps the custom names Caddy's route still carries for a deployment whose list is UNKNOWN, for a short grace only
    /// (<see cref="RuntimeOptions.CustomHostnameAdoptionGrace"/>), so a route rebuilt meanwhile keeps serving them until the Deploy API confirms its list. Nothing is
    /// adopted for a deployment the Deploy API already set (even to none, even with an ended lease). False when nothing was adopted.
    /// </summary>
    public bool AdoptCustomHostnames(string deploymentId, IEnumerable<string> hostnames)
    {
        TenantNaming.RequireDeploymentId(deploymentId);
        var list = hostnames.Where(h => CustomHostname.IsNormalized(h, ReservedSuffixes)).Distinct(StringComparer.Ordinal).Take(options.Value.MaxCustomHostnamesPerDeployment).ToArray();
        if (list.Length == 0) return false;
        return _customHostnames.TryAdd(deploymentId, new Lease(list, _time.GetUtcNow() + options.Value.CustomHostnameAdoptionGrace, Adopted: true));
    }

    /// <summary>Whether any deployment's custom host names include <paramref name="hostname"/>.</summary>
    public bool CarriesCustomHostname(string hostname) => _customHostnames.Keys.Any(id => CustomHostnamesOf(id)?.Contains(hostname, StringComparer.OrdinalIgnoreCase) == true);

    /// <summary>Forgets a deployment's custom host names (it was deleted).</summary>
    public void ForgetCustomHostnames(string deploymentId)
    {
        _customHostnames.TryRemove(deploymentId, out _);
        _subdomains.TryRemove(deploymentId, out _);
    }

    /// <summary>Restores a previous state after a failed route change (null: unknown again).</summary>
    internal void RestoreLease(string deploymentId, Lease? previous)
    {
        if (previous is null) _customHostnames.TryRemove(deploymentId, out _);
        else _customHostnames[deploymentId] = previous;
    }

    /// <summary>Every host a deployment's route matches: its current subdomain first, then one it was recently moved from, then its custom host names.</summary>
    public IReadOnlyList<string> HostsFor(string deploymentId, string deploymentName)
    {
        var hosts = (SubdomainsOf(deploymentId) ?? [deploymentName]).Select(name => $"{name}.{options.Value.PublicDomain}").ToList();
        foreach (var h in CustomHostnamesOf(deploymentId) ?? [])
            if (!hosts.Contains(h, StringComparer.OrdinalIgnoreCase) && CustomHostname.IsNormalized(h, ReservedSuffixes)) hosts.Add(h);
        return hosts;
    }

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

        var hosts = HostsFor(deploymentId, deploymentName);
        var hostname = hosts[0];
        // X-Forwarded-Host: the deployment's own name when that is the only host (exactly as before custom domains); with custom domains, the host the request was
        // matched on - the host matcher has already limited it to this deployment's own names, so a client cannot choose another value.
        var forwardedHost = hosts.Count == 1 ? hostname : "{http.request.host}";

        // A dictionary, not an anonymous type: the key must be the literal "@id" (a C# identifier cannot contain '@', so an
        // anonymous property named @id would serialise as "id", which Caddy would ignore and /id/<id> would never find).
        return new Dictionary<string, object>
        {
            ["@id"] = RouteId(deploymentId),
            ["match"] = new[] { new { host = hosts.ToArray() } },   // exact hosts, never a wildcard
            ["handle"] = new object[]
            {
                // The Caddyfile's request_body limit lives inside its site block, which a route inserted ahead of that block never
                // reaches; without this handler a tenant route would accept bodies of any size.
                new Dictionary<string, object> { ["handler"] = "request_body", ["max_size"] = options.Value.MaxRequestBodyBytes },
                new
                {
                    handler = "reverse_proxy",
                    upstreams = new[] { new { dial = $"{containerIp}:{port}" } },
                    headers = new { request = new { set = new Dictionary<string, string[]> { ["X-Forwarded-Host"] = [forwardedHost] } } },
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
        var hosts = HostsFor(deploymentId, deploymentName);
        var hostname = hosts[0];
        var client = httpClientFactory.CreateClient("caddy-admin");

        // Check and write are ONE critical section per hostname: two deployments cannot both pass the check and then both insert,
        // which would let the later insert (they go in first) take the hostname over from the earlier one. Every host of the route is locked, always in the
        // same (ordinal) order, so two routes that share hosts cannot deadlock.
        var held = new List<IDisposable>();
        try
        {
            foreach (var h in hosts.Select(h => h.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal))
                held.Add(await locks.LockAsync(KeyedLocks.HostKey(h), ct));

            await EnsureHostnamesFreeAsync(client, hosts, routeId, ct);
            await WriteRouteAsync(client, route, routeId, deploymentName, ct);
        }
        finally
        {
            foreach (var h in held) h.Dispose();
        }

        logger.LogInformation("Caddy route {RouteId} configured for {Hostname} ({Count} host(s))", routeId, hostname, hosts.Count);
    }

    private async Task WriteRouteAsync(HttpClient client, object route, string routeId, string deploymentName, CancellationToken ct)
    {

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
    }

    private async Task EnsureHostnamesFreeAsync(HttpClient client, IReadOnlyList<string> hostnames, string ownRouteId, CancellationToken ct)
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
                foreach (var hostname in hostnames)
                    if (hosts.EnumerateArray().Any(h => string.Equals(h.GetString(), hostname, StringComparison.OrdinalIgnoreCase)))
                        throw new HostnameInUseException(hostname, id ?? "(no id)");
            }
        }
    }

    /// <summary>A managed route as Caddy holds it. <paramref name="Host"/> is the first host (the deployment's own name); <paramref name="Hosts"/> all of them.</summary>
    public sealed record RouteInfo(string DeploymentId, string? Host, string? Dial, long? MaxBodyBytes)
    {
        public IReadOnlyList<string> Hosts { get; init; } = Host is null ? [] : [Host];

        // Value equality, the host list included element by element (a list compares by reference otherwise).
        public bool Equals(RouteInfo? other) => other is not null && DeploymentId == other.DeploymentId && Host == other.Host && Dial == other.Dial
            && MaxBodyBytes == other.MaxBodyBytes && Hosts.SequenceEqual(other.Hosts);

        public override int GetHashCode() => HashCode.Combine(DeploymentId, Host, Dial, MaxBodyBytes, Hosts.Count);
    }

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
            var allHosts = new List<string>();
            if (route.TryGetProperty("match", out var matchers) && matchers.ValueKind == JsonValueKind.Array)
                foreach (var matcher in matchers.EnumerateArray())
                    if (matcher.TryGetProperty("host", out var hosts) && hosts.ValueKind == JsonValueKind.Array && hosts.GetArrayLength() > 0)
                    {
                        host ??= hosts[0].GetString();
                        allHosts.AddRange(hosts.EnumerateArray().Select(h => h.GetString()).OfType<string>());
                    }
            if (route.TryGetProperty("handle", out var handlers) && handlers.ValueKind == JsonValueKind.Array)
                foreach (var handler in handlers.EnumerateArray())
                {
                    var kind = handler.TryGetProperty("handler", out var k) ? k.GetString() : null;
                    if (kind == "request_body" && handler.TryGetProperty("max_size", out var max) && max.TryGetInt64(out var m)) maxBody = m;
                    if (kind == "reverse_proxy" && handler.TryGetProperty("upstreams", out var ups) && ups.ValueKind == JsonValueKind.Array && ups.GetArrayLength() > 0
                        && ups[0].TryGetProperty("dial", out var d)) dial ??= d.GetString();
                }
            routes.Add(new RouteInfo(id["deploy-".Length..], host, dial, maxBody) { Hosts = allHosts });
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
