using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// Stage 1.5 (crash/restart recovery): after a Runtime Manager restart its registry is empty, so a running tenant was never health-checked or restarted again.
/// The reconciler now takes running tenants back, rebuilding the start request from Docker's own record. Only RUNNING containers: an exited one may be half-deleted
/// and only the Deploy API (the owner of "what is wanted") may revive it.
/// </summary>
public sealed class AdoptionTests
{
    private static string Tenant(string id) => ContainerManager.ContainerName(id);

    private static async Task<(Rig First, Rig Restarted)> RestartedAsync()
    {
        var first = new Rig();
        var request = Rig.Request(Rig.A, "my-app", b => b.MemoryMb = 128) with
        {
            EnvVars = new Dictionary<string, string> { ["DATABASE_URL"] = "postgres://x", ["MODE"] = "a=b" },
            HealthCheckPath = "/ready", Port = 9090, CpuCores = 0.5, DiskMb = 256, PidsLimit = 64,
        };
        await first.Deployments.StartAsync(request, default);
        return (first, new Rig(docker: first.Docker, caddy: first.CaddyAdmin));
    }

    [Fact]
    public async Task A_running_tenant_is_adopted_with_the_request_it_was_started_with()
    {
        var (first, restarted) = await RestartedAsync();
        var original = first.Registry.Get(Rig.A)!.StartRequest;
        Assert.Null(restarted.Registry.Get(Rig.A));                                  // the restart emptied the registry

        var report = await restarted.Reconciler.ReconcileAsync(default);

        Assert.Equal([Rig.A], report.Adopted);
        var state = restarted.Registry.Get(Rig.A)!;
        Assert.Equal((original.DeploymentName, original.OwnerId, original.ImageRef, original.Port, original.MemoryMb, original.CpuCores, original.DiskMb, original.PidsLimit, original.HealthCheckPath),
                     (state.StartRequest.DeploymentName, state.StartRequest.OwnerId, state.StartRequest.ImageRef, state.StartRequest.Port, state.StartRequest.MemoryMb, state.StartRequest.CpuCores, state.StartRequest.DiskMb, state.StartRequest.PidsLimit, state.StartRequest.HealthCheckPath));
        Assert.Equal("postgres://x", state.StartRequest.EnvVars["DATABASE_URL"]);
        Assert.Equal("a=b", state.StartRequest.EnvVars["MODE"]);                      // only the first '=' separates name and value
        Assert.False(state.Provisioning);
        Assert.NotEqual("", state.ContainerIp);
    }

    [Fact]
    public async Task An_adopted_tenant_is_health_checked_and_restarted_again()
    {
        var (_, restarted) = await RestartedAsync();
        await restarted.Reconciler.ReconcileAsync(default);
        restarted.Probe.AllUnhealthy = true;

        await restarted.Health.RunOnceAsync(default);                                  // threshold of 1 failure in the test rig

        Assert.Equal(1, restarted.Registry.Get(Rig.A)!.RestartCount);                  // before adoption nothing would ever have restarted it
        Assert.True(restarted.Docker.Containers[Tenant(Rig.A)].Running);
    }

    [Fact]
    public async Task An_adopted_tenant_can_be_deleted_normally()
    {
        var (_, restarted) = await RestartedAsync();
        await restarted.Reconciler.ReconcileAsync(default);

        await restarted.Deployments.StopAsync(Rig.A, default);

        Assert.Null(restarted.Registry.Get(Rig.A));
        Assert.DoesNotContain(Tenant(Rig.A), restarted.Docker.Containers.Keys);
    }

    [Fact]
    public async Task Adoption_is_done_once_and_changes_nothing_the_second_time()
    {
        var (_, restarted) = await RestartedAsync();
        await restarted.Reconciler.ReconcileAsync(default);
        var before = restarted.Registry.Get(Rig.A);

        var second = await restarted.Reconciler.ReconcileAsync(default);

        Assert.Empty(second.Adopted);
        Assert.Same(before, restarted.Registry.Get(Rig.A));
    }

    [Fact]
    public async Task An_exited_container_is_never_adopted()
    {
        // It may be the half-deleted deployment (a delete stops the container first). Only the Deploy API may bring it back.
        var (first, restarted) = await RestartedAsync();
        first.Docker.Containers[Tenant(Rig.A)].Running = false;

        var report = await restarted.Reconciler.ReconcileAsync(default);

        Assert.Empty(report.Adopted);
        Assert.Null(restarted.Registry.Get(Rig.A));
        restarted.Probe.AllUnhealthy = true;
        await restarted.Health.RunOnceAsync(default);
        Assert.False(first.Docker.Containers[Tenant(Rig.A)].Running);                  // nothing revived it
    }

    [Fact]
    public async Task A_deployment_whose_teardown_just_completed_is_not_adopted()
    {
        var (_, restarted) = await RestartedAsync();
        restarted.Registry.MarkDeleted(Rig.A);                                         // (this process finished a delete of it a moment ago)

        var report = await restarted.Reconciler.ReconcileAsync(default);

        Assert.Empty(report.Adopted);
    }

    [Fact]
    public async Task A_container_whose_labels_are_incomplete_is_reported_not_guessed_at()
    {
        var (first, restarted) = await RestartedAsync();
        first.Docker.Containers[Tenant(Rig.A)].Parameters!.Labels.Remove(ContainerManager.OwnerLabel);

        var report = await restarted.Reconciler.ReconcileAsync(default);

        Assert.Empty(report.Adopted);
        Assert.Contains(report.Problems, p => p.Contains("not adopted") && p.Contains("labels"));
        Assert.Null(restarted.Registry.Get(Rig.A));
    }

    [Fact]
    public async Task A_container_that_would_not_pass_a_new_start_is_not_adopted()
    {
        // e.g. an image that is not from the configured registry / the owner's namespace: whatever put it there, the Runtime Manager does not take responsibility.
        var (first, restarted) = await RestartedAsync();
        first.Docker.Containers[Tenant(Rig.A)].Parameters!.Image = "docker.io/library/evil@sha256:" + new string('0', 64);

        var report = await restarted.Reconciler.ReconcileAsync(default);

        Assert.Empty(report.Adopted);
        Assert.Contains(report.Problems, p => p.Contains("does not pass the start validation"));
    }

    [Fact]
    public async Task A_container_whose_limits_cannot_be_read_back_is_not_adopted()
    {
        var (first, restarted) = await RestartedAsync();
        first.Docker.Containers[Tenant(Rig.A)].Parameters!.HostConfig.Memory = 0;

        var report = await restarted.Reconciler.ReconcileAsync(default);

        Assert.Empty(report.Adopted);
        Assert.Contains(report.Problems, p => p.Contains("limits cannot be read back"));
    }

    [Fact]
    public async Task A_tenant_being_deleted_is_not_adopted()
    {
        var (_, restarted) = await RestartedAsync();
        restarted.Registry.BeginStopping(Rig.A);

        var report = await restarted.Reconciler.ReconcileAsync(default);

        Assert.Empty(report.Adopted);
        Assert.Equal([Rig.A], report.StopsFinished);                                   // the interrupted delete is finished instead
    }

    [Fact]
    public async Task Adoption_does_not_need_the_firewall_verdict_because_it_exposes_nothing()
    {
        var (_, restarted) = await RestartedAsync();
        restarted.Gate.Ok = false;

        var report = await restarted.Reconciler.ReconcileAsync(default);

        Assert.Equal([Rig.A], report.Adopted);
        Assert.Empty(report.RoutesUpserted);                                           // but nothing is exposed while the verdict is bad
    }

    [Fact]
    public async Task New_containers_carry_the_labels_adoption_needs()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);

        var labels = rig.Docker.Containers[Tenant(Rig.A)].Parameters!.Labels;

        Assert.Equal(Rig.Owner, labels[ContainerManager.OwnerLabel]);
        Assert.Equal("/health", labels[ContainerManager.HealthPathLabel]);
    }
}
