using System.Net;
using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// The lifecycle service against an in-memory Docker and Caddy: deletion with injected failures (H1), the health checker and the
/// deletion running at the same time (H1), the firewall gate and restart counters (M3), and concurrent starts that collide on a deployment,
/// a hostname or a bridge prefix (M4). Concurrency tests widen the race windows with latency in the fakes; the negative controls use
/// separate lock instances to show the race really exists, so a pass proves the shared locks are what prevents it.
/// </summary>
public sealed class DeploymentServiceTests
{
    private static string Tenant(string id) => NetworkManager.NetworkName(id);

    private static async Task<Rig> RunningAsync(Action<RuntimeOptions>? configure = null, params (string Id, string Name)[] deployments)
    {
        var rig = new Rig(configure);
        foreach (var (id, name) in deployments.Length > 0 ? deployments : [(Rig.A, "my-app")])
        {
            await rig.Deployments.StartAsync(Rig.Request(id, name), default);
            rig.Registry.RecordSuccess(id);   // the first health check passed
        }
        return rig;
    }

    private static int Created(Rig rig) { lock (rig.Docker.Sync) return rig.Docker.Calls.Count(c => c.StartsWith("Containers.Create")); }

    private static void AssertGone(Rig rig, string id)
    {
        Assert.DoesNotContain(Tenant(id), rig.Docker.Containers.Keys);
        Assert.DoesNotContain(Tenant(id), rig.Docker.Networks.Keys);
        Assert.Null(rig.CaddyAdmin.Route(id));
        Assert.Null(rig.Registry.Get(id));
        Assert.False(rig.Registry.IsStopping(id));
    }

    // ---- a normal start and stop -------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_start_registers_the_container_the_route_and_the_deployment_and_a_stop_removes_all_of_it()
    {
        var rig = await RunningAsync();

        Assert.NotNull(rig.CaddyAdmin.Route(Rig.A));
        Assert.Equal(DeploymentStatus.Running, rig.Registry.Get(Rig.A)!.Status);

        await rig.Deployments.StopAsync(Rig.A, default);

        AssertGone(rig, Rig.A);
        Assert.Equal(0, rig.Locks.ActiveKeys);
    }

    [Fact]
    public async Task Starting_an_existing_or_a_stopping_deployment_is_refused()
    {
        var rig = await RunningAsync();
        await Assert.ThrowsAsync<DeploymentExistsException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));

        rig.Registry.BeginStopping(Rig.A);
        await Assert.ThrowsAsync<DeploymentStoppingException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));
    }

    // ---- H1: deletion with an injected failure -------------------------------------------------------------------------------------

    public static TheoryData<string> DeletionFailures => new() { "network-removal", "container-removal", "route-removal", "caddy-detach" };

    private static void Inject(Rig rig, string failure)
    {
        switch (failure)
        {
            case "network-removal": rig.Docker.Faults["DeleteNetworkAsync"] = new InvalidOperationException("injected: network removal failed"); break;
            case "container-removal": rig.Docker.Faults["RemoveContainerAsync"] = new InvalidOperationException("injected: container removal failed"); break;
            case "caddy-detach": rig.Docker.Faults["DisconnectNetworkAsync"] = new InvalidOperationException("injected: disconnect failed"); break;
            case "route-removal":
                rig.CaddyAdmin.Interceptor = r => r.Method == HttpMethod.Delete ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;
                break;
            default: throw new ArgumentOutOfRangeException(nameof(failure));
        }
    }

    [Theory]
    [MemberData(nameof(DeletionFailures))]
    public async Task A_delete_that_fails_part_way_leaves_the_deployment_stopping_and_the_health_checker_never_brings_it_back(string failure)
    {
        var rig = await RunningAsync();
        rig.Probe.AllUnhealthy = true;   // the container is gone or going: every probe fails
        var createdBefore = Created(rig);
        Inject(rig, failure);

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Deployments.StopAsync(Rig.A, default));

        // The registry entry is NOT lost and NOT running: it is Stopping, so nothing may touch it but the retry of the delete.
        var state = rig.Registry.Get(Rig.A)!;
        Assert.Equal(DeploymentStatus.Stopping, state.Status);
        Assert.True(rig.Registry.IsStopping(Rig.A));

        // The health checker runs repeatedly against the unhealthy deployment: it must not restart it and must not re-add the route.
        for (var i = 0; i < 5; i++) await rig.Health.RunOnceAsync(default);

        Assert.Equal(createdBefore, Created(rig));                       // no container was (re)created
        Assert.Equal(DeploymentStatus.Stopping, rig.Registry.Get(Rig.A)!.Status);
        Assert.Equal(0, rig.Registry.Get(Rig.A)!.RestartCount);
        if (failure != "route-removal") Assert.Null(rig.CaddyAdmin.Route(Rig.A));   // the route stayed removed (or, for that failure, was never removable)

        // A new start of the same deployment is refused while the delete is unfinished.
        await Assert.ThrowsAsync<DeploymentStoppingException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));

        // The retry (the failure was one-shot) finishes the job and clears everything, tombstone included.
        rig.CaddyAdmin.Interceptor = null;
        await rig.Deployments.StopAsync(Rig.A, default);
        AssertGone(rig, Rig.A);
    }

    [Fact]
    public async Task A_failed_route_removal_leaves_the_container_untouched_and_still_not_resurrected()
    {
        var rig = await RunningAsync();
        rig.Probe.AllUnhealthy = true;
        Inject(rig, "route-removal");

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Deployments.StopAsync(Rig.A, default));

        Assert.False(rig.Docker.Containers[Tenant(Rig.A)].Running);   // stopped FIRST (it can no longer be re-exposed) ...
        Assert.Contains(Tenant(Rig.A), rig.Docker.Containers.Keys);   // ... but not removed yet
        Assert.NotNull(rig.CaddyAdmin.Route(Rig.A));                  // and the route could not be removed: reported, not swallowed
        for (var i = 0; i < 3; i++) await rig.Health.RunOnceAsync(default);
        Assert.Equal(1, Created(rig));                                // still the original container
    }

    [Fact]
    public async Task A_delete_that_fails_once_per_step_then_succeeds_after_repeated_retries()
    {
        var rig = await RunningAsync();
        Inject(rig, "network-removal");
        rig.Docker.Faults["DisconnectNetworkAsync"] = new InvalidOperationException("injected: disconnect failed");

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Deployments.StopAsync(Rig.A, default));   // fails at the disconnect
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Deployments.StopAsync(Rig.A, default));   // now at the delete
        await rig.Deployments.StopAsync(Rig.A, default);                                                          // finally complete

        AssertGone(rig, Rig.A);
    }

    [Fact]
    public async Task Deleting_a_deployment_that_is_not_registered_leaves_no_tombstone_behind()
    {
        var rig = new Rig();
        await rig.Deployments.StopAsync(Rig.A, default);
        Assert.False(rig.Registry.IsStopping(Rig.A));
        Assert.Empty(rig.Registry.StoppingIds());
    }

    [Fact]
    public async Task A_failed_delete_of_an_unregistered_deployment_keeps_its_tombstone_so_it_cannot_be_started_or_repaired()
    {
        var rig = new Rig();
        rig.Docker.AddTenantNetwork(Rig.A);
        rig.Docker.Faults["DeleteNetworkAsync"] = new InvalidOperationException("boom");

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Deployments.StopAsync(Rig.A, default));

        Assert.True(rig.Registry.IsStopping(Rig.A));
        await Assert.ThrowsAsync<DeploymentStoppingException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));
    }

    // ---- H1: the health checker and the delete at the same time --------------------------------------------------------------------

    [Fact]
    public async Task A_health_probe_in_flight_while_the_deployment_is_deleted_never_restarts_it()
    {
        var rig = await RunningAsync();
        rig.Probe.AllUnhealthy = true;
        rig.Probe.Latency = TimeSpan.FromMilliseconds(250);   // the probe is still pending while the delete runs

        var health = rig.Health.RunOnceAsync(default);
        await Task.Delay(50);
        await rig.Deployments.StopAsync(Rig.A, default);      // the delete completes first
        await health;

        Assert.Equal(1, Created(rig));
        AssertGone(rig, Rig.A);
    }

    [Fact]
    public async Task A_delete_in_progress_makes_a_restart_back_off_instead_of_waiting_or_racing()
    {
        var rig = await RunningAsync();
        rig.Docker.Latency = TimeSpan.FromMilliseconds(80);

        var stop = rig.Deployments.StopAsync(Rig.A, default);
        await Task.Delay(30);
        var outcome = await rig.Deployments.TryRestartAsync(Rig.A, default);
        await stop;

        Assert.Equal(RestartOutcome.Busy, outcome);
        Assert.Equal(1, Created(rig));
        AssertGone(rig, Rig.A);
    }

    [Fact]
    public async Task A_restart_in_progress_makes_the_delete_wait_and_then_remove_what_the_restart_created()
    {
        var rig = await RunningAsync();
        rig.Docker.Latency = TimeSpan.FromMilliseconds(60);

        var restart = rig.Deployments.TryRestartAsync(Rig.A, default);
        await Task.Delay(30);
        var stop = rig.Deployments.StopAsync(Rig.A, default);
        Assert.Equal(RestartOutcome.Restarted, await restart);
        await stop;

        Assert.Equal(2, Created(rig));      // the restart did run to completion ...
        AssertGone(rig, Rig.A);              // ... and the delete removed everything it left, route included
    }

    [Fact]
    public async Task Fifteen_random_interleavings_of_health_checks_and_a_delete_always_end_clean_without_a_second_container()
    {
        var random = new Random(20261116);
        for (var i = 0; i < 15; i++)
        {
            var rig = await RunningAsync();
            rig.Probe.AllUnhealthy = true;
            rig.Probe.Latency = TimeSpan.FromMilliseconds(random.Next(0, 40));
            rig.Docker.Latency = TimeSpan.FromMilliseconds(random.Next(0, 15));

            var checks = Task.WhenAll(Enumerable.Range(0, 3).Select(async _ => { await Task.Delay(random.Next(0, 30)); await rig.Health.RunOnceAsync(default); }));
            var delete = Task.Run(async () => { await Task.Delay(random.Next(0, 60)); await rig.Deployments.StopAsync(Rig.A, default); });
            await Task.WhenAll(checks, delete);

            // A restart that happened BEFORE the delete began is legitimate and is cleaned up by it; none may happen after.
            AssertGone(rig, Rig.A);
            Assert.Equal(0, rig.Locks.ActiveKeys);
        }
    }

    // ---- M3: the firewall gate is not a failed restart -------------------------------------------------------------------------------

    [Fact]
    public async Task A_closed_firewall_gate_neither_counts_a_restart_nor_changes_the_status_nor_leads_to_crash_looping()
    {
        var rig = await RunningAsync(o => o.RestartFailuresBeforeCrashLoop = 3);
        rig.Probe.AllUnhealthy = true;
        rig.Gate.Ok = false;
        var createdBefore = Created(rig);

        for (var i = 0; i < 12; i++) await rig.Health.RunOnceAsync(default);   // far more rounds than the crash-loop limit

        var state = rig.Registry.Get(Rig.A)!;
        Assert.Equal(0, state.RestartCount);
        Assert.NotEqual(DeploymentStatus.CrashLooping, state.Status);
        Assert.NotEqual(DeploymentStatus.Failed, state.Status);
        Assert.Equal(createdBefore, Created(rig));

        // When the verdict recovers the very next round restarts the deployment normally.
        rig.Gate.Ok = true;
        await rig.Health.RunOnceAsync(default);
        Assert.Equal(1, rig.Registry.Get(Rig.A)!.RestartCount);
        Assert.Equal(createdBefore + 1, Created(rig));
    }

    [Fact]
    public async Task A_gate_that_closes_between_the_check_and_the_start_takes_the_attempt_back()
    {
        var rig = await RunningAsync();
        rig.Gate.Script.Enqueue(true);    // the service's own check passes ...
        rig.Gate.Script.Enqueue(false);   // ... the check inside the container start fails

        var outcome = await rig.Deployments.TryRestartAsync(Rig.A, default);

        Assert.Equal(RestartOutcome.GateClosed, outcome);
        Assert.Equal(0, rig.Registry.Get(Rig.A)!.RestartCount);
        Assert.Equal(DeploymentStatus.Running, rig.Registry.Get(Rig.A)!.Status);
    }

    [Fact]
    public async Task Real_restart_failures_still_lead_to_crash_looping_after_the_limit()
    {
        var rig = await RunningAsync(o => o.RestartFailuresBeforeCrashLoop = 3);
        rig.Probe.AllUnhealthy = true;
        rig.Docker.FaultsAreSticky = true;
        rig.Docker.Faults["CreateContainerAsync"] = new InvalidOperationException("docker cannot create");

        await rig.Health.RunOnceAsync(default);
        Assert.Equal(DeploymentStatus.Failed, rig.Registry.Get(Rig.A)!.Status);
        await rig.Health.RunOnceAsync(default);
        await rig.Health.RunOnceAsync(default);

        Assert.Equal(DeploymentStatus.CrashLooping, rig.Registry.Get(Rig.A)!.Status);
        var created = Created(rig);
        await rig.Health.RunOnceAsync(default);                     // crash-looping deployments are left alone
        Assert.Equal(created, Created(rig));
    }

    [Theory]
    [InlineData(DeploymentStatus.Stopping)]
    [InlineData(DeploymentStatus.Stopped)]
    [InlineData(DeploymentStatus.CrashLooping)]
    public async Task The_health_checker_ignores_deployments_that_are_not_monitored(DeploymentStatus status)
    {
        var rig = await RunningAsync();
        rig.Probe.AllUnhealthy = true;
        if (status == DeploymentStatus.Stopping) rig.Registry.BeginStopping(Rig.A); else rig.Registry.SetStatus(Rig.A, status, null);

        for (var i = 0; i < 3; i++) await rig.Health.RunOnceAsync(default);

        Assert.Empty(rig.Probe.Probed);                      // not even probed
        Assert.Equal(1, Created(rig));
        Assert.Equal(status, rig.Registry.Get(Rig.A)!.Status);
    }

    [Fact]
    public async Task A_starting_deployment_is_monitored_so_it_can_become_running()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        Assert.Equal(DeploymentStatus.Starting, rig.Registry.Get(Rig.A)!.Status);

        await rig.Health.RunOnceAsync(default);   // healthy probe

        Assert.Equal(DeploymentStatus.Running, rig.Registry.Get(Rig.A)!.Status);
    }

    // ---- start failures ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_failed_route_registration_removes_the_container_and_the_network_and_registers_nothing()
    {
        var rig = new Rig();
        rig.CaddyAdmin.Interceptor = r => r.Method == HttpMethod.Put ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains("Caddy route upsert failed", ex.Message);
        AssertGone(rig, Rig.A);
    }

    [Fact]
    public async Task A_failing_clean_up_does_not_replace_the_error_the_caller_sees()
    {
        var rig = new Rig();
        rig.Docker.FaultsAreSticky = true;
        // The route write fails, and from that moment every container removal fails too: the start's own clean-up cannot succeed.
        rig.CaddyAdmin.Interceptor = r =>
        {
            if (r.Method != HttpMethod.Put) return null;
            rig.Docker.Faults["RemoveContainerAsync"] = new InvalidOperationException("clean-up broke too");
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains("Caddy route upsert failed", ex.Message);       // the ORIGINAL problem
        Assert.DoesNotContain("clean-up broke too", ex.Message);
        Assert.Null(rig.Registry.Get(Rig.A));
    }

    // ---- M4: concurrency --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Eight_concurrent_starts_of_the_same_deployment_create_it_exactly_once()
    {
        var rig = new Rig();
        rig.Docker.Latency = TimeSpan.FromMilliseconds(10);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            try { await rig.Deployments.StartAsync(Rig.Request(Rig.A), default); return (Exception?)null; }
            catch (Exception ex) { return ex; }
        }));

        Assert.Single(results, r => r is null);
        Assert.All(results.Where(r => r is not null), r => Assert.IsType<DeploymentExistsException>(r));
        Assert.Equal(1, Created(rig));
        Assert.Single(rig.Docker.Calls.Where(c => c == $"Networks.Create {Tenant(Rig.A)}"));
        Assert.Equal(0, rig.Locks.ActiveKeys);
    }

    [Fact]
    public async Task Concurrent_starts_of_different_deployments_that_want_the_same_hostname_leave_exactly_one_route_and_one_deployment()
    {
        var rig = new Rig();
        rig.CaddyAdmin.ListLatency = TimeSpan.FromMilliseconds(80);   // every hostname check is stale by the time the write lands
        var ids = new[] { Rig.A, Rig.B, Rig.C };

        var results = await Task.WhenAll(ids.Select(async id =>
        {
            try { await rig.Deployments.StartAsync(Rig.Request(id, "shop"), default); return (Exception?)null; }
            catch (Exception ex) { return ex; }
        }));

        Assert.Single(results, r => r is null);
        Assert.All(results.Where(r => r is not null), r => Assert.IsType<CaddyClient.HostnameInUseException>(r));
        Assert.Single(rig.CaddyAdmin.HostsOf("shop.awid.tech"));                       // exactly one route serves the host
        Assert.Single(rig.Registry.GetAll());
        var winner = rig.Registry.GetAll().Single().DeploymentId;
        foreach (var id in ids.Where(i => i != winner)) AssertGone(rig, id);            // the losers left no container, network or route
        Assert.Equal(0, rig.Locks.ActiveKeys);
    }

    [Fact]
    public async Task Control_without_a_shared_hostname_lock_the_same_race_does_produce_two_routes_for_one_host()
    {
        // Two Runtime-side clients that do NOT share a lock (what the code looked like before this fix) in front of one Caddy.
        var rig = new Rig();
        rig.CaddyAdmin.ListLatency = TimeSpan.FromMilliseconds(80);
        var options = Microsoft.Extensions.Options.Options.Create(rig.Options);
        var first = new CaddyClient(new HandlerFactory(rig.CaddyAdmin), rig.Gate, options, new KeyedLocks(), Microsoft.Extensions.Logging.Abstractions.NullLogger<CaddyClient>.Instance);
        var second = new CaddyClient(new HandlerFactory(rig.CaddyAdmin), rig.Gate, options, new KeyedLocks(), Microsoft.Extensions.Logging.Abstractions.NullLogger<CaddyClient>.Instance);

        await Task.WhenAll(first.UpsertRouteAsync(Rig.A, "shop", "172.31.2.5", 8080, default), second.UpsertRouteAsync(Rig.B, "shop", "172.31.3.5", 8080, default));

        Assert.Equal(2, rig.CaddyAdmin.HostsOf("shop.awid.tech").Count);   // a hostname takeover: the later insert shadows the earlier
    }

    [Fact]
    public async Task Concurrent_starts_whose_ids_share_the_bridge_prefix_let_exactly_one_win_with_a_clear_error()
    {
        var rig = new Rig();
        rig.Docker.Latency = TimeSpan.FromMilliseconds(40);

        var results = await Task.WhenAll(new[] { Rig.A, Rig.CollidesWithA }.Select(async id =>
        {
            try { await rig.Deployments.StartAsync(Rig.Request(id, id == Rig.A ? "app-a" : "app-b"), default); return (Exception?)null; }
            catch (Exception ex) { return ex; }
        }));

        Assert.Single(results, r => r is null);
        Assert.Single(results, r => r is BridgeNameCollisionException);   // not an obscure Docker error
        Assert.Single(rig.Docker.Networks.Keys, k => k.StartsWith("deploy-"));
        Assert.Single(rig.Registry.GetAll());
    }

    [Fact]
    public async Task Control_without_a_shared_bridge_lock_the_prefix_race_ends_in_a_raw_docker_error_instead()
    {
        var rig = new Rig();
        rig.Docker.Latency = TimeSpan.FromMilliseconds(40);
        var options = Microsoft.Extensions.Options.Options.Create(rig.Options);
        var one = new NetworkManager(rig.Docker.Client, rig.Gate, options, new KeyedLocks(), Microsoft.Extensions.Logging.Abstractions.NullLogger<NetworkManager>.Instance);
        var two = new NetworkManager(rig.Docker.Client, rig.Gate, options, new KeyedLocks(), Microsoft.Extensions.Logging.Abstractions.NullLogger<NetworkManager>.Instance);

        var results = await Task.WhenAll(new[] { (one, Rig.A), (two, Rig.CollidesWithA) }.Select(async t =>
        {
            try { await t.Item1.EnsureNetworkAsync(t.Item2, default); return (Exception?)null; }
            catch (Exception ex) { return ex; }
        }));

        var failure = Assert.Single(results, r => r is not null);
        Assert.IsNotType<BridgeNameCollisionException>(failure);   // both passed the collision check; only Docker stopped the second
    }

    [Fact]
    public async Task Concurrent_starts_of_unrelated_deployments_all_succeed()
    {
        var rig = new Rig();
        rig.Docker.Latency = TimeSpan.FromMilliseconds(10);

        await Task.WhenAll(new[] { (Rig.A, "app-a"), (Rig.B, "app-b"), (Rig.C, "app-c") }.Select(t => rig.Deployments.StartAsync(Rig.Request(t.Item1, t.Item2), default)));

        Assert.Equal(3, rig.Registry.GetAll().Count);
        Assert.Equal(3, Created(rig));
        Assert.Equal(0, rig.Locks.ActiveKeys);
    }

    [Fact]
    public async Task Locks_are_released_after_every_failure_so_nothing_deadlocks()
    {
        var rig = new Rig();
        rig.Gate.Ok = false;
        await Assert.ThrowsAsync<FirewallNotVerifiedException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));
        Assert.Equal(0, rig.Locks.ActiveKeys);

        rig.Gate.Ok = true;
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);   // not blocked by the earlier failure
    }

    // ---- found by the mutation check: paths a first version of the tests did not pin ------------------------------------------------------

    [Theory]
    [InlineData(DeploymentStatus.Stopping)]
    [InlineData(DeploymentStatus.Stopped)]
    [InlineData(DeploymentStatus.CrashLooping)]
    public async Task A_restart_requested_directly_for_a_deployment_that_is_not_monitored_does_nothing(DeploymentStatus status)
    {
        // Not through the health checker (which already skips these): TryRestartAsync itself must refuse, because the reconciler and any
        // future caller reach it too.
        var rig = await RunningAsync();
        if (status == DeploymentStatus.Stopping) rig.Registry.BeginStopping(Rig.A); else rig.Registry.SetStatus(Rig.A, status, null);
        var createdBefore = Created(rig);

        var outcome = await rig.Deployments.TryRestartAsync(Rig.A, default);

        Assert.Equal(RestartOutcome.Skipped, outcome);
        Assert.Equal(createdBefore, Created(rig));
        Assert.Equal(status, rig.Registry.Get(Rig.A)!.Status);
        Assert.Equal(0, rig.Registry.Get(Rig.A)!.RestartCount);
    }

    [Fact]
    public async Task A_closed_gate_never_pushes_a_deployment_over_the_crash_loop_limit_even_when_it_is_close_to_it()
    {
        var rig = await RunningAsync(o => o.RestartFailuresBeforeCrashLoop = 3);
        rig.Probe.AllUnhealthy = true;
        rig.Docker.FaultsAreSticky = true;
        rig.Docker.Faults["CreateContainerAsync"] = new InvalidOperationException("docker cannot create");
        await rig.Health.RunOnceAsync(default);
        await rig.Health.RunOnceAsync(default);
        Assert.Equal(2, rig.Registry.Get(Rig.A)!.RestartCount);              // two real failures; the limit is 3, so the NEXT counted attempt trips it

        rig.Docker.Faults.Clear();
        rig.Gate.Ok = false;
        for (var i = 0; i < 6; i++) await rig.Health.RunOnceAsync(default);   // the firewall is down, not the deployment

        var state = rig.Registry.Get(Rig.A)!;
        Assert.Equal(2, state.RestartCount);
        Assert.NotEqual(DeploymentStatus.CrashLooping, state.Status);
        Assert.Equal(DeploymentStatus.Failed, state.Status);                  // unchanged: the last real outcome

        rig.Gate.Ok = true;
        await rig.Health.RunOnceAsync(default);                                // with the gate back, the next attempt IS counted: the third of three
        Assert.Equal(DeploymentStatus.CrashLooping, rig.Registry.Get(Rig.A)!.Status);   // the limit is reached by a real attempt, not by the gate
        Assert.Equal(3, rig.Registry.Get(Rig.A)!.RestartCount);
    }
}
