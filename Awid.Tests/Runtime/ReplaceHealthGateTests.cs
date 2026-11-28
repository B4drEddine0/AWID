using System.Net;
using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// A replacement (an update of a running deployment) must not leave a broken version in place of a working one. The new container has to answer its health path with a success status
/// before the replacement is accepted; if it never does (or stops running), the attempt is rolled back like any other failure after the old container was removed: the new container is
/// removed, the previous request is started again and routed, and the caller learns that the previous version is back. Found on the real Runtime (2026-11-26): an update to an image whose
/// /health always answered 503 was accepted, served 503 publicly and was only restarted in a loop; the previous version was never restored.
/// </summary>
public sealed class ReplaceHealthGateTests
{
    private static string Tenant(string id) => ContainerManager.ContainerName(id);

    private static readonly string NewDigest = "sha256:" + new string('1', 64);

    private static StartRequest Old() => Rig.Request(Rig.A);

    private static StartRequest New() =>
        Rig.Request(Rig.A, "my-app", b => { b.ImageRef = Rig.Image("app2", digest: NewDigest); b.Port = 9090; });

    private static async Task<Rig> RunningAsync(Action<RuntimeOptions>? configure = null)
    {
        var rig = new Rig(o =>
        {
            o.ReplaceHealthTimeout = TimeSpan.FromMilliseconds(400);
            o.ReplaceHealthPollInterval = TimeSpan.FromMilliseconds(20);
            configure?.Invoke(o);
        });
        await rig.Deployments.StartAsync(Old(), default);
        rig.Registry.RecordSuccess(Rig.A);
        rig.Probe.Probed.Clear();
        rig.Probe.Paths.Clear();
        return rig;
    }

    [Fact]
    public async Task A_new_version_that_is_healthy_replaces_the_old_one_and_is_Running_at_once()
    {
        var rig = await RunningAsync();

        await rig.Deployments.ReplaceAsync(New(), default);

        ReplaceTests.AssertConsistent(rig, Rig.A, New());
        var state = rig.Registry.Get(Rig.A)!;
        Assert.Equal(DeploymentStatus.Running, state.Status);                                  // it passed the check just now: no 30-second "starting" window
        Assert.Equal(state.ContainerIp, Assert.Single(rig.Probe.Probed));                       // exactly one probe, at the NEW address
        Assert.Equal("/health", Assert.Single(rig.Probe.Paths));                                // on the deployment's health path
    }

    [Fact]
    public async Task A_new_version_that_never_becomes_healthy_is_rolled_back_and_its_route_is_never_written()
    {
        var rig = await RunningAsync();
        var oldContainer = rig.Registry.Get(Rig.A)!.ContainerId;
        rig.Probe.AllUnhealthy = true;
        var routeWrites = rig.CaddyAdmin.Log.Count;

        var failure = await Assert.ThrowsAsync<ReplaceFailedException>(() => rig.Deployments.ReplaceAsync(New(), default));

        Assert.True(failure.RolledBack);
        var cause = Assert.IsType<ReplacementUnhealthyException>(failure.InnerException);
        Assert.Contains("/health", cause.Message);
        Assert.Contains("HTTP 503", cause.Message);
        ReplaceTests.AssertConsistent(rig, Rig.A, Old());                                       // the previous request runs again, registered and routed
        Assert.NotEqual(oldContainer, rig.Registry.Get(Rig.A)!.ContainerId);                    // a new container from the previous request (the old one was removed first)
        Assert.Single(rig.Docker.Containers.Keys.Where(k => k == Tenant(Rig.A)));                // the unhealthy one is gone
        // The only route write after the replacement began is the restoration: it points at the restored container, never at the unhealthy one.
        Assert.Single(rig.CaddyAdmin.Log.Skip(routeWrites).Where(c => c.StartsWith("PATCH ")));
    }

    [Fact]
    public async Task A_new_version_that_needs_a_moment_is_waited_for()
    {
        var rig = await RunningAsync(o => o.ReplaceHealthTimeout = TimeSpan.FromSeconds(5));
        rig.Probe.FailFirst = 4;

        await rig.Deployments.ReplaceAsync(New(), default);

        ReplaceTests.AssertConsistent(rig, Rig.A, New());
        Assert.Equal(5, rig.Probe.Probed.Count);                                                // four 503s, then the first success
        Assert.Equal(DeploymentStatus.Running, rig.Registry.Get(Rig.A)!.Status);
    }

    [Fact]
    public async Task A_new_version_that_stops_running_fails_at_once_without_waiting_for_the_timeout()
    {
        var rig = await RunningAsync(o => o.ReplaceHealthTimeout = TimeSpan.FromMinutes(5));
        rig.Probe.AllUnhealthy = true;
        rig.Probe.OnProbe = _ => { lock (rig.Docker.Sync) rig.Docker.Containers[Tenant(Rig.A)].Running = false; };   // it crashes while the first probe is in flight
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var failure = await Assert.ThrowsAsync<ReplaceFailedException>(() => rig.Deployments.ReplaceAsync(New(), default));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "it must not wait for the 5-minute timeout");
        Assert.True(failure.RolledBack);
        Assert.Contains("stopped running", failure.InnerException!.Message);
        rig.Probe.OnProbe = null;
        ReplaceTests.AssertConsistent(rig, Rig.A, Old());
    }

    [Fact]
    public async Task A_delete_while_the_new_version_is_being_waited_for_cancels_the_replacement_and_wins()
    {
        var rig = await RunningAsync(o => o.ReplaceHealthTimeout = TimeSpan.FromMinutes(5));
        rig.Probe.AllUnhealthy = true;

        var replace = rig.Deployments.ReplaceAsync(New(), default);
        for (var i = 0; i < 500 && rig.Probe.Probed.Count == 0; i++) await Task.Delay(10);
        Assert.NotEmpty(rig.Probe.Probed);                                                      // it is waiting on the health probe now

        await rig.Deployments.StopAsync(Rig.A, default);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replace);
        ReplaceTests.AssertGone(rig, Rig.A);                                                    // nothing restored, nothing left behind
    }

    [Fact]
    public async Task A_caller_that_goes_away_while_the_new_version_is_waited_for_still_gets_the_previous_version_back()
    {
        var rig = await RunningAsync(o => o.ReplaceHealthTimeout = TimeSpan.FromMinutes(5));
        rig.Probe.AllUnhealthy = true;
        using var caller = new CancellationTokenSource();

        var replace = rig.Deployments.ReplaceAsync(New(), caller.Token);
        for (var i = 0; i < 500 && rig.Probe.Probed.Count == 0; i++) await Task.Delay(10);
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replace);
        rig.Probe.AllUnhealthy = false;
        ReplaceTests.AssertConsistent(rig, Rig.A, Old());                                       // the previous container is back before the caller learns it
    }

    [LinuxFact]
    public async Task The_API_answers_422_with_X_Awid_Rolled_Back_true_when_the_new_version_does_not_become_healthy()
    {
        var rig = await RunningAsync();
        rig.Probe.AllUnhealthy = true;
        await using var host = await RuntimeApiHost.StartAsync(rig);

        var response = await host.PutAsync(Rig.A, New());

        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        Assert.Equal("true", response.Headers.GetValues("X-Awid-Rolled-Back").Single());
        Assert.Contains("did not answer /health", await response.Content.ReadAsStringAsync());
        ReplaceTests.AssertConsistent(rig, Rig.A, Old());
    }
}
