using System.Reflection;
using Awid.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Awid.Tests.Runtime;

/// <summary>
/// The service graph the Runtime Manager really runs with (<see cref="RuntimeServiceRegistration"/>), built and resolved. A constructor that
/// gained a parameter but was not wired, a lock that is not shared, or a hosted service that was dropped fails here instead of on the VM.
/// The Docker client is created but never connected: nothing here talks to Docker.
/// </summary>
public sealed class RuntimeCompositionTests
{
    private static ServiceProvider Build()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Runtime:CaddyContainerName"] = Rig.CaddyName }).Build();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(Microsoft.Extensions.Logging.Abstractions.NullLoggerProvider.Instance));
        services.AddAwidRuntime(configuration);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    [Theory]
    [InlineData(typeof(KeyedLocks))]
    [InlineData(typeof(DeploymentRegistry))]
    [InlineData(typeof(NetworkManager))]
    [InlineData(typeof(ContainerManager))]
    [InlineData(typeof(CaddyClient))]
    [InlineData(typeof(DeploymentService))]
    [InlineData(typeof(RuntimeReconciler))]
    [InlineData(typeof(FirewallVerifier))]
    [InlineData(typeof(FirewallMonitor))]
    [InlineData(typeof(QuotaVerifier))]
    [InlineData(typeof(IFirewallGate))]
    [InlineData(typeof(TimeProvider))]
    public void Every_service_the_runtime_manager_needs_resolves(Type service)
    {
        using var provider = Build();
        Assert.NotNull(provider.GetRequiredService(service));
    }

    [Fact]
    public void All_background_services_are_registered_and_the_firewall_monitor_is_the_same_instance_the_health_endpoint_could_use()
    {
        using var provider = Build();

        var hosted = provider.GetServices<IHostedService>().Select(h => h.GetType()).ToList();

        Assert.Equal(
            [typeof(HealthChecker), typeof(FirewallMonitor), typeof(ReconcileLoop), typeof(ImageGarbageCollector), typeof(BuildLeftovers), typeof(SocketApi)],
            hosted);
        Assert.Same(provider.GetRequiredService<FirewallMonitor>(), provider.GetServices<IHostedService>().OfType<FirewallMonitor>().Single());
    }

    [Fact]
    public void The_firewall_gate_is_the_file_reading_verifier_and_nothing_that_runs_iptables()
    {
        using var provider = Build();
        Assert.Same(provider.GetRequiredService<FirewallVerifier>(), provider.GetRequiredService<IFirewallGate>());
    }

    [Fact]
    public void Deployments_the_network_manager_and_the_caddy_client_share_one_lock_table()
    {
        using var provider = Build();
        var shared = provider.GetRequiredService<KeyedLocks>();

        foreach (var instance in new object[] { provider.GetRequiredService<NetworkManager>(), provider.GetRequiredService<CaddyClient>(), provider.GetRequiredService<DeploymentService>(), provider.GetRequiredService<RuntimeReconciler>() })
        {
            var fields = instance.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic).Where(f => f.FieldType == typeof(KeyedLocks)).ToList();
            Assert.True(fields.Count > 0, $"{instance.GetType().Name} holds no KeyedLocks");
            Assert.All(fields, f => Assert.Same(shared, f.GetValue(instance)));
        }
    }

    [Fact]
    public async Task A_lock_taken_from_the_container_blocks_the_services_built_from_it()
    {
        using var provider = Build();
        var locks = provider.GetRequiredService<KeyedLocks>();

        using (await locks.LockAsync(KeyedLocks.DeploymentKey(Rig.A)))
            Assert.Equal(RestartOutcome.Busy, await provider.GetRequiredService<DeploymentService>().TryRestartAsync(Rig.A, default));

        Assert.Equal(RestartOutcome.Skipped, await provider.GetRequiredService<DeploymentService>().TryRestartAsync(Rig.A, default));   // not registered, not busy
    }

    [Fact]
    public void The_defaults_are_the_documented_ones()
    {
        using var provider = Build();
        var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<RuntimeOptions>>().Value;

        Assert.Equal("/run/awid-runtime/awid-runtime.sock", options.RuntimeSocketPath);
        Assert.Equal(TimeSpan.FromSeconds(90), options.FirewallStatusMaxAge);
        Assert.Equal(TimeSpan.FromSeconds(30), options.ReconcileInterval);
        Assert.False(options.DisableContainerIpv6);
        Assert.Null(options.LimitsProblem());
    }
}
