using Awid.Runtime;

namespace Awid.Deploy;

/// <summary>
/// Abstraction over the Runtime Manager HTTP API.
/// Enables unit-testing of services that depend on the runtime without a live Unix socket.
/// </summary>
public interface IRuntimeClient
{
    Task<StartResponse> StartAsync(StartRequest request, CancellationToken ct);
    Task<ContainerStatusResponse?> GetStatusAsync(string deploymentId, CancellationToken ct);
    Task StopAsync(string deploymentId, CancellationToken ct);
    Task<string?> GetLogsAsync(string deploymentId, int tail, CancellationToken ct);
    Task<bool> IsAvailableAsync(CancellationToken ct);

    /// <summary>The IDs of every deployment the Runtime Manager holds anything for (containers, networks, routes). Throws <see cref="RuntimeException"/> when it cannot say.</summary>
    Task<IReadOnlyList<string>> ListDeploymentIdsAsync(CancellationToken ct);
}
