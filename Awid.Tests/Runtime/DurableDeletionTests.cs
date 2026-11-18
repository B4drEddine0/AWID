using System.Net;
using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// N1 (Runtime Manager side): a delete that is interrupted at ANY step, followed by a Runtime Manager restart (empty registry, no tombstone; Docker and
/// Caddy keep their state), must never publish the deployment again, and a retry of the delete (what the Deploy API does until it gets 204) finishes it.
///
/// The teardown stops the container FIRST: an exited container is never re-exposed by the reconciler, so the in-memory tombstone is not what protects a
/// deleted deployment across a restart. A restart is simulated with a second <see cref="Rig"/> on the same <see cref="FakeDocker"/> and <see cref="FakeCaddy"/>;
/// a real process kill is a Stage 2 check.
/// </summary>
public sealed class DurableDeletionTests
{
    private static string Tenant(string id) => ContainerManager.ContainerName(id);

    public enum Step { Stop, RouteRemoval, ContainerRemoval, NetworkRemoval }

    private static async Task<Rig> RunningAsync()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        Assert.NotNull(rig.CaddyAdmin.Route(Rig.A));
        return rig;
    }

    /// <summary>Makes the NEXT teardown fail at <paramref name="step"/> (one-shot); returns a way to clear a Caddy fault.</summary>
    private static void FailAt(Rig rig, Step step)
    {
        switch (step)
        {
            case Step.Stop: rig.Docker.Faults["StopContainerAsync"] = new InvalidOperationException("injected: stop failed"); break;
            case Step.RouteRemoval:
                rig.CaddyAdmin.Interceptor = r => r.Method == HttpMethod.Delete ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;
                break;
            case Step.ContainerRemoval: rig.Docker.Faults["RemoveContainerAsync"] = new InvalidOperationException("injected: remove failed"); break;
            case Step.NetworkRemoval: rig.Docker.Faults["DeleteNetworkAsync"] = new InvalidOperationException("injected: network removal failed"); break;
        }
    }

    private static bool Exposed(Rig rig, string id) =>
        rig.CaddyAdmin.Route(id) is not null || (rig.Docker.Containers.TryGetValue(Tenant(id), out var c) && c.Running);

    private static void AssertGone(Rig rig, string id)
    {
        Assert.DoesNotContain(Tenant(id), rig.Docker.Containers.Keys);
        Assert.DoesNotContain(Tenant(id), rig.Docker.Networks.Keys);
        Assert.Null(rig.CaddyAdmin.Route(id));
        Assert.Null(rig.Registry.Get(id));
        Assert.False(rig.Registry.IsStopping(id));
        Assert.Empty(rig.Docker.Volumes);
    }

    [Theory]
    [InlineData(Step.RouteRemoval)]
    [InlineData(Step.ContainerRemoval)]
    [InlineData(Step.NetworkRemoval)]
    public async Task A_delete_interrupted_after_the_stop_is_never_published_again_by_a_restarted_runtime_manager(Step step)
    {
        var rig = await RunningAsync();
        FailAt(rig, step);
        await Assert.ThrowsAnyAsync<Exception>(() => rig.Deployments.StopAsync(Rig.A, default));
        rig.CaddyAdmin.Interceptor = null;

        // Runtime Manager restart: nothing in memory survives, so no tombstone and no registry entry. Docker and Caddy keep what they have.
        var restarted = new Rig(docker: rig.Docker, caddy: rig.CaddyAdmin);
        var report = await restarted.Reconciler.ReconcileAsync(default);

        Assert.Empty(report.RoutesUpserted);                                                   // never re-published ...
        Assert.Empty(report.Reattached);                                                       // ... and Caddy is never re-attached to it
        Assert.False(Exposed(restarted, Rig.A), "the deleted deployment is reachable again after the restart");
        Assert.Null(restarted.Registry.Get(Rig.A));                                            // and nothing is registered for health checks

        // Health checks and several more rounds change nothing either.
        restarted.Probe.AllUnhealthy = true;
        for (var i = 0; i < 3; i++) { await restarted.Health.RunOnceAsync(default); await restarted.Reconciler.ReconcileAsync(default); }
        Assert.False(Exposed(restarted, Rig.A));
        Assert.DoesNotContain(restarted.Docker.Calls.Skip(rig.Docker.Calls.Count), c => c.StartsWith("Containers.Create") || c.StartsWith("Containers.Start"));

        // The retry (the Deploy API repeats the delete until it is confirmed) finishes the job, whatever was left.
        await restarted.Deployments.StopAsync(Rig.A, default);
        AssertGone(restarted, Rig.A);
    }

    [Fact]
    public async Task A_delete_that_failed_before_the_stop_changed_nothing_so_nothing_was_republished_and_the_retry_completes()
    {
        var rig = await RunningAsync();
        FailAt(rig, Step.Stop);
        await Assert.ThrowsAnyAsync<Exception>(() => rig.Deployments.StopAsync(Rig.A, default));

        var restarted = new Rig(docker: rig.Docker, caddy: rig.CaddyAdmin);
        var report = await restarted.Reconciler.ReconcileAsync(default);

        // The delete never took effect (the container still runs and the route still exists): there is nothing to "republish", and the reconciler
        // changes nothing. Only the retry of the delete removes it.
        Assert.Empty(report.RoutesUpserted); Assert.Empty(report.Reattached); Assert.Empty(report.StopsFinished);   // nothing was changed about its exposure ...
        Assert.Equal([Rig.A], report.Adopted);                                       // ... it is a running tenant like any other, so the restarted Runtime Manager takes it back
        Assert.True(restarted.Docker.Containers[Tenant(Rig.A)].Running);
        Assert.NotNull(restarted.CaddyAdmin.Route(Rig.A));

        await restarted.Deployments.StopAsync(Rig.A, default);
        AssertGone(restarted, Rig.A);
    }

    [Theory]
    [InlineData(Step.Stop)]
    [InlineData(Step.RouteRemoval)]
    [InlineData(Step.ContainerRemoval)]
    [InlineData(Step.NetworkRemoval)]
    public async Task A_delete_that_failed_at_any_step_is_completed_by_repeating_it_in_the_same_process(Step step)
    {
        var rig = await RunningAsync();
        FailAt(rig, step);
        await Assert.ThrowsAnyAsync<Exception>(() => rig.Deployments.StopAsync(Rig.A, default));
        Assert.True(rig.Registry.IsStopping(Rig.A));                                   // marked before anything was touched
        rig.CaddyAdmin.Interceptor = null;

        await rig.Deployments.StopAsync(Rig.A, default);                              // the repeat: idempotent, continues where it stopped

        AssertGone(rig, Rig.A);
    }

    [Theory]
    [InlineData(Step.Stop)]
    [InlineData(Step.RouteRemoval)]
    [InlineData(Step.ContainerRemoval)]
    [InlineData(Step.NetworkRemoval)]
    public async Task A_delete_repeated_to_a_restarted_runtime_manager_completes_it_even_without_any_memory_of_the_first(Step step)
    {
        var rig = await RunningAsync();
        FailAt(rig, step);
        await Assert.ThrowsAnyAsync<Exception>(() => rig.Deployments.StopAsync(Rig.A, default));
        rig.CaddyAdmin.Interceptor = null;
        var restarted = new Rig(docker: rig.Docker, caddy: rig.CaddyAdmin);

        await restarted.Deployments.StopAsync(Rig.A, default);

        AssertGone(restarted, Rig.A);
    }

    // ---- teardown never depends on the firewall (Stage 1.3 audit) ------------------------------------------------------------------------------

    [Theory]
    [InlineData(Step.Stop)]
    [InlineData(Step.RouteRemoval)]
    [InlineData(Step.ContainerRemoval)]
    [InlineData(Step.NetworkRemoval)]
    public async Task A_delete_is_interrupted_and_completed_while_the_firewall_is_not_verified(Step step)
    {
        var rig = await RunningAsync();
        rig.Gate.Ok = false;                                                      // the verdict is bad for the whole delete, retries and restart included
        FailAt(rig, step);
        await Assert.ThrowsAnyAsync<Exception>(() => rig.Deployments.StopAsync(Rig.A, default));
        rig.CaddyAdmin.Interceptor = null;

        var restarted = new Rig(docker: rig.Docker, caddy: rig.CaddyAdmin);
        restarted.Gate.Ok = false;
        var report = await restarted.Reconciler.ReconcileAsync(default);          // never re-publishes, with or without a verdict
        Assert.Empty(report.RoutesUpserted);
        await restarted.Deployments.StopAsync(Rig.A, default);                    // and the repeated delete still completes

        AssertGone(restarted, Rig.A);
    }

    [Fact]
    public async Task The_reconciler_finishes_an_interrupted_delete_while_the_firewall_is_not_verified()
    {
        var rig = await RunningAsync();
        FailAt(rig, Step.ContainerRemoval);
        await Assert.ThrowsAnyAsync<Exception>(() => rig.Deployments.StopAsync(Rig.A, default));
        rig.CaddyAdmin.Interceptor = null;
        rig.Gate.Ok = false;

        var report = await rig.Reconciler.ReconcileAsync(default);

        Assert.Equal([Rig.A], report.StopsFinished);                              // removals are never gated
        AssertGone(rig, Rig.A);
    }

    [Fact]
    public async Task The_reconciler_removes_an_orphan_route_while_the_firewall_is_not_verified()
    {
        var rig = await RunningAsync();
        rig.Docker.Containers[Tenant(Rig.A)].Running = false;                     // the tenant is not running, its route is an orphan
        var restarted = new Rig(docker: rig.Docker, caddy: rig.CaddyAdmin);      // (a restarted Runtime Manager: no registry entry owns it)
        restarted.Gate.Ok = false;

        var report = await restarted.Reconciler.ReconcileAsync(default);

        Assert.Equal([Rig.A], report.RoutesRemoved);
        Assert.Null(restarted.CaddyAdmin.Route(Rig.A));
    }

    [Fact]
    public async Task A_delete_of_something_that_is_already_gone_is_confirmed_too()
    {
        var rig = new Rig();
        await rig.Deployments.StopAsync(Rig.A, default);      // never existed: the Deploy API treats the answer as "confirmed"
        await rig.Deployments.StopAsync(Rig.A, default);
        AssertGone(rig, Rig.A);
    }

    [Fact]
    public async Task The_stop_is_the_first_thing_a_delete_does()
    {
        var rig = await RunningAsync();
        bool? runningWhenTheRouteWasRemoved = null;
        rig.CaddyAdmin.Interceptor = r =>
        {
            if (r.Method == HttpMethod.Delete) runningWhenTheRouteWasRemoved = rig.Docker.Containers[Tenant(Rig.A)].Running;
            return null;
        };

        await rig.Deployments.StopAsync(Rig.A, default);

        Assert.False(runningWhenTheRouteWasRemoved);   // by the time the route is removed the container has already been stopped
    }


    [Fact]
    public async Task A_delete_needs_no_caddy_to_stop_the_container()
    {
        // Caddy is down: the route cannot be removed, but the tenant container is stopped anyway (and is not re-exposed once Caddy is back).
        var rig = await RunningAsync();
        FailAt(rig, Step.RouteRemoval);

        await Assert.ThrowsAnyAsync<Exception>(() => rig.Deployments.StopAsync(Rig.A, default));

        Assert.False(rig.Docker.Containers[Tenant(Rig.A)].Running);
    }

    [Fact]
    public async Task A_deployment_whose_container_exited_is_never_re_exposed_by_the_reconciler()
    {
        var rig = await RunningAsync();
        rig.Docker.Containers[Tenant(Rig.A)].Running = false;
        rig.CaddyAdmin.Restart();   // Caddy lost its routes too
        var restarted = new Rig(docker: rig.Docker, caddy: rig.CaddyAdmin);

        var report = await restarted.Reconciler.ReconcileAsync(default);

        Assert.Empty(report.RoutesUpserted);
        Assert.Null(restarted.CaddyAdmin.Route(Rig.A));
    }

    [Fact]
    public async Task A_health_check_never_brings_a_half_deleted_deployment_back()
    {
        var rig = await RunningAsync();
        FailAt(rig, Step.NetworkRemoval);
        await Assert.ThrowsAnyAsync<Exception>(() => rig.Deployments.StopAsync(Rig.A, default));
        rig.Probe.AllUnhealthy = true;

        for (var i = 0; i < 5; i++) await rig.Health.RunOnceAsync(default);

        Assert.DoesNotContain(rig.Docker.Calls, c => c.StartsWith("Containers.Create") && rig.Docker.Calls.Count(x => x.StartsWith("Containers.Create")) > 1);
        Assert.Equal(1, rig.Docker.Calls.Count(c => c.StartsWith("Containers.Create")));   // the original only
    }
}
