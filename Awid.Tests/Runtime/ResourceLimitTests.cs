using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>
/// H2: every resource limit has an explicit minimum and maximum. A value below the minimum, zero, negative, NaN or infinite is REJECTED
/// before Docker is called (Docker reads 0, and -1 for PIDs, as "unlimited"); a value above the maximum is CLAMPED to it (the documented
/// contract). These tests drive both the validator and the real container creation against the in-memory Docker, and read back what
/// Docker would have received.
/// </summary>
public sealed class ResourceLimitTests
{
    private static readonly RuntimeOptions Defaults = new() { AcrHostname = Rig.Acr };

    private static StartRequest Base() => Rig.Request(Rig.A);

    private static async Task<(Rig Rig, FakeDocker.FakeContainer Container)> StartWith(Func<StartRequest, StartRequest> change, Action<RuntimeOptions>? configure = null)
    {
        var rig = new Rig(configure);
        await rig.Containers.StartAsync(change(Base()), default);
        return (rig, rig.Docker.Containers[ContainerManager.ContainerName(Rig.A)]);
    }

    private static async Task AssertRejectedBeforeDocker(Func<StartRequest, StartRequest> change, string field)
    {
        var rig = new Rig();
        var request = change(Base());

        Assert.Contains(RequestValidator.Validate(request, rig.Options), p => p.Contains(field, StringComparison.OrdinalIgnoreCase));
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Containers.StartAsync(request, default));
        Assert.Empty(rig.Docker.Calls);   // Docker never saw it
    }

    // ---- defaults are coherent ---------------------------------------------------------------------------------------------

    [Fact]
    public void The_default_limits_are_valid_and_the_default_request_is_within_them()
    {
        Assert.Null(Defaults.LimitsProblem());
        Assert.Empty(RequestValidator.Validate(Base(), Defaults));
        Assert.InRange(Base().MemoryMb, Defaults.MinMemoryMb, Defaults.MaxMemoryMb);
        Assert.InRange(Base().CpuCores, Defaults.MinCpuCores, Defaults.MaxCpuCores);
        Assert.InRange(Base().DiskMb, Defaults.MinDiskMb, Defaults.MaxDiskMb);
        Assert.InRange(Base().PidsLimit, Defaults.MinPids, Defaults.MaxPids);
    }

    // ---- memory ---------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(31)]   // minimum - 1
    public async Task Memory_below_the_minimum_zero_and_negative_is_rejected(int memoryMb) =>
        await AssertRejectedBeforeDocker(r => r with { MemoryMb = memoryMb }, "Memory");

    [Fact]
    public async Task Memory_at_the_minimum_and_at_the_maximum_is_accepted_exactly()
    {
        var (_, atMin) = await StartWith(r => r with { MemoryMb = Defaults.MinMemoryMb });
        Assert.Equal(Defaults.MinMemoryMb * 1024L * 1024L, atMin.Parameters!.HostConfig.Memory);
        Assert.Equal(atMin.Parameters.HostConfig.Memory, atMin.Parameters.HostConfig.MemorySwap);   // no swap

        var (_, atMax) = await StartWith(r => r with { MemoryMb = Defaults.MaxMemoryMb });
        Assert.Equal(Defaults.MaxMemoryMb * 1024L * 1024L, atMax.Parameters!.HostConfig.Memory);
    }

    [Theory]
    [InlineData(513)]
    [InlineData(100_000)]
    [InlineData(int.MaxValue)]
    public async Task Memory_above_the_maximum_is_clamped_without_overflow(int memoryMb)
    {
        var (_, container) = await StartWith(r => r with { MemoryMb = memoryMb });
        Assert.Equal(Defaults.MaxMemoryMb * 1024L * 1024L, container.Parameters!.HostConfig.Memory);
    }

    // ---- CPU ------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(0.0)]
    [InlineData(-0.0)]
    [InlineData(-1.0)]
    [InlineData(0.049999)]   // just below the minimum
    [InlineData(double.Epsilon)]
    public async Task Cpu_that_is_not_finite_zero_negative_or_below_the_minimum_is_rejected(double cpu) =>
        await AssertRejectedBeforeDocker(r => r with { CpuCores = cpu }, "CPU");

    [Fact]
    public async Task Cpu_at_the_minimum_and_maximum_is_accepted_exactly_and_never_becomes_zero_nano_cpus()
    {
        var (_, atMin) = await StartWith(r => r with { CpuCores = Defaults.MinCpuCores });
        Assert.Equal((long)(Defaults.MinCpuCores * 1_000_000_000), atMin.Parameters!.HostConfig.NanoCPUs);
        Assert.True(atMin.Parameters.HostConfig.NanoCPUs > 0);

        var (_, atMax) = await StartWith(r => r with { CpuCores = Defaults.MaxCpuCores });
        Assert.Equal((long)(Defaults.MaxCpuCores * 1_000_000_000), atMax.Parameters!.HostConfig.NanoCPUs);
    }

    [Theory]
    [InlineData(1.0001)]
    [InlineData(64.0)]
    [InlineData(double.MaxValue)]   // finite, so accepted and clamped; infinity is rejected above
    public async Task Cpu_above_the_maximum_is_clamped(double cpu)
    {
        var (_, container) = await StartWith(r => r with { CpuCores = cpu });
        Assert.Equal((long)(Defaults.MaxCpuCores * 1_000_000_000), container.Parameters!.HostConfig.NanoCPUs);
    }

    // ---- disk -------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(63)]
    public async Task Disk_below_the_minimum_zero_and_negative_is_rejected(int diskMb) =>
        await AssertRejectedBeforeDocker(r => r with { DiskMb = diskMb }, "Disk");

    [Fact]
    public async Task Disk_at_the_minimum_and_maximum_is_accepted_exactly()
    {
        var (_, atMin) = await StartWith(r => r with { DiskMb = Defaults.MinDiskMb });
        Assert.Equal($"{Defaults.MinDiskMb}m", atMin.Parameters!.HostConfig.StorageOpt["size"]);
        var (_, atMax) = await StartWith(r => r with { DiskMb = Defaults.MaxDiskMb });
        Assert.Equal($"{Defaults.MaxDiskMb}m", atMax.Parameters!.HostConfig.StorageOpt["size"]);
    }

    [Theory]
    [InlineData(2049)]
    [InlineData(int.MaxValue)]
    public async Task Disk_above_the_maximum_is_clamped(int diskMb)
    {
        var (_, container) = await StartWith(r => r with { DiskMb = diskMb });
        Assert.Equal($"{Defaults.MaxDiskMb}m", container.Parameters!.HostConfig.StorageOpt["size"]);
    }

    // ---- PIDs -------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(-1)]   // Docker: unlimited
    [InlineData(0)]    // Docker: unlimited
    [InlineData(15)]
    public async Task Pids_below_the_minimum_zero_and_negative_are_rejected(int pids) =>
        await AssertRejectedBeforeDocker(r => r with { PidsLimit = pids }, "PID");

    [Fact]
    public async Task Pids_at_the_minimum_and_maximum_are_accepted_exactly_and_never_zero_or_negative()
    {
        var (_, atMin) = await StartWith(r => r with { PidsLimit = Defaults.MinPids });
        Assert.Equal(Defaults.MinPids, atMin.Parameters!.HostConfig.PidsLimit);
        var (_, atMax) = await StartWith(r => r with { PidsLimit = Defaults.MaxPids });
        Assert.Equal(Defaults.MaxPids, atMax.Parameters!.HostConfig.PidsLimit);
        Assert.True(atMin.Parameters.HostConfig.PidsLimit > 0);
    }

    [Theory]
    [InlineData(129)]
    [InlineData(int.MaxValue)]
    public async Task Pids_above_the_maximum_are_clamped(int pids)
    {
        var (_, container) = await StartWith(r => r with { PidsLimit = pids });
        Assert.Equal(Defaults.MaxPids, container.Parameters!.HostConfig.PidsLimit);
    }

    // ---- every limit at once, and the configured bounds ---------------------------------------------------------------------------

    [Fact]
    public void Every_invalid_limit_is_reported_in_one_answer()
    {
        var problems = RequestValidator.Validate(Base() with { MemoryMb = 0, CpuCores = double.NaN, DiskMb = -1, PidsLimit = 0 }, Defaults);
        Assert.Equal(4, problems.Count(p => p.Contains("Memory") || p.Contains("CPU") || p.Contains("Disk") || p.Contains("PID")));
    }

    [Fact]
    public void The_validator_without_options_uses_the_default_limits() =>
        Assert.NotEmpty(RequestValidator.Validate(Base() with { PidsLimit = 0 }));

    [Theory]
    [InlineData("memory-max-below-min")]
    [InlineData("zero-min")]
    [InlineData("nan-min-cpu")]
    [InlineData("cpu-max-below-min")]
    public async Task Misconfigured_limits_stop_every_start_and_are_reported(string scenario)
    {
        Action<RuntimeOptions> configure = scenario switch
        {
            "memory-max-below-min" => o => o.MaxMemoryMb = o.MinMemoryMb - 1,
            "zero-min" => o => o.MinPids = 0,
            "nan-min-cpu" => o => o.MinCpuCores = double.NaN,
            _ => o => o.MaxCpuCores = o.MinCpuCores / 2,
        };
        var rig = new Rig(configure);

        Assert.NotNull(rig.Options.LimitsProblem());
        Assert.Contains(RequestValidator.Validate(Base(), rig.Options), p => p.Contains("limits"));
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Containers.StartAsync(Base(), default));
        Assert.Empty(rig.Docker.Calls);
    }

    [Fact]
    public async Task A_deployment_service_start_rejects_a_zero_limit_before_taking_any_lock_or_touching_docker()
    {
        var rig = new Rig();
        await Assert.ThrowsAsync<InvalidStartRequestException>(() => rig.Deployments.StartAsync(Base() with { PidsLimit = 0 }, default));
        Assert.Empty(rig.Docker.Calls);
        Assert.Equal(0, rig.Locks.ActiveKeys);
        Assert.Null(rig.Registry.Get(Rig.A));
    }
}
