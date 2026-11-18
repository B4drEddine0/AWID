using Awid.Runtime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Runtime;

/// <summary>M2: a bad firewall verdict is made visible (CRITICAL log entries that alerting can key on), not just silently enforced.</summary>
public sealed class FirewallMonitorTests
{
    private static (FirewallMonitor Monitor, FakeGate Gate, CapturingLogger<FirewallMonitor> Log) Create()
    {
        var gate = new FakeGate();
        var log = new CapturingLogger<FirewallMonitor>();
        return (new FirewallMonitor(gate, Options.Create(new RuntimeOptions { FirewallMonitorInterval = TimeSpan.FromMilliseconds(20) }), log), gate, log);
    }

    [Fact]
    public async Task A_good_verdict_logs_nothing()
    {
        var (monitor, _, log) = Create();
        for (var i = 0; i < 5; i++) Assert.True((await monitor.CheckOnceAsync(default)).Ok);
        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task The_first_bad_verdict_is_logged_at_critical_with_the_reason_and_the_consequence()
    {
        var (monitor, gate, log) = Create();
        gate.Ok = false;

        await monitor.CheckOnceAsync(default);

        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Critical, entry.Level);
        Assert.Contains("FIREWALL NOT VERIFIED", entry.Message);
        Assert.Contains("refused", entry.Message);
        Assert.False(monitor.Last!.Ok);
    }

    [Fact]
    public async Task A_verdict_that_stays_bad_is_repeated_every_n_checks_not_on_every_check()
    {
        var (monitor, gate, log) = Create();
        gate.Ok = false;

        for (var i = 0; i < FirewallMonitor.RepeatEvery * 2; i++) await monitor.CheckOnceAsync(default);

        Assert.Equal(3, log.Count(LogLevel.Critical));   // the first, then at the 20th and the 40th
    }

    [Fact]
    public async Task A_recovery_is_logged_once_and_a_new_failure_is_reported_again()
    {
        var (monitor, gate, log) = Create();
        gate.Ok = false; await monitor.CheckOnceAsync(default);
        gate.Ok = true; await monitor.CheckOnceAsync(default); await monitor.CheckOnceAsync(default);
        gate.Ok = false; await monitor.CheckOnceAsync(default);

        Assert.Equal(2, log.Count(LogLevel.Critical));
        Assert.Equal(1, log.Count(LogLevel.Warning));
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("recovered"));
    }

    [Fact]
    public async Task The_background_loop_keeps_checking_and_stops_when_asked()
    {
        var (monitor, gate, _) = Create();
        gate.Ok = false;

        await monitor.StartAsync(default);
        for (var i = 0; i < 50 && monitor.Last is null; i++) await Task.Delay(20);
        await monitor.StopAsync(default);

        Assert.NotNull(monitor.Last);
        Assert.False(monitor.Last!.Ok);
    }
}
