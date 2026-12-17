using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Options;

namespace Awid.Runtime;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);

        // Systemd integration: Type=notify, watchdog, journal logging
        builder.Services.AddSystemd();
        builder.Logging.AddSystemdConsole();

        // Everything else is registered in RuntimeServiceRegistration (shared with the composition test).
        builder.Services.AddAwidRuntime(builder.Configuration);

        var host = builder.Build();
        var services = host.Services;

        var logger = services.GetRequiredService<ILogger<StartupLogCategory>>();
        var options = services.GetRequiredService<IOptions<RuntimeOptions>>().Value;
        var firewallVerifier = services.GetRequiredService<FirewallVerifier>();
        var quotaVerifier = services.GetRequiredService<QuotaVerifier>();
        var capacity = services.GetRequiredService<CapacityManager>();
        var reconciler = services.GetRequiredService<RuntimeReconciler>();

        logger.LogInformation("Running pre-flight checks (budget {Budget})...", options.StartupTimeout);

        // Pre-flight checks: configuration, firewall rules and disk quotas, before accepting any requests.
        var steps = new List<StartupStep>
        {
            new("resource limits are configured consistently", _ => Task.FromResult(Report(logger, options.LimitsProblem()))),
            new("image policy is configured (Runtime:AcrHostname)", _ => Task.FromResult(Report(logger, options.ImagePolicyProblem()))),
            new("image builds are off, or configured with a pinned builder", _ => Task.FromResult(Report(logger, options.BuilderProblem()))),
            new("capacity configuration", _ =>
            {
                // Not fatal: the Runtime Manager still serves status, deletes and reconciliation, but admits no tenant (Enforced mode).
                if (capacity.ConfigurationProblem() is { } problem) logger.LogCritical("{Problem}", problem);
                return Task.FromResult(true);
            }),
            new("host firewall is verified", firewallVerifier.VerifyAsync),
            new("XFS pquota enforces disk limits", quotaVerifier.VerifyAsync),
            // Recovery: re-attach Caddy and repair the routes of running deployments (a recreated Caddy loses both), remove routes and
            // networks of deployments that no longer exist, finish interrupted deletes. Repeated every Runtime:ReconcileInterval (ReconcileLoop).
            new("startup reconciliation", async ct =>
            {
                var report = await reconciler.ReconcileAsync(ct);
                logger.LogInformation("Startup reconciliation: {Report}", report);
                return true;
            }),
        };

        var exitCode = await StartupChecks.RunAsync(steps, options.StartupTimeout, logger);
        if (exitCode != 0) return exitCode;

        logger.LogInformation("All pre-flight checks passed. Starting Runtime Manager.");

        await host.RunAsync();
        return 0;
    }

    private static bool Report(ILogger logger, string? problem)
    {
        if (problem is null) return true;
        logger.LogCritical("{Problem}", problem);
        return false;
    }

    // Marker class for the start-up logger category
    private sealed class StartupLogCategory { }
}
