using System.Net;
using System.Text.Json;
using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// N2: a start that is in flight (an image pull can take minutes) is a Starting deployment, not a missing one. It is registered as provisioning
/// BEFORE the pull; the health checker and the reconciler leave it alone; a delete cancels it instead of waiting behind it; a failed or cancelled start
/// removes everything it created and restores what was registered before.
/// </summary>
public sealed class StartDeleteRaceTests
{
    private static string Tenant(string id) => ContainerManager.ContainerName(id);

    private static async Task Eventually(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition(), what);
    }

    private static async Task<(Rig Rig, TaskCompletionSource Release, Task<StartResponse> Start)> StartPullingAsync()
    {
        var rig = new Rig();
        var release = new TaskCompletionSource();
        rig.Docker.PullBlock = release.Task;
        var start = rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        await Eventually(() => rig.Docker.PullAuths.Count == 1, "the start never reached the pull");
        return (rig, release, start);
    }

    [Fact]
    public async Task A_start_that_is_pulling_is_registered_as_Starting_before_the_pull_completes()
    {
        var (rig, release, start) = await StartPullingAsync();

        var state = rig.Registry.Get(Rig.A);
        Assert.NotNull(state);
        Assert.True(state!.Provisioning);
        Assert.Equal(DeploymentStatus.Starting, state.Status);
        Assert.Equal("", state.ContainerId);                       // no container yet

        release.SetResult();
        await start;
        Assert.False(rig.Registry.Get(Rig.A)!.Provisioning);       // the placeholder became a normal entry
        Assert.NotEqual("", rig.Registry.Get(Rig.A)!.ContainerId);
    }

    [LinuxFact]
    public async Task The_status_endpoint_reports_Starting_for_a_start_in_flight_instead_of_404()
    {
        var rig = new Rig();
        var release = new TaskCompletionSource();
        rig.Docker.PullBlock = release.Task;
        await using var host = await RuntimeApiHost.StartAsync(rig);
        var post = host.PostAsync(Rig.Request(Rig.A));
        await Eventually(() => rig.Docker.PullAuths.Count == 1, "the start never reached the pull");

        var response = await host.GetAsync(Rig.A);               // what the Deploy API's reconciliation asks while the pull is under way

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);   // not 404: the Deploy API must not conclude "orphaned"
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var status = body.GetProperty("status");
        Assert.Equal("Starting", status.ValueKind == JsonValueKind.Number ? ((DeploymentStatus)status.GetInt32()).ToString() : status.GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("containerId").ValueKind);

        release.SetResult();
        Assert.Equal(HttpStatusCode.Created, (await post).StatusCode);
    }

    [Fact]
    public async Task The_health_checker_leaves_a_start_in_flight_alone_even_when_everything_looks_unhealthy()
    {
        var (rig, release, start) = await StartPullingAsync();
        rig.Probe.AllUnhealthy = true;

        for (var i = 0; i < 5; i++) await rig.Health.RunOnceAsync(default);

        Assert.Empty(rig.Probe.Probed);                            // nothing was even probed (there is no address yet)
        Assert.Equal(0, rig.Registry.Get(Rig.A)!.RestartCount);
        Assert.Equal(1, rig.Docker.PullAuths.Count);               // and no second start was triggered

        release.SetResult();
        await start;
    }

    [Fact]
    public async Task The_reconciler_skips_a_start_in_flight_and_changes_nothing()
    {
        var (rig, release, start) = await StartPullingAsync();

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Contains(Rig.A, report.Skipped);                    // the deployment lock is held by the start
        Assert.False(report.Changed);

        release.SetResult();
        await start;
        Assert.NotNull(rig.CaddyAdmin.Route(Rig.A));
    }

    [Fact]
    public async Task A_delete_cancels_the_start_that_is_pulling_and_leaves_nothing_behind()
    {
        var (rig, _, start) = await StartPullingAsync();           // the pull is never released

        await rig.Deployments.StopAsync(Rig.A, default).WaitAsync(TimeSpan.FromSeconds(10));   // does not wait behind the pull

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
        Assert.Null(rig.Registry.Get(Rig.A));
        Assert.False(rig.Registry.IsStopping(Rig.A));
    }

    [Fact]
    public async Task A_delete_that_arrives_while_the_start_waits_for_the_deployment_lock_cancels_it_as_well()
    {
        var rig = new Rig();
        var held = await rig.Locks.LockAsync(KeyedLocks.DeploymentKey(Rig.A));   // some other lifecycle operation holds the deployment
        var start = rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        await Task.Delay(50);

        var stop = rig.Deployments.StopAsync(Rig.A, default);
        held.Dispose();

        await stop.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);
        Assert.Null(rig.Registry.Get(Rig.A));
    }

    [Fact]
    public async Task A_cancelled_start_cleans_up_a_network_it_had_created()
    {
        var (rig, _, start) = await StartPullingAsync();
        Assert.Contains(Tenant(Rig.A), rig.Docker.Networks.Keys);   // created before the pull

        await rig.Deployments.StopAsync(Rig.A, default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);

        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);
    }

    [Fact]
    public async Task The_caller_cancelling_a_start_also_cleans_up()
    {
        var rig = new Rig();
        rig.Docker.PullBlock = new TaskCompletionSource().Task;
        using var cts = new CancellationTokenSource();
        var start = rig.Deployments.StartAsync(Rig.Request(Rig.A), cts.Token);
        await Eventually(() => rig.Docker.PullAuths.Count == 1, "the start never reached the pull");

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.Null(rig.Registry.Get(Rig.A));
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);
    }

    [Fact]
    public async Task A_failed_start_removes_the_placeholder_and_brings_back_what_was_registered_before()
    {
        var rig = new Rig();
        rig.Registry.Register(Rig.Request(Rig.A), "old-container", "172.31.9.9");
        rig.Registry.SetStatus(Rig.A, DeploymentStatus.Failed, "earlier failure");
        rig.Docker.AutoRegistry = false;                           // the new start fails at the pull

        await Assert.ThrowsAsync<ImagePullException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));

        var state = rig.Registry.Get(Rig.A)!;
        Assert.False(state.Provisioning);
        Assert.Equal((DeploymentStatus.Failed, "old-container"), (state.Status, state.ContainerId));
    }

    [Fact]
    public async Task A_failed_start_of_a_new_deployment_leaves_no_registry_entry()
    {
        var rig = new Rig();
        rig.Docker.AutoRegistry = false;
        await Assert.ThrowsAsync<ImagePullException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));
        Assert.Null(rig.Registry.Get(Rig.A));
    }

    [Fact]
    public async Task A_start_whose_route_fails_leaves_no_registry_entry_container_network_or_route()
    {
        var rig = new Rig();
        rig.CaddyAdmin.Interceptor = r => r.Method == HttpMethod.Patch || r.Method == HttpMethod.Put ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));
        rig.CaddyAdmin.Interceptor = null;

        Assert.Null(rig.Registry.Get(Rig.A));
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
    }

    // ---- a start that arrives AFTER its delete (Stage 1.3 audit) -----------------------------------------------------------------------------

    [Fact]
    public async Task A_start_that_was_delayed_in_flight_and_arrives_after_the_delete_completed_creates_nothing()
    {
        // The Deploy API sent a start; the user deleted the (listed, still starting) deployment; the delete reached the Runtime Manager FIRST and was
        // answered "nothing there" (confirmed). The late start must not create a deployment nobody wants and nobody will ever clean up.
        var rig = new Rig();
        await rig.Deployments.StopAsync(Rig.A, default);                       // the delete overtook the start: nothing to remove, confirmed
        var callsBefore = rig.Docker.Calls.Count;

        await Assert.ThrowsAsync<DeploymentDeletedException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));

        Assert.Equal(callsBefore, rig.Docker.Calls.Count);                      // not one Docker call: no network, no pull, no container
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
        Assert.Null(rig.Registry.Get(Rig.A));
        Assert.Empty(rig.Docker.PullAuths);
    }

    [Fact]
    public async Task A_deployment_that_was_started_and_then_deleted_cannot_be_started_again_by_a_late_duplicate_request()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        await rig.Deployments.StopAsync(Rig.A, default);

        await Assert.ThrowsAsync<DeploymentDeletedException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));

        Assert.DoesNotContain(ContainerManager.ContainerName(Rig.A), rig.Docker.Containers.Keys);
    }

    [Fact]
    public async Task Only_the_deleted_deployment_is_remembered_not_others()
    {
        var rig = new Rig();
        await rig.Deployments.StopAsync(Rig.A, default);

        await rig.Deployments.StartAsync(Rig.Request(Rig.B, "other-app"), default);   // a different deployment is unaffected

        Assert.NotNull(rig.Registry.Get(Rig.B));
    }

    [Fact]
    public async Task A_delete_that_failed_halfway_does_not_count_as_a_completed_delete()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        rig.Docker.Faults["DeleteNetworkAsync"] = new InvalidOperationException("injected");
        await Assert.ThrowsAnyAsync<Exception>(() => rig.Deployments.StopAsync(Rig.A, default));

        Assert.False(rig.Registry.WasRecentlyDeleted(Rig.A));                    // not completed: it is still "being deleted", not "deleted"
        Assert.True(rig.Registry.IsStopping(Rig.A));
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public void A_remembered_deletion_expires_so_the_memory_stays_bounded()
    {
        var clock = new Clock();
        var registry = new DeploymentRegistry(clock);
        registry.MarkDeleted(Rig.A);

        Assert.True(registry.WasRecentlyDeleted(Rig.A));
        clock.Advance(DeploymentRegistry.RecentlyDeletedFor - TimeSpan.FromSeconds(1));
        Assert.True(registry.WasRecentlyDeleted(Rig.A));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(registry.WasRecentlyDeleted(Rig.A));

        registry.MarkDeleted(Rig.B);                                              // pruning happens on the next write
        Assert.False(registry.WasRecentlyDeleted(Rig.A));
        Assert.True(registry.WasRecentlyDeleted(Rig.B));
    }

    [Fact]
    public void Removing_an_entry_without_a_delete_does_not_mark_it_deleted()
    {
        var registry = new DeploymentRegistry();
        registry.Register(Rig.Request(Rig.A), "c", "172.31.1.2");
        registry.Remove(Rig.A);                                                   // what the restart simulation in the tests does
        Assert.False(registry.WasRecentlyDeleted(Rig.A));
    }

    [LinuxFact]
    public async Task The_start_endpoint_answers_409_for_a_start_that_arrives_after_its_delete()
    {
        await using var host = await RuntimeApiHost.StartAsync(new Rig());
        Assert.Equal(HttpStatusCode.NoContent, (await host.DeleteAsync(Rig.A)).StatusCode);

        var response = await host.PostAsync(Rig.Request(Rig.A));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("was deleted", await response.Content.ReadAsStringAsync());
    }

    // ---- everything at once ---------------------------------------------------------------------------------------------------------

    private static void AssertConsistent(Rig rig, string id)
    {
        var container = rig.Docker.Containers.TryGetValue(Tenant(id), out var c) ? c : null;
        var network = rig.Docker.Networks.ContainsKey(Tenant(id));
        var route = rig.CaddyAdmin.Route(id) is not null;
        var state = rig.Registry.Get(id);

        var absent = container is null && !network && !route && state is null && !rig.Registry.IsStopping(id);
        var present = container is { Running: true } && network && route && state is { Provisioning: false } && !rig.Registry.IsStopping(id);
        Assert.True(absent || present,
            $"partial deployment: container={(container is null ? "none" : container.Running ? "running" : "exited")} network={network} route={route} registry={(state is null ? "none" : state.Status + (state.Provisioning ? "/provisioning" : ""))} stopping={rig.Registry.IsStopping(id)}");
    }

    [Fact]
    public async Task Concurrent_start_delete_reconcile_and_health_checks_never_leave_a_partial_deployment()
    {
        for (var round = 0; round < 25; round++)
        {
            var rig = new Rig();
            rig.Docker.Latency = TimeSpan.FromMilliseconds(3);
            var delay = (round % 5) * 4;   // the delete lands at a different point of the start in each round

            var start = Task.Run(async () => { try { await rig.Deployments.StartAsync(Rig.Request(Rig.A), default); } catch (Exception) { /* cancelled or refused: fine */ } });
            var stop = Task.Run(async () => { await Task.Delay(delay); try { await rig.Deployments.StopAsync(Rig.A, default); } catch (Exception) { } });
            var others = Task.Run(async () =>
            {
                for (var i = 0; i < 4; i++) { await rig.Reconciler.ReconcileAsync(default); await rig.Health.RunOnceAsync(default); await Task.Delay(3); }
            });
            await Task.WhenAll(start, stop, others);

            // A delete that ran before the start began leaves the start to succeed; one that ran later removes it. Either is fine; a half-state is not.
            AssertConsistent(rig, Rig.A);
            await rig.Reconciler.ReconcileAsync(default);
            AssertConsistent(rig, Rig.A);
        }
    }

    [Fact]
    public async Task Concurrent_starts_of_the_same_deployment_start_it_once()
    {
        var rig = new Rig();
        rig.Docker.Latency = TimeSpan.FromMilliseconds(10);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            try { await rig.Deployments.StartAsync(Rig.Request(Rig.A), default); return (Exception?)null; }
            catch (Exception ex) { return ex; }
        }));

        Assert.Single(results, r => r is null);
        Assert.All(results.Where(r => r is not null), r => Assert.IsType<DeploymentExistsException>(r));
        Assert.Equal(1, rig.Docker.Calls.Count(c => c.StartsWith("Containers.Create")));
    }
}
