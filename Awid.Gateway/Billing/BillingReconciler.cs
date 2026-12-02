using Microsoft.Extensions.Options;

namespace Awid.Gateway.Billing;

/// <summary>
/// Runs <see cref="BillingService.ReconcileAsync"/> every <see cref="PaddleCatalogOptions.ReconcileMinutes"/> (off at 0): webhooks can be missed (Paddle's sandbox retries a failed
/// delivery only 3 times within minutes), so what they would have changed is read back from the provider's API. Registered only with a payment provider.
/// </summary>
public sealed class BillingReconciler(IServiceScopeFactory scopes, IOptions<PaddleCatalogOptions> options, ILogger<BillingReconciler> logger) : BackgroundService
{
    private const int MaxPerRun = 200;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var minutes = options.Value.ReconcileMinutes;
        if (minutes <= 0) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(minutes));
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);   // let the Gateway start first
            do
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var changes = await scope.ServiceProvider.GetRequiredService<BillingService>().ReconcileAsync(MaxPerRun, stoppingToken);
                    if (changes > 0) logger.LogInformation("Billing reconciliation applied {Count} missed change(s).", changes);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Billing reconciliation failed; it runs again in {Minutes} minutes.", minutes);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
