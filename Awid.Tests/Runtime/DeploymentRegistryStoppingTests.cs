using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>The Stopping lifecycle state (H1): once a delete has begun, nothing but completing the delete may change the deployment.</summary>
public sealed class DeploymentRegistryStoppingTests
{
    private static (DeploymentRegistry Registry, StartRequest Request) Registered(DeploymentStatus? status = null)
    {
        var registry = new DeploymentRegistry();
        var request = Rig.Request(Rig.A);
        registry.Register(request, "container-1", "172.31.2.2");
        if (status is { } s) registry.SetStatus(Rig.A, s, null);
        return (registry, request);
    }

    [Theory]
    [InlineData(DeploymentStatus.Starting, true)]
    [InlineData(DeploymentStatus.Running, true)]
    [InlineData(DeploymentStatus.Failed, true)]       // bounded retries continue
    [InlineData(DeploymentStatus.Stopping, false)]
    [InlineData(DeploymentStatus.Stopped, false)]
    [InlineData(DeploymentStatus.CrashLooping, false)]   // operator intervention
    [InlineData(DeploymentStatus.Unknown, false)]
    public void Only_starting_running_and_failed_deployments_are_monitored(DeploymentStatus status, bool monitored) =>
        Assert.Equal(monitored, DeploymentRegistry.IsMonitored(status));

    [Fact]
    public void Beginning_a_stop_marks_the_deployment_stopping_and_records_a_tombstone()
    {
        var (registry, _) = Registered(DeploymentStatus.Running);

        registry.BeginStopping(Rig.A);

        Assert.Equal(DeploymentStatus.Stopping, registry.Get(Rig.A)!.Status);
        Assert.True(registry.IsStopping(Rig.A));
        Assert.Equal([Rig.A], registry.StoppingIds());
    }

    [Fact]
    public void A_tombstone_exists_even_for_a_deployment_that_is_not_registered()
    {
        var registry = new DeploymentRegistry();
        registry.BeginStopping(Rig.B);   // e.g. found by the reconciler after a Runtime Manager restart
        Assert.True(registry.IsStopping(Rig.B));
        Assert.Null(registry.Get(Rig.B));
    }

    [Fact]
    public void While_stopping_a_late_health_result_cannot_make_the_deployment_running_again()
    {
        var (registry, _) = Registered(DeploymentStatus.Starting);
        registry.BeginStopping(Rig.A);

        registry.RecordSuccess(Rig.A);
        registry.SetStatus(Rig.A, DeploymentStatus.Running, null);
        registry.SetStatus(Rig.A, DeploymentStatus.Failed, "late");
        Assert.Equal(0, registry.RecordFailure(Rig.A));
        Assert.Equal(0, registry.IncrementRestarts(Rig.A));
        registry.RecordRestart(Rig.A, "new-container", "172.31.2.9");

        var state = registry.Get(Rig.A)!;
        Assert.Equal(DeploymentStatus.Stopping, state.Status);
        Assert.Equal("container-1", state.ContainerId);   // a late restart did not even swap the container
        Assert.Equal(0, state.RestartCount);
    }

    [Fact]
    public void A_stopping_deployment_cannot_be_registered_again()
    {
        var (registry, request) = Registered();
        registry.BeginStopping(Rig.A);
        Assert.Throws<InvalidOperationException>(() => registry.Register(request, "c2", "172.31.2.3"));
    }

    [Fact]
    public void Removing_the_deployment_completes_the_stop_and_clears_the_tombstone()
    {
        var (registry, _) = Registered(DeploymentStatus.Running);
        registry.BeginStopping(Rig.A);

        Assert.True(registry.Remove(Rig.A));

        Assert.False(registry.IsStopping(Rig.A));
        Assert.Empty(registry.StoppingIds());
        Assert.Null(registry.Get(Rig.A));
    }

    [Fact]
    public void Removing_clears_a_tombstone_that_had_no_registry_entry()
    {
        var registry = new DeploymentRegistry();
        registry.BeginStopping(Rig.A);
        Assert.False(registry.Remove(Rig.A));   // nothing was registered ...
        Assert.False(registry.IsStopping(Rig.A));   // ... but the tombstone is gone
    }

    [Fact]
    public void Beginning_a_stop_twice_is_harmless()
    {
        var (registry, _) = Registered(DeploymentStatus.Running);
        registry.BeginStopping(Rig.A);
        registry.BeginStopping(Rig.A);
        Assert.Single(registry.StoppingIds());
    }

    [Fact]
    public void A_crash_looping_deployment_does_not_become_running_by_a_stray_success()
    {
        var (registry, _) = Registered(DeploymentStatus.CrashLooping);
        registry.RecordSuccess(Rig.A);
        Assert.Equal(DeploymentStatus.CrashLooping, registry.Get(Rig.A)!.Status);   // operator intervention is still required
    }

    [Fact]
    public void Undoing_a_restart_attempt_restores_the_counters_and_the_status()
    {
        var (registry, _) = Registered(DeploymentStatus.Running);
        var before = registry.Get(Rig.A)!;
        registry.RecordFailure(Rig.A);
        before = registry.Get(Rig.A)!;

        registry.IncrementRestarts(Rig.A);
        registry.SetStatus(Rig.A, DeploymentStatus.Starting, null);
        registry.UndoRestartAttempt(Rig.A, before);

        var after = registry.Get(Rig.A)!;
        Assert.Equal(0, after.RestartCount);
        Assert.Equal(1, after.ConsecutiveFailures);
        Assert.Equal(DeploymentStatus.Running, after.Status);
    }
}
