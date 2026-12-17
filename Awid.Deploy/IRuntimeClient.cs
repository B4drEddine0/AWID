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

    /// <summary>
    /// Stops a deployment WITHOUT deleting it (<c>POST /deployments/{id}/stop</c>): the container, its route and network go, nothing marks it deleted, and a later
    /// <see cref="StartAsync"/> of the same request starts it again. Returns only when the Runtime Manager confirmed (204); anything else is a <see cref="RuntimeException"/>.
    /// Never <see cref="StopAsync"/>, which is the DELETE.
    /// </summary>
    Task SuspendAsync(string deploymentId, CancellationToken ct);
    Task<string?> GetLogsAsync(string deploymentId, int tail, CancellationToken ct);
    Task<bool> IsAvailableAsync(CancellationToken ct);

    /// <summary>The Runtime Manager's diagnostics (counts, reserved capacity, firewall verdict, last reconciliation; no configuration, no secrets). Throws <see cref="RuntimeException"/>.</summary>
    Task<RuntimeDiagnosticsResponse> GetDiagnosticsAsync(CancellationToken ct);

    /// <summary>The IDs of every deployment the Runtime Manager holds anything for (containers, networks, routes). Throws <see cref="RuntimeException"/> when it cannot say.</summary>
    Task<IReadOnlyList<string>> ListDeploymentIdsAsync(CancellationToken ct);

    /// <summary>
    /// Sets a deployment's custom host names, the WHOLE current list (<c>PUT /deployments/{id}/hostnames</c>; idempotent). True when its running route was rewritten,
    /// false when it does not run (the list applies at its next start). Throws <see cref="RuntimeException"/> (409: a name is served by another deployment).
    /// </summary>
    Task<bool> SetHostnamesAsync(string deploymentId, IReadOnlyList<string> hostnames, CancellationToken ct);

    /// <summary>
    /// Sets the subdomains a deployment is served at, the WHOLE current list with the current one first (<c>PUT /deployments/{id}/subdomains</c>; idempotent). Routing only. True when its running
    /// route says them, false when it does not run. Throws <see cref="RuntimeException"/> (409: another deployment is served there).
    /// </summary>
    Task<bool> SetSubdomainsAsync(string deploymentId, IReadOnlyList<string> subdomains, CancellationToken ct);

    /// <summary>Whether Caddy serves a trusted certificate for a custom host name; null when no deployment carries it there.</summary>
    Task<CertificateStatusResponse?> GetCertificateAsync(string hostname, CancellationToken ct);
}
