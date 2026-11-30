using System.Net;
using System.Net.Http.Json;
using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// The NON-destructive stop (<see cref="DeploymentService.SuspendAsync"/>, <c>POST /deployments/{id}/stop</c>): it stops and removes the container, route and network but never marks
/// the deployment deleted, so the same deployment can be started again at once - unlike the delete, whose tombstone refuses late starts. Against the in-memory Docker and Caddy.
/// </summary>
public sealed class SuspendTests
{
    private static async Task<Rig> RunningAsync()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A, "my-app"), default);
        rig.Registry.RecordSuccess(Rig.A);
        return rig;
    }

    [Fact]
    public async Task A_stop_removes_the_container_route_and_network_but_does_not_mark_the_deployment_deleted()
    {
        var rig = await RunningAsync();

        await rig.Deployments.SuspendAsync(Rig.A, default);

        Assert.DoesNotContain(NetworkManager.NetworkName(Rig.A), rig.Docker.Containers.Keys);
        Assert.DoesNotContain(NetworkManager.NetworkName(Rig.A), rig.Docker.Networks.Keys);
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
        Assert.Null(rig.Registry.Get(Rig.A));
        Assert.False(rig.Registry.IsStopping(Rig.A));
        Assert.False(rig.Registry.WasRecentlyDeleted(Rig.A));   // the difference from the delete
        Assert.Equal(0, rig.Locks.ActiveKeys);
    }

    [Fact]
    public async Task A_stopped_deployment_starts_again_with_the_same_id_and_name_while_a_deleted_one_is_refused()
    {
        var rig = await RunningAsync();
        await rig.Deployments.SuspendAsync(Rig.A, default);

        var started = await rig.Deployments.StartAsync(Rig.Request(Rig.A, "my-app"), default);
        Assert.Equal(Rig.A, started.DeploymentId);
        Assert.NotNull(rig.CaddyAdmin.Route(Rig.A));
        Assert.Contains(NetworkManager.NetworkName(Rig.A), rig.Docker.Containers.Keys);

        await rig.Deployments.StopAsync(Rig.A, default);   // the real delete
        await Assert.ThrowsAsync<DeploymentDeletedException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A, "my-app"), default));
    }

    [Fact]
    public async Task Stopping_twice_or_stopping_what_is_not_held_succeeds()
    {
        var rig = await RunningAsync();
        await rig.Deployments.SuspendAsync(Rig.A, default);
        await rig.Deployments.SuspendAsync(Rig.A, default);
        await rig.Deployments.SuspendAsync(Rig.B, default);
        Assert.Null(rig.Registry.Get(Rig.B));
    }

    [Fact]
    public async Task A_stop_during_a_delete_is_refused_and_changes_nothing()
    {
        var rig = await RunningAsync();
        rig.Registry.BeginStopping(Rig.A);

        await Assert.ThrowsAsync<DeploymentStoppingException>(() => rig.Deployments.SuspendAsync(Rig.A, default));
        Assert.True(rig.Registry.IsStopping(Rig.A));
        Assert.NotNull(rig.CaddyAdmin.Route(Rig.A));
    }

    [Fact]
    public async Task A_stop_that_fails_part_way_leaves_an_exited_container_that_the_health_checker_and_the_reconciler_never_bring_back_and_a_retry_finishes()
    {
        var rig = await RunningAsync();
        rig.Docker.Faults["RemoveContainerAsync"] = new InvalidOperationException("injected: container removal failed");

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Deployments.SuspendAsync(Rig.A, default));

        Assert.Null(rig.CaddyAdmin.Route(Rig.A));                                  // traffic stopped
        Assert.Equal(DeploymentStatus.Stopped, rig.Registry.Get(Rig.A)!.Status);   // not monitored: the health checker leaves it alone
        rig.Probe.AllUnhealthy = true;
        await rig.Health.RunOnceAsync(default);
        await rig.Reconciler.ReconcileAsync(default);
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));                                  // the reconciler did not re-expose it

        rig.Docker.Faults.Remove("RemoveContainerAsync");
        await rig.Deployments.SuspendAsync(Rig.A, default);
        Assert.Null(rig.Registry.Get(Rig.A));
        Assert.DoesNotContain(NetworkManager.NetworkName(Rig.A), rig.Docker.Containers.Keys);
    }

    [Fact]
    public async Task The_endpoint_answers_204_and_409_during_a_delete()
    {
        await using var api = await RuntimeApiHost.StartAsync(new Rig());
        Assert.Equal(HttpStatusCode.Created, (await api.Client.PostAsJsonAsync("deployments", Rig.Request(Rig.A))).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await api.Client.PostAsync($"deployments/{Rig.A}/stop", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.Client.GetAsync($"deployments/{Rig.A}")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await api.Client.PostAsJsonAsync("deployments", Rig.Request(Rig.A))).StatusCode);   // started again

        api.Rig.Registry.BeginStopping(Rig.A);
        Assert.Equal(HttpStatusCode.Conflict, (await api.Client.PostAsync($"deployments/{Rig.A}/stop", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await api.Client.PostAsync("deployments/--help/stop", null)).StatusCode);
    }
}
