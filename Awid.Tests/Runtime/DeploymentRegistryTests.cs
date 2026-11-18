using Awid.Runtime;

namespace Awid.Tests.Runtime;

public sealed class DeploymentRegistryTests
{
    private static StartRequest MakeRequest(string id = "test-deploy-1", string name = "myapp") => new()
    {
        DeploymentId = id,
        DeploymentName = name,
        ImageRef = "registry.example.com/owner/myapp@sha256:abc123",
        OwnerId = "owner",
        Port = 8080,
    };

    [Fact]
    public void Register_then_Get_returns_deployment()
    {
        var registry = new DeploymentRegistry();
        var request = MakeRequest();

        registry.Register(request, "container-abc", "172.18.0.2");

        var state = registry.Get("test-deploy-1");
        Assert.NotNull(state);
        Assert.Equal("test-deploy-1", state.DeploymentId);
        Assert.Equal("container-abc", state.ContainerId);
        Assert.Equal("172.18.0.2", state.ContainerIp);
        Assert.Equal(DeploymentStatus.Starting, state.Status);
        Assert.Equal(0, state.RestartCount);
        Assert.Equal(0, state.ConsecutiveFailures);
    }

    [Fact]
    public void Get_unknown_deployment_returns_null()
    {
        var registry = new DeploymentRegistry();
        Assert.Null(registry.Get("does-not-exist"));
    }

    [Fact]
    public void Remove_returns_true_and_Get_returns_null()
    {
        var registry = new DeploymentRegistry();
        registry.Register(MakeRequest(), "cid", "10.0.0.1");

        Assert.True(registry.Remove("test-deploy-1"));
        Assert.Null(registry.Get("test-deploy-1"));
    }

    [Fact]
    public void Remove_nonexistent_returns_false()
    {
        var registry = new DeploymentRegistry();
        Assert.False(registry.Remove("ghost"));
    }

    [Fact]
    public void RecordSuccess_sets_Running_and_clears_failures()
    {
        var registry = new DeploymentRegistry();
        registry.Register(MakeRequest(), "cid", "10.0.0.1");

        registry.RecordFailure("test-deploy-1");
        registry.RecordFailure("test-deploy-1");
        registry.RecordSuccess("test-deploy-1");

        var state = registry.Get("test-deploy-1")!;
        Assert.Equal(DeploymentStatus.Running, state.Status);
        Assert.Equal(0, state.ConsecutiveFailures);
        Assert.Null(state.LastError);
    }

    [Fact]
    public void RecordFailure_increments_and_returns_count()
    {
        var registry = new DeploymentRegistry();
        registry.Register(MakeRequest(), "cid", "10.0.0.1");

        Assert.Equal(1, registry.RecordFailure("test-deploy-1"));
        Assert.Equal(2, registry.RecordFailure("test-deploy-1"));
        Assert.Equal(3, registry.RecordFailure("test-deploy-1"));

        Assert.Equal(3, registry.Get("test-deploy-1")!.ConsecutiveFailures);
    }

    [Fact]
    public void RecordFailure_on_nonexistent_returns_zero()
    {
        var registry = new DeploymentRegistry();
        Assert.Equal(0, registry.RecordFailure("ghost"));
    }

    [Fact]
    public void IncrementRestarts_increments_restart_count_and_clears_failures()
    {
        var registry = new DeploymentRegistry();
        registry.Register(MakeRequest(), "cid", "10.0.0.1");

        registry.RecordFailure("test-deploy-1");
        registry.RecordFailure("test-deploy-1");

        var count = registry.IncrementRestarts("test-deploy-1");
        Assert.Equal(1, count);

        var state = registry.Get("test-deploy-1")!;
        Assert.Equal(1, state.RestartCount);
        Assert.Equal(0, state.ConsecutiveFailures);
    }

    [Fact]
    public void SetStatus_updates_status_and_error()
    {
        var registry = new DeploymentRegistry();
        registry.Register(MakeRequest(), "cid", "10.0.0.1");

        registry.SetStatus("test-deploy-1", DeploymentStatus.CrashLooping, "Too many restarts");

        var state = registry.Get("test-deploy-1")!;
        Assert.Equal(DeploymentStatus.CrashLooping, state.Status);
        Assert.Equal("Too many restarts", state.LastError);
    }

    [Fact]
    public void RecordRestart_updates_container_id_ip_and_resets_start_time()
    {
        var registry = new DeploymentRegistry();
        registry.Register(MakeRequest(), "old-cid", "10.0.0.1");

        registry.RecordFailure("test-deploy-1");
        registry.RecordRestart("test-deploy-1", "new-cid", "10.0.0.2");

        var state = registry.Get("test-deploy-1")!;
        Assert.Equal("new-cid", state.ContainerId);
        Assert.Equal("10.0.0.2", state.ContainerIp);
        Assert.Equal(DeploymentStatus.Starting, state.Status);
        Assert.Equal(0, state.ConsecutiveFailures);
        Assert.NotNull(state.StartedAt);
        Assert.Null(state.LastError);
    }

    [Fact]
    public void GetAll_returns_all_registered_deployments()
    {
        var registry = new DeploymentRegistry();
        registry.Register(MakeRequest("d1", "app1"), "c1", "10.0.0.1");
        registry.Register(MakeRequest("d2", "app2"), "c2", "10.0.0.2");
        registry.Register(MakeRequest("d3", "app3"), "c3", "10.0.0.3");

        var all = registry.GetAll();
        Assert.Equal(3, all.Count);
        Assert.Contains(all, s => s.DeploymentId == "d1");
        Assert.Contains(all, s => s.DeploymentId == "d2");
        Assert.Contains(all, s => s.DeploymentId == "d3");
    }

    [Fact]
    public void GetAll_excludes_removed_deployments()
    {
        var registry = new DeploymentRegistry();
        registry.Register(MakeRequest("d1", "app1"), "c1", "10.0.0.1");
        registry.Register(MakeRequest("d2", "app2"), "c2", "10.0.0.2");
        registry.Remove("d1");

        var all = registry.GetAll();
        Assert.Single(all);
        Assert.Equal("d2", all[0].DeploymentId);
    }

    [Fact]
    public void StartRequest_resource_defaults_are_sane()
    {
        // Verify the contract defaults haven't been accidentally changed
        var r = new StartRequest
        {
            DeploymentId = "id",
            DeploymentName = "name",
            ImageRef = "img",
            OwnerId = "owner",
        };

        Assert.Equal(8080, r.Port);
        Assert.Equal(256, r.MemoryMb);
        Assert.Equal(0.25, r.CpuCores);
        Assert.Equal(512, r.DiskMb);
        Assert.Equal(128, r.PidsLimit);
        Assert.Equal("/health", r.HealthCheckPath);
        Assert.Empty(r.EnvVars);
    }

    [Fact]
    public void ContainerName_follows_deploy_prefix_convention()
    {
        Assert.Equal("deploy-abc123", ContainerManager.ContainerName("abc123"));
    }

    [Fact]
    public void NetworkName_follows_deploy_prefix_convention()
    {
        Assert.Equal("deploy-abc123", NetworkManager.NetworkName("abc123"));
    }
}
