using Microsoft.Extensions.Options;

namespace Awid.Runtime;

/// <summary>
/// Runs periodic HTTP health checks against deployed containers and triggers restarts
/// when containers become unhealthy. Tracks restart counts and marks deployments as
/// <see cref="DeploymentStatus.CrashLooping"/> after too many consecutive failures.
///
/// It acts only on deployments that are being monitored (<see cref="DeploymentRegistry.IsMonitored"/>: Starting, Running, Failed -
/// Starting must be checked or it never becomes Running, Failed keeps its bounded retries). It never touches a deployment that is
/// Stopping, Stopped or CrashLooping, and every restart goes through <see cref="DeploymentService.TryRestartAsync"/>, which takes the
/// deployment's lock without waiting, so it can neither run during a delete nor resurrect a deployment whose delete is under way.
/// </summary>
public sealed class HealthChecker(
    IHttpClientFactory httpClientFactory,
    DeploymentService deployments,
    DeploymentRegistry registry,
    IOptions<RuntimeOptions> options,
    ILogger<HealthChecker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Health checker started, interval={Interval}s", options.Value.HealthCheckInterval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(options.Value.HealthCheckInterval, stoppingToken);
            await RunOnceAsync(stoppingToken);
        }
    }

    /// <summary>One pass over all deployments (the loop body; public so it can be driven by tests).</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        foreach (var deployment in registry.GetAll())
        {
            if (ct.IsCancellationRequested) break;

            if (registry.IsStopping(deployment.DeploymentId) || !DeploymentRegistry.IsMonitored(deployment))
                continue;

            // Don't check containers that are still in startup grace period
            if (deployment.StartedAt is not null &&
                DateTimeOffset.UtcNow - deployment.StartedAt < options.Value.HealthCheckStartupGrace)
            {
                continue;
            }

            await CheckDeploymentAsync(deployment, ct);
        }
    }

    private async Task CheckDeploymentAsync(DeploymentState deployment, CancellationToken ct)
    {
        try
        {
            var healthy = await IsHealthyAsync(deployment, ct);

            // The probe took time: a delete may have begun meanwhile. The registry ignores results for a Stopping deployment, and the
            // restart below re-checks under the lock; this early exit just avoids pointless work.
            if (registry.IsStopping(deployment.DeploymentId)) return;

            if (healthy)
            {
                if (deployment.ConsecutiveFailures > 0)
                {
                    logger.LogInformation("Deployment {DeploymentId} recovered after {Failures} failure(s)",
                        deployment.DeploymentId, deployment.ConsecutiveFailures);
                }

                registry.RecordSuccess(deployment.DeploymentId, deployment.ContainerId);
                return;
            }

            var newFailures = registry.RecordFailure(deployment.DeploymentId, deployment.ContainerId);
            logger.LogWarning("Deployment {DeploymentId} health check failed ({Failures}/{Max})",
                deployment.DeploymentId, newFailures, options.Value.HealthCheckFailuresBeforeRestart);

            if (newFailures >= options.Value.HealthCheckFailuresBeforeRestart)
            {
                var outcome = await deployments.TryRestartAsync(deployment.DeploymentId, ct);
                logger.LogDebug("Restart of {DeploymentId}: {Outcome}", deployment.DeploymentId, outcome);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error checking deployment {DeploymentId}", deployment.DeploymentId);
        }
    }

    private async Task<bool> IsHealthyAsync(DeploymentState deployment, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(options.Value.HealthCheckTimeout);

            // A deployment recorded without a container (a failed replacement whose previous container could not be restored) has nothing to probe: it is unhealthy,
            // so that its restart - from the request the registry holds - is attempted, and counted, like any other.
            if (string.IsNullOrEmpty(deployment.ContainerId)) return false;

            var url = $"http://{deployment.ContainerIp}:{deployment.Port}{deployment.HealthCheckPath}";
            var client = httpClientFactory.CreateClient("health-check");
            var response = await client.GetAsync(url, cts.Token);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug("Health check timed out for deployment {DeploymentId}", deployment.DeploymentId);
            return false;
        }
        catch (HttpRequestException ex)
        {
            logger.LogDebug(ex, "Health check HTTP error for deployment {DeploymentId}", deployment.DeploymentId);
            return false;
        }
    }
}
