using Awid.Deploy.Data;

namespace Awid.Deploy;

/// <summary>
/// Background service that periodically records compute usage for each active deployment
/// to the Core API's <c>/api/internal/usage</c> endpoint.
///
/// Design:
/// <list type="bullet">
///   <item>Reports every <see cref="ReportInterval"/> (default 10 minutes).</item>
///   <item>Each report covers the minutes elapsed since <c>LastUsageReportedAt</c> (or <c>CreatedAt</c>
///         if this is the first report), so a restart continues from the last confirmed report instead of starting over. This does not make reporting
///         exactly-once: see the at-least-once note below.</item>
///   <item>A report counts as made only when the Core API accepted it (a 2xx answer). If it is unreachable, answers with any other status or the connection
///         fails or the request times out, the report is skipped and tried again on the next cycle (never within the same cycle). Usage is not lost — the
///         unreported minutes accumulate and go out as a larger window on the next success. One deployment's failure or timeout never stops the others;
///         only the host shutting down (the cycle's own cancellation token) ends a cycle early.</item>
///   <item>The <c>last_usage_reported_at</c> column is updated only after that confirmed success. This is "at least once", not exactly once: the Gateway
///         adds each report to the day's row, so a report it recorded whose answer never arrived is sent again and counted twice.</item>
///   <item>A window is attributed to the UTC day it ends on, whole, even when it started on the previous day.</item>
/// </list>
/// </summary>
public sealed class UsageReporter(
    IServiceScopeFactory scopeFactory,
    ILogger<UsageReporter> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan ReportInterval = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(InitialDelay, stoppingToken);

        using var timer = new PeriodicTimer(ReportInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await ReportAsync(stoppingToken);
        }
    }

    internal async Task ReportAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var repo = scope.ServiceProvider.GetRequiredService<IDeploymentRepository>();
            var coreApi = scope.ServiceProvider.GetRequiredService<CoreApiClient>();

            var now = DateTimeOffset.UtcNow;
            var active = await repo.GetAllActiveAsync(ct);
            if (active.Count == 0) return;

            int reported = 0, skipped = 0;
            foreach (var deployment in active)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var lastReport = deployment.LastUsageReportedAt ?? deployment.CreatedAt;
                    // A stopped deployment uses nothing from the moment it was stopped (a start counts again from its own time, see CompleteStartAsync).
                    var until = deployment.StopRequestedAt is { } stoppedAt && deployment.StartRequestedAt is null && stoppedAt < now ? stoppedAt : now;
                    var computeMinutes = (long)Math.Round((until - lastReport).TotalMinutes);

                    if (computeMinutes < 1)
                    {
                        skipped++;
                        continue;
                    }

                    // Send the report. RecordUsageAsync returns only once the Core accepted it; if the Core is unreachable or refuses it, it throws
                    // (HttpRequestException), we catch that below and leave LastUsageReportedAt unchanged so the window accumulates for the next cycle.
                    await coreApi.RecordUsageAsync(deployment.UserId, deployment.Name, DateOnly.FromDateTime(now.UtcDateTime), computeMinutes, 0, ct);

                    // Only stamp the timestamp after a confirmed successful report.
                    await repo.UpdateLastUsageReportedAtAsync(deployment.DeploymentId, until, ct);
                    reported++;
                }
                catch (HttpRequestException ex)
                {
                    logger.LogWarning(ex, "UsageReporter: the Core API did not accept the report for deployment {Id} (status {Status}) — will retry next cycle.",
                        deployment.DeploymentId, ex.StatusCode is { } status ? (int)status : "none: no answer");
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    // The HTTP client's request timeout surfaces as a cancellation too, but the host is not stopping (ct is not cancelled): this one
                    // deployment stays unreported and the rest of the cycle goes on. Real shutdown (ct cancelled) is not caught here and ends the cycle below.
                    logger.LogWarning(ex, "UsageReporter: the report for deployment {Id} timed out — will retry next cycle.", deployment.DeploymentId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "UsageReporter: error reporting usage for deployment {Id}.", deployment.DeploymentId);
                }
            }

            if (reported > 0 || skipped < active.Count)
                logger.LogInformation("UsageReporter: reported {Reported} deployments, skipped {Skipped} (< 1 min elapsed).", reported, skipped);
        }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (Exception ex)
        {
            logger.LogError(ex, "UsageReporter: unhandled error.");
        }
    }
}
