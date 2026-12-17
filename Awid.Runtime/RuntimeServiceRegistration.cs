using System.Net.Sockets;
using Docker.DotNet;
using Microsoft.Extensions.Options;

namespace Awid.Runtime;

/// <summary>
/// The Runtime Manager's composition root, separate from <see cref="Program"/> so a test can build exactly the service graph that runs
/// on the VM and resolve every service and hosted service from it (a constructor change that is not wired here fails that test, not
/// the first request on the Deploy VM).
/// </summary>
public static class RuntimeServiceRegistration
{
    public static IServiceCollection AddAwidRuntime(this IServiceCollection services, IConfiguration configuration)
    {
        // Configuration
        services.Configure<RuntimeOptions>(configuration.GetSection(RuntimeOptions.SectionName));

        // Docker Engine client via Unix socket
        services.AddSingleton<IDockerClient>(_ =>
            new DockerClientConfiguration(new Uri("unix:///var/run/docker.sock"))
                .CreateClient());

        // HTTP client for Caddy admin socket
        services.AddHttpClient("caddy-admin")
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var opts = sp.GetRequiredService<IOptions<RuntimeOptions>>().Value;
                return new SocketsHttpHandler
                {
                    ConnectCallback = async (ctx, ct) =>
                    {
                        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                        await socket.ConnectAsync(new UnixDomainSocketEndPoint(opts.CaddyAdminSocket), ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    },
                };
            });

        // HTTP client for container health checks (direct to container IP)
        services.AddHttpClient("health-check")
            .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(10));

        // Core services
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<KeyedLocks>();                 // one instance: deployment, hostname and bridge-name locks are shared
        services.AddSingleton<DeploymentRegistry>();
        services.AddSingleton<NetworkManager>();
        // Reads the verdict of the root-owned firewall verifier; the Runtime Manager itself holds no network capability.
        services.AddSingleton<FirewallVerifier>();
        services.AddSingleton<IFirewallGate>(sp => sp.GetRequiredService<FirewallVerifier>());
        services.AddSingleton<IRegistryCredentialSource, FileRegistryCredentialSource>();
        services.AddSingleton<ImageStorage>();
        services.AddSingleton<ContainerManager>();
        services.AddSingleton<CapacityManager>();
        services.AddSingleton<CaddyClient>();
        services.AddSingleton<DeploymentService>();
        services.AddSingleton<RuntimeReconciler>();
        services.AddSingleton<ImageBuilder>();
        services.AddSingleton<DeploymentInventory>();
        services.AddSingleton<RuntimeDiagnostics>();
        services.AddSingleton<FirewallMonitor>();
        services.AddSingleton<QuotaVerifier>();

        // Background services
        services.AddHostedService<HealthChecker>();
        services.AddHostedService(sp => sp.GetRequiredService<FirewallMonitor>());
        services.AddHostedService<ReconcileLoop>();
        services.AddHostedService<ImageGarbageCollector>();
        services.AddHostedService<BuildLeftovers>();
        services.AddHostedService<SocketApi>();

        return services;
    }
}
