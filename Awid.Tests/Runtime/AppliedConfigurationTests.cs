using Awid.Runtime;
using Docker.DotNet.Models;

namespace Awid.Tests.Runtime;

/// <summary>
/// N5: nothing is trusted because it was requested. After create (and BEFORE start) the container is inspected: Docker must have given no warning,
/// it must run the verified image, and every limit and hardening option must read back as requested. Anything else fails the start; the container is
/// removed and never runs.
/// </summary>
public sealed class AppliedConfigurationTests
{
    private static string Tenant(string id) => ContainerManager.ContainerName(id);

    private static HostConfig Copy(HostConfig h) => new()
    {
        Memory = h.Memory, MemorySwap = h.MemorySwap, NanoCPUs = h.NanoCPUs, PidsLimit = h.PidsLimit,
        StorageOpt = new Dictionary<string, string>(h.StorageOpt), NetworkMode = h.NetworkMode, Privileged = h.Privileged,
        CapDrop = [.. h.CapDrop], CapAdd = [.. h.CapAdd], SecurityOpt = [.. h.SecurityOpt], RestartPolicy = h.RestartPolicy,
        ReadonlyRootfs = h.ReadonlyRootfs,
    };

    /// <summary>Docker "applies" what was requested except for one change.</summary>
    private static Rig RigWhereDockerApplies(Action<HostConfig, FakeDocker.FakeContainer> change)
    {
        var rig = new Rig();
        rig.Docker.OnCreate = c => { var applied = Copy(c.Parameters!.HostConfig); change(applied, c); c.AppliedHostConfig = applied; };
        return rig;
    }

    public static TheoryData<string, Action<HostConfig, FakeDocker.FakeContainer>, string> Mismatches => new()
    {
        { "memory not applied", (h, _) => h.Memory = 0, "memory is 0" },
        { "memory lower", (h, _) => h.Memory /= 2, "memory is" },
        { "swap allowed", (h, _) => h.MemorySwap = 0, "no swap" },
        { "swap larger", (h, _) => h.MemorySwap *= 2, "no swap" },
        { "cpu not applied", (h, _) => h.NanoCPUs = 0, "nano-CPUs" },
        { "cpu higher", (h, _) => h.NanoCPUs *= 4, "nano-CPUs" },
        { "pids unlimited", (h, _) => h.PidsLimit = -1, "PID limit" },
        { "pids zero", (h, _) => h.PidsLimit = 0, "PID limit" },
        { "disk quota dropped", (h, _) => h.StorageOpt = new Dictionary<string, string>(), "disk limit" },
        { "disk quota different", (h, _) => h.StorageOpt["size"] = "999999m", "disk limit" },
        { "privileged", (h, _) => h.Privileged = true, "privileged" },
        { "capabilities not dropped", (h, _) => h.CapDrop = [], "CapDrop" },
        { "capability added", (h, _) => h.CapAdd = ["NET_ADMIN"], "capabilities were added" },
        { "no-new-privileges missing", (h, _) => h.SecurityOpt = [], "no-new-privileges" },
        { "host network", (h, _) => h.NetworkMode = "host", "network mode" },
        { "restart policy", (h, _) => h.RestartPolicy = new RestartPolicy { Name = RestartPolicyKind.Always }, "restart policy" },
        { "bind mount", (h, _) => h.Binds = ["/var/run/docker.sock:/var/run/docker.sock"], "bind mounts" },
        { "mount", (h, c) => c.MountDestinations.Add("/data"), "mount(s): /data" },
        { "host PID namespace", (h, _) => h.PidMode = "host", "PID mode" },
    };

    [Theory]
    [MemberData(nameof(Mismatches))]
    public async Task A_limit_or_option_that_Docker_did_not_apply_fails_the_start_before_the_container_runs(
        string _, Action<HostConfig, FakeDocker.FakeContainer> change, string expected)
    {
        var rig = RigWhereDockerApplies(change);

        var ex = await Assert.ThrowsAsync<AppliedConfigurationException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains(ex.Problems, p => p.Contains(expected, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(rig.Docker.Calls, c => c.StartsWith("Containers.Start"));            // never ran a single instruction
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);                          // removed
        Assert.DoesNotContain(rig.Docker.Calls, c => c.StartsWith("Networks.Connect"));            // and never exposed
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);                            // the network of this start is removed again
    }

    [Fact]
    public async Task A_docker_warning_on_create_is_a_failure_not_a_log_line()
    {
        var rig = new Rig();
        rig.Docker.NextCreateWarnings.Add("Your kernel does not support swap limit capabilities or the cgroup is not mounted. Memory limited without swap.");

        var ex = await Assert.ThrowsAsync<AppliedConfigurationException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains(ex.Problems, p => p.StartsWith("Docker warning:") && p.Contains("swap limit"));
        Assert.DoesNotContain(rig.Docker.Calls, c => c.StartsWith("Containers.Start"));
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);
    }

    [Fact]
    public async Task Every_mismatch_is_reported_at_once()
    {
        var rig = RigWhereDockerApplies((h, _) => { h.Memory = 0; h.NanoCPUs = 0; h.Privileged = true; });
        rig.Docker.NextCreateWarnings.Add("a warning");

        var ex = await Assert.ThrowsAsync<AppliedConfigurationException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.True(ex.Problems.Count >= 4);
    }

    [Fact]
    public async Task When_everything_was_applied_the_start_succeeds_and_reports_the_applied_limits()
    {
        var rig = new Rig();

        var started = await rig.Containers.StartAsync(Rig.Request(Rig.A, tweak: b => b.MemoryMb = 128), default);

        Assert.Equal(new AppliedLimits(128, 0.25, 512, 128), started.Applied);
        Assert.Contains(rig.Docker.Calls, c => c.StartsWith("Containers.Start"));
    }

    [Fact]
    public async Task A_request_above_the_maximum_is_clamped_and_the_clamped_values_are_what_is_verified_and_reported()
    {
        var rig = new Rig();   // default maxima: 512 MB, 1 CPU, 2048 MB disk, 128 PIDs
        var request = Rig.Request(Rig.A, tweak: b => b.MemoryMb = 100_000);

        var response = await rig.Deployments.StartAsync(request with { CpuCores = 64, DiskMb = 1_000_000, PidsLimit = 100_000 }, default);

        Assert.Equal((512, 1.0, 2048, 128), (response.AppliedMemoryMb, response.AppliedCpuCores, response.AppliedDiskMb, response.AppliedPidsLimit));
    }

    [Fact]
    public async Task A_mismatch_through_the_deployment_service_leaves_no_placeholder_route_or_reservation()
    {
        var rig = RigWhereDockerApplies((h, _) => h.Memory = 0);

        await Assert.ThrowsAsync<AppliedConfigurationException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));

        Assert.Null(rig.Registry.Get(Rig.A));
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
    }

    [LinuxFact]
    public async Task A_mismatch_is_a_500_through_the_running_service_and_names_the_problem()
    {
        await using var host = await RuntimeApiHost.StartAsync(RigWhereDockerApplies((h, _) => h.Privileged = true));

        var response = await host.PostAsync(Rig.Request(Rig.A));

        Assert.Equal(System.Net.HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("privileged", await response.Content.ReadAsStringAsync());
    }
}
