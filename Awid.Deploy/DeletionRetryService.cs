using Awid.Deploy.Data;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>
/// Retries unconfirmed deletions until the Runtime Manager confirms them (204, or 404 because nothing is left). This is what makes a delete durable across
/// restarts of the Deploy API and of the Runtime Manager: the "deleting" state lives in the database, the Runtime Manager keeps no durable record of its
/// own, and this loop re-asserts the intent. It runs at start-up and then every <see cref="DeployOptions.DeletionRetryInterval"/>; a deployment whose delete keeps
/// failing is retried with exponential back-off (interval x 2^failures, at most <see cref="DeployOptions.DeletionRetryMaxBackoff"/>) so a down Runtime Manager is not hammered.
/// A confirmed row is never touched again. Rows that were stopped before this mechanism existed have no confirmation and are retried once.
/// </summary>
public sealed class DeletionRetryService(
    IServiceScopeFactory scopeFactory,
    IOptions<DeployOptions> options,
    TimeProvider time,
    ILogger<DeletionRetryService> logger) : BackgroundService
{
    private const int BatchSize = 50;

    private readonly Dictionary<string, (int Failures, DateTimeOffset NextAttempt)> _backoff = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A short delay so the HTTP server accepts connections first; then the first pass at once.
        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            await RunOnceAsync(stoppingToken);
            await Task.Delay(options.Value.DeletionRetryInterval, stoppingToken);
        }
    }

    /// <summary>One pass; returns the number of deletions confirmed. Public so tests can drive it.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var confirmed = 0;
        var consecutiveFailures = 0;   // a Runtime Manager that is down fails every row: stop the pass early instead of waiting out a timeout per row
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var repo = scope.ServiceProvider.GetRequiredService<IDeploymentRepository>();
            var confirmer = scope.ServiceProvider.GetRequiredService<DeletionConfirmer>();

            var pending = await repo.GetPendingDeletionsAsync(BatchSize, ct);
            var now = time.GetUtcNow();
            foreach (var deployment in pending)
            {
                ct.ThrowIfCancellationRequested();
                if (_backoff.TryGetValue(deployment.DeploymentId, out var b) && b.NextAttempt > now) continue;

                if (await confirmer.TryConfirmAsync(deployment.DeploymentId, ct))
                {
                    _backoff.Remove(deployment.DeploymentId);
                    consecutiveFailures = 0;
                    confirmed++;
                    logger.LogInformation("Deletion of {DeploymentId} confirmed by the Runtime Manager.", deployment.DeploymentId);
                    continue;
                }

                var failures = (_backoff.TryGetValue(deployment.DeploymentId, out var previous) ? previous.Failures : 0) + 1;
                var delay = TimeSpan.FromTicks(Math.Min(options.Value.DeletionRetryMaxBackoff.Ticks, options.Value.DeletionRetryInterval.Ticks * (1L << Math.Min(failures, 20))));
                _backoff[deployment.DeploymentId] = (failures, now + delay);
                if (++consecutiveFailures >= 3) break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Deletion retry pass failed; it runs again at the next interval.");
        }
        return confirmed;
    }
}
