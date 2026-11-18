namespace Awid.Runtime;

/// <summary>One start-up check: it returns true when the Runtime Manager may go on.</summary>
public sealed record StartupStep(string Name, Func<CancellationToken, Task<bool>> Run);

/// <summary>
/// Runs the start-up checks one after the other inside ONE time budget (<see cref="RuntimeOptions.StartupTimeout"/>). A check that fails, throws
/// or does not finish in the budget ends the start-up with exit code 1, and systemd's <c>Restart=on-failure</c> tries again with its back-off;
/// that retry is also how the Runtime Manager recovers when the firewall verifier was not ready yet (the in-process firewall check is authoritative,
/// the unit's ordering is only a courtesy). awid-runtime.service sets <c>TimeoutStartSec=</c> larger than the budget, so systemd never kills the
/// process while it is still inside a legitimate check (the service signals READY only after they have all passed).
/// </summary>
public static class StartupChecks
{
    public static async Task<int> RunAsync(IReadOnlyList<StartupStep> steps, TimeSpan budget, ILogger logger)
    {
        using var cts = new CancellationTokenSource(budget);
        foreach (var step in steps)
        {
            try
            {
                // WaitAsync: the budget holds even for a check that ignores its cancellation token.
                var ok = await step.Run(cts.Token).WaitAsync(cts.Token);
                if (!ok)
                {
                    logger.LogCritical("Pre-flight check FAILED: {Check}. Refusing to start.", step.Name);
                    return 1;
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                logger.LogCritical("Pre-flight check TIMED OUT: {Check} did not finish within the {Budget} start-up budget. Refusing to start.", step.Name, budget);
                return 1;
            }
            catch (Exception ex)
            {
                logger.LogCritical(ex, "Pre-flight check FAILED with an error: {Check}. Refusing to start.", step.Name);
                return 1;
            }
        }
        return 0;
    }
}
