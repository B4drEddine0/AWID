using Awid.Runtime;

namespace Awid.Deploy;

/// <summary>
/// Abstraction over the Runtime Manager HTTP API.
/// Enables unit-testing of services that depend on the runtime without a live Unix socket.
/// </summary>
public interface IRuntimeClient
{
    Task<StartResponse> StartAsync(StartRequest request, CancellationToken ct);

    /// <summary>
    /// Replaces the container of a deployment the Runtime Manager holds (same ID, hostname, route and network) with one built from <paramref name="request"/>.
    /// Throws <see cref="RuntimeException"/>; its <see cref="RuntimeException.RolledBack"/> is true when the attempt changed something and the previous container runs again, false when
    /// the previous container could not be restored (the Runtime Manager then keeps trying to start the previous configuration), and null when the Runtime Manager did not say. Null with
    /// a refusal status (400, 404, 405, 409, 503) means it refused BEFORE changing anything; null with any other status, or without one (no answer: timeout, socket error), says
    /// nothing about what happened (see <see cref="DeploymentUpdater"/>).
    /// </summary>
    Task<StartResponse> ReplaceAsync(StartRequest request, CancellationToken ct);
    Task<ContainerStatusResponse?> GetStatusAsync(string deploymentId, CancellationToken ct);
    Task StopAsync(string deploymentId, CancellationToken ct);
    Task<string?> GetLogsAsync(string deploymentId, int tail, CancellationToken ct);
    Task<bool> IsAvailableAsync(CancellationToken ct);

    /// <summary>The IDs of every deployment the Runtime Manager holds anything for (containers, networks, routes). Throws <see cref="RuntimeException"/> when it cannot say.</summary>
    Task<IReadOnlyList<string>> ListDeploymentIdsAsync(CancellationToken ct);
}
