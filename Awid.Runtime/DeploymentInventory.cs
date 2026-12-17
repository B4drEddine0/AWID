namespace Awid.Runtime;

/// <summary>
/// Everything this Runtime Manager can see that belongs to a deployment: managed containers (running or not), managed networks, managed Caddy routes, and
/// registry entries (including a teardown that has begun). The Deploy API compares this list with its database - the authority for what is wanted - and
/// asks for the removal of what is not (<c>ReconciliationService</c>): that is the durable answer to anything that left a deployment behind (a start that
/// outran its delete, a crashed request handler, a Runtime Manager restart). The list only NAMES things; it removes nothing and carries no configuration.
/// A source that cannot be read is skipped (the list is then shorter, never longer); Docker itself being unreadable is an error, so the caller does not
/// mistake "could not look" for "nothing there".
/// </summary>
public sealed class DeploymentInventory(ContainerManager containers, NetworkManager networks, CaddyClient caddy, DeploymentRegistry registry, ILogger<DeploymentInventory> logger, ImageBuilder? builds = null)
{
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);

        foreach (var container in await containers.ListManagedContainersAsync(ct)) ids.Add(container.DeploymentId);
        foreach (var id in await networks.ListManagedDeploymentIdsAsync(ct)) ids.Add(id);

        try { foreach (var route in await caddy.ListManagedRoutesAsync(ct)) ids.Add(route.DeploymentId); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Inventory: Caddy could not be read; routes are not listed");
        }

        foreach (var state in registry.GetAll()) ids.Add(state.DeploymentId);
        foreach (var id in registry.StoppingIds()) ids.Add(id);

        return [.. ids.Where(i => TenantNaming.IsValidDeploymentId(i) && builds?.IsBuild(i) != true).OrderBy(i => i, StringComparer.Ordinal)];
    }
}
