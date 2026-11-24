using System.Net;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Options;

namespace Awid.Runtime;

/// <summary>Another Docker network already owns the kernel bridge name derived from this deployment ID.</summary>
public sealed class BridgeNameCollisionException(string bridge, string existingNetwork)
    : InvalidOperationException($"Bridge name '{bridge}' is already used by network '{existingNetwork}'.");

/// <summary>A network with the expected name exists but is not configured the way the firewall policy requires.</summary>
public sealed class NetworkConfigurationException(string network, IReadOnlyList<string> problems)
    : InvalidOperationException($"Network '{network}' has an unsafe configuration: {string.Join("; ", problems)}")
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

/// <summary>The network still has a container other than Caddy attached, so it must not be removed.</summary>
public sealed class NetworkInUseException(string network, IReadOnlyList<string> containers)
    : InvalidOperationException($"Network '{network}' still has attached containers: {string.Join(", ", containers)}");

public sealed record NetworkEnsureResult(string Id, bool Created);

/// <summary>
/// Manages per-deployment Docker bridge networks. Each deployment gets its own bridge network named
/// <c>deploy-{deploymentId}</c> whose KERNEL bridge is named <c>deploy-&lt;first 8 hex&gt;</c> (see <see cref="TenantNaming"/>),
/// and Caddy is attached to it. A tenant is alone on its bridge with Caddy: there is no layer-2 path between tenants, and
/// the DOCKER-USER rules drop any routed traffic between two tenant bridges or between a tenant bridge and awid-infra.
///
/// ICC stays at Docker's default (enabled). Docker implements enable_icc=false as <c>-i br -o br -j DROP</c> in
/// DOCKER-FORWARD (moby iptabler, docker-v29.0.0): with br_netfilter loaded - which the physdev firewall rule causes - that
/// would also drop Caddy's own traffic to the tenant. Tenant-to-tenant isolation comes from one bridge per tenant plus the
/// explicit firewall rules, not from ICC.
/// </summary>
public sealed class NetworkManager(IDockerClient docker, IFirewallGate gate, IOptions<RuntimeOptions> options, KeyedLocks locks, ILogger<NetworkManager> logger)
{
    public static string NetworkName(string deploymentId) => TenantNaming.NetworkName(deploymentId);

    private string CaddyContainer => options.Value.CaddyContainerName;

    // ---- the configuration every tenant network must have ---------------------------------------------------------------

    /// <summary>Everything wrong with an existing network as a tenant network; empty when it is as the firewall policy expects.</summary>
    public static IReadOnlyList<string> PolicyProblems(NetworkResponse network, string deploymentId, string? tenantPool = null)
    {
        var problems = new List<string>();
        var netOptions = network.Options ?? new Dictionary<string, string>();
        var labels = network.Labels ?? new Dictionary<string, string>();

        if (!string.Equals(network.Driver, "bridge", StringComparison.Ordinal)) problems.Add($"driver is '{network.Driver}', expected 'bridge'");
        if (!netOptions.TryGetValue(TenantNaming.BridgeNameOption, out var bridge) || bridge != TenantNaming.BridgeName(deploymentId))
            problems.Add($"kernel bridge name is '{(netOptions.TryGetValue(TenantNaming.BridgeNameOption, out var b) ? b : "(docker default br-*)")}', expected '{TenantNaming.BridgeName(deploymentId)}' (the firewall matches deploy-+)");
        if (network.EnableIPv6) problems.Add("IPv6 is enabled");
        if (network.IPAM?.Config?.Any(c => c.Subnet?.Contains(':') == true) == true) problems.Add("an IPv6 subnet is configured");
        if (tenantPool is not null)
        {
            // Exactly one IPv4 subnet, inside the tenant pool: a route can only ever point inside the pool (CaddyClient), and the
            // private-range firewall rules assume the tenant ranges. A hand-made network elsewhere would break both.
            var subnets = (network.IPAM?.Config ?? []).Select(c => c.Subnet).Where(s => !string.IsNullOrEmpty(s) && !s!.Contains(':')).ToList();
            var pool = IPNetwork.Parse(tenantPool);
            if (subnets.Count != 1) problems.Add($"expected exactly one IPv4 subnet, found {subnets.Count}");
            foreach (var subnet in subnets)
                if (!IPNetwork.TryParse(subnet!, out var net) || !pool.Contains(net.BaseAddress) || net.PrefixLength < pool.PrefixLength)
                    problems.Add($"subnet {subnet} is outside the tenant address pool {tenantPool}");
        }
        if (network.Internal) problems.Add("network is internal (the tenant would have no egress and Docker would add other rules)");
        if (netOptions.TryGetValue(TenantNaming.IccOption, out var icc) && !string.Equals(icc, "true", StringComparison.OrdinalIgnoreCase))
            problems.Add("inter-container communication is disabled (would block Caddy -> tenant once br_netfilter is loaded)");
        if (netOptions.TryGetValue(TenantNaming.MasqueradeOption, out var masq) && !string.Equals(masq, "true", StringComparison.OrdinalIgnoreCase))
            problems.Add("IP masquerade is disabled");
        foreach (var (key, value) in netOptions.Where(o => o.Key.Contains("gateway_mode", StringComparison.Ordinal) && !string.Equals(o.Value, "nat", StringComparison.Ordinal)))
            problems.Add($"{key}={value} lifts Docker's own network isolation");
        if (netOptions.ContainsKey("com.docker.network.bridge.trusted_host_interfaces")) problems.Add("trusted_host_interfaces lifts Docker's own network isolation");
        if (!labels.TryGetValue(TenantNaming.ManagedLabel, out var managed) || managed != "true") problems.Add("missing label awid.managed=true");
        if (!labels.TryGetValue(TenantNaming.DeploymentIdLabel, out var label) || label != deploymentId) problems.Add("label awid.deployment-id does not match");
        return problems;
    }

    private static string? BridgeOf(NetworkResponse n) =>
        n.Options is not null && n.Options.TryGetValue(TenantNaming.BridgeNameOption, out var b) ? b : null;

    // ---- create ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Creates the tenant network, or returns the existing one after checking it is configured as required. An existing
    /// network with an unsafe configuration is an error: it is never reused and never silently "fixed".
    /// </summary>
    public async Task<NetworkEnsureResult> EnsureNetworkAsync(string deploymentId, CancellationToken ct)
    {
        TenantNaming.RequireDeploymentId(deploymentId);
        var name = NetworkName(deploymentId);
        var bridge = TenantNaming.BridgeName(deploymentId);

        // The collision check and the create are ONE critical section per bridge name: two deployment IDs that share their first 8 hex
        // characters (the same bridge name) cannot both pass the check before either has created its network.
        using var bridgeLock = await locks.LockAsync(KeyedLocks.BridgeKey(bridge), ct);

        var all = await docker.Networks.ListNetworksAsync(new NetworksListParameters(), ct);

        // Two deployment IDs can share their first 8 hex characters. Refuse rather than let Docker (or the kernel) pick a winner.
        var owner = all.FirstOrDefault(n => n.Name != name && BridgeOf(n) == bridge);
        if (owner is not null) throw new BridgeNameCollisionException(bridge, owner.Name);

        var existing = all.FirstOrDefault(n => n.Name == name);
        if (existing is not null)
        {
            var inspected = await docker.Networks.InspectNetworkAsync(existing.ID, ct);
            var problems = PolicyProblems(inspected, deploymentId, options.Value.TenantAddressPool);
            if (problems.Count > 0) throw new NetworkConfigurationException(name, problems);
            logger.LogDebug("Network {Network} already exists ({NetworkId})", name, existing.ID[..12]);
            return new NetworkEnsureResult(existing.ID, Created: false);
        }

        var response = await docker.Networks.CreateNetworkAsync(new NetworksCreateParameters
        {
            Name = name,
            Driver = "bridge",
            Internal = false,    // outbound internet is controlled by the DOCKER-USER rules
            EnableIPv6 = false,  // enforced here and re-checked on every reuse (PolicyProblems); the firewall's IPv6 side is only a second layer
            Options = new Dictionary<string, string>
            {
                // The firewall matches this kernel name (-i/-o deploy-+).
                [TenantNaming.BridgeNameOption] = bridge,
                // Explicit true, never false: see the class comment.
                [TenantNaming.IccOption] = "true",
                // Egress needs masquerade; which destinations are reachable is decided by DOCKER-USER.
                [TenantNaming.MasqueradeOption] = "true",
            },
            Labels = new Dictionary<string, string>
            {
                [TenantNaming.DeploymentIdLabel] = deploymentId,
                [TenantNaming.ManagedLabel] = "true",
            },
        }, ct);

        logger.LogInformation("Created network {Network} ({NetworkId}), bridge {Bridge}, for deployment {DeploymentId}",
            name, response.ID[..12], bridge, deploymentId);
        return new NetworkEnsureResult(response.ID, Created: true);
    }

    // ---- inspection helpers for the reconciler ---------------------------------------------------------------------------

    /// <summary>The tenant network of a deployment (inspected, with its attached containers), or null when it does not exist.</summary>
    public async Task<NetworkResponse?> FindAsync(string deploymentId, CancellationToken ct)
    {
        try { return await docker.Networks.InspectNetworkAsync(NetworkName(TenantNaming.RequireDeploymentId(deploymentId)), ct); }
        catch (DockerNetworkNotFoundException) { return null; }
    }

    /// <summary>Deployment IDs of every network labelled awid.managed (valid labels only).</summary>
    public async Task<IReadOnlyList<string>> ListManagedDeploymentIdsAsync(CancellationToken ct)
    {
        var managed = await docker.Networks.ListNetworksAsync(new NetworksListParameters
        {
            Filters = new Dictionary<string, IDictionary<string, bool>> { ["label"] = new Dictionary<string, bool> { [$"{TenantNaming.ManagedLabel}=true"] = true } },
        }, ct);
        return managed.Select(n => n.Labels is not null && n.Labels.TryGetValue(TenantNaming.DeploymentIdLabel, out var l) ? l : null)
            .Where(id => TenantNaming.IsValidDeploymentId(id)).Select(id => id!).Distinct().ToList();
    }

    /// <summary>Everything wrong with an existing tenant network, including who is attached (only the tenant and Caddy may be).</summary>
    public IReadOnlyList<string> AuditProblems(NetworkResponse network, string deploymentId)
    {
        var problems = PolicyProblems(network, deploymentId, options.Value.TenantAddressPool).ToList();
        var allowed = new HashSet<string>([ContainerManager.ContainerName(deploymentId), CaddyContainer], StringComparer.Ordinal);
        var strangers = ContainerNames(network).Where(c => !allowed.Contains(c)).ToList();
        if (strangers.Count > 0) problems.Add($"unexpected container(s) attached: {string.Join(", ", strangers)}");
        return problems;
    }

    // ---- Caddy attachment -----------------------------------------------------------------------------------------------

    private static bool IsCaddy(string? endpointName, string caddy) => string.Equals(endpointName?.TrimStart('/'), caddy, StringComparison.Ordinal);

    private static IEnumerable<string> ContainerNames(NetworkResponse n) =>
        (n.Containers ?? new Dictionary<string, EndpointResource>()).Values.Select(c => c.Name?.TrimStart('/') ?? "?");

    public async Task<bool> IsCaddyAttachedAsync(string deploymentId, CancellationToken ct)
    {
        var network = await docker.Networks.InspectNetworkAsync(NetworkName(TenantNaming.RequireDeploymentId(deploymentId)), ct);
        return ContainerNames(network).Any(c => IsCaddy(c, CaddyContainer));
    }

    /// <summary>Attaches Caddy to the tenant network (idempotent) and confirms it by inspecting the network.</summary>
    public async Task AttachCaddyAsync(string deploymentId, CancellationToken ct)
    {
        var name = NetworkName(TenantNaming.RequireDeploymentId(deploymentId));
        var network = await docker.Networks.InspectNetworkAsync(name, ct);
        if (ContainerNames(network).Any(c => IsCaddy(c, CaddyContainer))) return;

        // EXPOSURE POINT: joining Caddy to the tenant network is what makes the tenant reachable from outside. The CURRENT verdict is read
        // here, immediately before the connect (not at the start of a long operation), so every caller - start, restart, reconciler -
        // fails closed by construction, including callers added later.
        var verdict = await gate.CheckAsync(ct);
        if (!verdict.Ok) throw new FirewallNotVerifiedException(verdict.Reason);

        await docker.Networks.ConnectNetworkAsync(network.ID, new NetworkConnectParameters { Container = CaddyContainer }, ct);

        var after = await docker.Networks.InspectNetworkAsync(network.ID, ct);
        if (!ContainerNames(after).Any(c => IsCaddy(c, CaddyContainer)))
            throw new InvalidOperationException($"Caddy is not attached to {name} after the connect call.");
        logger.LogInformation("Attached {Caddy} to {Network}", CaddyContainer, name);
    }

    /// <summary>Disconnects Caddy (idempotent). Forced, so a stale endpoint of a dead Caddy is cleaned up too.</summary>
    public async Task DetachCaddyAsync(string deploymentId, CancellationToken ct)
    {
        var name = NetworkName(TenantNaming.RequireDeploymentId(deploymentId));
        NetworkResponse network;
        try { network = await docker.Networks.InspectNetworkAsync(name, ct); }
        catch (DockerNetworkNotFoundException) { return; }
        if (!ContainerNames(network).Any(c => IsCaddy(c, CaddyContainer))) return;

        await docker.Networks.DisconnectNetworkAsync(network.ID, new NetworkDisconnectParameters { Container = CaddyContainer, Force = true }, ct);
        logger.LogInformation("Detached {Caddy} from {Network}", CaddyContainer, name);
    }

    // ---- remove ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Detaches Caddy and removes the network. No-ops if the network does not exist. Failures are NOT swallowed: a network that
    /// cannot be removed stays labelled awid.managed and is picked up by <see cref="ReconcileAsync"/>. Refuses (with
    /// <see cref="NetworkInUseException"/>) while any container other than Caddy is still attached.
    /// </summary>
    public async Task RemoveNetworkAsync(string deploymentId, CancellationToken ct)
    {
        var name = NetworkName(TenantNaming.RequireDeploymentId(deploymentId));
        NetworkResponse network;
        try { network = await docker.Networks.InspectNetworkAsync(name, ct); }
        catch (DockerNetworkNotFoundException)
        {
            logger.LogDebug("Network {Network} not found, nothing to remove", name);
            return;
        }

        var others = ContainerNames(network).Where(c => !IsCaddy(c, CaddyContainer)).ToList();
        if (others.Count > 0) throw new NetworkInUseException(name, others);

        await DetachCaddyAsync(deploymentId, ct);
        await docker.Networks.DeleteNetworkAsync(network.ID, ct);
        logger.LogInformation("Removed network {Network} for deployment {DeploymentId}", name, deploymentId);
    }

}
