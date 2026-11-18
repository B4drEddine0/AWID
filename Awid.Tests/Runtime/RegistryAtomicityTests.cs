using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// N10: registry updates and removals are atomic. A write based on a stale read can never recreate a deployment that a delete has removed, a late health
/// result for a container that has since been replaced is ignored, and the Stopping state is never overwritten.
/// </summary>
public sealed class RegistryAtomicityTests
{
    private static StartRequest Request(string id) => Rig.Request(id);

    [Fact]
    public async Task Writers_racing_a_remove_can_never_bring_the_removed_deployment_back()
    {
        // Eight writers hammer the entry with every kind of update while the main thread removes it and then watches: once Remove has returned,
        // the deployment must stay gone however late the writers' updates land.
        var registry = new DeploymentRegistry();
        using var stop = new CancellationTokenSource();
        var writers = Enumerable.Range(0, 8).Select(w => Task.Run(() =>
        {
            var i = 0;
            while (!stop.IsCancellationRequested)
            {
                switch (i++ % 6)
                {
                    case 0: registry.RecordFailure(Rig.A); break;
                    case 1: registry.RecordSuccess(Rig.A); break;
                    case 2: registry.IncrementRestarts(Rig.A); break;
                    case 3: registry.SetStatus(Rig.A, DeploymentStatus.Failed, "x"); break;
                    case 4: registry.RecordRestart(Rig.A, "c2", "172.31.1.9"); break;
                    default: registry.UndoRestartAttempt(Rig.A, registry.Get(Rig.A) ?? DummyState()); break;
                }
            }
        })).ToArray();

        var resurrections = 0;
        for (var round = 0; round < 300; round++)
        {
            registry.Register(Request(Rig.A), "c1", "172.31.1.2");
            await Task.Yield();
            registry.Remove(Rig.A);
            for (var check = 0; check < 200; check++)
            {
                if (registry.Get(Rig.A) is not null) { resurrections++; registry.Remove(Rig.A); break; }
                Thread.SpinWait(50);
            }
        }
        stop.Cancel();
        await Task.WhenAll(writers);

        Assert.Equal(0, resurrections);
    }

    private static DeploymentState DummyState() => new()
    {
        DeploymentId = Rig.A, StartRequest = Request(Rig.A), ContainerId = "c", ContainerIp = "172.31.1.2", Port = 8080, HealthCheckPath = "/health",
        Status = DeploymentStatus.Running, StartedAt = DateTimeOffset.UtcNow, RestartCount = 0, ConsecutiveFailures = 0,
    };

    [Fact]
    public async Task Writers_racing_BeginStopping_never_overwrite_the_Stopping_status()
    {
        for (var round = 0; round < 200; round++)
        {
            var registry = new DeploymentRegistry();
            registry.Register(Request(Rig.A), "c1", "172.31.1.2");
            using var stop = new CancellationTokenSource();
            var writers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                while (!stop.IsCancellationRequested) { registry.RecordFailure(Rig.A); registry.RecordSuccess(Rig.A); registry.SetStatus(Rig.A, DeploymentStatus.Running, null); registry.IncrementRestarts(Rig.A); }
            })).ToArray();

            await Task.Yield();
            registry.BeginStopping(Rig.A);
            Thread.SpinWait(2000);
            var status = registry.Get(Rig.A)!.Status;
            stop.Cancel();
            await Task.WhenAll(writers);

            Assert.Equal(DeploymentStatus.Stopping, status);
            Assert.Equal(DeploymentStatus.Stopping, registry.Get(Rig.A)!.Status);
            Assert.True(registry.IsStopping(Rig.A));
        }
    }

    [Fact]
    public async Task Concurrent_counters_lose_no_update()
    {
        var registry = new DeploymentRegistry();
        registry.Register(Request(Rig.A), "c1", "172.31.1.2");

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => { for (var i = 0; i < 500; i++) registry.IncrementRestarts(Rig.A); })));

        Assert.Equal(4000, registry.Get(Rig.A)!.RestartCount);
    }

    [Fact]
    public async Task Concurrent_failure_counts_lose_no_update()
    {
        var registry = new DeploymentRegistry();
        registry.Register(Request(Rig.A), "c1", "172.31.1.2");

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => { for (var i = 0; i < 500; i++) registry.RecordFailure(Rig.A, "c1"); })));

        Assert.Equal(4000, registry.Get(Rig.A)!.ConsecutiveFailures);
    }

    // ---- stale results are dropped ---------------------------------------------------------------------------------------------------

    [Fact]
    public void A_late_health_result_for_a_replaced_container_is_ignored()
    {
        var registry = new DeploymentRegistry();
        registry.Register(Request(Rig.A), "old-container", "172.31.1.2");
        registry.RecordRestart(Rig.A, "new-container", "172.31.1.3");     // the deployment was restarted onto another container

        registry.RecordSuccess(Rig.A, "old-container");                    // the probe of the OLD container finishes late
        Assert.Equal(DeploymentStatus.Starting, registry.Get(Rig.A)!.Status);   // does not make the new one Running

        Assert.Equal(0, registry.RecordFailure(Rig.A, "old-container"));  // nor count against it
        Assert.Equal(0, registry.Get(Rig.A)!.ConsecutiveFailures);

        registry.RecordSuccess(Rig.A, "new-container");
        Assert.Equal(DeploymentStatus.Running, registry.Get(Rig.A)!.Status);
    }

    [Fact]
    public void A_result_for_a_deployment_that_was_removed_changes_nothing_and_adds_nothing()
    {
        var registry = new DeploymentRegistry();
        registry.Register(Request(Rig.A), "c1", "172.31.1.2");
        registry.Remove(Rig.A);

        registry.RecordSuccess(Rig.A, "c1");
        Assert.Equal(0, registry.RecordFailure(Rig.A, "c1"));
        Assert.Equal(0, registry.IncrementRestarts(Rig.A));
        registry.SetStatus(Rig.A, DeploymentStatus.Running, null);
        registry.RecordRestart(Rig.A, "c2", "172.31.1.4");
        registry.UndoRestartAttempt(Rig.A, DummyState());

        Assert.Null(registry.Get(Rig.A));
        Assert.Empty(registry.GetAll());
    }

    [Fact]
    public void Registering_or_provisioning_a_deployment_that_is_being_deleted_is_refused()
    {
        var registry = new DeploymentRegistry();
        registry.BeginStopping(Rig.A);

        Assert.Throws<InvalidOperationException>(() => registry.Register(Request(Rig.A), "c", "172.31.1.2"));
        Assert.Throws<InvalidOperationException>(() => registry.BeginProvisioning(Request(Rig.A)));
        Assert.Null(registry.Get(Rig.A));
    }

    [Fact]
    public void A_start_that_finishes_after_a_delete_began_cannot_complete()
    {
        var registry = new DeploymentRegistry();
        registry.BeginProvisioning(Request(Rig.A));
        registry.BeginStopping(Rig.A);

        Assert.False(registry.CompleteProvisioning(Rig.A, "c", "172.31.1.2"));
        Assert.Equal(DeploymentStatus.Stopping, registry.Get(Rig.A)!.Status);
    }

    [Fact]
    public void Aborting_provisioning_never_touches_the_state_of_a_delete()
    {
        var registry = new DeploymentRegistry();
        var prior = registry.BeginProvisioning(Request(Rig.A));
        registry.BeginStopping(Rig.A);

        registry.AbortProvisioning(Rig.A, prior);

        Assert.True(registry.IsStopping(Rig.A));   // the tombstone stays until the teardown completes
    }

    [Fact]
    public void Aborting_provisioning_of_a_deployment_that_was_never_registered_before_removes_the_placeholder()
    {
        var registry = new DeploymentRegistry();
        var prior = registry.BeginProvisioning(Request(Rig.A));
        Assert.Null(prior);

        registry.AbortProvisioning(Rig.A, prior);

        Assert.Null(registry.Get(Rig.A));
    }

    [Fact]
    public void A_provisioning_deployment_is_never_monitored()
    {
        var registry = new DeploymentRegistry();
        registry.BeginProvisioning(Request(Rig.A));
        var state = registry.Get(Rig.A)!;
        Assert.False(DeploymentRegistry.IsMonitored(state));
        Assert.Equal(0, registry.RecordFailure(Rig.A));
        registry.RecordSuccess(Rig.A);
        Assert.Equal(DeploymentStatus.Starting, registry.Get(Rig.A)!.Status);

        Assert.True(registry.CompleteProvisioning(Rig.A, "c", "172.31.1.2"));
        Assert.True(DeploymentRegistry.IsMonitored(registry.Get(Rig.A)!));
    }

    [Fact]
    public async Task A_delete_racing_a_health_probe_through_the_real_services_never_leaves_a_registry_entry_behind()
    {
        for (var round = 0; round < 25; round++)
        {
            var rig = new Rig();
            await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
            rig.Probe.AllUnhealthy = true;
            rig.Probe.Latency = TimeSpan.FromMilliseconds(2 + round % 6);

            var health = Task.Run(async () => { for (var i = 0; i < 6; i++) await rig.Health.RunOnceAsync(default); });
            var stop = Task.Run(async () => { await Task.Delay(round % 5); await rig.Deployments.StopAsync(Rig.A, default); });
            await Task.WhenAll(health, stop);

            Assert.Null(rig.Registry.Get(Rig.A));                                   // the late probe results did not recreate it
            Assert.False(rig.Registry.IsStopping(Rig.A));
            Assert.DoesNotContain(ContainerManager.ContainerName(Rig.A), rig.Docker.Containers.Keys);
        }
    }
}
