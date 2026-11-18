using Microsoft.Extensions.Options;

namespace Awid.Runtime;

/// <summary>
/// Watches the firewall verdict while the Runtime Manager runs. The gate refuses new starts the moment the verdict is bad, but a
/// refusal is silent; this logs the change at CRITICAL (journald priority 2, which alerting can key on) and again, every
/// <see cref="RepeatEvery"/> checks, while it stays bad, and logs the recovery. <see cref="Last"/> feeds the health endpoint.
/// Running tenants are not re-protected by this: it only makes the failure visible.
/// </summary>
public sealed class FirewallMonitor(IFirewallGate gate, IOptions<RuntimeOptions> options, ILogger<FirewallMonitor> logger) : BackgroundService
{
    public const int RepeatEvery = 20;

    private bool? _lastOk;
    private int _badChecks;

    public FirewallStatusResult? Last { get; private set; }

    /// <summary>One check; logs a failure, a repeated failure or a recovery. Public so tests can drive it.</summary>
    public async Task<FirewallStatusResult> CheckOnceAsync(CancellationToken ct)
    {
        var result = await gate.CheckAsync(ct);
        Last = result;

        if (result.Ok)
        {
            if (_lastOk == false) logger.LogWarning("Firewall verification recovered: new deployments are accepted again.");
            _badChecks = 0;
        }
        else
        {
            _badChecks++;
            if (_lastOk != false || _badChecks % RepeatEvery == 0)
                logger.LogCritical("FIREWALL NOT VERIFIED ({Checks} consecutive failed check(s)): {Reason}. New deployments are refused; running tenants may be unprotected. See awid-firewall-verify.service.",
                    _badChecks, result.Reason);
        }

        _lastOk = result.Ok;
        return result;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await CheckOnceAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Firewall monitor check failed"); }
            await Task.Delay(options.Value.FirewallMonitorInterval, stoppingToken);
        }
    }
}
